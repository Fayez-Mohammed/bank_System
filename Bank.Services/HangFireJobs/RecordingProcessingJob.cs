using Bank.DAL.Context;
using Bank.DAL.Models.SystemModels;
using Bank.Services.Helpers;
using Bank.Services.Interfaces;
using Bank.Shared.Enums;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NetTopologySuite.Geometries;

namespace Bank.Services.HangFireJobs;

[Queue("recording-processing")]
public class RecordingProcessingJob
{
    private readonly AppDbContext _dbContext;
    private readonly IFileStorageService _fileStorage;
    private readonly IAiTranscriptionService _aiService;
    private readonly IRecordingArchiveService _archiveService;
    private readonly ILogger<RecordingProcessingJob> _logger;

    public RecordingProcessingJob(
        AppDbContext dbContext, IFileStorageService fileStorage, IAiTranscriptionService aiService,
        IRecordingArchiveService archiveService, ILogger<RecordingProcessingJob> logger)
    {
        _dbContext = dbContext;
        _fileStorage = fileStorage;
        _aiService = aiService;
        _archiveService = archiveService;
        _logger = logger;
    }

    [AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Fail)]
    public async Task ProcessAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Recording processing job started for Session {SessionId}", sessionId);

        var session = await _dbContext.RecordingSessions
            .AsNoTracking()
            .Where(s => s.Id == sessionId)
            .Select(s => new
            {
                s.StartedAt,
                s.CheckFileId,
                s.AudioUrl,
                s.UserId,
                s.District,
                s.Street,
                s.RecorderName,
                s.DisplayName
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (session is null || session.AudioUrl is null)
        {
            _logger.LogWarning("RecordingSession {SessionId} not found or has no audio — aborting", sessionId);
            return;
        }

        try
        {
            await using var audioStream = await _fileStorage.OpenReadAsync(session.AudioUrl, cancellationToken);
            var aiResult = await _aiService.TranscribeAsync(audioStream, "recording.aac", "audio/aac", cancellationToken);

            var gpsPoints = await _dbContext.RecordingGpsPoints
                .AsNoTracking()
                .Where(g => g.SessionId == sessionId && g.Location != null)
                .OrderBy(g => g.CapturedAt)
                .Select(g => new GpsPointDto(g.Location!, g.CapturedAt, g.AudioOffsetMs))
                .ToListAsync(cancellationToken);

            // ليستة مترتبة بـ AudioOffsetMs لو التطبيق الجديد بيبعتها
            var gpsPointsByOffset = gpsPoints
                .Where(g => g.AudioOffsetMs.HasValue)
                .OrderBy(g => g.AudioOffsetMs!.Value)
                .ToList();

            // استعلام واحد يجيب Id + BankName + VehicleType بدون N+1 وحماية من التكرار
            var checkPlatesLookup = new Dictionary<string, CheckPlateLookupDto>(StringComparer.Ordinal);
            if (session.CheckFileId is not null)
            {
                var checkPlates = await _dbContext.CheckPlates
                    .AsNoTracking()
                    .Where(cp => cp.CheckFileId == session.CheckFileId.Value && cp.NormalizedPlate != null)
                    .Select(cp => new CheckPlateLookupDto(cp.Id, cp.NormalizedPlate, cp.BankName, cp.VehicleType))
                    .ToListAsync(cancellationToken);

                foreach (var cp in checkPlates)
                {
                    checkPlatesLookup.TryAdd(cp.NormalizedPlate, cp);
                }
            }

            var strategy = _dbContext.Database.CreateExecutionStrategy();
            var savedPlatesCount = 0;
            var matchedPlatesCount = 0;

            await strategy.ExecuteAsync(async () =>
            {
                _dbContext.ChangeTracker.Clear();

                await using var transaction = await _dbContext.Database.BeginTransactionAsync(cancellationToken);

                // 1) مسح اللوحات القديمة بتاعة الـ Session الأول (يمنع التكرار من أي مصدر)
                await _dbContext.RecordedPlates
                    .Where(p => p.SessionId == sessionId)
                    .ExecuteDeleteAsync(cancellationToken);

                // 2) تجهيز وإضافة اللوحات الجديدة
                var recordedPlates = new List<RecordedPlate>(aiResult.Cars.Count);
                var sequence = 0;

                foreach (var car in aiResult.Cars)
                {
                    if (string.IsNullOrWhiteSpace(car.PlateNumber)) continue;

                    sequence++;
                    var normalized = PlateNormalizer.Normalize(car.PlateNumber);
                    var effectiveOffsetMs = Math.Max(0, car.TimestampMs);

                    DateTime recordedAt;
                    Point? nearestLocation;

                    if (gpsPointsByOffset.Count > 0)
                    {
                        var nearest = FindNearestGpsPointByOffset(gpsPointsByOffset, effectiveOffsetMs);
                        nearestLocation = nearest?.Location;

                        // بنحسب وقت التسجيل الحقيقي من CapturedAt بتاع أقرب نقطة GPS
                        // كده حتى عمود "تاريخ التسجيل" في الإكسل هيكون مظبوط بالثانية ومش مترحّل بوقت الـ Pause
                        recordedAt = nearest is not null
                            ? nearest.CapturedAt.AddMilliseconds(effectiveOffsetMs - nearest.AudioOffsetMs!.Value)
                            : session.StartedAt.AddMilliseconds(effectiveOffsetMs);
                    }
                    else
                    {
                        // Fallback للنسخ القديمة من Flutter اللي مش بتبعت AudioOffsetMs
                        recordedAt = session.StartedAt.AddMilliseconds(effectiveOffsetMs);
                        nearestLocation = FindNearestGpsPointByTime(gpsPoints, recordedAt)?.Location;
                    }

                    var isMatched = checkPlatesLookup.TryGetValue(normalized, out var matchedPlate);

                    recordedPlates.Add(new RecordedPlate
                    {
                        SessionId = sessionId,
                        UserId = session.UserId,
                        SequenceNumber = sequence,
                        RawPlate = car.PlateNumber,
                        NormalizedPlate = normalized,
                        VehicleType = car.VehicleType,
                        Notes = car.Notes,
                        District = session.District,
                        Street = session.Street,
                        Location = nearestLocation,
                        AudioOffsetMs = effectiveOffsetMs,
                        IsMatched = isMatched,
                        MatchedCheckPlateId = isMatched ? matchedPlate!.Id : null,
                        IsManualEntry = false,
                        RecordedAt = recordedAt,
                        BankName = matchedPlate?.BankName,
                        VehicleTypeInCheckFile = matchedPlate?.VehicleType
                    });
                }

                await _dbContext.RecordedPlates.AddRangeAsync(recordedPlates, cancellationToken);
                await _dbContext.SaveChangesAsync(cancellationToken);

                // 3) تحديث حالة الـ Session (من غير ما نكتب فوق EndedAt لو كانت متسجلة قبل كده)
                await _dbContext.RecordingSessions
                    .Where(s => s.Id == sessionId)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(s => s.TotalPlates, recordedPlates.Count)
                        .SetProperty(s => s.TotalGpsPoints, gpsPoints.Count)
                        .SetProperty(s => s.Status, SessionStatus.Completed)
                        .SetProperty(s => s.EndedAt, s => s.EndedAt ?? DateTime.UtcNow)
                        .SetProperty(s => s.ProcessingError, (string?)null),
                        cancellationToken);

                // 4) تحديث الأرشيف جوه نفس الـ Transaction
                var archiveEntries = recordedPlates.Select(p => new RecordingArchiveEntryInput(
                    p.RawPlate, p.NormalizedPlate, p.VehicleType, session.District, session.Street, p.Notes,
                    LocationLinkHelper.ToGoogleMapsLink(p.Location), p.RecordedAt, session.RecorderName, p.IsMatched)).ToList();

                await _archiveService.ReplaceSessionEntriesAsync(sessionId, session.UserId, archiveEntries, cancellationToken);

                await transaction.CommitAsync(cancellationToken);

                savedPlatesCount = recordedPlates.Count;
                matchedPlatesCount = recordedPlates.Count(p => p.IsMatched);
            });

            _logger.LogInformation(
                "Recording processing completed for Session {SessionId}: {PlateCount} plates, {MatchedCount} matched",
                sessionId, savedPlatesCount, matchedPlatesCount);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Recording processing failed for Session {SessionId}", sessionId);

            await _dbContext.RecordingSessions
                .Where(s => s.Id == sessionId)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(s => s.Status, SessionStatus.Failed)
                    .SetProperty(s => s.ProcessingError, ex.Message),
                    cancellationToken);

            throw;
        }
    }

    private static GpsPointDto? FindNearestGpsPointByOffset(
        List<GpsPointDto> orderedByOffset, int targetOffsetMs)
    {
        if (orderedByOffset.Count == 0) return null;

        GpsPointDto? nearest = null;
        var smallestDiff = int.MaxValue;

        foreach (var point in orderedByOffset)
        {
            var diff = Math.Abs(point.AudioOffsetMs!.Value - targetOffsetMs);
            if (diff <= smallestDiff)
            {
                smallestDiff = diff;
                nearest = point;
            }
            else
            {
                // النقط مترتبة بالـ AudioOffsetMs، فلو الفرق بدأ يزيد يبقى عدّينا أقرب نقطة
                break;
            }
        }

        return nearest;
    }

    private static GpsPointDto? FindNearestGpsPointByTime(
        List<GpsPointDto> orderedByTime, DateTime targetTime)
    {
        if (orderedByTime.Count == 0) return null;

        GpsPointDto? nearest = null;
        var smallestDiff = TimeSpan.MaxValue;

        foreach (var point in orderedByTime)
        {
            var diff = (point.CapturedAt - targetTime).Duration();
            if (diff <= smallestDiff)
            {
                smallestDiff = diff;
                nearest = point;
            }
            else
            {
                // النقط مترتبة زمنياً، فلو الفرق بدأ يزيد يبقى عدّينا أقرب نقطة
                break;
            }
        }

        return nearest;
    }

    private sealed record GpsPointDto(Point Location, DateTime CapturedAt, int? AudioOffsetMs);

    private sealed record CheckPlateLookupDto(long Id, string NormalizedPlate, string? BankName, string? VehicleType);
}



