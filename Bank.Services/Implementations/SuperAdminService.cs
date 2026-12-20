using Bank.DAL.Context;
using Bank.DAL.Models.BaseModels;
using Bank.DAL.Models.SystemModels;
using Bank.Repo.Interfaces;
using Bank.Services.HangFireJobs;
using Bank.Services.Interfaces;
using Bank.Shared.DTOs;
using Bank.Shared.DTOs.AdminDTOs;
using Bank.Shared.DTOs.CheckFileDTos;
using Bank.Shared.DTOs.DataFileDTOs;
using Bank.Shared.DTOs.SubscriptionDTOs;
using Bank.Shared.DTOs.SuperAdminDTOs;
using Bank.Shared.Enums;
using DocumentFormat.OpenXml.Spreadsheet;
using Google.Apis.Drive.v3.Data;
using Hangfire;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Text;

namespace Bank.Services.Implementations
{
    public class SuperAdminService : ISuperAdminService
    {
        private readonly IUnitOfWork _unitOfWork;
        private readonly AppDbContext _context;
        private readonly IUserService _userService;
        private readonly ILogger<SuperAdminService> _logger;

        private readonly IMemoryCache _cache;
        private readonly IBackgroundJobClient _jobs;

        public SuperAdminService(
            IUnitOfWork unitOfWork,
            AppDbContext context,
            IUserService userService,
            ILogger<SuperAdminService> logger,
            IMemoryCache cache,
            IBackgroundJobClient jobs)
        {
            _unitOfWork = unitOfWork;
            _context = context;
            _logger = logger;
            _userService = userService;
            _cache = cache;
            _jobs = jobs;
        }
        public async Task<ApiResponse<DateTime?>> SetUserSubscriptionAsync(
    Guid userId, SetUserSubscriptionDto dto, CancellationToken ct = default)
        {
            var modes = (dto.Months.HasValue ? 1 : 0) + (dto.ExpiresAt.HasValue ? 1 : 0) + (dto.Unlimited ? 1 : 0);
            if (modes != 1)
                return ApiResponse<DateTime?>.Fail("حدد واحد بس: Months أو ExpiresAt أو Unlimited.");
            if (dto.Months is <= 0 or > 60)
                return ApiResponse<DateTime?>.Fail("عدد الشهور لازم يكون من 1 لـ 60.");

            var user = await _context.Users.FirstOrDefaultAsync(u => u.Id == userId && u.Role != UserRole.SuperAdmin, ct);
            if (user is null) return ApiResponse<DateTime?>.Fail("المستخدم غير موجود.", null, 404);

            var now = DateTime.UtcNow;
            DateTime? newExpiry;

            if (dto.Unlimited)
            {
                newExpiry = null;
            }
            else if (dto.Months.HasValue)
            {
                var from = user.SubscriptionExpiresAt is { } current && current > now ? current : now;
                newExpiry = from.AddMonths(dto.Months.Value);
            }
            else
            {
                var e = dto.ExpiresAt!.Value;
                newExpiry = e.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(e, DateTimeKind.Utc) : e.ToUniversalTime();
                if (newExpiry <= now) return ApiResponse<DateTime?>.Fail("تاريخ الانتهاء لازم يكون في المستقبل.");
            }

            user.SubscriptionExpiresAt = newExpiry;
            user.ExpiryReminderStage = 0;      // التجديد يرجّع التنبيهات من الأول
            await _context.SaveChangesAsync(ct);

            _logger.LogInformation("Subscription for user {UserId} set to {ExpiresAt}", userId, newExpiry);
            return ApiResponse<DateTime?>.SuccessResponse(newExpiry, "تم تحديث الاشتراك.");
        }

        public async Task<ApiResponse<UpdateUserFeaturesDto>> UpdateUserFeaturesAsync(
            Guid userId, UpdateUserFeaturesDto dto, CancellationToken ct = default)
        {
            var updated = await _context.Users
                .Where(u => u.Id == userId && u.Role != UserRole.SuperAdmin)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(u => u.CanRecord, dto.CanRecord)
                    .SetProperty(u => u.CanCheck, dto.CanCheck), ct);

            if (updated == 0)
                return ApiResponse<UpdateUserFeaturesDto>.Fail("المستخدم غير موجود.", null, 404);

            _logger.LogInformation(
                "SuperAdmin updated features for User {UserId}: CanRecord={CanRecord}, CanCheck={CanCheck}",
                userId, dto.CanRecord, dto.CanCheck);

            return ApiResponse<UpdateUserFeaturesDto>.SuccessResponse(dto, "تم تحديث صلاحيات التسجيل والتشييك.");
        }

        public async Task<ApiResponse<long?>> SetGroupDataRowLimitAsync(
            Guid groupId, SetDataRowLimitDto dto, CancellationToken ct = default)
        {
            if (dto.MaxRows is < 0) return ApiResponse<long?>.Fail("الحد لازم يكون صفر أو أكتر.");

            var updated = await _context.Groups
                .Where(g => g.Id == groupId)
                .ExecuteUpdateAsync(s => s.SetProperty(g => g.MaxDataFileRows, dto.MaxRows), ct);

            return updated == 0
                ? ApiResponse<long?>.Fail("الجروب غير موجود.", null, 404)
                : ApiResponse<long?>.SuccessResponse(dto.MaxRows, "تم تحديث الحد.");
        }

