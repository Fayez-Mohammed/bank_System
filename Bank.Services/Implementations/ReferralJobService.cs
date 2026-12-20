using Bank.DAL.Context;
using Bank.DAL.Models.SystemModels;
using Bank.Repo.Interfaces;
using Bank.Services.HangFireJobs;
using Bank.Services.Helpers;
using Bank.Services.Interfaces;
using Bank.Shared.DTOs;
using Bank.Shared.DTOs.ReferralJobDTOs;
using Bank.Shared.Enums;
using ClosedXML.Excel;
using ExcelDataReader.Exceptions;
using Hangfire;
using Microsoft.AspNetCore.Http;
using Npgsql;
using NpgsqlTypes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using System.Text.Json;
namespace Bank.Services.Implementations;

public class ReferralJobService : IReferralJobService
{
    private const long MaxUploadSizeBytes = 50L * 1024 * 1024;
    private static readonly string[] AllowedExtensions = { ".xlsx", ".xlsm", ".xltx", ".xltm", ".xlsb", ".xls", ".csv" };

    private readonly ILogger<ReferralJobService> _logger;
    private readonly IUnitOfWork _unit;
    private readonly AppDbContext _dbContext;
    private readonly IPlateColumnDetector _columnDetector;
    private readonly IBackgroundJobClient _backgroundJobClient;
    private readonly ICheckPlateCacheService _checkPlateCache;
    private readonly ReferralUploadCache _uploads;

    // لوحة إحالة واحدة بعد قراءتها من الملف — القيمة الخام + باقي أعمدة نفس الصف كـ JSON.
    private sealed record RawReferralPlate(string RawPlate, string? ExtraDataJson);
    private readonly IPermissionService _permissions;
    public ReferralJobService(
        ILogger<ReferralJobService> logger, IUnitOfWork unit, AppDbContext dbContext,
        IPlateColumnDetector columnDetector, IBackgroundJobClient backgroundJobClient,
        ICheckPlateCacheService checkPlateCache, IPermissionService permissions,
        ReferralUploadCache uploads)
    {
        _uploads = uploads;
        _permissions = permissions;
        _logger = logger;
        _unit = unit;
        _dbContext = dbContext;
        _columnDetector = columnDetector;
        _backgroundJobClient = backgroundJobClient;
        _checkPlateCache = checkPlateCache;
    }
    public async Task<ApiResponse<int>> DeleteAllAsync(Guid currentUserId, CancellationToken cancellationToken = default)
    {
        // عمليات الفرز اللي المستخدم ده عملها هو بس (مش بتاعة الجروب كله)
        var query = _dbContext.ReferralJobs.Where(j => j.UserId == currentUserId);

        var count = await query.CountAsync(cancellationToken);
        if (count == 0) return ApiResponse<int>.SuccessResponse(0, "مفيش عمليات فرز تمسحها أصلاً.");

        // Cascade في الداتابيز بيشيل ReferralPlates وMatchResults تلقائيًا
        await query.ExecuteDeleteAsync(cancellationToken);

        _logger.LogInformation("Deleted all {Count} referral jobs for user {UserId}", count, currentUserId);
        return ApiResponse<int>.SuccessResponse(count, $"اتمسح {count} عملية فرز.");
    }
    public async Task<ApiResponse<Guid>> CreateFromActiveCheckFileAsync(
     Guid userId, CancellationToken cancellationToken = default)
    {
        var userScope = await _dbContext.Users
            .AsNoTracking()
            .WithEffectiveGroup()
            .Where(x => x.User.Id == userId)
            .Select(x => new { x.GroupId })
            .FirstOrDefaultAsync(cancellationToken);

        if (userScope is null) return ApiResponse<Guid>.Fail("المستخدم غير موجود.");

        var activeCheckFile = await _dbContext.CheckFiles
            .AsNoTracking()
            .Where(f => f.IsActive)
            .Where(f => userScope.GroupId.HasValue
                ? f.GroupId == userScope.GroupId.Value
                : f.GroupId == null && f.UploadedBy == userId)
            .FirstOrDefaultAsync(cancellationToken);

        if (activeCheckFile is null)
        {
            return ApiResponse<Guid>.Fail("مفيش ملف تشييك نشط حاليًا.", null, 400);
        }

        var checkPlates = await _dbContext.CheckPlates
            .AsNoTracking()
            .Where(cp => cp.CheckFileId == activeCheckFile.Id)
            .Select(cp => new { cp.RawPlate, cp.VehicleType, cp.BankName })
            .ToListAsync(cancellationToken);

        if (checkPlates.Count == 0)
        {
            return ApiResponse<Guid>.Fail("ملف التشييك النشط فاضي، مفيش لوحات فيه.", null, 400);
        }

        // كل لوحة في ملف التشييك بتتحول لـ "لوحة إحالة"، وأعمدتها الإضافية (ExtraDataJson)
        // هي نوع السيارة والبنك — نفس آلية ExtraDataJson بتاعة ملفات الإحالة المرفوعة عادي.
        var rawPlates = checkPlates.Select(cp =>
        {
            var extra = new Dictionary<string, string?>();
            if (!string.IsNullOrWhiteSpace(cp.VehicleType)) extra["نوع السيارة"] = cp.VehicleType;
            if (!string.IsNullOrWhiteSpace(cp.BankName)) extra["البنك"] = cp.BankName;

            return new RawReferralPlate(cp.RawPlate, extra.Count > 0 ? JsonSerializer.Serialize(extra) : null);
        }).ToList();

        // دايمًا Full — لأن المصدر هنا هو ملف التشييك النشط نفسه. لو استخدمنا New
        // (اللي بيعلّم اللوحات الموجودة في ملف التشييك النشط كـ Skipped) كل اللوحات
        // هتتعلّم Skipped على طول وهو أصلًا نفس الملف.
        return await CreateReferralJobInternalAsync(
            userId, FilterType.Full, SourceType.CheckFile, activeCheckFile.FileName,
            password: null, rawPlates,
            selectedReferralColumns: new List<string> { "نوع السيارة", "البنك" },
            selectedHistoricalColumns: null,
            cancellationToken);
    }

    public async Task<(byte[] FileBytes, string FileName)> ExportCombinedResultsAsync(
    List<Guid> referralJobIds, Guid currentUserId, CancellationToken cancellationToken = default)
    {
        if (referralJobIds is null || referralJobIds.Count == 0)
        {
            throw new ArgumentException("لازم تختار عملية فرز واحدة على الأقل.");
        }

        var distinctIds = referralJobIds.Distinct().ToList();
        var jobs = new List<ReferralJob>();

        foreach (var id in distinctIds)
        {
            var job = await GetJobInScopeAsync(id, currentUserId, cancellationToken)
                ?? throw new KeyNotFoundException($"عملية فرز غير موجودة أو مش تبعتك ({id}).");
            jobs.Add(job);
        }

        var data = await BuildCombinedResultsAsync(jobs, cancellationToken);

        using var workbook = new XLWorkbook();
        WriteMatchedSheet(workbook, "التطابقات", data);

        using var stream = new MemoryStream();
        workbook.SaveAs(stream);

        return (stream.ToArray(), ExcelDownloadNames.Referral());
    }