//using Bank.DAL.Context;
//using Bank.DAL.Models.SystemModels;
//using Bank.Services.Helpers;
//using Bank.Services.Interfaces;
//using Bank.Shared.Enums;
//using Hangfire;
//using Microsoft.EntityFrameworkCore;
//using Microsoft.Extensions.Logging;
//using NetTopologySuite.Geometries;

//namespace Bank.Services.HangFireJobs;

//[Queue("recording-processing")]
//public class RecordingProcessingJob
//{
//    private readonly AppDbContext _dbContext;
//    private readonly IFileStorageService _fileStorage;
//    private readonly IAiTranscriptionService _aiService;
//    private readonly IRecordingArchiveService _archiveService;
//    private readonly ILogger<RecordingProcessingJob> _logger;
//    public RecordingProcessingJob(
//        AppDbContext dbContext, IFileStorageService fileStorage, IAiTranscriptionService aiService,
//        IRecordingArchiveService archiveService, ILogger<RecordingProcessingJob> logger)
//    {
//        _dbContext = dbContext;
//        _fileStorage = fileStorage;
//        _aiService = aiService;
//        _archiveService = archiveService;
//        _logger = logger;
//    }

//    [AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Fail)]
//    public async Task ProcessAsync(Guid sessionId, CancellationToken cancellationToken)
//    {
//        _logger.LogInformation("Recording processing job started for Session {SessionId}", sessionId);