        public async Task<ApiResponse<long?>> SetUserDataRowLimitAsync(
            Guid userId, SetDataRowLimitDto dto, CancellationToken ct = default)
        {
            if (dto.MaxRows is < 0) return ApiResponse<long?>.Fail("الحد لازم يكون صفر أو أكتر.");

            var user = await _context.Users.AsNoTracking()
                .Where(u => u.Id == userId && u.Role != UserRole.SuperAdmin)
                .Select(u => new
                {
                    u.GroupId,
                    AdminsGroup = _context.Groups.Any(g => g.AdminId == u.Id && g.IsActive)
                })
                .FirstOrDefaultAsync(ct);

            if (user is null) return ApiResponse<long?>.Fail("المستخدم غير موجود.", null, 404);

            // اللي في جروب بيتحسب على الجروب
            if (user.GroupId.HasValue || user.AdminsGroup)
                return ApiResponse<long?>.Fail("اليوزر ده تابع لجروب، الحد بيتحدد على الجروب نفسه.", null, 400);

            await _context.Users
                .Where(u => u.Id == userId)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.MaxDataFileRows, dto.MaxRows), ct);

            return ApiResponse<long?>.SuccessResponse(dto.MaxRows, "تم تحديث الحد.");
        }

        public async Task<ApiResponse<DeleteUserResultDto>> DeleteUserAsync(Guid userId, CancellationToken ct = default)
        {
            var user = await _context.Users.AsNoTracking()
                .Where(u => u.Id == userId)
                .Select(u => new
                {
                    u.Role,
                    u.GroupId,
                    GroupAdminId = u.Group != null ? u.Group.AdminId : null,
                    GroupAdminName = u.Group != null && u.Group.Admin != null ? u.Group.Admin.FullName : null,
                    AdministersGroup = _context.Groups.Any(g => g.AdminId == u.Id)
                })
                .FirstOrDefaultAsync(ct);

            if (user is null) return ApiResponse<DeleteUserResultDto>.Fail("المستخدم غير موجود.", null, 404);

            //if (user.Role != UserRole.User || user.AdministersGroup)
            //    return ApiResponse<DeleteUserResultDto>.Fail("الـ endpoint ده لحذف اليوزرز العاديين بس.", null, 400);
            // 💡 1. منع حذف حسابات الـ SuperAdmin نهائياً
            if (user.Role == UserRole.SuperAdmin)
                return ApiResponse<DeleteUserResultDto>.Fail("لا يمكن حذف حساب Super Admin من النظام.", null, 400);

            // 💡 2. منع حذف الأدمن الذي يدير مجموعة حالياً حتى يتم تغيير أدمن الجروب أو حذف الجروب أولاً
            if (user.AdministersGroup)
                return ApiResponse<DeleteUserResultDto>.Fail("هذا المستخدم يدير مجموعة حالياً. يرجى تعيين أدمن آخر للمجموعة أولاً قبل حذفه.", null, 400);

            Guid? adminId = null;
            if (user.GroupId.HasValue)
            {
                adminId = user.GroupAdminId;
                if (adminId is null)
                    return ApiResponse<DeleteUserResultDto>.Fail(
                        "الجروب ده مالوش أدمن، عيّن أدمن للجروب الأول عشان تنتقل ليه الملفات.", null, 409);
            }

            var transferredData = 0;
            var transferredChecks = 0;

            await using (var tx = await _context.Database.BeginTransactionAsync(ct))
            {
                // قفل الحساب فورًا (مايقدرش يدخل ولا يكمل بتوكنه)
                await _context.Users.Where(u => u.Id == userId)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(u => u.IsActive, false)
                        .SetProperty(u => u.FcmToken, (string?)null)
                        .SetProperty(u => u.FcmTokenUpdatedAt, (DateTime?)null), ct);

                await _context.RefreshTokens.Where(t => t.UserId == userId && !t.IsRevoked)
                    .ExecuteUpdateAsync(s => s.SetProperty(t => t.IsRevoked, true), ct);

                if (adminId.HasValue)
                {
                    var groupId = user.GroupId!.Value;

                    // نقل ملكية ملفات الجروب بس (الـ unique indexes بتاعة التشيك آمنة لأن GroupId ثابت)
                    transferredData = await _context.DataFiles
                        .Where(f => f.OwnerId == userId && f.GroupId == groupId)
                        .ExecuteUpdateAsync(s => s.SetProperty(f => f.OwnerId, adminId.Value), ct);

                    transferredChecks = await _context.CheckFiles
                        .Where(f => f.UploadedBy == userId && f.GroupId == groupId)
                        .ExecuteUpdateAsync(s => s.SetProperty(f => f.UploadedBy, adminId.Value), ct);

                    // خرائط الجروب (مفيش FK عليها)
                    await _context.Set<MapResult>()
                        .Where(m => m.UserId == userId && m.GroupId == groupId)
                        .ExecuteUpdateAsync(s => s.SetProperty(m => m.UserId, adminId.Value), ct);

                    await _context.Set<MapUploadedFile>()
                        .Where(m => m.UploadedBy == userId && m.GroupId == groupId)
                        .ExecuteUpdateAsync(s => s.SetProperty(m => m.UploadedBy, adminId.Value), ct);
                }

                await tx.CommitAsync(ct);
            }

            _cache.Remove($"user-active:{userId}");

            // باقي الحذف (ثقيل) في الخلفية
            var transferTo = adminId;
            _jobs.Enqueue<UserDeletionJob>(j => j.RunAsync(userId, transferTo, CancellationToken.None));

            _logger.LogWarning(
                "User {UserId} deactivated and queued for deletion; transferred {Data} data file(s) and {Checks} check file(s) to admin {AdminId}",
                userId, transferredData, transferredChecks, adminId);

            return ApiResponse<DeleteUserResultDto>.SuccessResponse(
                new DeleteUserResultDto(transferredData, transferredChecks, user.GroupAdminName),
                "اتقفل الحساب والحذف الكامل شغال في الخلفية.", 202);
        }

        public async Task<ApiResponse<bool>> DeleteGroupAsync(Guid groupId, CancellationToken ct = default)
        {
            if (!await _context.Groups.AnyAsync(g => g.Id == groupId, ct))
                return ApiResponse<bool>.Fail("الجروب غير موجود.", null, 404);

            var membersCount = await _context.Users.CountAsync(u => u.GroupId == groupId, ct);
            if (membersCount > 0)
                return ApiResponse<bool>.Fail(
                    $"مينفعش تحذف جروب فيه أعضاء ({membersCount}). شيل الأعضاء الأول.", null, 409);

            await using var tx = await _context.Database.BeginTransactionAsync(ct);

            // ملف التشيك النشط بتاع الجروب هيبقى شخصي: نوقفه عشان ما يتعارضش مع "ملف نشط واحد لكل يوزر منفرد"
            await _context.CheckFiles
                .Where(f => f.GroupId == groupId && f.IsActive)
                .ExecuteUpdateAsync(s => s.SetProperty(f => f.IsActive, false), ct);

            var dataFiles = await _context.DataFiles.CountAsync(f => f.GroupId == groupId, ct);
            var checkFiles = await _context.CheckFiles.CountAsync(f => f.GroupId == groupId, ct);

            // الخرائط مالهاش FK على الجروب، فلازم نمسحها يدويًا (صفوفها بتتمسح بالـ cascade)
            await _context.Set<MapResult>().Where(m => m.GroupId == groupId).ExecuteDeleteAsync(ct);
            await _context.Set<MapUploadedFile>().Where(m => m.GroupId == groupId).ExecuteDeleteAsync(ct);

            // شرط "مفيش أعضاء" جوه نفس الـ DELETE: لو حد اتضاف في نفس اللحظة مش هيتمسح الجروب
            var deleted = await _context.Groups
                .Where(g => g.Id == groupId && !_context.Users.Any(u => u.GroupId == g.Id))
                .ExecuteDeleteAsync(ct);

            if (deleted == 0)
            {
                await tx.RollbackAsync(ct);
                return ApiResponse<bool>.Fail("الجروب اتضاف له أعضاء، حاول تاني.", null, 409);
            }

            await tx.CommitAsync(ct);

            _logger.LogWarning(
                "Group {GroupId} deleted; {DataFiles} data file(s) and {CheckFiles} check file(s) became personal",
                groupId, dataFiles, checkFiles);

            return ApiResponse<bool>.SuccessResponse(true,
                $"اتحذف الجروب. فضل {dataFiles} ملف داتا و{checkFiles} ملف تشيك وبقوا ملفات شخصية لأصحابهم.");
        }
        //Admins
        public async Task<ApiResponse<AdminResponseDto>> CreateAdminAsync(CreateAdminDto dto, CancellationToken ct = default)
        {
            if (await _userService.GetByEmailAsync(dto.Email) is not null)
            {
                _logger.LogWarning("CreateAdmin rejected: email {Email} already taken", dto.Email);
                return ApiResponse<AdminResponseDto>.Fail("Email is already taken.");
            }

            var admin = new ApplicationUser
            {
                FullName = dto.FullName,
                UserName = dto.Email,
                Email = dto.Email,
                Role = UserRole.Admin,
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            };

            // UserManager handles password hashing, security stamp, normalized
            // username/email — never insert a user manually through the context.
            var adminUser = await _userService.CreateUserAsync(admin, dto.Password);
            if (adminUser is null)
            {
                _logger.LogWarning("CreateAdmin failed for {Email}: User creation unsuccessful", dto.Email);
                return ApiResponse<AdminResponseDto>.Fail("Failed to create admin user.");
            }

            _logger.LogInformation("Admin {AdminId} ({Username}) created", admin.Id, admin.UserName);

            return ApiResponse<AdminResponseDto>.SuccessResponse(new AdminResponseDto
            {
                Id = admin.Id,
                FullName = admin.FullName,
                Email = admin.Email!,
                IsActive = admin.IsActive,
                CanRecord = admin.CanRecord,
                CanCheck = admin.CanCheck,
                CreatedAt = admin.CreatedAt
            });
        }

        public async Task<ApiResponse<PagedResult<AdminResponseDto>>> GetAdminsAsync(PaginationParams pagination, CancellationToken ct = default)
        {
            
            var query = _context.Users
                .AsNoTracking()
                .Where(u => u.Role == UserRole.Admin);

            if (!string.IsNullOrWhiteSpace(pagination.SearchTerm))
            {
                var term = pagination.SearchTerm.Trim();
                query = query.Where(u =>
                    u.FullName.ToLower().Contains(term.ToLower()) ||
                   
                    u.Email!.ToLower().Contains(term.ToLower()));
            }

            var totalCount = await query.CountAsync(ct);
            var items = await query
                               // .OrderByDescending(u => u.CreatedAt)
                 .OrderBy(u => u.SubscriptionExpiresAt == null)
                .ThenBy(u => u.SubscriptionExpiresAt)
                .ThenByDescending(u => u.CreatedAt)
                .Skip((pagination.PageNumber - 1) * pagination.PageSize)
                .Take(pagination.PageSize)
                .Select(u => new AdminResponseDto
                {
                    Id = u.Id,
                    FullName = u.FullName,
                    Email = u.Email!,
                    IsActive = u.IsActive,
                    CanRecord = u.CanRecord,
                    CanCheck = u.CanCheck,
                    CreatedAt = u.CreatedAt,
                    SubscriptionExpiresAt = u.SubscriptionExpiresAt,
                    AdministeredGroupId = u.AdministeredGroup != null ? u.AdministeredGroup.Id : (Guid?)null,
                    AdministeredGroupName = u.AdministeredGroup != null ? u.AdministeredGroup.Name : null
                })
                .ToListAsync(ct);

            return ApiResponse<PagedResult<AdminResponseDto>>.SuccessResponse(new PagedResult<AdminResponseDto>
            {
                Items = items,
                TotalCount = totalCount,
                PageNumber = pagination.PageNumber,
                PageSize = pagination.PageSize
            });
        }

        public async Task<ApiResponse<AdminResponseDto>> GetAdminByIdAsync(Guid adminId, CancellationToken ct = default)
        {
            var admin = await _context.Users
                .AsNoTracking()
                .Where(u => u.Id == adminId && u.Role == UserRole.Admin)
                .Select(u => new AdminResponseDto
                {
                    Id = u.Id,
                    FullName = u.FullName,
                    Email = u.Email!,
                    IsActive = u.IsActive,
                    CanRecord = u.CanRecord,
                    CanCheck = u.CanCheck,
                    CreatedAt = u.CreatedAt,
                    AdministeredGroupId = u.AdministeredGroup != null ? u.AdministeredGroup.Id : (Guid?)null,
                    AdministeredGroupName = u.AdministeredGroup != null ? u.AdministeredGroup.Name : null
                })
                .FirstOrDefaultAsync(ct);

            if (admin is null)
            {
                _logger.LogWarning("Admin {AdminId} not found", adminId);
                return ApiResponse<AdminResponseDto>.Fail("Admin not found.");
            }

            return ApiResponse<AdminResponseDto>.SuccessResponse(admin);
        }
        public async Task<ApiResponse<AdminResponseDto>> UpdateAdminAsync(Guid adminId, UpdateAdminDto dto, CancellationToken ct = default)
        {
            var admin = await _userService.GetByIdAsync(adminId.ToString());
            if (admin is null || admin.Role != UserRole.Admin)
            {
                _logger.LogWarning("UpdateAdmin failed: {AdminId} not found", adminId);
                return ApiResponse<AdminResponseDto>.Fail("Admin not found.", null, 404);
            }

            // الباسورد الأول، قبل ما نغيّر أي حقل تاني: لو فشل (سياسة الباسورد) مايتحفظش تعديل جزئي
            var passwordChanged = false;
            if (!string.IsNullOrWhiteSpace(dto.NewPassword))
            {
                var result = await _userService.ResetPasswordAsync(admin, dto.NewPassword);
                if (!result.Succeeded)
                {
                    var errors = result.Errors.Select(e => e.Description).ToList();
                    _logger.LogWarning("UpdateAdmin {AdminId}: password change rejected: {Errors}", adminId, string.Join("; ", errors));
                    return ApiResponse<AdminResponseDto>.Fail("تعذّر تغيير الباسورد.", errors, 400);
                }

                // إنهاء كل الجلسات القديمة: الأدمن لازم يسجل دخول بالباسورد الجديد
                await _context.RefreshTokens
                    .Where(t => t.UserId == adminId && !t.IsRevoked)
                    .ExecuteUpdateAsync(s => s.SetProperty(t => t.IsRevoked, true), ct);

                passwordChanged = true;
            }

            admin.FullName = dto.FullName;
            admin.Email = dto.Email;
            await _unitOfWork.CompleteAsync();

            _logger.LogInformation("Admin {AdminId} updated (passwordChanged={PasswordChanged})", adminId, passwordChanged);

            return ApiResponse<AdminResponseDto>.SuccessResponse(new AdminResponseDto
            {
                Id = admin.Id,
                FullName = admin.FullName,
                Email = admin.Email!,
                IsActive = admin.IsActive,
                CanRecord = admin.CanRecord,
                CanCheck = admin.CanCheck,
                CreatedAt = admin.CreatedAt
            }, passwordChanged ? "تم التحديث وتغيير الباسورد." : null);
        }
        //public async Task<ApiResponse<AdminResponseDto>> UpdateAdminAsync(Guid adminId, UpdateAdminDto dto, CancellationToken ct = default)
        //{
        //    var admin = await _userService.GetByIdAsync(adminId.ToString());
        //    if (admin is null || admin.Role != UserRole.Admin)
        //    {
        //        _logger.LogWarning("UpdateAdmin failed: {AdminId} not found", adminId);
        //        return ApiResponse<AdminResponseDto>.Fail("Admin not found.", null, 404);
        //    }

        //    admin.FullName = dto.FullName;
        //    admin.Email = dto.Email;

        //    // Going through UserManager keeps NormalizedEmail in sync.
        //    //var result = await _unitOfWork.CompleteAsync()
        //    //if (!result.Succeeded)
        //    //{
        //    //    var errors = result.Errors.Select(e => e.Description).ToList();
        //    //    _logger.LogWarning("UpdateAdmin {AdminId} failed: {Errors}", adminId, string.Join("; ", errors));
        //    //    return ApiResponse<AdminResponseDto>.Fail(errors);
        //    //}
        //    await _unitOfWork.CompleteAsync();
        //    _logger.LogInformation("Admin {AdminId} updated", adminId);

        //    return ApiResponse<AdminResponseDto>.SuccessResponse(new AdminResponseDto
        //    {
        //        Id = admin.Id,
        //        FullName = admin.FullName,
        //        Email = admin.Email!,
        //        IsActive = admin.IsActive,
        //        CreatedAt = admin.CreatedAt
        //    });
        //}

        public async Task<ApiResponse<bool>> SetAdminToggleActiveStatusAsync(Guid adminId, CancellationToken ct = default)
        {
            var admin = await _userService.GetByIdAsync(adminId.ToString());
            if (admin is null || admin.Role != UserRole.Admin)
            {
                _logger.LogWarning("SetAdminActiveStatus failed: {AdminId} not found", adminId);
                return ApiResponse<bool>.Fail("Admin not found.", null, 404);
            }
            admin.IsActive = !admin.IsActive;
            _cache.Remove($"user-active:{adminId}");
            if (!admin.IsActive)
            {
                var refreshTokens = await _context.RefreshTokens
                    .Where(r => r.UserId == adminId)
                    .ToListAsync(ct);

                if (refreshTokens.Any())
                {
                    _context.RefreshTokens.RemoveRange(refreshTokens);
                }

                //  await DisconnectUserLiveCheckSessionsAsync(userId);
            }
            await _unitOfWork.CompleteAsync();

            _logger.LogInformation("Admin {AdminId} active status set to {IsActive}", adminId, admin.IsActive);
            return ApiResponse<bool>.SuccessResponse(true);
        }
        //////////////
       //groups

        public async Task<ApiResponse<GroupResponseDto>> CreateGroupAsync(CreateGroupDto dto, CancellationToken ct = default)
        {
            var admin = await _context.Users.AsNoTracking()
                .FirstOrDefaultAsync(u => u.Id == dto.AdminId && u.Role == UserRole.Admin, ct);

            if (admin is null)
            {
                _logger.LogWarning("CreateGroup rejected: AdminId {AdminId} is not a valid Admin", dto.AdminId);
                return ApiResponse<GroupResponseDto>.Fail("The selected user is not a valid Admin.", null, 400);
            }

            var alreadyAdministers = await _context.Groups.AsNoTracking()
                .AnyAsync(g => g.AdminId == dto.AdminId && g.IsActive, ct);

            if (alreadyAdministers)
            {
                _logger.LogWarning("CreateGroup rejected: Admin {AdminId} already administers an active group", dto.AdminId);
                return ApiResponse<GroupResponseDto>.Fail("This admin already administers an active group.", null, 409);
            }

            var group = new Bank.DAL.Models.SystemModels.Group
            {
                Name = dto.Name,
                AdminId = dto.AdminId,
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            };

            await using (var tx = await _context.Database.BeginTransactionAsync(ct))
            {
                await _unitOfWork.Repository<Bank.DAL.Models.SystemModels.Group>().AddAsync(group);
                await _unitOfWork.CompleteAsync();

                // لو الأدمن ده كان يوزر مستقل وعنده ملفات شخصية قبل الترقية، ننقلها للجروب الجديد عشان تظهر فيه
                await _context.DataFiles
                    .Where(f => f.OwnerId == dto.AdminId && f.GroupId == null)
                    .ExecuteUpdateAsync(s => s.SetProperty(f => f.GroupId, group.Id), ct);

                await _context.CheckFiles
                    .Where(f => f.UploadedBy == dto.AdminId && f.GroupId == null)
                    .ExecuteUpdateAsync(s => s.SetProperty(f => f.GroupId, group.Id), ct);

                await _context.Set<MapResult>()
                    .Where(m => m.UserId == dto.AdminId && m.GroupId == null)
                    .ExecuteUpdateAsync(s => s.SetProperty(m => m.GroupId, group.Id), ct);

                await _context.Set<MapUploadedFile>()
                    .Where(m => m.UploadedBy == dto.AdminId && m.GroupId == null)
                    .ExecuteUpdateAsync(s => s.SetProperty(m => m.GroupId, group.Id), ct);

                await tx.CommitAsync(ct);
            }

            _logger.LogInformation("Group {GroupId} ({GroupName}) created with Admin {AdminId}", group.Id, group.Name, group.AdminId);

            return ApiResponse<GroupResponseDto>.SuccessResponse(new GroupResponseDto
            {
                Id = group.Id,
                Name = group.Name,
                IsActive = group.IsActive,
                AdminId = group.AdminId,
                AdminName = admin.FullName,
                MembersCount = 0,
                CreatedAt = group.CreatedAt,
                MaxDataFileRows = group.MaxDataFileRows
            });
        }

        public async Task<ApiResponse<PagedResult<GroupResponseDto>>> GetGroupsAsync(PaginationParams pagination, CancellationToken ct = default)
        {
            var query = _context.Groups.AsNoTracking();

            if (!string.IsNullOrWhiteSpace(pagination.SearchTerm))
            {
                var term = pagination.SearchTerm.Trim();
                query = query.Where(g => g.Name.ToLower().Contains(term.ToLower()));
            }

            var totalCount = await query.CountAsync(ct);

            var items = await query
                .OrderByDescending(g => g.CreatedAt)
                .Skip((pagination.PageNumber - 1) * pagination.PageSize)
                .Take(pagination.PageSize)
                .Select(g => new GroupResponseDto
                {
                    Id = g.Id,
                    Name = g.Name,
                    IsActive = g.IsActive,
                    AdminId = g.AdminId,
                    AdminName = g.Admin.FullName,
                    MembersCount =g.Members.Count(), //_context.Users.Count(u => u.GroupId == g.Id),
                    CreatedAt = g.CreatedAt,
                    MaxDataFileRows = g.MaxDataFileRows
                })
                .ToListAsync(ct);

            return ApiResponse<PagedResult<GroupResponseDto>>.SuccessResponse(new PagedResult<GroupResponseDto>
            {
                Items = items,
                TotalCount = totalCount,
                PageNumber = pagination.PageNumber,
                PageSize = pagination.PageSize
            });
        }

        public async Task<ApiResponse<GroupResponseDto>> GetGroupByIdAsync(Guid groupId, CancellationToken ct = default)
        {
            var group = await _context.Groups.AsNoTracking()
                .Where(g => g.Id == groupId)
                .Select(g => new GroupResponseDto
                {
                    Id = g.Id,
                    Name = g.Name,
                    IsActive = g.IsActive,
                    AdminId = g.AdminId,
                    AdminName = g.Admin != null ? g.Admin.FullName : null,
                    MembersCount =g.Members.Count(), //_context.Users.Count(u => u.GroupId == g.Id),
                    CreatedAt = g.CreatedAt,
                    MaxDataFileRows = g.MaxDataFileRows
                })
                .FirstOrDefaultAsync(ct);

            if (group is null)
            {
                _logger.LogWarning("Group {GroupId} not found", groupId);
                return ApiResponse<GroupResponseDto>.Fail("Group not found.", null, 404);
            }

            return ApiResponse<GroupResponseDto>.SuccessResponse(group);
        }

        public async Task<ApiResponse<GroupResponseDto>> UpdateGroupAsync(Guid groupId, UpdateGroupDto dto, CancellationToken ct = default)
        {
            var repo = _unitOfWork.Repository<Bank.DAL.Models.SystemModels.Group>();
            var group = await repo.GetByIdAsync(groupId);
            if (group is null)
            {
                _logger.LogWarning("UpdateGroup failed: {GroupId} not found", groupId);
                return ApiResponse<GroupResponseDto>.Fail("Group not found.", null, 404);
            }

            group.Name = dto.Name;
            await _unitOfWork.CompleteAsync();

            _logger.LogInformation("Group {GroupId} renamed to {GroupName}", groupId, dto.Name);

            return await GetGroupByIdAsync(groupId, ct);
        }

        public async Task<ApiResponse<bool>> SetGroupToggleActiveStatusAsync(Guid groupId, CancellationToken ct = default)
        {
            var repo = _unitOfWork.Repository<Bank.DAL.Models.SystemModels.Group>();
            var group = await repo.GetByIdAsync(groupId);
            if (group is null)
            {
                _logger.LogWarning("SetGroupActiveStatus failed: {GroupId} not found", groupId);
                return ApiResponse<bool>.Fail("Group not found.", null, 404);
            }

            group.IsActive = !group.IsActive;
            await _unitOfWork.CompleteAsync();

            _logger.LogInformation("Group {GroupId} active status set to {IsActive}", groupId, group.IsActive);
            return ApiResponse<bool>.SuccessResponse(true);
        }

        public async Task<ApiResponse<GroupResponseDto>> AssignAdminToGroupAsync(Guid groupId, AssignAdminToGroupDto dto, CancellationToken ct = default)
        {
            await using var tx = await _context.Database.BeginTransactionAsync(ct);

            // Concurrent replacements must transfer files from the latest assigned admin.
            var group = await _context.Groups
                .FromSql($"SELECT * FROM groups WHERE id = {groupId} FOR UPDATE")
                .FirstOrDefaultAsync(ct);
            if (group is null)
            {
                _logger.LogWarning("AssignAdminToGroup failed: Group {GroupId} not found", groupId);
                return ApiResponse<GroupResponseDto>.Fail("Group not found.", null, 404);
            }

            var newAdmin = await _context.Users.AsNoTracking()
                .FirstOrDefaultAsync(u => u.Id == dto.AdminId && u.Role == UserRole.Admin, ct);

            if (newAdmin is null)
            {
                _logger.LogWarning("AssignAdminToGroup rejected: {AdminId} is not a valid Admin", dto.AdminId);
                return ApiResponse<GroupResponseDto>.Fail("The selected user is not a valid Admin.", null, 400);
            }

            var alreadyAdministersOther = await _context.Groups.AsNoTracking()
                .AnyAsync(g => g.AdminId == dto.AdminId && g.Id != groupId, ct);

            if (alreadyAdministersOther)
            {
                _logger.LogWarning("AssignAdminToGroup rejected: Admin {AdminId} already administers another group", dto.AdminId);
                return ApiResponse<GroupResponseDto>.Fail("الأدمن ده بيدير جروب تاني بالفعل.", null, 409);
            }

            var previousAdminId = group.AdminId;
            group.AdminId = dto.AdminId;
            await _context.SaveChangesAsync(ct);

            if (previousAdminId is Guid oldAdminId && oldAdminId != dto.AdminId)
            {
                await _context.Users
                    .Where(u => u.Id == oldAdminId && u.GroupId != null)
                    .ExecuteUpdateAsync(s => s.SetProperty(u => u.GroupId, (Guid?)null), ct);

                await _context.DataFiles
                    .Where(f => f.GroupId == groupId && f.OwnerId == oldAdminId)
                    .ExecuteUpdateAsync(s => s.SetProperty(f => f.OwnerId, dto.AdminId), ct);

                await _context.CheckFiles
                    .Where(f => f.GroupId == groupId && f.UploadedBy == oldAdminId)
                    .ExecuteUpdateAsync(s => s.SetProperty(f => f.UploadedBy, dto.AdminId), ct);

                var groupDataFileIds = _context.DataFiles
                    .Where(f => f.GroupId == groupId)
                    .Select(f => f.Id);

                await _context.UserDataFilePermissions
                    .Where(p => p.GrantedByAdminId == oldAdminId && groupDataFileIds.Contains(p.DataFileId))
                    .ExecuteUpdateAsync(s => s.SetProperty(p => p.GrantedByAdminId, dto.AdminId), ct);
            }

            await tx.CommitAsync(ct);

            _logger.LogInformation("Group {GroupId} admin changed from {OldAdminId} to {NewAdminId}", groupId, previousAdminId, dto.AdminId);

            return await GetGroupByIdAsync(groupId, ct);
        }

        public async Task<ApiResponse<ChangeGroupAdminResultDto>> ChangeGroupAdminFromMemberAsync(
            Guid groupId, ChangeGroupAdminFromMemberDto dto, CancellationToken ct = default)
        {
            var group = await _context.Groups.FirstOrDefaultAsync(g => g.Id == groupId, ct);
            if (group is null)
                return ApiResponse<ChangeGroupAdminResultDto>.Fail("الجروب غير موجود.", null, 404);

            if (group.AdminId == dto.NewAdminUserId)
                return ApiResponse<ChangeGroupAdminResultDto>.Fail("المستخدم ده هو أدمن الجروب بالفعل.", null, 400);

            var newAdmin = await _context.Users
                .FirstOrDefaultAsync(u => u.Id == dto.NewAdminUserId, ct);

            if (newAdmin is null || !newAdmin.IsActive)
                return ApiResponse<ChangeGroupAdminResultDto>.Fail("المستخدم غير موجود أو غير نشط.", null, 404);

            if (newAdmin.Role != UserRole.User || newAdmin.GroupId != groupId)
                return ApiResponse<ChangeGroupAdminResultDto>.Fail(
                    "لازم المستخدم المختار يكون عضو عادي في نفس الجروب.", null, 400);

            var administersAnotherGroup = await _context.Groups.AsNoTracking()
                .AnyAsync(g => g.AdminId == dto.NewAdminUserId && g.Id != groupId, ct);

            if (administersAnotherGroup)
                return ApiResponse<ChangeGroupAdminResultDto>.Fail("المستخدم ده بيدير جروب تاني بالفعل.", null, 409);

            ApplicationUser? oldAdmin = group.AdminId.HasValue
                ? await _context.Users.FirstOrDefaultAsync(u => u.Id == group.AdminId.Value, ct)
                : null;

            var transferredData = 0;
            var transferredChecks = 0;

            await using (var tx = await _context.Database.BeginTransactionAsync(ct))
            {
                // 1) تعيين الأدمن الجديد على الجروب وترقيته (GroupId = null لأن الربط عبر Groups.AdminId)
                group.AdminId = newAdmin.Id;
                newAdmin.Role = UserRole.Admin;
                newAdmin.GroupId = null;
                await SyncIdentityRoleAsync(newAdmin.Id, UserRole.Admin, ct);

                // الأدمن الجديد مش محتاج أذونات اليوزر العادي
                await _context.UserDataFilePermissions
                    .Where(p => p.UserId == newAdmin.Id)
                    .ExecuteDeleteAsync(ct);

                await _context.UserPermissions
                    .Where(p => p.UserId == newAdmin.Id)
                    .ExecuteDeleteAsync(ct);

                // 2) إرجاع الأدمن القديم كـ User عادي جوه نفس الجروب + نقل ملفات الجروب منه للجديد
                if (oldAdmin is not null)
                {
                    oldAdmin.Role = UserRole.User;
                    oldAdmin.GroupId = groupId;
                    await SyncIdentityRoleAsync(oldAdmin.Id, UserRole.User, ct);

                    // ضمان وجود صف UserPermission للأدمن القديم (لأنه كأدمن ما كانش له صف)
                    var existingPerm = await _context.UserPermissions
                        .FirstOrDefaultAsync(p => p.UserId == oldAdmin.Id, ct);

                    if (existingPerm is null)
                    {
                        _context.UserPermissions.Add(new UserPermission
                        {
                            UserId = oldAdmin.Id,
                            CanManageCheckFiles = dto.OldAdminPermissions?.CanManageCheckFiles ?? false,
                            CanUploadDataFiles = dto.OldAdminPermissions?.CanUploadDataFiles ?? false,
                            CanSort = dto.OldAdminPermissions?.CanSort ?? false
                        });
                    }
                    else if (dto.OldAdminPermissions is not null)
                    {
                        existingPerm.CanManageCheckFiles = dto.OldAdminPermissions.CanManageCheckFiles;
                        existingPerm.CanUploadDataFiles = dto.OldAdminPermissions.CanUploadDataFiles;
                        existingPerm.CanSort = dto.OldAdminPermissions.CanSort;
                    }

                    // نقل ملفات الداتا الخاصة بالجروب من الأدمن القديم للأدمن الجديد
                    transferredData = await _context.DataFiles
                        .Where(f => f.GroupId == groupId && f.OwnerId == oldAdmin.Id)
                        .ExecuteUpdateAsync(s => s.SetProperty(f => f.OwnerId, newAdmin.Id), ct);

                    // نقل ملفات التشييك الخاصة بالجروب من الأدمن القديم للأدمن الجديد
                    transferredChecks = await _context.CheckFiles
                        .Where(f => f.GroupId == groupId && f.UploadedBy == oldAdmin.Id)
                        .ExecuteUpdateAsync(s => s.SetProperty(f => f.UploadedBy, newAdmin.Id), ct);

                    // نقل ملكية الخرائط الخاصة بالجروب
                    await _context.Set<MapResult>()
                        .Where(m => m.GroupId == groupId && m.UserId == oldAdmin.Id)
                        .ExecuteUpdateAsync(s => s.SetProperty(m => m.UserId, newAdmin.Id), ct);

                    await _context.Set<MapUploadedFile>()
                        .Where(m => m.GroupId == groupId && m.UploadedBy == oldAdmin.Id)
                        .ExecuteUpdateAsync(s => s.SetProperty(m => m.UploadedBy, newAdmin.Id), ct);

                    // تحديث GrantedByAdminId على أذونات ملفات الجروب (عشان الـ FK عليها Restrict وما تمنعش حذف الأدمن القديم مستقبلاً)
                    var groupDataFileIds = _context.DataFiles
                        .Where(f => f.GroupId == groupId)
                        .Select(f => f.Id);

                    await _context.UserDataFilePermissions
                        .Where(p => p.GrantedByAdminId == oldAdmin.Id && groupDataFileIds.Contains(p.DataFileId))
                        .ExecuteUpdateAsync(s => s.SetProperty(p => p.GrantedByAdminId, newAdmin.Id), ct);
                }

                await _context.SaveChangesAsync(ct);

                // 3) إلغاء refresh tokens للاتنين عشان يجددوا الدخول بالـ Role الجديد
                var affectedUserIds = oldAdmin is not null
                    ? new[] { newAdmin.Id, oldAdmin.Id }
                    : new[] { newAdmin.Id };

                await _context.RefreshTokens
                    .Where(t => affectedUserIds.Contains(t.UserId) && !t.IsRevoked)
                    .ExecuteUpdateAsync(s => s.SetProperty(t => t.IsRevoked, true), ct);

                await tx.CommitAsync(ct);
            }

            _cache.Remove($"user-active:{newAdmin.Id}");
            if (oldAdmin is not null) _cache.Remove($"user-active:{oldAdmin.Id}");

            _logger.LogInformation(
                "Group {GroupId} admin swapped from {OldAdminId} to {NewAdminId}; transferred {Data} data file(s) and {Checks} check file(s)",
                groupId, oldAdmin?.Id, newAdmin.Id, transferredData, transferredChecks);

            var result = new ChangeGroupAdminResultDto(
                groupId,
                oldAdmin?.Id,
                oldAdmin?.FullName,
                newAdmin.Id,
                newAdmin.FullName,
                transferredData,
                transferredChecks);

            return ApiResponse<ChangeGroupAdminResultDto>.SuccessResponse(
                result,
                $"تم تعيين {newAdmin.FullName} أدمن للجروب ونقل {transferredData} ملف داتا و{transferredChecks} ملف تشييك.");
        }
       // users

        public async Task<ApiResponse<UserResponseDto>> CreateUserAsync(CreateUserDto dto, CancellationToken ct = default)
        {
            if (await _userService.GetByEmailAsync(dto.Email) is not null)
            {
                _logger.LogWarning("CreateUser rejected: email {Email} already taken", dto.Email);
                return ApiResponse<UserResponseDto>.Fail("Email is already taken.", null, 409);
            }

            if (dto.GroupId.HasValue)
            {
                var groupExists = await _context.Groups.AsNoTracking()
                    .AnyAsync(g => g.Id == dto.GroupId.Value && g.IsActive, ct);

                if (!groupExists)
                {
                    _logger.LogWarning("CreateUser rejected: GroupId {GroupId} not found/inactive", dto.GroupId);
                    return ApiResponse<UserResponseDto>.Fail("Group not found or inactive.", null, 400);
                }
            }

            var user = new ApplicationUser
            {
                FullName = dto.FullName,
                Email = dto.Email,
                Role = UserRole.User,
                IsActive = true,
                UserName=dto.Email,
                CreatedAt = DateTime.UtcNow,
                GroupId = dto.GroupId
            };

            var newUser = await _userService.CreateUserAsync(user, dto.Password);
            if (newUser is null)
            {
                _logger.LogWarning("CreateUser failed for {Email}: Failed to create user.", dto.Email);
                return ApiResponse<UserResponseDto>.Fail("Failed to create user.", null, 400);
            }


            //var permission = new UserPermission { UserId = user.Id };
            var permission = dto.Permissions is not null ? new UserPermission { UserId = user.Id,
                CanManageCheckFiles = dto.Permissions.CanManageCheckFiles,
                CanUploadDataFiles = dto.Permissions.CanUploadDataFiles,
                CanSort = dto.Permissions.CanSort
            } : new UserPermission { UserId = user.Id };

            await _unitOfWork.Repository<UserPermission>().AddAsync(permission);
            await _unitOfWork.CompleteAsync();

            _logger.LogInformation("User {UserId} ({Username}) created, GroupId={GroupId}", user.Id, user.UserName, dto.GroupId);

            string? groupName = dto.GroupId.HasValue
                ? await _context.Groups.AsNoTracking().Where(g => g.Id == dto.GroupId.Value).Select(g => g.Name).FirstOrDefaultAsync(ct)
                : null;

            return ApiResponse<UserResponseDto>.SuccessResponse(new UserResponseDto
            {
                Id = user.Id,
                FullName = user.FullName,
                Email = user.Email!,
                IsActive = user.IsActive,
                CanRecord = user.CanRecord,
                CanCheck = user.CanCheck,
                CreatedAt = user.CreatedAt,
                GroupId = user.GroupId,
                GroupName = groupName,
                SubscriptionExpiresAt = user.SubscriptionExpiresAt,
                MaxDataFileRows = user.MaxDataFileRows,
                Permissions = new UserPermissionDto
                {
                    CanManageCheckFiles = permission.CanManageCheckFiles,
                    CanUploadDataFiles = permission.CanUploadDataFiles,
                    CanSort = permission.CanSort
                }
            });
        }

        public async Task<ApiResponse<PagedResult<UserResponseDto>>> GetUsersAsync(PaginationParams pagination, Guid? groupId, CancellationToken ct = default)
        {
            var query = _context.Users.AsNoTracking().Where(u => u.Role == UserRole.User);

            if (groupId.HasValue)
            {
                query = query.Where(u => u.GroupId == groupId.Value);
            }

            if (!string.IsNullOrWhiteSpace(pagination.SearchTerm))
            {
                var term = pagination.SearchTerm.Trim();
                query = query.Where(u =>
                    u.FullName.ToLower().Contains(term.ToLower()) ||
                    u.Email!.ToLower().Contains(term.ToLower()));
            }

            var totalCount = await query.CountAsync(ct);

            var items = await query
                //.OrderByDescending(u => u.CreatedAt)
                .OrderBy(u => u.SubscriptionExpiresAt == null)
                .ThenBy(u => u.SubscriptionExpiresAt)
                .ThenByDescending(u => u.CreatedAt)
                .Skip((pagination.PageNumber - 1) * pagination.PageSize)
                .Take(pagination.PageSize)
                .Select(u => new UserResponseDto
                {
                    Id = u.Id,
                    FullName = u.FullName,
                    Email = u.Email!,
                    IsActive = u.IsActive,
                    CanRecord = u.CanRecord,
                    CanCheck = u.CanCheck,
                    CreatedAt = u.CreatedAt,
                    GroupId = u.GroupId,
                    GroupName = u.Group != null ? u.Group.Name : null,
                    SubscriptionExpiresAt = u.SubscriptionExpiresAt,
                    MaxDataFileRows = u.MaxDataFileRows,

                    Permissions = _context.UserPermissions
                    .Where(p => p.UserId == u.Id)
                    .Select(p => new UserPermissionDto
                    {
                        CanManageCheckFiles = p.CanManageCheckFiles,
                        CanUploadDataFiles = p.CanUploadDataFiles,
                        CanSort = p.CanSort
                    })
                    .FirstOrDefault() ?? new UserPermissionDto()
                })
                .ToListAsync(ct);

            return ApiResponse<PagedResult<UserResponseDto>>.SuccessResponse(new PagedResult<UserResponseDto>
            {
                Items = items,
                TotalCount = totalCount,
                PageNumber = pagination.PageNumber,
                PageSize = pagination.PageSize
            });
        }

        public async Task<ApiResponse<UserResponseDto>> GetUserByIdAsync(Guid userId, CancellationToken ct = default)
        {
            var user = await _context.Users.AsNoTracking()
                .Where(u => u.Id == userId && u.Role == UserRole.User)
                .Select(u => new UserResponseDto
                {
                    Id = u.Id,
                    FullName = u.FullName,
                    Email = u.Email!,
                    IsActive = u.IsActive,
                    CanRecord = u.CanRecord,
                    CanCheck = u.CanCheck,
                    CreatedAt = u.CreatedAt,
                    GroupId = u.GroupId,
                    GroupName = u.Group != null ? u.Group.Name : null,
                    SubscriptionExpiresAt = u.SubscriptionExpiresAt,
                    MaxDataFileRows = u.MaxDataFileRows,
                    Permissions = _context.UserPermissions
                        .Where(p => p.UserId == u.Id)
                        .Select(p => new UserPermissionDto
                        {
                            CanManageCheckFiles = p.CanManageCheckFiles,
                            CanUploadDataFiles = p.CanUploadDataFiles,
                            CanSort = p.CanSort
                        })
                        .FirstOrDefault() ?? new UserPermissionDto()
                })
                .FirstOrDefaultAsync(ct);

            if (user is null)
            {
                _logger.LogWarning("User {UserId} not found", userId);
                return ApiResponse<UserResponseDto>.Fail("User not found.", null, 404);
            }

            return ApiResponse<UserResponseDto>.SuccessResponse(user);
        }
        private const int MinPasswordLength = 8;   // نفس حد CreateUserDto

        public async Task<ApiResponse<UserResponseDto>> UpdateUserAsync(Guid userId, UpdateUserDto dto, CancellationToken ct = default)
        {
            var user = await _userService.GetByIdAsync(userId.ToString());
            if (user is null )
            {
                _logger.LogWarning("UpdateUser failed: {UserId} not found", userId);
                return ApiResponse<UserResponseDto>.Fail("User not found.", null, 404);
            }

            var changePassword = !string.IsNullOrWhiteSpace(dto.NewPassword);
            if (changePassword && dto.NewPassword!.Length < MinPasswordLength)
                return ApiResponse<UserResponseDto>.Fail($"كلمة المرور لازم تكون {MinPasswordLength} حروف على الأقل.", null, 400);

            user.FullName = dto.FullName;
            user.Email = dto.Email;

            if (changePassword)
            {
                // لو الباسورد اترفض، مفيش أي حاجة بتتحفظ (حتى الاسم والإيميل)
                var reset = await _userService.ResetPasswordAsync(user, dto.NewPassword!);
                if (!reset.Succeeded)
                {
                    var errors = reset.Errors.Select(e => e.Description).ToList();
                    _logger.LogWarning("UpdateUser {UserId}: password change rejected: {Errors}", userId, string.Join("; ", errors));
                    return ApiResponse<UserResponseDto>.Fail("تعذّر تغيير كلمة المرور.", errors, 400);
                }

                // الجلسات القديمة (refresh tokens) تتلغي: المستخدم لازم يدخل بالباسورد الجديد
                await _context.RefreshTokens
                    .Where(t => t.UserId == userId && !t.IsRevoked)
                    .ExecuteUpdateAsync(s => s.SetProperty(t => t.IsRevoked, true), ct);
            }

            await _unitOfWork.CompleteAsync();
            _logger.LogInformation("User {UserId} updated{PasswordNote}", userId, changePassword ? " (password changed)" : "");

            var response = await GetUserByIdAsync(userId, ct);
            return changePassword && response.Success
                ? ApiResponse<UserResponseDto>.SuccessResponse(response.Data!, "تم تحديث بيانات المستخدم وتغيير كلمة المرور.")
                : response;
        }
        //public async Task<ApiResponse<UserResponseDto>> UpdateUserAsync(Guid userId, UpdateUserDto dto, CancellationToken ct = default)
        //{
        //    var user = await _userService.GetByIdAsync(userId.ToString());
        //    if (user is null || user.Role != UserRole.User)
        //    {
        //        _logger.LogWarning("UpdateUser failed: {UserId} not found", userId);
        //        return ApiResponse<UserResponseDto>.Fail("User not found.", null, 404);
        //    }

        //    user.FullName = dto.FullName;
        //    user.Email = dto.Email;

        //    //var result = await _userManager.UpdateAsync(user);
        //    //if (!result.Succeeded)
        //    //{
        //    //    var errors = result.Errors.Select(e => e.Description).ToList();
        //    //    _logger.LogWarning("UpdateUser {UserId} failed: {Errors}", userId, string.Join("; ", errors));
        //    //    return ApiResponse<UserResponseDto>.Fail("Failed to update user.", null, 400);
        //    //}
        //    await _unitOfWork.CompleteAsync();
        //    _logger.LogInformation("User {UserId} updated", userId);
        //    return await GetUserByIdAsync(userId, ct);
        //}

        //public async Task<ApiResponse<bool>> SetUserToggleActiveStatusAsync(Guid userId, CancellationToken ct = default)
        //{

        //    var user = await _userService.GetByIdAsync(userId.ToString());
        //    if (user is null || user.Role != UserRole.User)
        //    {
        //        _logger.LogWarning("SetUserActiveStatus failed: {UserId} not found", userId);
        //        return ApiResponse<bool>.Fail("User not found.", null, 404);
        //    }

        //    user.IsActive = !user.IsActive;
        //    await _unitOfWork.CompleteAsync();

        //    _logger.LogInformation("User {UserId} active status set to {IsActive}", userId, user.IsActive);
        //    return ApiResponse<bool>.SuccessResponse(true);
        //}
        public async Task<ApiResponse<bool>> SetUserToggleActiveStatusAsync(Guid userId, CancellationToken ct = default)
        {
            var user = await _userService.GetByIdAsync(userId.ToString());
            if (user is null || user.Role != UserRole.User)
            {
                _logger.LogWarning("SetUserActiveStatus failed: {UserId} not found", userId);
                return ApiResponse<bool>.Fail("User not found.", null, 404);
            }

            // 1. عكس حالة الـ Active
            user.IsActive = !user.IsActive;
            _cache.Remove($"user-active:{userId}");

            if (!user.IsActive)
            {
                var refreshTokens = await _context.RefreshTokens
                    .Where(r => r.UserId == userId)
                    .ToListAsync(ct);

                if (refreshTokens.Any())
                {
                    _context.RefreshTokens.RemoveRange(refreshTokens);
                }

              //  await DisconnectUserLiveCheckSessionsAsync(userId);
            }

            await _unitOfWork.CompleteAsync();

            _logger.LogInformation("User {UserId} active status set to {IsActive}", userId, user.IsActive);
            return ApiResponse<bool>.SuccessResponse(true);
        }

        //// دالة مساعدة لقطع الـ SignalR
        //private async Task DisconnectUserLiveCheckSessionsAsync(Guid userId)
        //{
        //    // بنجيب الاتصالات النشطة للمستخدم من الـ LiveCheckConnectionManager
        //    var activeConnections = _connections.GetConnectionsByUserId(userId);

        //    foreach (var connectionId in activeConnections)
        //    {
        //        // نبعت إيفنت للفرونت إند يعرفه إن حسابه اتقفل
        //        await _hubContext.Clients.Client(connectionId).SendAsync("AccountDeactivated", new { message = "تم تعطيل حسابك بواسطة الأدمن." });

        //        // نلغي الـ Session ونقفل الاتصال
        //        var state = _connections.Get(connectionId);
        //        if (state is not null)
        //        {
        //            state.ListenCts.Cancel();
        //            await state.AiSession.CloseAsync(CancellationToken.None);
        //            _connections.Remove(connectionId);
        //        }
        //    }
        //}
        public async Task<ApiResponse<UserResponseDto>> AssignUserToGroupAsync(Guid userId, AssignUserToGroupDto dto, CancellationToken ct = default)
        {
           
            var user = await _userService.GetByIdAsync(userId.ToString());
            if (user is null || user.Role != UserRole.User)
            {
                _logger.LogWarning("AssignUserToGroup failed: User {UserId} not found", userId);
                return ApiResponse<UserResponseDto>.Fail("User not found.", null, 404);
            }

            var groupExists = await _context.Groups.AsNoTracking()
                .AnyAsync(g => g.Id == dto.GroupId && g.IsActive, ct);

            if (!groupExists)
            {
                _logger.LogWarning("AssignUserToGroup rejected: GroupId {GroupId} not found/inactive", dto.GroupId);
                return ApiResponse<UserResponseDto>.Fail("Group not found or inactive.", null, 400);
            }

            var previousGroupId = user.GroupId;
            user.GroupId = dto.GroupId;
            await _unitOfWork.CompleteAsync();

            // أذونات الفرز كانت على ملفات الجروب القديم
            if (previousGroupId != dto.GroupId)
                await _context.UserDataFilePermissions.Where(p => p.UserId == userId).ExecuteDeleteAsync(ct);

            _logger.LogInformation("User {UserId} moved from Group {OldGroupId} to Group {NewGroupId}", userId, previousGroupId, dto.GroupId);

            return await GetUserByIdAsync(userId, ct);
        }
        public async Task<ApiResponse<UserResponseDto>> RemoveUserFromGroupAsync(Guid userId, CancellationToken ct = default)
        {
            var user = await _userService.GetByIdAsync(userId.ToString());
            if (user is null || user.Role != UserRole.User)
            {
                _logger.LogWarning("RemoveUserFromGroup failed: User {UserId} not found", userId);
                return ApiResponse<UserResponseDto>.Fail("User not found.", null, 404);
            }

            var previousGroupId = user.GroupId;

            // أدمن الجروب اللي هتنتقل له الملفات
            Guid? adminId = null;
            if (previousGroupId.HasValue)
            {
                adminId = await _context.Groups.AsNoTracking()
                    .Where(g => g.Id == previousGroupId.Value)
                    .Select(g => g.AdminId)
                    .FirstOrDefaultAsync(ct);

                if (adminId is null)
                    return ApiResponse<UserResponseDto>.Fail(
                        "الجروب ده مالوش أدمن، عيّن أدمن للجروب الأول عشان تنتقل ليه الملفات.", null, 409);
            }

            var transferredData = 0;
            var transferredChecks = 0;

            // الإخراج من الجروب ونقل الملكية في transaction واحدة: يا الاتنين يحصلوا يا ولا واحد
            await using (var tx = await _context.Database.BeginTransactionAsync(ct))
            {
                user.GroupId = null;
                await _unitOfWork.CompleteAsync();

                // أذونات الفرز كانت على ملفات الجروب ده
                await _context.UserDataFilePermissions.Where(p => p.UserId == userId).ExecuteDeleteAsync(ct);

                if (adminId.HasValue)
                {
                    var groupId = previousGroupId!.Value;

                    // ملفات الجروب بس (الـ GroupId ثابت فالـ unique indexes بتاعة التشيك مش بتتأثر)
                    transferredData = await _context.DataFiles
                        .Where(f => f.OwnerId == userId && f.GroupId == groupId)
                        .ExecuteUpdateAsync(s => s.SetProperty(f => f.OwnerId, adminId.Value), ct);

                    transferredChecks = await _context.CheckFiles
                        .Where(f => f.UploadedBy == userId && f.GroupId == groupId)
                        .ExecuteUpdateAsync(s => s.SetProperty(f => f.UploadedBy, adminId.Value), ct);

                    // خرائط الجروب (مفيش FK عليها)
                    await _context.Set<MapResult>()
                        .Where(m => m.UserId == userId && m.GroupId == groupId)
                        .ExecuteUpdateAsync(s => s.SetProperty(m => m.UserId, adminId.Value), ct);

                    await _context.Set<MapUploadedFile>()
                        .Where(m => m.UploadedBy == userId && m.GroupId == groupId)
                        .ExecuteUpdateAsync(s => s.SetProperty(m => m.UploadedBy, adminId.Value), ct);
                }

                await tx.CommitAsync(ct);
            }

            _logger.LogInformation(
                "User {UserId} removed from Group {GroupId}; transferred {Data} data file(s) and {Checks} check file(s) to admin {AdminId}",
                userId, previousGroupId, transferredData, transferredChecks, adminId);

            return await GetUserByIdAsync(userId, ct);
        }

        public async Task<ApiResponse<AdminResponseDto>> PromoteSoloUserToAdminAsync(
            Guid userId, CancellationToken ct = default)
        {
            var user = await _context.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
            if (user is null)
                return ApiResponse<AdminResponseDto>.Fail("المستخدم غير موجود.", null, 404);

            if (user.Role != UserRole.User)
                return ApiResponse<AdminResponseDto>.Fail("المستخدم ده مش يوزر عادي أصلاً.", null, 400);

            if (user.GroupId.HasValue)
                return ApiResponse<AdminResponseDto>.Fail(
                    "المستخدم ده عضو في جروب حالياً. شيله من الجروب الأول أو عيّنه أدمن لنفس الجروب.", null, 400);

            await using (var tx = await _context.Database.BeginTransactionAsync(ct))
            {
                user.Role = UserRole.Admin;
                await SyncIdentityRoleAsync(userId, UserRole.Admin, ct);
                await _context.SaveChangesAsync(ct);

                // الأدمن مش بيستخدم جداول صلاحيات اليوزر العادي
                await _context.UserDataFilePermissions
                    .Where(p => p.UserId == userId)
                    .ExecuteDeleteAsync(ct);

                await _context.UserPermissions
                    .Where(p => p.UserId == userId)
                    .ExecuteDeleteAsync(ct);

                // إلغاء الـ refresh tokens عشان ياخد JWT جديد فيه Role = Admin
                await _context.RefreshTokens
                    .Where(t => t.UserId == userId && !t.IsRevoked)
                    .ExecuteUpdateAsync(s => s.SetProperty(t => t.IsRevoked, true), ct);

                await tx.CommitAsync(ct);
            }

            _cache.Remove($"user-active:{userId}");
            _logger.LogInformation("Solo User {UserId} promoted to Admin by SuperAdmin", userId);

            return await GetAdminByIdAsync(userId, ct);
        }

        public async Task<ApiResponse<UserResponseDto>> DemoteAdminToUserAsync(
            Guid adminId, UpdateUserPermissionDto? permissions = null, CancellationToken ct = default)
        {
            var user = await _context.Users.FirstOrDefaultAsync(u => u.Id == adminId, ct);
            if (user is null)
                return ApiResponse<UserResponseDto>.Fail("المستخدم غير موجود.", null, 404);

            if (user.Role != UserRole.Admin)
                return ApiResponse<UserResponseDto>.Fail("المستخدم ده مش أدمن أصلاً.", null, 400);

            // نفحص أي جروب مربوط بيه (نشط أو غير نشط) عشان ما نسيبش جروب بيديره يوزر عادي
            var administersGroup = await _context.Groups.AsNoTracking()
                .AnyAsync(g => g.AdminId == adminId, ct);

            if (administersGroup)
                return ApiResponse<UserResponseDto>.Fail(
                    "الأدمن ده بيدير جروب حالياً. غيّر أدمن الجروب أو احذف الجروب الأول.", null, 409);

            await using (var tx = await _context.Database.BeginTransactionAsync(ct))
            {
                user.Role = UserRole.User;
                user.GroupId = null;
                await SyncIdentityRoleAsync(adminId, UserRole.User, ct);

                // الأدمن ما كانش له صف في user_permissions، فنضمن وجود صف له بعد ما يرجع User
                var existingPerm = await _context.UserPermissions
                    .FirstOrDefaultAsync(p => p.UserId == adminId, ct);

                if (existingPerm is null)
                {
                    _context.UserPermissions.Add(new UserPermission
                    {
                        UserId = adminId,
                        CanManageCheckFiles = permissions?.CanManageCheckFiles ?? false,
                        CanUploadDataFiles = permissions?.CanUploadDataFiles ?? false,
                        CanSort = permissions?.CanSort ?? false
                    });
                }
                else if (permissions is not null)
                {
                    existingPerm.CanManageCheckFiles = permissions.CanManageCheckFiles;
                    existingPerm.CanUploadDataFiles = permissions.CanUploadDataFiles;
                    existingPerm.CanSort = permissions.CanSort;
                }

                await _context.SaveChangesAsync(ct);

                // إلغاء الـ refresh tokens عشان يجدد الدخول وياخد JWT جديد بـ Role = User
                await _context.RefreshTokens
                    .Where(t => t.UserId == adminId && !t.IsRevoked)
                    .ExecuteUpdateAsync(s => s.SetProperty(t => t.IsRevoked, true), ct);

                await tx.CommitAsync(ct);
            }

            // مسح الكاش عشان OnTokenValidated يرفض التوكن القديم فوراً بـ 401
            _cache.Remove($"user-active:{adminId}");
            _logger.LogInformation("Admin {AdminId} demoted to solo User by SuperAdmin", adminId);

            return await GetUserByIdAsync(adminId, ct);
        }

        public async Task<ApiResponse<SuperAdminScopeFilesDto>> GetGroupFilesAsync(
            Guid groupId, CancellationToken ct = default)
        {
            var group = await _context.Groups.AsNoTracking()
                .Where(g => g.Id == groupId)
                .Select(g => new { g.Id, g.Name, g.MaxDataFileRows })
                .FirstOrDefaultAsync(ct);

            if (group is null)
                return ApiResponse<SuperAdminScopeFilesDto>.Fail("الجروب غير موجود.", null, 404);

            var result = await BuildScopeFilesAsync(group.Id, null, group.Name, group.MaxDataFileRows, ct);
            return ApiResponse<SuperAdminScopeFilesDto>.SuccessResponse(result);
        }

        public async Task<ApiResponse<SuperAdminScopeFilesDto>> GetSoloUserFilesAsync(
            Guid userId, CancellationToken ct = default)
        {
            var user = await _context.Users.AsNoTracking()
                .Where(u => u.Id == userId && u.Role != UserRole.SuperAdmin)
                .Select(u => new
                {
                    u.Id,
                    u.FullName,
                    u.GroupId,
                    u.MaxDataFileRows,
                    AdminsGroup = _context.Groups.Any(g => g.AdminId == u.Id && g.IsActive)
                })
                .FirstOrDefaultAsync(ct);

            if (user is null)
                return ApiResponse<SuperAdminScopeFilesDto>.Fail("المستخدم غير موجود.", null, 404);

            // نفس قاعدة SetUserDataRowLimitAsync: اللي تابع لجروب ملفاته على الجروب نفسه
            if (user.GroupId.HasValue || user.AdminsGroup)
                return ApiResponse<SuperAdminScopeFilesDto>.Fail(
                    "المستخدم ده تابع لجروب، اعرض ملفات الجروب نفسه.", null, 400);

            var result = await BuildScopeFilesAsync(null, user.Id, user.FullName, user.MaxDataFileRows, ct);
            return ApiResponse<SuperAdminScopeFilesDto>.SuccessResponse(result);
        }

        private async Task<SuperAdminScopeFilesDto> BuildScopeFilesAsync(
            Guid? groupId, Guid? soloUserId, string displayName, long? maxRows, CancellationToken ct)
        {
            var dataQuery = _context.DataFiles.AsNoTracking();
            dataQuery = groupId.HasValue
                ? dataQuery.Where(f => f.GroupId == groupId.Value)
                : dataQuery.Where(f => f.GroupId == null && f.OwnerId == soloUserId!.Value);

            var dataItems = await dataQuery
                .OrderBy(f => f.SortOrder)
                .Select(f => new DataFileSummaryDto(
                    f.Id, f.FileName, f.RowCount, f.IsActiveForFiltering, f.SortOrder,
                    f.PasswordHash != null, f.Owner.FullName, f.ImportStatus.ToString(), f.CreatedAt))
                .ToListAsync(ct);

            var totalRows = dataItems.Sum(f => (long)f.RowCount);
            var remainingRows = maxRows.HasValue ? Math.Max(0, maxRows.Value - totalRows) : (long?)null;

            var header = new DataFilesHeaderDto(
                dataItems.Count, totalRows, totalRows, displayName, maxRows, remainingRows);

            var checkQuery = _context.CheckFiles.AsNoTracking();
            checkQuery = groupId.HasValue
                ? checkQuery.Where(f => f.GroupId == groupId.Value)
                : checkQuery.Where(f => f.GroupId == null && f.UploadedBy == soloUserId!.Value);

            var checkItems = await checkQuery
                .OrderByDescending(f => f.CreatedAt)
                .Select(f => new CheckFileSummaryDto(
                    f.Id, f.FileName, f.TotalPlates, f.IsActive, f.Uploader.FullName, f.CreatedAt))
                .ToListAsync(ct);

            return new SuperAdminScopeFilesDto(
                new DataFilesListResponseDto(header, dataItems),
                checkItems);
        }

        private async Task SyncIdentityRoleAsync(Guid userId, UserRole newRole, CancellationToken ct)
        {
            var normalizedRoleName = newRole.ToString().ToUpperInvariant();
            var targetRoleId = await _context.Roles
                .AsNoTracking()
                .Where(r => r.NormalizedName == normalizedRoleName)
                .Select(r => (Guid?)r.Id)
                .FirstOrDefaultAsync(ct);

            if (!targetRoleId.HasValue) return;

            await _context.UserRoles
                .Where(ur => ur.UserId == userId)
                .ExecuteDeleteAsync(ct);

            _context.UserRoles.Add(new IdentityUserRole<Guid>
            {
                UserId = userId,
                RoleId = targetRoleId.Value
            });
        }
        //public async Task<ApiResponse<UserResponseDto>> RemoveUserFromGroupAsync(Guid userId, CancellationToken ct = default)
        //{

        //    var user = await _userService.GetByIdAsync(userId.ToString());
        //    if (user is null || user.Role != UserRole.User)
        //    {
        //        _logger.LogWarning("RemoveUserFromGroup failed: User {UserId} not found", userId);
        //        return ApiResponse<UserResponseDto>.Fail("User not found.", null, 404);
        //    }

        //    var previousGroupId = user.GroupId;
        //    user.GroupId = null;
        //    await _unitOfWork.CompleteAsync();

        //    // أذونات الفرز كانت على ملفات الجروب ده
        //    await _context.UserDataFilePermissions.Where(p => p.UserId == userId).ExecuteDeleteAsync(ct);

        //    _logger.LogInformation("User {UserId} removed from Group {GroupId}", userId, previousGroupId);

        //    return await GetUserByIdAsync(userId, ct);
        //}
    }
}