    private async Task<ReferralResultsResponseDto> BuildCombinedResultsAsync(
     List<ReferralJob> jobs, CancellationToken cancellationToken)
    {
        var jobIds = jobs.Select(j => j.Id).ToList();

        // أولوية كل عملية فرز حسب ترتيبها في الاختيار (اللي جاي الأول بياخد الأولوية
        // لو نفس الصف ظهر في أكتر من عملية).
        var jobPriority = jobs.Select((j, idx) => (j.Id, idx)).ToDictionary(x => x.Id, x => x.idx);

        var selectedHistorical = jobs
            .SelectMany(j => DeserializeHistoricalColumns(j.SelectedHistoricalColumnsJson))
            .Distinct()
            .OrderBy(c => (int)c)
            .ToList();

        var selectedReferral = jobs
            .SelectMany(j => DeserializeStringList(j.ReferralColumnsJson))
            .Distinct()
            .ToList();

        var allRows = await _dbContext.MatchResults
            .AsNoTracking()
            .Where(m => jobIds.Contains(m.ReferralJobId))
            .Select(m => new
            {
                m.Id,
                m.ReferralJobId,
                m.HistoricalPlateId,
                m.NormalizedPlate,
                m.FoundVehicleType,
                m.FoundDistrict,
                m.FoundStreet,
                m.Location,
                m.FoundRecordedAt,
                m.SourceDataFileId,
                SourceFileName = m.SourceDataFile.FileName,
                SortOrder = m.SourceDataFile.SortOrder,
                RawPlate = m.HistoricalPlate.RawPlate,
                Notes = m.HistoricalPlate.Notes,
                RecorderName = m.HistoricalPlate.RecorderName
            })
            .ToListAsync(cancellationToken);

        // دي الإضافة الجديدة: نفس صف الداتا (HistoricalPlateId) ممكن يكون matched في
        // أكتر من عملية فرز من اللي اختارهم المستخدم — نسيب نسخة واحدة بس منه في
        // النتيجة المجمّعة، حسب أولوية ترتيب العمليات المختارة.
        var rows = allRows
            .GroupBy(r => r.HistoricalPlateId)
            .Select(g => g.OrderBy(r => jobPriority[r.ReferralJobId]).First())
            .ToList();

        var extraByJobAndPlate = new Dictionary<string, string?>();
        if (selectedReferral.Count > 0)
        {
            var referralExtras = await _dbContext.ReferralPlates
                .AsNoTracking()
                .Where(p => jobIds.Contains(p.ReferralJobId))
                .Select(p => new { p.ReferralJobId, p.NormalizedPlate, p.ExtraDataJson })
                .ToListAsync(cancellationToken);

            foreach (var e in referralExtras)
            {
                extraByJobAndPlate[$"{e.ReferralJobId}|{e.NormalizedPlate}"] = e.ExtraDataJson;
            }
        }

        // التلوين بعد الـ Dedupe — لو نفس رقم اللوحة لسه ظاهر في أكتر من صف حقيقي
        // مختلف (HistoricalPlateId مختلف)، ده تكرار فعلي وبيفضل ملوّن زي الأول.
        var colorByPlate = rows
            .GroupBy(r => r.NormalizedPlate)
            .Where(g => g.Count() > 1)
            .Select((g, idx) => new { g.Key, Color = idx % ReferralColorPalette.Colors.Count })
            .ToDictionary(x => x.Key, x => x.Color);

        //var groups = rows
        //    .GroupBy(r => new { r.SourceDataFileId, r.SourceFileName, r.SortOrder })
        //    .OrderBy(g => g.Key.SortOrder)
        //    .Select(g => new ReferralResultGroupDto(
        //        g.Key.SourceDataFileId,
        //        g.Key.SourceFileName,
        //        g.Key.SortOrder,
        //        g.OrderBy(r => r.HistoricalPlateId).Select(r =>
        //        {
        //            var dataCols = BuildDataColumns(
        //                selectedHistorical, r.FoundVehicleType, r.FoundDistrict, r.FoundStreet,
        //                r.Location, r.FoundRecordedAt, r.Notes, r.RecorderName);

        //            extraByJobAndPlate.TryGetValue($"{r.ReferralJobId}|{r.NormalizedPlate}", out var extraJson);
        //            var referralCols = BuildReferralColumns(selectedReferral, extraJson);

        //            var hasColor = colorByPlate.TryGetValue(r.NormalizedPlate, out var colorIdx);

        //            return new ReferralResultRowDto(
        //                r.Id, r.HistoricalPlateId, r.NormalizedPlate, r.RawPlate,
        //                hasColor ? colorIdx : null,
        //                dataCols, referralCols);
        //        }).ToList()))
        //    .ToList();
        var groups = rows
    .GroupBy(r => new { r.SourceDataFileId, r.SourceFileName, r.SortOrder })
    .OrderBy(g => g.Key.SortOrder)
    .Select(g =>
    {
        // 1. تحديد أول ظهور لكل حي داخل ملف الداتا المحدد (أقل HistoricalPlateId للحي)
        var districtOrder = g
            .Where(r => !string.IsNullOrWhiteSpace(r.FoundDistrict))
            .GroupBy(r => r.FoundDistrict!.Trim())
            .ToDictionary(dg => dg.Key, dg => dg.Min(r => r.HistoricalPlateId));

        // 2. ترتيب صفوف المجموعة بحسب أولوية الحي ثم بحسب الـ HistoricalPlateId
        var orderedRows = g
            .OrderBy(r => !string.IsNullOrWhiteSpace(r.FoundDistrict) && districtOrder.TryGetValue(r.FoundDistrict.Trim(), out var minId)
                ? minId
                : long.MaxValue)
            .ThenBy(r => r.HistoricalPlateId);

        return new ReferralResultGroupDto(
            g.Key.SourceDataFileId,
            g.Key.SourceFileName,
            g.Key.SortOrder,
            orderedRows.Select(r =>
            {
                var dataCols = BuildDataColumns(
                    selectedHistorical, r.FoundVehicleType, r.FoundDistrict, r.FoundStreet,
                    r.Location, r.FoundRecordedAt, r.Notes, r.RecorderName);

                // الحفاظ على تركيب المفتاح الخاص بالتطابق المدمج
                extraByJobAndPlate.TryGetValue($"{r.ReferralJobId}|{r.NormalizedPlate}", out var extraJson);
                var referralCols = BuildReferralColumns(selectedReferral, extraJson);

                var hasColor = colorByPlate.TryGetValue(r.NormalizedPlate, out var colorIdx);

                return new ReferralResultRowDto(
                    r.Id, r.HistoricalPlateId, r.NormalizedPlate, r.RawPlate,
                    hasColor ? colorIdx : null,
                    dataCols, referralCols);
            }).ToList());
    })
    .ToList();
        return new ReferralResultsResponseDto(
            selectedHistorical.Select(c => c.ToString()).ToList(),
            selectedReferral,
            groups);
    }
    public async Task<ApiResponse<InspectReferralFileResponseDto>> InspectUploadAsync(
        Guid userId, IFormFile file, string? password = null, CancellationToken cancellationToken = default)
    {
        var validationError = ValidateUploadedFile(file);
        if (validationError is not null) return ApiResponse<InspectReferralFileResponseDto>.Fail(validationError, null, 400);

        var extension = Path.GetExtension(file.FileName).ToLowerInvariant();

        using var capacity = _uploads.TryReserve(file.Length, file.FileName);
        byte[]? bytes = null;
        List<ExcelSheetInfo> sheets;
        try
        {
            await using var source = file.OpenReadStream();
            if (capacity is not null)
            {
                // Read once into the exact buffer that the cache will own.
                bytes = GC.AllocateUninitializedArray<byte>((int)file.Length);
                await source.ReadExactlyAsync(bytes, cancellationToken);
            }
            using var buffered = bytes is null ? null : new MemoryStream(bytes, writable: false);
            sheets = ExcelSheetReader.GetSheetsInfo(buffered ?? source, extension, password);
        }
        catch (InvalidPasswordException)
        {
            return ApiResponse<InspectReferralFileResponseDto>.Fail("كلمة مرور الملف مطلوبة أو غير صحيحة.");
        }

        if (sheets.Count == 0)
            return ApiResponse<InspectReferralFileResponseDto>.Fail("الملف مفيهوش أي ورقة عمل ظاهرة فيها بيانات بعد صف العناوين.", null, 400);

        var sheetDtos = sheets.Select(s =>
        {
            var plateColumn = _columnDetector.DetectPlateColumn(s.Headers, s.SampleRows);
            var (colorHeader, vehicleTypeHeader, modelHeader) = ReferralColumnSuggestor.SuggestDefaults(s.Headers);
            var suggestions = new SuggestedReferralColumnsDto(plateColumn, colorHeader, vehicleTypeHeader, modelHeader);
            return new SheetInfoDto(s.Index, s.Name, s.RowCount, s.Headers, suggestions, s.HeaderRowIndex);
        }).ToList();

        cancellationToken.ThrowIfCancellationRequested();
        (Guid? UploadId, DateTime? ExpiresAt) ticket = default;
        if (capacity is not null && bytes is not null)
        {
            try
            {
                ticket = _uploads.TryStore(new(userId, file.FileName, extension, bytes, capacity));
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                _logger.LogWarning(ex, "Referral upload was inspected but could not be cached");
            }
        }

        return ApiResponse<InspectReferralFileResponseDto>.SuccessResponse(
            new InspectReferralFileResponseDto(sheetDtos, ticket.UploadId, ticket.ExpiresAt));
    }

    public async Task<ApiResponse<Guid>> CreateFromUploadAsync(
        Guid userId, CreateReferralJobUploadRequestDto request, CancellationToken cancellationToken = default)
    {
        if ((request.File is not null) == request.UploadId.HasValue || request.UploadId == Guid.Empty)
            return ApiResponse<Guid>.Fail("لازم تبعت الملف أو معرّف الرفع، واحد منهم بس.");

        if (request.File is not null)
        {
            var validationError = ValidateUploadedFile(request.File);
            if (validationError is not null) return ApiResponse<Guid>.Fail(validationError);
        }

        if (request.Sheets is null || request.Sheets.Count == 0)
        {
            return ApiResponse<Guid>.Fail("لازم تختار Sheet واحدة على الأقل وتحدد عمود رقم اللوحة فيها.", null, 400);
        }

        if (request.UploadId is not Guid id)
            return await CreateFromFileAsync(userId, request, null, cancellationToken);

        switch (_uploads.TryClaim(id, userId, out var upload))
        {
            case ReferralUploadCache.Claim.Forbidden:
                return ApiResponse<Guid>.Fail("ليس لديك صلاحية استخدام هذا الملف.", null, 403);
            case ReferralUploadCache.Claim.InProgress:
                return ApiResponse<Guid>.Fail("جاري إنشاء عملية الفرز.", ["UPLOAD_IN_PROGRESS"], 409);
        }

        try
        {
            // A lost commit acknowledgement can leave both the bytes and a durable job.
            // Older versions could also persist a job without its plates.
            var existing = await _dbContext.ReferralJobs
                .Where(j => j.Id == id && j.UserId == userId && j.SourceType == SourceType.FileUpload)
                .Select(j => new { j.TotalReferralPlates, Stored = j.ReferralPlates.Count })
                .SingleOrDefaultAsync(cancellationToken);
            if (existing is not null)
            {
                if (existing.Stored == 0 || existing.Stored != existing.TotalReferralPlates)
                    return ApiResponse<Guid>.Fail("عملية الفرز غير مكتملة. تواصل مع الدعم.", ["UPLOAD_INCOMPLETE"], 409);

                _uploads.Remove(id);
                return ApiResponse<Guid>.Fail("تم إنشاء عملية الفرز لهذا الملف بالفعل.", ["UPLOAD_ALREADY_CONSUMED"], 409);
            }

            if (upload is null)
                return ApiResponse<Guid>.Fail("انتهت صلاحية الملف أو لم يعد متاحًا. ارفعه مرة أخرى.", ["UPLOAD_EXPIRED_OR_MISSING"], 410);

            var result = await CreateFromFileAsync(userId, request, upload, cancellationToken);
            if (result.Success) _uploads.Remove(id);
            return result;
        }
        finally
        {
            if (upload is not null) _uploads.Release(id, upload);
        }
    }