//        var session = await _dbContext.RecordingSessions
//            .AsNoTracking()
//            .Where(s => s.Id == sessionId)
//            .Select(s => new { s.StartedAt, s.CheckFileId, s.AudioUrl, s.UserId, s.District, s.Street,s.RecorderName,s.DisplayName })
//            .FirstOrDefaultAsync(cancellationToken);

//        if (session is null || session.AudioUrl is null)
//        {
//            _logger.LogWarning("RecordingSession {SessionId} not found or has no audio — aborting", sessionId);
//            return;
//        }

//        try
//        {
//            await using var audioStream = await _fileStorage.OpenReadAsync(session.AudioUrl, cancellationToken);
//            var aiResult = await _aiService.TranscribeAsync(audioStream, "recording.aac", "audio/aac", cancellationToken);

//            var gpsPoints = await _dbContext.RecordingGpsPoints
//                .AsNoTracking()
//                .Where(g => g.SessionId == sessionId)
//                .OrderBy(g => g.CapturedAt)
//                .Select(g => new GpsPointDto(
//        g.Location,
//        g.CapturedAt))/*(g => new { g.Location, g.CapturedAt })*/
//                .ToListAsync(cancellationToken);

//            var checkPlatesLookup = session.CheckFileId is null
//                ? new Dictionary<string, long>()
//                : await _dbContext.CheckPlates
//                    .AsNoTracking()
//                    .Where(cp => cp.CheckFileId == session.CheckFileId.Value)
//                    .ToDictionaryAsync(cp => cp.NormalizedPlate, cp => cp.Id, cancellationToken);

//            var recordedPlates = new List<RecordedPlate>();
//            var sequence = 0;

//            foreach (var car in aiResult.Cars)
//            {
//                sequence++;
//                if (string.IsNullOrWhiteSpace(car.PlateNumber)) continue;

//                var normalized = PlateNormalizer.Normalize(car.PlateNumber);


//                var effectiveOffsetMs = /*car.TimestampStartMs.HasValue && car.TimestampEndMs.HasValue
//                    ? (car.TimestampStartMs.Value + car.TimestampEndMs.Value) / 2
//                    :*/ car.TimestampMs;

//                var recordedAt = session.StartedAt.AddMilliseconds(effectiveOffsetMs);
//                var nearestLocation = FindNearestGpsPoint(gpsPoints, recordedAt);