    private async Task<ApiResponse<Guid>> CreateFromFileAsync(
        Guid userId, CreateReferralJobUploadRequestDto request, ReferralUploadCache.Upload? upload,
        CancellationToken cancellationToken)
    {
        var fileName = upload?.FileName ?? request.File!.FileName;
        var extension = upload?.Extension ?? Path.GetExtension(fileName).ToLowerInvariant();
        var selections = new Dictionary<int, SheetSelectionDto>();
        foreach (var selection in request.Sheets)
        {
            if (!selections.TryAdd(selection.SheetIndex, selection))
                return ApiResponse<Guid>.Fail("لازم تختار كل ورقة عمل مرة واحدة بس.");
        }

        List<ExcelSheetData> sheets;
        try
        {
            await using var stream = upload is null
                ? request.File!.OpenReadStream()
                : new MemoryStream(upload.Bytes, writable: false);
            sheets = ExcelSheetReader.ReadSelectedSheets(stream, extension, false, selections.Keys.ToList(), request.Password);
        }
        catch (InvalidPasswordException)
        {
            return ApiResponse<Guid>.Fail("كلمة مرور الملف مطلوبة أو غير صحيحة.");
        }

        if (sheets.Count == 0)
            return ApiResponse<Guid>.Fail("أوراق العمل المختارة مفيهاش بيانات بعد صف العناوين.", null, 400);

        var rawPlates = new List<RawReferralPlate>();

        foreach (var sheet in sheets)
        {
            if (!selections.TryGetValue(sheet.Index, out var selection)) continue;

            var plateColIdx = selection.PlateColumnIndex;
            var headerRowIdx = selection.HeaderRowIndex;
            if (headerRowIdx < 0 || headerRowIdx >= sheet.Rows.Count)
            {
                _logger.LogWarning("Invalid header row index {Index} for sheet '{SheetName}' — skipping sheet", headerRowIdx, sheet.Name);
                continue;
            }

            var headerRow = sheet.Rows[headerRowIdx];
            if (plateColIdx < 0 || plateColIdx >= headerRow.Count)
            {
                _logger.LogWarning("Invalid plate column index {Index} for sheet '{SheetName}' — skipping sheet", plateColIdx, sheet.Name);
                continue;
            }

            var dataRows = sheet.Rows.Skip(headerRowIdx + 1);

            foreach (var dataRow in dataRows)
            {
                if (plateColIdx >= dataRow.Count) continue;
                var rawPlate = dataRow[plateColIdx]?.Trim();
                if (string.IsNullOrWhiteSpace(rawPlate)) continue;

                // نخزّن كل أعمدة الصف الأخرى (مش بس المختار للعرض) عشان لو المستخدم
                // غيّر اختيار الأعمدة بعدين ما يبقاش محتاج يرفع الملف تاني.
                Dictionary<string, string?>? extra = null;
                for (var i = 0; i < headerRow.Count && i < dataRow.Count; i++)
                {
                    if (i == plateColIdx) continue;
                    var header = headerRow[i]?.Trim();
                    if (string.IsNullOrWhiteSpace(header)) continue;
                    var value = dataRow[i]?.Trim();
                    if (string.IsNullOrWhiteSpace(value)) continue;

                    extra ??= new Dictionary<string, string?>();
                    extra[header] = value;
                }

                rawPlates.Add(new RawReferralPlate(rawPlate, extra is null ? null : JsonSerializer.Serialize(extra)));
            }
        }

        if (rawPlates.Count == 0)
        {
            return ApiResponse<Guid>.Fail("مقدرناش نلاقي أي لوحات صالحة في الـ Sheets اللي اخترتها.", null, 422);
        }

        return await CreateReferralJobInternalAsync(
            userId, request.FilterType, SourceType.FileUpload, fileName,
            request.Password, rawPlates, request.SelectedReferralColumns, request.SelectedHistoricalColumns,
            cancellationToken, request.UploadId);
    }
    public async Task<ApiResponse<Guid>> CreateFromPasteAsync(
        Guid userId, CreateReferralJobPasteRequestDto request, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.PlatesText))
        {
            return ApiResponse<Guid>.Fail("محتاج تلصق لوحة واحدة على الأقل.", null, 400);
        }

        var rawPlates = request.PlatesText
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => new RawReferralPlate(v, null))
            .ToList();

        return await CreateReferralJobInternalAsync(
            userId, request.FilterType, SourceType.DirectPaste, null, null, rawPlates,
            selectedReferralColumns: null, request.SelectedHistoricalColumns, cancellationToken);
    }

    private async Task<ApiResponse<Guid>> CreateReferralJobInternalAsync(
        Guid userId, FilterType filterType, SourceType sourceType, string? sourceFileName,
        string? password, List<RawReferralPlate> rawPlates,
        List<string>? selectedReferralColumns, List<HistoricalDataColumn>? selectedHistoricalColumns,
        CancellationToken cancellationToken, Guid? uploadId = null)
    {
        var userScope = await _dbContext.Users
            .AsNoTracking()
            .WithEffectiveGroup()
            .Where(x => x.User.Id == userId)
            .Select(x => new { x.GroupId })
            .FirstOrDefaultAsync(cancellationToken);

        if (userScope is null) return ApiResponse<Guid>.Fail("المستخدم غير موجود.");

        // المستخدم العادي محتاج CanSort + إذن صريح على ملفات الداتا (الـ matching job بيفرز عليها بس)
        var sortDenied = await _permissions.GetSortDeniedReasonAsync(userId, cancellationToken);
        if (sortDenied is not null) return ApiResponse<Guid>.Fail(sortDenied, null, 403);

        var distinctPlates = new Dictionary<string, RawReferralPlate>();
        foreach (var raw in rawPlates)
        {
            var normalized = PlateNormalizer.NormalizeReferralPlate(raw.RawPlate);
            // if (string.IsNullOrWhiteSpace(normalized)) continue;
            if (string.IsNullOrWhiteSpace(normalized) || normalized.Length > 30)
            {
                continue;
            }
            distinctPlates.TryAdd(normalized, raw);
        }

        if (distinctPlates.Count == 0)
        {
            return ApiResponse<Guid>.Fail("مفيش أي لوحة صالحة في الملف/النص.", null, 400);
        }

        var referralJob = new ReferralJob
        {
            Id = uploadId.GetValueOrDefault(),
            GroupId = userScope.GroupId,
            UserId = userId,
            FilterType = filterType,
            SourceType = sourceType,
            SourceFileName = sourceFileName,
            PasswordHash = string.IsNullOrWhiteSpace(password) ? null : BCrypt.Net.BCrypt.HashPassword(password),
            TotalReferralPlates = distinctPlates.Count,
            Status = JobStatus.Processing,
            SelectedHistoricalColumnsJson = JsonSerializer.Serialize(
                selectedHistoricalColumns is { Count: > 0 } ? selectedHistoricalColumns : Enum.GetValues<HistoricalDataColumn>().ToList()),
            ReferralColumnsJson = JsonSerializer.Serialize(selectedReferralColumns ?? new List<string>())
        };

        await using var transaction = await _dbContext.Database.BeginTransactionAsync(cancellationToken);
        _dbContext.ReferralJobs.Add(referralJob);
        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
            await BulkInsertReferralPlatesAsync(referralJob.Id, distinctPlates, cancellationToken);

            // COPY generates fresh plate IDs on each attempt, including retries of the same upload.
            var plateId = await _dbContext.ReferralPlates
                .Where(p => p.ReferralJobId == referralJob.Id)
                .Select(p => p.Id)
                .FirstAsync(cancellationToken);
            await ReferralMatchingJob.LockCreationAsync(_dbContext, plateId, cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var queued = _backgroundJobClient.Enqueue<ReferralMatchingJob>(job =>
                    job.ProcessQueuedAsync(referralJob.Id, plateId, CancellationToken.None));
                if (string.IsNullOrWhiteSpace(queued))
                    throw new InvalidOperationException("Hangfire did not accept the matching job.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger.LogError(ex, "Failed to queue referral job {ReferralJobId}", referralJob.Id);
                return ApiResponse<Guid>.Fail("تعذر بدء الفرز. حاول مرة أخرى.", ["REFERRAL_ENQUEUE_FAILED"], 503);
            }

            cancellationToken.ThrowIfCancellationRequested();
            await transaction.CommitAsync(CancellationToken.None);
        }
        finally
        {
            _dbContext.Entry(referralJob).State = EntityState.Detached;
        }

        _logger.LogInformation(
            "ReferralJob {ReferralJobId} created by user {UserId} ({FilterType}, {Count} distinct plates); matching queued",
            referralJob.Id, userId, filterType, distinctPlates.Count);

        return ApiResponse<Guid>.SuccessResponse(referralJob.Id, "بدأنا نعالج الفرز في الخلفية.", 202);
    }

    private async Task BulkInsertReferralPlatesAsync(
        Guid referralJobId, Dictionary<string, RawReferralPlate> distinctPlates, CancellationToken cancellationToken)
    {
        var connection = (NpgsqlConnection)_dbContext.Database.GetDbConnection();
        await using var importer = await connection.BeginBinaryImportAsync(
            "COPY referral_plates (referral_job_id, raw_plate, normalized_plate, status, extra_data_json) FROM STDIN (FORMAT BINARY)", cancellationToken);
        importer.Timeout = TimeSpan.FromSeconds(120);

        foreach (var (normalized, raw) in distinctPlates)
        {
            await importer.StartRowAsync(cancellationToken);
            await importer.WriteAsync(referralJobId, NpgsqlDbType.Uuid, cancellationToken);
            await importer.WriteAsync(raw.RawPlate, NpgsqlDbType.Varchar, cancellationToken);
            await importer.WriteAsync(normalized, NpgsqlDbType.Varchar, cancellationToken);
            await importer.WriteAsync(nameof(ReferralPlateStatus.Unmatched), NpgsqlDbType.Varchar, cancellationToken);
            if (raw.ExtraDataJson is null)
                await importer.WriteNullAsync(cancellationToken);
            else
                await importer.WriteAsync(raw.ExtraDataJson, NpgsqlDbType.Varchar, cancellationToken);
        }

        var inserted = await importer.CompleteAsync(cancellationToken);
        if (inserted != (ulong)distinctPlates.Count)
            throw new InvalidOperationException("COPY did not insert all referral plates.");
    }

    public async Task<ApiResponse<ReferralJobStatusDto>> GetStatusAsync(
        Guid referralJobId, Guid currentUserId, CancellationToken cancellationToken = default)
    {
        var job = await GetJobInScopeAsync(referralJobId, currentUserId, cancellationToken);
        if (job is null) return ApiResponse<ReferralJobStatusDto>.Fail("عملية الفرز غير موجودة.", null, 404);

        var unmatched = job.TotalReferralPlates - job.SkippedPlatesCount - job.MatchedPlatesCount;
        var dto = new ReferralJobStatusDto(
            job.Id, job.Status, job.FilterType, job.SourceType,
            job.TotalReferralPlates, job.SkippedPlatesCount, job.MatchedPlatesCount, unmatched, job.CreatedAt);

        return ApiResponse<ReferralJobStatusDto>.SuccessResponse(dto);
    }

    public async Task<ApiResponse<ReferralResultsResponseDto>> GetResultsAsync(
        Guid referralJobId, Guid currentUserId, CancellationToken cancellationToken = default)
    {
        var job = await GetJobInScopeAsync(referralJobId, currentUserId, cancellationToken);
        if (job is null) return ApiResponse<ReferralResultsResponseDto>.Fail("عملية الفرز غير موجودة.", null, 404);

        var data = await BuildResultsAsync(job, cancellationToken);
        return ApiResponse<ReferralResultsResponseDto>.SuccessResponse(data);
    }

    public async Task<ApiResponse<PagedResultDto<UnmatchedPlateRowDto>>> GetUnmatchedResultsAsync(
        Guid referralJobId, Guid currentUserId, int page, int pageSize, CancellationToken cancellationToken = default)
    {
        var job = await GetJobInScopeAsync(referralJobId, currentUserId, cancellationToken);
        if (job is null) return ApiResponse<PagedResultDto<UnmatchedPlateRowDto>>.Fail("عملية الفرز غير موجودة.", null, 404);

        var query = _dbContext.ReferralPlates
            .AsNoTracking()
            .Where(p => p.ReferralJobId == referralJobId && p.Status == ReferralPlateStatus.Unmatched);

        var totalCount = await query.CountAsync(cancellationToken);

        var items = await query
            .OrderBy(p => p.NormalizedPlate)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(p => new UnmatchedPlateRowDto(p.Id, p.RawPlate, p.NormalizedPlate))
            .ToListAsync(cancellationToken);

        return ApiResponse<PagedResultDto<UnmatchedPlateRowDto>>.SuccessResponse(
            new PagedResultDto<UnmatchedPlateRowDto>(items, totalCount, page, pageSize));
    }

    public async Task<ApiResponse<AppendUnmatchedResultDto>> AppendAllToCheckFileAsync(
        Guid referralJobId, Guid currentUserId, AppendUnmatchedToCheckFileRequestDto request, CancellationToken cancellationToken = default)
    {
        var job = await GetJobInScopeAsync(referralJobId, currentUserId, cancellationToken);
        if (job is null) return ApiResponse<AppendUnmatchedResultDto>.Fail("عملية الفرز غير موجودة.", null, 404);

        var groupId = job.GroupId;

        var activeCheckFile = await _dbContext.CheckFiles
            .Where(f => f.IsActive)
            .Where(f => groupId.HasValue
                ? f.GroupId == groupId.Value
                : f.GroupId == null && f.UploadedBy == currentUserId)
            .FirstOrDefaultAsync(cancellationToken);

        if (activeCheckFile is null)
        {
            return ApiResponse<AppendUnmatchedResultDto>.Fail("مفيش ملف تشيك نشط حاليًا تقدر تلحق فيه.", null, 400);
        }

        // 1) نجيب كل لوحات الإحالة غير المستبعدة ومعاها ExtraDataJson (عشان نطلع منها نوع المركبة والشاصي للمفرز وغير المفرز)
        var referralPlates = await _dbContext.ReferralPlates
            .AsNoTracking()
            .Where(p => p.ReferralJobId == referralJobId && p.Status != ReferralPlateStatus.Skipped)
            .Select(p => new { p.RawPlate, p.NormalizedPlate, p.Status, p.ExtraDataJson })
            .ToListAsync(cancellationToken);

        var extraByPlate = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in referralPlates)
        {
            extraByPlate.TryAdd(p.NormalizedPlate, p.ExtraDataJson);
        }

        // 2) اللوحات المفرزة (matched) بترجع من match_results مع FoundVehicleType كـ fallback لو ملف الإحالة مفيهوش نوع،
        // والقيمة الخام بتتاخد من HistoricalPlate.RawPlate بتاعها — دي اللوحة زي ما اتلاقت فعليًا في الداتا التاريخية.
        var matchedPlates = await _dbContext.MatchResults
            .AsNoTracking()
            .Where(m => m.ReferralJobId == referralJobId)
            .Select(m => new
            {
                RawPlate = m.HistoricalPlate.RawPlate,
                m.NormalizedPlate,
                m.FoundVehicleType
            })
            .ToListAsync(cancellationToken);

        // 3) دمج مفرزة + غير مفرزة بدون تكرار بالـ NormalizedPlate —
        // لأن اللوحة الواحدة ممكن يكون ليها أكتر من صف matched لو اتلاقت في أكتر من ملف داتا.
        var combinedByPlate = new Dictionary<string, (string RawPlate, string? VehicleType, string? ChassisNumber)>(
            StringComparer.OrdinalIgnoreCase);

        foreach (var m in matchedPlates)
        {
            extraByPlate.TryGetValue(m.NormalizedPlate, out var extraJson);
            var (referralVehicleType, chassis) = ExtractCheckPlateExtras(extraJson);

            // الأولوية لنوع المركبة اللي في ملف الإحالة/الشهادة، ولو فاضي ناخد بتاع ملف الداتا
            var vehicleType = referralVehicleType ?? m.FoundVehicleType;

            if (!combinedByPlate.TryGetValue(m.NormalizedPlate, out var existing))
            {
                combinedByPlate[m.NormalizedPlate] = (m.RawPlate, vehicleType, chassis);
            }
            else if (string.IsNullOrWhiteSpace(existing.VehicleType) && !string.IsNullOrWhiteSpace(vehicleType))
            {
                combinedByPlate[m.NormalizedPlate] = (existing.RawPlate, vehicleType, existing.ChassisNumber ?? chassis);
            }
        }

        foreach (var u in referralPlates.Where(p => p.Status == ReferralPlateStatus.Unmatched))
        {
            if (combinedByPlate.ContainsKey(u.NormalizedPlate)) continue;

            var (referralVehicleType, chassis) = ExtractCheckPlateExtras(u.ExtraDataJson);
            combinedByPlate[u.NormalizedPlate] = (u.RawPlate, referralVehicleType, chassis);
        }

        if (combinedByPlate.Count == 0)
        {
            return ApiResponse<AppendUnmatchedResultDto>.SuccessResponse(new AppendUnmatchedResultDto(0, 0), "مفيش لوحات (مفرزة ولا غير مفرزة) في عملية الفرز دي أصلاً.");
        }

        var existingNormalizedPlates = await _dbContext.CheckPlates
            .AsNoTracking()
            .Where(cp => cp.CheckFileId == activeCheckFile.Id)
            .Select(cp => cp.NormalizedPlate)
            .ToListAsync(cancellationToken);

        var existingSet = new HashSet<string>(existingNormalizedPlates, StringComparer.OrdinalIgnoreCase);
        var toAppend = combinedByPlate.Where(p => existingSet.Add(p.Key)).ToList();
        var skippedCount = combinedByPlate.Count - toAppend.Count;

        if (toAppend.Count > 0)
        {
            var bankName = string.IsNullOrWhiteSpace(request.BankName) ? "غير محدد" : TextUtil.Truncate(request.BankName.Trim(), 150)!;

            var newCheckPlates = toAppend.Select(p => new CheckPlate
            {
                CheckFileId = activeCheckFile.Id,
                RawPlate = TextUtil.Truncate(p.Value.RawPlate, 50)!,
                NormalizedPlate = TextUtil.Truncate(p.Key, 30)!,
                BankName = bankName,
                VehicleType = TextUtil.Truncate(p.Value.VehicleType, 1000),
                ChassisNumber = TextUtil.Truncate(p.Value.ChassisNumber, 100)
            });

            await _dbContext.CheckPlates.AddRangeAsync(newCheckPlates, cancellationToken);

            await _dbContext.CheckFiles
                .Where(f => f.Id == activeCheckFile.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(f => f.TotalPlates, f => f.TotalPlates + toAppend.Count), cancellationToken);

            await _unit.CompleteAsync();

            _checkPlateCache.InvalidateActiveCheckFileCache(groupId, currentUserId);
        }

        _logger.LogInformation(
            "Appended {Count} plates (matched + unmatched) from ReferralJob {ReferralJobId} into CheckFile {CheckFileId} ({Skipped} already existed)",
            toAppend.Count, referralJobId, activeCheckFile.Id, skippedCount);

        return ApiResponse<AppendUnmatchedResultDto>.SuccessResponse(new AppendUnmatchedResultDto(toAppend.Count, skippedCount));
    }
    public async Task<ApiResponse<WhatsAppShareLinkDto>> GetWhatsAppShareLinkAsync(
        Guid referralJobId, Guid currentUserId, CancellationToken cancellationToken = default)
    {
        var job = await GetJobInScopeAsync(referralJobId, currentUserId, cancellationToken);
        if (job is null) return ApiResponse<WhatsAppShareLinkDto>.Fail("عملية الفرز غير موجودة.", null, 404);

        var unmatched = job.TotalReferralPlates - job.SkippedPlatesCount - job.MatchedPlatesCount;

        var message =
            $"نتائج الفرز:\n" +
            $"✅ لوحات مفرزة: {job.MatchedPlatesCount}\n" +
            $"⏭️ فرز من الإحالة: {job.SkippedPlatesCount}\n" +
            $"❌ غير مفرزة: {unmatched}";

        var shareUrl = WhatsAppShareHelper.BuildGenericShareLink(message);
        return ApiResponse<WhatsAppShareLinkDto>.SuccessResponse(new WhatsAppShareLinkDto(shareUrl, message));
    }

    public async Task<ApiResponse<PagedResultDto<ReferralJobSummaryDto>>> GetReferralJobsAsync(
        Guid currentUserId, int page, int pageSize, CancellationToken cancellationToken = default)
    {
        var userScope = await _dbContext.Users
            .AsNoTracking()
            .WithEffectiveGroup()
            .Where(x => x.User.Id == currentUserId)
            .Select(x => new { x.GroupId, x.User.Role })
            .FirstOrDefaultAsync(cancellationToken);

        if (userScope is null) return ApiResponse<PagedResultDto<ReferralJobSummaryDto>>.Fail("المستخدم غير موجود.");

        //var query = _dbContext.ReferralJobs.AsNoTracking();
        //query = userScope.GroupId.HasValue
        //    ? query.Where(j => j.GroupId == userScope.GroupId.Value)
        //    : query.Where(j => j.GroupId == null && j.UserId == currentUserId);

        //// المستخدم العادي بيشوف عمليات الفرز بتاعته بس (شوف GetJobInScopeAsync)
        //if (userScope.Role == UserRole.User)
        //    query = query.Where(j => j.UserId == currentUserId);
        // كل واحد (يوزر أو أدمن) بيشوف عمليات الإحالة بتاعته هو بس
        var query = _dbContext.ReferralJobs.AsNoTracking().Where(j => j.UserId == currentUserId);
        var totalCount = await query.CountAsync(cancellationToken);

        var items = await query
            .OrderByDescending(j => j.CreatedAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(j => new ReferralJobSummaryDto(
                j.Id, j.FilterType, j.SourceType, j.Status,
                j.TotalReferralPlates, j.SkippedPlatesCount, j.MatchedPlatesCount,
                j.TotalReferralPlates - j.SkippedPlatesCount - j.MatchedPlatesCount,
                j.CreatedAt))
            .ToListAsync(cancellationToken);

        return ApiResponse<PagedResultDto<ReferralJobSummaryDto>>.SuccessResponse(
            new PagedResultDto<ReferralJobSummaryDto>(items, totalCount, page, pageSize));
    }

    public async Task<ApiResponse<bool>> DeleteAsync(
        Guid referralJobId, Guid currentUserId, CancellationToken cancellationToken = default)
    {
        var userScope = await _dbContext.Users
            .AsNoTracking()
            .WithEffectiveGroup()
            .Where(x => x.User.Id == currentUserId)
            .Select(x => new { x.GroupId, x.User.Role })
            .FirstOrDefaultAsync(cancellationToken);

        if (userScope is null) return ApiResponse<bool>.Fail("المستخدم غير موجود.");

        var job = await _dbContext.ReferralJobs.FirstOrDefaultAsync(j => j.Id == referralJobId &&
            (userScope.GroupId.HasValue ? j.GroupId == userScope.GroupId.Value : j.GroupId == null && j.UserId == currentUserId) &&
            (userScope.Role != UserRole.User || j.UserId == currentUserId),
            cancellationToken);

        if (job is null) return ApiResponse<bool>.Fail("عملية الفرز غير موجودة.", null, 404);


        await _unit.Repository<ReferralJob>().RemoveAsync(job);
        await _unit.CompleteAsync();

        _logger.LogInformation("ReferralJob {ReferralJobId} deleted by user {UserId}", referralJobId, currentUserId);
        return ApiResponse<bool>.SuccessResponse(true);
    }

    public async Task<ApiResponse<DeleteMatchedPlateResponseDto>> DeleteMatchedPlateAsync(
        Guid referralJobId, long matchResultId, Guid currentUserId, bool deleteFromDataFile, CancellationToken cancellationToken = default)
    {
        var job = await GetJobInScopeAsync(referralJobId, currentUserId, cancellationToken);
        if (job is null) return ApiResponse<DeleteMatchedPlateResponseDto>.Fail("عملية الفرز غير موجودة.", null, 404);

        var match = await _dbContext.MatchResults
            .FirstOrDefaultAsync(m => m.Id == matchResultId && m.ReferralJobId == referralJobId, cancellationToken);

        if (match is null)
        {
            return ApiResponse<DeleteMatchedPlateResponseDto>.Fail("اللوحة غير موجودة في نتيجة الفرز.", null, 404);
        }

        // مسح من نتيجة الفرز بس — صف match_result واحد، والداتا التاريخية متتأثرش.
        if (!deleteFromDataFile)
        {
            _dbContext.MatchResults.Remove(match);
            await _dbContext.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "MatchResult {MatchResultId} removed from ReferralJob {ReferralJobId} results only (data kept) by user {UserId}",
                matchResultId, referralJobId, currentUserId);

            return ApiResponse<DeleteMatchedPlateResponseDto>.SuccessResponse(new DeleteMatchedPlateResponseDto(false));
        }

        // مسح من الداتا نهائي — الصف بيتشال من historical_plates + أي match_results
        // مرتبطة بيه (في كل عمليات الفرز، مش بس دي)، وrow_count بينقّص.
        var historicalPlateId = match.HistoricalPlateId;
        var dataFileId = match.SourceDataFileId;

        // ده تعديل على ملف الداتا نفسه، فبياخد نفس قاعدة تعديل ملف الداتا
        if (!await _permissions.CanManageDataFileAsync(currentUserId, dataFileId, cancellationToken))
        {
            return ApiResponse<DeleteMatchedPlateResponseDto>.Fail("ليس لديك صلاحية على ملف الداتا ده.", null, 403);
        }

        await using var transaction = await _dbContext.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            await _dbContext.MatchResults
                .Where(m => m.HistoricalPlateId == historicalPlateId)
                .ExecuteDeleteAsync(cancellationToken);

            var deletedRows = await _dbContext.HistoricalPlates
                .Where(h => h.Id == historicalPlateId)
                .ExecuteDeleteAsync(cancellationToken);

            if (deletedRows > 0)
            {
                await _dbContext.DataFiles
                    .Where(f => f.Id == dataFileId)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(f => f.RowCount, f => f.RowCount - 1), cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }

        _logger.LogInformation(
            "HistoricalPlate {HistoricalPlateId} permanently deleted from DataFile {DataFileId} (triggered from ReferralJob {ReferralJobId}) by user {UserId}",
            historicalPlateId, dataFileId, referralJobId, currentUserId);

        return ApiResponse<DeleteMatchedPlateResponseDto>.SuccessResponse(new DeleteMatchedPlateResponseDto(true));
    }

    public async Task<(byte[] FileBytes, string FileName)> ExportMatchedAsync(
        Guid referralJobId, Guid currentUserId, CancellationToken cancellationToken = default)
    {
        var job = await GetJobInScopeAsync(referralJobId, currentUserId, cancellationToken)
            ?? throw new KeyNotFoundException("عملية الفرز غير موجودة.");

        var data = await BuildResultsAsync(job, cancellationToken);

        using var workbook = new XLWorkbook();
        WriteMatchedSheet(workbook, "مطابقة", data);

        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return (stream.ToArray(), ExcelDownloadNames.Referral());
    }

    public async Task<(byte[] FileBytes, string FileName)> ExportUnmatchedAsync(
        Guid referralJobId, Guid currentUserId, CancellationToken cancellationToken = default)
    {
        _ = await GetJobInScopeAsync(referralJobId, currentUserId, cancellationToken)
            ?? throw new KeyNotFoundException("عملية الفرز غير موجودة.");

        var rows = await GetUnmatchedExportRowsAsync(referralJobId, cancellationToken);

        using var workbook = new XLWorkbook();
        WriteUnmatchedSheet(workbook, "غير مفرزة", rows);

        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return (stream.ToArray(), ExcelDownloadNames.Referral());
    }

    public async Task<(byte[] FileBytes, string FileName)> ExportResultsAsync(
        Guid referralJobId, Guid currentUserId, CancellationToken cancellationToken = default)
    {
        var job = await GetJobInScopeAsync(referralJobId, currentUserId, cancellationToken)
            ?? throw new KeyNotFoundException("عملية الفرز غير موجودة.");

        var matchedData = await BuildResultsAsync(job, cancellationToken);
        var unmatchedRows = await GetUnmatchedExportRowsAsync(referralJobId, cancellationToken);

        using var workbook = new XLWorkbook();
        WriteMatchedSheet(workbook, "التطابقات", matchedData);
        WriteUnmatchedSheet(workbook, "غير مفرزة", unmatchedRows);

        using var stream = new MemoryStream();
        workbook.SaveAs(stream);

        return (stream.ToArray(), ExcelDownloadNames.Referral());
    }

    // ---------- Helpers ----------

    private async Task<ReferralJob?> GetJobInScopeAsync(Guid referralJobId, Guid currentUserId, CancellationToken cancellationToken)
    {
        var userScope = await _dbContext.Users
            .AsNoTracking()
            .WithEffectiveGroup()
            .Where(x => x.User.Id == currentUserId)
            .Select(x => new { x.GroupId, x.User.Role })
            .FirstOrDefaultAsync(cancellationToken);

        if (userScope is null) return null;

        // المستخدم العادي بيشوف عمليات الفرز بتاعته بس: عملية زميل ممكن تكون اتفرزت على ملفات داتا
        // هو مش واخد إذن عليها، فنتايجها متتعرضش له. الأدمن بيشوف كل عمليات الجروب.
        var ownJobsOnly = userScope.Role == UserRole.User;

        return await _dbContext.ReferralJobs
            .AsNoTracking()
            .FirstOrDefaultAsync(j => j.Id == referralJobId &&
                (userScope.GroupId.HasValue ? j.GroupId == userScope.GroupId.Value : j.GroupId == null && j.UserId == currentUserId) &&
                (!ownJobsOnly || j.UserId == currentUserId),
                cancellationToken);
    }

    private async Task<ReferralResultsResponseDto> BuildResultsAsync(ReferralJob job, CancellationToken cancellationToken)
    {
        var selectedHistorical = DeserializeHistoricalColumns(job.SelectedHistoricalColumnsJson);
        var selectedReferral = DeserializeStringList(job.ReferralColumnsJson);

          var rows = await _dbContext.MatchResults
            .AsNoTracking()
            .Where(m => m.ReferralJobId == job.Id)
            .Select(m => new
            {
                m.Id,
                m.HistoricalPlateId,
                m.NormalizedPlate,
                m.FoundVehicleType,
                m.FoundDistrict,
                m.FoundStreet,
                m.Location,
                m.FoundRecordedAt,
                m.SourceDataFileId,
                SourceFileName = m.SourceDataFile.FileName,
                SortOrder = m.SourceDataFile.SortOrder,
                RawPlate = m.HistoricalPlate.RawPlate,
                Notes = m.HistoricalPlate.Notes,
                RecorderName = m.HistoricalPlate.RecorderName
            })
            .ToListAsync(cancellationToken);

        var extraByPlate = new Dictionary<string, string?>();
        if (selectedReferral.Count > 0)
        {
            extraByPlate = await _dbContext.ReferralPlates
                .AsNoTracking()
                .Where(p => p.ReferralJobId == job.Id)
                .Select(p => new { p.NormalizedPlate, p.ExtraDataJson })
                .ToDictionaryAsync(p => p.NormalizedPlate, p => p.ExtraDataJson, cancellationToken);
        }

        // اللوحة المتكررة (في أكتر من صف) بتاخد نفس اللون على طول النتيجة،
        // بترتيب أول ظهور. اللوحة الفريدة تفضل من غير تلوين.
        var colorByPlate = rows
            .GroupBy(r => r.NormalizedPlate)
            .Where(g => g.Count() > 1)
            .Select((g, idx) => new { g.Key, Color = idx % ReferralColorPalette.Colors.Count })
            .ToDictionary(x => x.Key, x => x.Color);

        //var groups = rows
        //    .GroupBy(r => new { r.SourceDataFileId, r.SourceFileName, r.SortOrder })
        //    .OrderBy(g => g.Key.SortOrder)
        //    .Select(g => new ReferralResultGroupDto(
        //        g.Key.SourceDataFileId,
        //        g.Key.SourceFileName,
        //        g.Key.SortOrder,
        //        g.OrderBy(r => r.HistoricalPlateId).Select(r =>
        //        {
        //            var dataCols = BuildDataColumns(
        //                selectedHistorical, r.FoundVehicleType, r.FoundDistrict, r.FoundStreet,
        //                r.Location, r.FoundRecordedAt, r.Notes, r.RecorderName);

        //            extraByPlate.TryGetValue(r.NormalizedPlate, out var extraJson);
        //            var referralCols = BuildReferralColumns(selectedReferral, extraJson);

        //            var hasColor = colorByPlate.TryGetValue(r.NormalizedPlate, out var colorIdx);

        //            return new ReferralResultRowDto(
        //                r.Id, r.HistoricalPlateId, r.NormalizedPlate, r.RawPlate,
        //                hasColor ? colorIdx : null,
        //                dataCols, referralCols);
        //        }).ToList()))
        //    .ToList();
        var groups = rows
    .GroupBy(r => new { r.SourceDataFileId, r.SourceFileName, r.SortOrder })
    .OrderBy(g => g.Key.SortOrder)
    .Select(g =>
    {
        // 1. تحديد أول ظهور لكل حي داخل ملف الداتا ده (أقل HistoricalPlateId للحي)
        var districtOrder = g
            .Where(r => !string.IsNullOrWhiteSpace(r.FoundDistrict))
            .GroupBy(r => r.FoundDistrict!.Trim())
            .ToDictionary(dg => dg.Key, dg => dg.Min(r => r.HistoricalPlateId));

        // 2. ترتيب صفوف المجموعة حسب الحي ثم حسب الـ HistoricalPlateId
        var orderedRows = g
            .OrderBy(r => !string.IsNullOrWhiteSpace(r.FoundDistrict) && districtOrder.TryGetValue(r.FoundDistrict.Trim(), out var minId)
                ? minId
                : long.MaxValue)
            .ThenBy(r => r.HistoricalPlateId);

        return new ReferralResultGroupDto(
            g.Key.SourceDataFileId,
            g.Key.SourceFileName,
            g.Key.SortOrder,
            orderedRows.Select(r =>
            {
                var dataCols = BuildDataColumns(
                    selectedHistorical, r.FoundVehicleType, r.FoundDistrict, r.FoundStreet,
                    r.Location, r.FoundRecordedAt, r.Notes, r.RecorderName);

                extraByPlate.TryGetValue(r.NormalizedPlate, out var extraJson);
                var referralCols = BuildReferralColumns(selectedReferral, extraJson);

                var hasColor = colorByPlate.TryGetValue(r.NormalizedPlate, out var colorIdx);

                return new ReferralResultRowDto(
                    r.Id, r.HistoricalPlateId, r.NormalizedPlate, r.RawPlate,
                    hasColor ? colorIdx : null,
                    dataCols, referralCols);
            }).ToList());
    })
    .ToList();
        return new ReferralResultsResponseDto(
            selectedHistorical.Select(c => c.ToString()).ToList(),
            selectedReferral,
            groups);
    }

    private static Dictionary<string, string?> BuildDataColumns(
        List<HistoricalDataColumn> selected, string? vehicleType, string? district, string? street,
        string? location, string? recordedAt, string? notes, string? recorderName)
    {
        var dict = new Dictionary<string, string?>();
        foreach (var col in selected)
        {
            dict[col.ToString()] = col switch
            {
                HistoricalDataColumn.VehicleType => vehicleType,
                HistoricalDataColumn.District => district,
                HistoricalDataColumn.Street => street,
                HistoricalDataColumn.Location => location,
                HistoricalDataColumn.RecordedAt => recordedAt,
                HistoricalDataColumn.Notes => notes,
                HistoricalDataColumn.RecorderName => recorderName,
                _ => null
            };
        }
        return dict;
    }

    private static Dictionary<string, string?> BuildReferralColumns(List<string> selectedHeaders, string? extraJson)
    {
        var dict = new Dictionary<string, string?>();
        if (selectedHeaders.Count == 0) return dict;

        Dictionary<string, string?>? extra = null;
        if (!string.IsNullOrWhiteSpace(extraJson))
        {
            try { extra = JsonSerializer.Deserialize<Dictionary<string, string?>>(extraJson); }
            catch (JsonException) { extra = null; }
        }

        foreach (var header in selectedHeaders)
        {
            dict[header] = extra != null && extra.TryGetValue(header, out var v) ? v : null;
        }
        return dict;
    }

    private static List<HistoricalDataColumn> DeserializeHistoricalColumns(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Enum.GetValues<HistoricalDataColumn>().ToList();
        try
        {
            var names = JsonSerializer.Deserialize<List<string>>(json) ?? new();
            var parsed = names
                .Select(n => Enum.TryParse<HistoricalDataColumn>(n, out var v) ? v : (HistoricalDataColumn?)null)
                .Where(v => v.HasValue)
                .Select(v => v!.Value)
                .ToList();
            return parsed.Count > 0 ? parsed : Enum.GetValues<HistoricalDataColumn>().ToList();
        }
        catch (JsonException) { return Enum.GetValues<HistoricalDataColumn>().ToList(); }
    }

    private static List<string> DeserializeStringList(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new List<string>();
        try { return JsonSerializer.Deserialize<List<string>>(json) ?? new List<string>(); }
        catch (JsonException) { return new List<string>(); }
    }

    private static string HistoricalColumnLabel(string columnName) => columnName switch
    {
        nameof(HistoricalDataColumn.VehicleType) => "نوع السيارة",
        nameof(HistoricalDataColumn.District) => "الحي",
        nameof(HistoricalDataColumn.Street) => "الشارع",
        nameof(HistoricalDataColumn.Location) => "GPS",
        nameof(HistoricalDataColumn.RecordedAt) => "تاريخ التسجيل",
        nameof(HistoricalDataColumn.Notes) => "ملاحظات",
        nameof(HistoricalDataColumn.RecorderName) => "اسم المسجّل",
        _ => columnName
    };

    private static readonly string[] GroupBannerColors = { "2F5496", "C55A11", "548235", "7030A0", "BF8F00", "1F4E78" };
    private static readonly string[] GroupHeaderColors = { "1F3864", "833C00", "375623", "4C1F6D", "806000", "0F2A44" };
    //private static void WriteMatchedSheet(XLWorkbook workbook, string sheetName, ReferralResultsResponseDto data)
    //{
    //    var sheet = workbook.Worksheets.Add(sheetName);
    //    sheet.RightToLeft = true;

    //    var historicalHeaders = data.SelectedHistoricalColumns.Select(HistoricalColumnLabel).ToList();
    //    var referralHeaders = data.SelectedReferralColumns;
    //    var totalCols = 1 + historicalHeaders.Count + referralHeaders.Count;
    //    var locationColIndex = data.SelectedHistoricalColumns.IndexOf(nameof(HistoricalDataColumn.Location));

    //    var row = 1;
    //    var groupIndex = 0;

    //    foreach (var group in data.Groups)
    //    {
    //        var bannerColor = XLColor.FromHtml("#" + GroupBannerColors[groupIndex % GroupBannerColors.Length]);
    //        var headerColor = XLColor.FromHtml("#" + GroupHeaderColors[groupIndex % GroupHeaderColors.Length]);
    //        groupIndex++;

    //        var titleCell = sheet.Cell(row, 1);
    //        titleCell.Value = $"📁 {group.DataFileName}";
    //        titleCell.Style.Font.Bold = true;
    //        titleCell.Style.Font.FontSize = 13;
    //        titleCell.Style.Font.FontColor = XLColor.White;
    //        titleCell.Style.Fill.BackgroundColor = bannerColor;
    //        titleCell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
    //        titleCell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
    //        if (totalCols > 1) sheet.Range(row, 1, row, totalCols).Merge();
    //        sheet.Row(row).Height = 24;
    //        row++;

    //        var headerRow = row;
    //        sheet.Cell(headerRow, 1).Value = "رقم اللوحة";
    //        var headerCol = 2;
    //        foreach (var h in historicalHeaders) sheet.Cell(headerRow, headerCol++).Value = h;
    //        foreach (var h in referralHeaders) sheet.Cell(headerRow, headerCol++).Value = h;

    //        var headerRange = sheet.Range(headerRow, 1, headerRow, totalCols);
    //        headerRange.Style.Font.Bold = true;
    //        headerRange.Style.Font.FontColor = XLColor.White;
    //        headerRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#" + GroupHeaderColors[groupIndex % GroupHeaderColors.Length]); headerRange.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
    //        headerRange.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
    //        headerRange.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
    //        headerRange.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
    //        sheet.Row(headerRow).Height = 20;
    //        row++;

    //        var firstDataRow = row;

    //        foreach (var r in group.Rows)
    //        {
    //            var plateCell = sheet.Cell(row, 1);
    //            plateCell.Value = r.NormalizedPlate;
    //            plateCell.Style.Font.Bold = true;
    //            plateCell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
    //            plateCell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
    //            if (r.ColorIndex.HasValue)
    //            {
    //                plateCell.Style.Fill.BackgroundColor = XLColor.FromHtml("#" + ReferralColorPalette.Colors[r.ColorIndex.Value]);
    //            }

    //            var col = 2;
    //            foreach (var key in data.SelectedHistoricalColumns)
    //            {
    //                var cell = sheet.Cell(row, col);
    //                var value = r.DataColumns.TryGetValue(key, out var v) ? v : null;
    //                cell.Value = value;
    //                cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;

    //                if (key == nameof(HistoricalDataColumn.Location) && !string.IsNullOrWhiteSpace(value)
    //                    && Uri.TryCreate(value, UriKind.Absolute, out var uri))
    //                {
    //                    cell.Value = value;
    //                    cell.SetHyperlink(new XLHyperlink(uri.AbsoluteUri));
    //                    cell.Style.Font.FontColor = XLColor.FromHtml("#0563C1");
    //                    cell.Style.Font.Underline = XLFontUnderlineValues.Single;
    //                    cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
    //                    cell.Style.Alignment.WrapText = true;
    //                }
    //                else if (key == nameof(HistoricalDataColumn.Location))
    //                {
    //                    cell.Value = value;
    //                    cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

    //                    // 💡 إضافة التغليف هنا أيضاً في حال لم يكن الرابط صالحاً
    //                    cell.Style.Alignment.WrapText = true;
    //                }
    //                if (r.ColorIndex.HasValue)
    //                {
    //                    cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#" + ReferralColorPalette.Colors[r.ColorIndex.Value]);
    //                }
    //                col++;
    //            }

    //            foreach (var key in referralHeaders)
    //            {
    //                var cell = sheet.Cell(row, col);
    //                cell.Value = r.ReferralColumns.TryGetValue(key, out var v) ? v : null;
    //                cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#" + ReferralColorPalette.ReferralColumnBackground);
    //                cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
    //                col++;
    //            }
    //            row++;
    //        }

    //        if (row > firstDataRow)
    //        {
    //            var dataRange = sheet.Range(firstDataRow, 1, row - 1, totalCols);
    //            dataRange.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
    //            dataRange.Style.Border.InsideBorder = XLBorderStyleValues.Hair;
    //        }

    //        row++; 
    //    }

    //    sheet.Columns().AdjustToContents();

    //    if (locationColIndex >= 0)
    //    {
    //        var targetColumn = sheet.Column(2 + locationColIndex);
    //        targetColumn.Width = 35;
    //        // sheet.Column(2 + locationColIndex).Width = 14;
    //    }

    //    sheet.Column(1).Width = Math.Max(sheet.Column(1).Width, 14);
    //    sheet.SheetView.FreezeColumns(1); 
    //}
    private static int GetHistoricalColumnOrder(string colName) => colName switch
    {
        nameof(HistoricalDataColumn.Notes) => 1,
        nameof(HistoricalDataColumn.VehicleType) => 2,
        nameof(HistoricalDataColumn.Street) => 3,       // الشارع أولاً
        nameof(HistoricalDataColumn.District) => 4,     // الحي ثانياً
        nameof(HistoricalDataColumn.Location) => 5,     // GPS ثالثاً
        nameof(HistoricalDataColumn.RecordedAt) => 6,
        nameof(HistoricalDataColumn.RecorderName) => 7,
        _ => 99
    };
    private static void WriteMatchedSheet(XLWorkbook workbook, string sheetName, ReferralResultsResponseDto data)
    {
        var sheet = workbook.Worksheets.Add(sheetName);
        sheet.RightToLeft = true;

        // إعادة ترتيب الأعمدة لضمان ظهور الشارع والحي قبل الـ GPS
        var orderedHistoricalColumns = data.SelectedHistoricalColumns
            .OrderBy(GetHistoricalColumnOrder)
            .ToList();

        var historicalHeaders = orderedHistoricalColumns.Select(HistoricalColumnLabel).ToList();
        var referralHeaders = data.SelectedReferralColumns;
        var totalCols = 1 + historicalHeaders.Count + referralHeaders.Count;
        const int maxWrappedWidth = 35;
        static bool IsWrappedTextColumn(string key) =>
            key is nameof(HistoricalDataColumn.Notes) or nameof(HistoricalDataColumn.VehicleType);

        var locationColIndex = orderedHistoricalColumns.IndexOf(nameof(HistoricalDataColumn.Location));

        var row = 1;
        var groupIndex = 0;

        foreach (var group in data.Groups)
        {
            var bannerColor = XLColor.FromHtml("#" + GroupBannerColors[groupIndex % GroupBannerColors.Length]);
            var headerColor = XLColor.FromHtml("#" + GroupHeaderColors[groupIndex % GroupHeaderColors.Length]);
            groupIndex++;

            // 1. هيدر اسم الملف
            var titleCell = sheet.Cell(row, 1);
            titleCell.Value = $"📁 {group.DataFileName}";
            titleCell.Style.Font.Bold = true;
            titleCell.Style.Font.FontSize = 11;
            titleCell.Style.Font.FontColor = XLColor.White;
            titleCell.Style.Fill.BackgroundColor = bannerColor;
            titleCell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
            titleCell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;

            if (totalCols > 1)
            {
                sheet.Range(row, 1, row, totalCols).Merge();
            }

            sheet.Row(row).Height = 30;
            row++;

            // 2. هيدر أسماء الأعمدة
            var headerRow = row;
            sheet.Cell(headerRow, 1).Value = "رقم اللوحة";
            var headerCol = 2;
            foreach (var h in historicalHeaders) sheet.Cell(headerRow, headerCol++).Value = h;
            foreach (var h in referralHeaders) sheet.Cell(headerRow, headerCol++).Value = h;

            var headerRange = sheet.Range(headerRow, 1, headerRow, totalCols);
            headerRange.Style.Font.Bold = true;
            headerRange.Style.Font.FontColor = XLColor.White;
            headerRange.Style.Fill.BackgroundColor = headerColor;
            headerRange.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            headerRange.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
            headerRange.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
            headerRange.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
            sheet.Row(headerRow).Height = 30;
            row++;

            var firstDataRow = row;

            // 3. صفوف البيانات
            foreach (var r in group.Rows)
            {
                sheet.Row(row).Height = 35;

                var plateCell = sheet.Cell(row, 1);
                plateCell.Value = r.NormalizedPlate;
                plateCell.Style.Font.Bold = true;
                plateCell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                plateCell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
                if (r.ColorIndex.HasValue)
                {
                    plateCell.Style.Fill.BackgroundColor = XLColor.FromHtml("#" + ReferralColorPalette.Colors[r.ColorIndex.Value]);
                }

                var col = 2;
                foreach (var key in orderedHistoricalColumns)
                {
                    var cell = sheet.Cell(row, col);
                    var value = r.DataColumns.TryGetValue(key, out var v) ? v : null;
                    cell.Value = value;
                    cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;

                    if (key == nameof(HistoricalDataColumn.Location) && !string.IsNullOrWhiteSpace(value)
                        && Uri.TryCreate(value, UriKind.Absolute, out var uri))
                    {
                        cell.Value = value;
                        cell.SetHyperlink(new XLHyperlink(uri.AbsoluteUri));
                        cell.Style.Font.FontColor = XLColor.FromHtml("#0563C1");
                        cell.Style.Font.Underline = XLFontUnderlineValues.Single;
                        cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                        cell.Style.Alignment.WrapText = true;
                    }
                    else if (key == nameof(HistoricalDataColumn.Location))
                    {
                        cell.Value = value;
                        cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                        cell.Style.Alignment.WrapText = true;
                    }
                    else if (IsWrappedTextColumn(key))
                    {
                        cell.Style.Alignment.WrapText = true;
                        if (value?.Length > maxWrappedWidth || value?.Contains('\n') == true)
                            sheet.Row(row).ClearHeight();
                    }

                    if (r.ColorIndex.HasValue)
                    {
                        cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#" + ReferralColorPalette.Colors[r.ColorIndex.Value]);
                    }
                    col++;
                }

                foreach (var key in referralHeaders)
                {
                    var cell = sheet.Cell(row, col);
                    cell.Value = r.ReferralColumns.TryGetValue(key, out var v) ? v : null;
                    cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#" + ReferralColorPalette.ReferralColumnBackground);
                    cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
                    col++;
                }
                row++;
            }

            if (row > firstDataRow)
            {
                var dataRange = sheet.Range(firstDataRow, 1, row - 1, totalCols);
                dataRange.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                dataRange.Style.Border.InsideBorder = XLBorderStyleValues.Hair;
            }

            row++;
        }

        // 1. جعل كل الأعمدة مرنة وتكبير عرضها تلقائياً حسب أطول نص محتوى فيها
        sheet.Columns().AdjustToContents();

        for (var i = 0; i < orderedHistoricalColumns.Count; i++)
        {
            if (!IsWrappedTextColumn(orderedHistoricalColumns[i])) continue;
            var column = sheet.Column(2 + i);
            column.Width = Math.Min(column.Width, maxWrappedWidth);
        }

        // 2. تثبيت عرض عمود الـ GPS حتى لا يتمدد بسبب طول رابط Google Maps
        if (locationColIndex >= 0)
        {
            var targetColumn = sheet.Column(2 + locationColIndex);
            targetColumn.Width = 35;
        }

        // 3. تجميد العمود الأول (رقم اللوحة) لسهولة التصفح
        sheet.SheetView.FreezeColumns(1);
    }
    //private static void WriteMatchedSheet(XLWorkbook workbook, string sheetName, ReferralResultsResponseDto data)
    //{
    //    var sheet = workbook.Worksheets.Add(sheetName);
    //    sheet.RightToLeft = true;

    //    // إعادة ترتيب الأعمدة لضمان ظهور الشارع والحي قبل الـ GPS
    //    var orderedHistoricalColumns = data.SelectedHistoricalColumns
    //        .OrderBy(GetHistoricalColumnOrder)
    //        .ToList();

    //    var historicalHeaders = orderedHistoricalColumns.Select(HistoricalColumnLabel).ToList();
    //    var referralHeaders = data.SelectedReferralColumns;
    //    var totalCols = 1 + historicalHeaders.Count + referralHeaders.Count;
    //    var locationColIndex = orderedHistoricalColumns.IndexOf(nameof(HistoricalDataColumn.Location));

    //    var row = 1;
    //    var groupIndex = 0;

    //    foreach (var group in data.Groups)
    //    {
    //        var bannerColor = XLColor.FromHtml("#" + GroupBannerColors[groupIndex % GroupBannerColors.Length]);
    //        var headerColor = XLColor.FromHtml("#" + GroupHeaderColors[groupIndex % GroupHeaderColors.Length]);
    //        groupIndex++;

    //        // 1. هيدر اسم الملف (دمج الخلية عبر عرض التقرير حتى لا يُوسع العمود A)
    //        var titleCell = sheet.Cell(row, 1);
    //        titleCell.Value = $"📁 {group.DataFileName}";
    //        titleCell.Style.Font.Bold = true;
    //        titleCell.Style.Font.FontSize = 11;
    //        titleCell.Style.Font.FontColor = XLColor.White;
    //        titleCell.Style.Fill.BackgroundColor = bannerColor;
    //        titleCell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right; // محاذاة لليمين أو الوسط
    //        titleCell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;

    //        if (totalCols > 1)
    //        {
    //            sheet.Range(row, 1, row, totalCols).Merge();
    //        }

    //        sheet.Row(row).Height = 30;
    //        row++;

    //        // 2. هيدر أسماء الأعمدة
    //        var headerRow = row;
    //        sheet.Cell(headerRow, 1).Value = "رقم اللوحة";
    //        var headerCol = 2;
    //        foreach (var h in historicalHeaders) sheet.Cell(headerRow, headerCol++).Value = h;
    //        foreach (var h in referralHeaders) sheet.Cell(headerRow, headerCol++).Value = h;

    //        var headerRange = sheet.Range(headerRow, 1, headerRow, totalCols);
    //        headerRange.Style.Font.Bold = true;
    //        headerRange.Style.Font.FontColor = XLColor.White;
    //        headerRange.Style.Fill.BackgroundColor = headerColor;
    //        headerRange.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
    //        headerRange.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
    //        headerRange.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
    //        headerRange.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
    //        sheet.Row(headerRow).Height = 30;
    //        row++;

    //        var firstDataRow = row;

    //        // 3. صفوف البيانات مع زيادة الارتفاع
    //        foreach (var r in group.Rows)
    //        {
    //            sheet.Row(row).Height = 35; // ارتفاع الصفوف

    //            var plateCell = sheet.Cell(row, 1);
    //            plateCell.Value = r.NormalizedPlate;
    //            plateCell.Style.Font.Bold = true;
    //            plateCell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
    //            plateCell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
    //            if (r.ColorIndex.HasValue)
    //            {
    //                plateCell.Style.Fill.BackgroundColor = XLColor.FromHtml("#" + ReferralColorPalette.Colors[r.ColorIndex.Value]);
    //            }

    //            var col = 2;
    //            foreach (var key in orderedHistoricalColumns)
    //            {
    //                var cell = sheet.Cell(row, col);
    //                var value = r.DataColumns.TryGetValue(key, out var v) ? v : null;
    //                cell.Value = value;
    //                cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;

    //                if (key == nameof(HistoricalDataColumn.Location) && !string.IsNullOrWhiteSpace(value)
    //                    && Uri.TryCreate(value, UriKind.Absolute, out var uri))
    //                {
    //                    cell.Value = value;
    //                    cell.SetHyperlink(new XLHyperlink(uri.AbsoluteUri));
    //                    cell.Style.Font.FontColor = XLColor.FromHtml("#0563C1");
    //                    cell.Style.Font.Underline = XLFontUnderlineValues.Single;
    //                    cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
    //                    cell.Style.Alignment.WrapText = true;
    //                }
    //                else if (key == nameof(HistoricalDataColumn.Location))
    //                {
    //                    cell.Value = value;
    //                    cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
    //                    cell.Style.Alignment.WrapText = true;
    //                }

    //                if (r.ColorIndex.HasValue)
    //                {
    //                    cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#" + ReferralColorPalette.Colors[r.ColorIndex.Value]);
    //                }
    //                col++;
    //            }

    //            foreach (var key in referralHeaders)
    //            {
    //                var cell = sheet.Cell(row, col);
    //                cell.Value = r.ReferralColumns.TryGetValue(key, out var v) ? v : null;
    //                cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#" + ReferralColorPalette.ReferralColumnBackground);
    //                cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
    //                col++;
    //            }
    //            row++;
    //        }

    //        if (row > firstDataRow)
    //        {
    //            var dataRange = sheet.Range(firstDataRow, 1, row - 1, totalCols);
    //            dataRange.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
    //            dataRange.Style.Border.InsideBorder = XLBorderStyleValues.Hair;
    //        }

    //        row++;
    //    }

    //    sheet.Columns().AdjustToContents();

    //    if (locationColIndex >= 0)
    //    {
    //        var targetColumn = sheet.Column(2 + locationColIndex);
    //        targetColumn.Width = 35;
    //    }

    //    // تحديد عرض العمود الأول بدقة ليكون رفيعاً ومناسباً للموبايل
    //    sheet.Column(1).Width = 14;
    //    sheet.SheetView.FreezeColumns(1);
    //}
    private async Task<List<(string NormalizedPlate, string? VehicleType)>> GetUnmatchedExportRowsAsync(
        Guid referralJobId, CancellationToken cancellationToken)
    {
        var rows = await _dbContext.ReferralPlates
            .AsNoTracking()
            .Where(p => p.ReferralJobId == referralJobId && p.Status == ReferralPlateStatus.Unmatched)
            .OrderBy(p => p.NormalizedPlate)
            .Select(p => new { p.NormalizedPlate, p.ExtraDataJson })
            .ToListAsync(cancellationToken);

        return rows
            .Select(r => (r.NormalizedPlate, ExtractCheckPlateExtras(r.ExtraDataJson).VehicleType))
            .ToList();
    }

    private static void WriteUnmatchedSheet(
        XLWorkbook workbook, string sheetName, List<(string NormalizedPlate, string? VehicleType)> rows)
    {
        var sheet = workbook.Worksheets.Add(sheetName);
        sheet.RightToLeft = true;

        sheet.Cell(1, 1).Value = "اللوحة";
        sheet.Cell(1, 2).Value = "النوع";
        sheet.Row(1).Style.Font.Bold = true;

        var r = 2;
        foreach (var row in rows)
        {
            sheet.Cell(r, 1).Value = row.NormalizedPlate;
            sheet.Cell(r, 2).Value = row.VehicleType;
            r++;
        }
        sheet.Columns().AdjustToContents();
    }

    private static string? ValidateUploadedFile(Microsoft.AspNetCore.Http.IFormFile? file)
    {
        if (file is null || file.Length == 0) return "لازم ترفع ملف.";
        if (file.Length > MaxUploadSizeBytes) return $"حجم الملف أكبر من الحد المسموح ({MaxUploadSizeBytes / 1024 / 1024} MB).";

        var extension = Path.GetExtension(file.FileName).ToLowerInvariant();
        if (!AllowedExtensions.Contains(extension))
        {
            return $"صيغة الملف غير مدعومة. المسموح: {string.Join(", ", AllowedExtensions)}";
        }

        return null;
    }

    private static readonly string[] VehicleTypeKeys =
    {
        "نوع السيارة", "نوع المركبة", "النوع", "التصنيف", "asset type", "vehicle type", "vehicletype", "type"
    };

    private static readonly string[] MakeKeys =
    {
        "الماركة", "الماركه", "الشركة المصنعة", "المصنع", "ماركة", "make", "brand"
    };

    private static readonly string[] ModelKeys =
    {
        "طراز المركبة", "موديل السيارة", "الطراز", "الموديل", "طراز", "تراز", "موديل", "model"
    };

    private static readonly string[] ChassisKeys =
    {
        "الشاص", "الشاصي", "رقم الشاصي", "رقم الهيكل", "الهيكل", "chassis", "chasis", "vin"
    };

    private static (string? VehicleType, string? ChassisNumber) ExtractCheckPlateExtras(string? extraJson)
    {
        if (string.IsNullOrWhiteSpace(extraJson)) return (null, null);

        Dictionary<string, string?>? extra;
        try
        {
            extra = JsonSerializer.Deserialize<Dictionary<string, string?>>(extraJson);
        }
        catch (JsonException)
        {
            return (null, null);
        }

        if (extra is null || extra.Count == 0) return (null, null);

        var make = FindExtraValue(extra, MakeKeys);
        var model = FindExtraValue(extra, ModelKeys);
        var directType = FindExtraValue(extra, VehicleTypeKeys);

        // لو فيه ماركة وموديل (زي ملفات الشهادات): ندمجهم مع بعض، وإلا ناخد عمود النوع/الطراز
        string? vehicleType;
        if (!string.IsNullOrWhiteSpace(make) && !string.IsNullOrWhiteSpace(model))
        {
            vehicleType = model.Contains(make, StringComparison.OrdinalIgnoreCase)
                ? model
                : $"{make} {model}";
        }
        else
        {
            vehicleType = directType ?? model ?? make;
        }

        var chassis = FindExtraValue(extra, ChassisKeys);
        return (vehicleType, chassis);
    }

    private static string? FindExtraValue(Dictionary<string, string?> extra, string[] keywords)
    {
        // 1) مطابقة تامة أولاً
        foreach (var key in keywords)
        {
            foreach (var kv in extra)
            {
                if (string.IsNullOrWhiteSpace(kv.Value)) continue;
                if (string.Equals(kv.Key.Trim(), key, StringComparison.OrdinalIgnoreCase))
                    return kv.Value.Trim();
            }
        }

        // 2) مطابقة جزئية لو الهيدر فيه كلمات إضافية
        foreach (var key in keywords)
        {
            foreach (var kv in extra)
            {
                if (string.IsNullOrWhiteSpace(kv.Value)) continue;
                if (kv.Key.Contains(key, StringComparison.OrdinalIgnoreCase))
                    return kv.Value.Trim();
            }
        }

        return null;
    }
}