//                var isMatched = checkPlatesLookup.TryGetValue(normalized, out var matchedCheckPlateId);
//               var bankNameAndVehicleTypeResult = isMatched
//                    ? await _dbContext.CheckPlates
//                        .AsNoTracking()
//                        .Where(cp => cp.Id == matchedCheckPlateId)
//                        .Select(cp => new { cp.BankName, cp.VehicleType })
//                        .FirstOrDefaultAsync(cancellationToken)
//                    : null;
//                recordedPlates.Add(new RecordedPlate
//                {
//                    SessionId = sessionId,
//                    UserId = session.UserId,
//                    SequenceNumber = sequence,
//                    RawPlate = car.PlateNumber,
//                    NormalizedPlate = normalized,
//                    VehicleType = car.VehicleType,
//                    Notes = car.Notes,

//                    District = session.District,
//                    Street = session.Street,
//                    Location = nearestLocation,
//                    AudioOffsetMs = effectiveOffsetMs,
//                    IsMatched = isMatched,
//                    MatchedCheckPlateId = isMatched ? matchedCheckPlateId : null,
//                    IsManualEntry = false,
//                    RecordedAt = recordedAt,
//                    BankName = bankNameAndVehicleTypeResult?.BankName,
//                    VehicleTypeInCheckFile = bankNameAndVehicleTypeResult?.VehicleType
//                });
//            }

//            await _dbContext.RecordedPlates.AddRangeAsync(recordedPlates, cancellationToken);

//            await _dbContext.RecordingSessions
//                .Where(s => s.Id == sessionId)
//                .ExecuteUpdateAsync(setters => setters
//                    .SetProperty(s => s.TotalPlates, recordedPlates.Count)
//                    .SetProperty(s => s.TotalGpsPoints, gpsPoints.Count)
//                    .SetProperty(s => s.Status, SessionStatus.Completed)
//                    .SetProperty(s => s.EndedAt, DateTime.UtcNow)
//                    .SetProperty(s => s.ProcessingError, (string?)null),
//                    cancellationToken);

//            await _dbContext.SaveChangesAsync(cancellationToken);

//            // نسخة دائمة من الناتج في الأرشيف — بتفضل حتى لو اليوزر مسح الـ Session
//            // أو كل التسجيلات بعد كده. أي "تفريغ تاني" لنفس الـ Session بيبدأ من جديد
//            // (ReplaceSessionEntriesAsync بتمسح نسخة الأرشيف القديمة بتاعته الأول).
//            var recorderName = session.RecorderName; //await _dbContext.Users
//            //    .AsNoTracking()
//            //    .Where(u => u.Id == session.UserId)
//            //    .Select(u => u.FullName)
//            //    .FirstOrDefaultAsync(cancellationToken);

//            var archiveEntries = recordedPlates.Select(p => new RecordingArchiveEntryInput(
//                p.RawPlate, p.NormalizedPlate, p.VehicleType, session.District,/*session.DisplayName*/ session.Street, p.Notes,
//                LocationLinkHelper.ToGoogleMapsLink(p.Location), p.RecordedAt, recorderName, p.IsMatched)).ToList();

//            await _archiveService.ReplaceSessionEntriesAsync(sessionId, session.UserId, archiveEntries, cancellationToken);

//            _logger.LogInformation(
//                "Recording processing completed for Session {SessionId}: {PlateCount} plates, {MatchedCount} matched",
//                sessionId, recordedPlates.Count, recordedPlates.Count(p => p.IsMatched));
//        }
//        catch (Exception ex)
//        {
//            _logger.LogError(ex, "Recording processing failed for Session {SessionId}", sessionId);

//            await _dbContext.RecordingSessions
//                .Where(s => s.Id == sessionId)
//                .ExecuteUpdateAsync(setters => setters
//                    .SetProperty(s => s.Status, SessionStatus.Failed)
//                    .SetProperty(s => s.ProcessingError, ex.Message),
//                    cancellationToken);

//            throw;
//        }
//    }


//    private static NetTopologySuite.Geometries.Point? FindNearestGpsPoint(
//        List<GpsPointDto> orderedGpsPoints, DateTime targetTime)
//    {
//        if (orderedGpsPoints.Count == 0) return null;

//        NetTopologySuite.Geometries.Point? nearest = null;
//        var smallestDiff = TimeSpan.MaxValue;

//        foreach (var point in orderedGpsPoints)
//        {
//            TimeSpan diff = ((DateTime)point.CapturedAt - targetTime).Duration();
//            if (diff < smallestDiff)
//            {
//                smallestDiff = diff;
//                nearest = (NetTopologySuite.Geometries.Point)point.Location;
//            }
//        }

//        return nearest;
//    }
//    private sealed record GpsPointDto(
//    Point? Location,
//    DateTime CapturedAt);
//}
