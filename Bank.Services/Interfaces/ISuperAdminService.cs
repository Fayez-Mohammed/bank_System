using Bank.Shared.DTOs;
using Bank.Shared.DTOs.AdminDTOs;
using Bank.Shared.DTOs.SubscriptionDTOs;
using Bank.Shared.DTOs.SuperAdminDTOs;

public interface ISuperAdminService
{
    // ----- Admins -----
    Task<ApiResponse<AdminResponseDto>> CreateAdminAsync(CreateAdminDto dto, CancellationToken ct = default);
    Task<ApiResponse<PagedResult<AdminResponseDto>>> GetAdminsAsync(PaginationParams pagination, CancellationToken ct = default);
    Task<ApiResponse<AdminResponseDto>> GetAdminByIdAsync(Guid adminId, CancellationToken ct = default);
    Task<ApiResponse<AdminResponseDto>> UpdateAdminAsync(Guid adminId, UpdateAdminDto dto, CancellationToken ct = default);
    Task<ApiResponse<bool>> SetAdminToggleActiveStatusAsync(Guid adminId, CancellationToken ct = default);
    Task<ApiResponse<UserResponseDto>> DemoteAdminToUserAsync(Guid adminId, UpdateUserPermissionDto? permissions = null, CancellationToken ct = default);

    // ----- Groups -----
    Task<ApiResponse<GroupResponseDto>> CreateGroupAsync(CreateGroupDto dto, CancellationToken ct = default);
    Task<ApiResponse<PagedResult<GroupResponseDto>>> GetGroupsAsync(PaginationParams pagination, CancellationToken ct = default);
    Task<ApiResponse<GroupResponseDto>> GetGroupByIdAsync(Guid groupId, CancellationToken ct = default);
    Task<ApiResponse<GroupResponseDto>> UpdateGroupAsync(Guid groupId, UpdateGroupDto dto, CancellationToken ct = default);
    Task<ApiResponse<bool>> SetGroupToggleActiveStatusAsync(Guid groupId, CancellationToken ct = default);
    Task<ApiResponse<GroupResponseDto>> AssignAdminToGroupAsync(Guid groupId, AssignAdminToGroupDto dto, CancellationToken ct = default);
    Task<ApiResponse<ChangeGroupAdminResultDto>> ChangeGroupAdminFromMemberAsync(Guid groupId, ChangeGroupAdminFromMemberDto dto, CancellationToken ct = default);
    Task<ApiResponse<SuperAdminScopeFilesDto>> GetGroupFilesAsync(Guid groupId, CancellationToken ct = default);
    Task<ApiResponse<long?>> SetGroupDataRowLimitAsync(Guid groupId, SetDataRowLimitDto dto, CancellationToken ct = default);

    // ----- Users -----
    Task<ApiResponse<UserResponseDto>> CreateUserAsync(CreateUserDto dto, CancellationToken ct = default);
    Task<ApiResponse<PagedResult<UserResponseDto>>> GetUsersAsync(PaginationParams pagination, Guid? groupId, CancellationToken ct = default);
    Task<ApiResponse<UserResponseDto>> GetUserByIdAsync(Guid userId, CancellationToken ct = default);
    Task<ApiResponse<UserResponseDto>> UpdateUserAsync(Guid userId, UpdateUserDto dto, CancellationToken ct = default);
    Task<ApiResponse<bool>> SetUserToggleActiveStatusAsync(Guid userId, CancellationToken ct = default);
    Task<ApiResponse<UserResponseDto>> AssignUserToGroupAsync(Guid userId, AssignUserToGroupDto dto, CancellationToken ct = default);
    Task<ApiResponse<UserResponseDto>> RemoveUserFromGroupAsync(Guid userId, CancellationToken ct = default);
    Task<ApiResponse<SuperAdminScopeFilesDto>> GetSoloUserFilesAsync(Guid userId, CancellationToken ct = default);
    Task<ApiResponse<AdminResponseDto>> PromoteSoloUserToAdminAsync(Guid userId, CancellationToken ct = default);
    Task<ApiResponse<DateTime?>> SetUserSubscriptionAsync(Guid userId, SetUserSubscriptionDto dto, CancellationToken ct = default);
    Task<ApiResponse<UpdateUserFeaturesDto>> UpdateUserFeaturesAsync(Guid userId, UpdateUserFeaturesDto dto, CancellationToken ct = default);
    Task<ApiResponse<long?>> SetUserDataRowLimitAsync(Guid userId, SetDataRowLimitDto dto, CancellationToken ct = default);
    Task<ApiResponse<DeleteUserResultDto>> DeleteUserAsync(Guid userId, CancellationToken ct = default);
    Task<ApiResponse<bool>> DeleteGroupAsync(Guid groupId, CancellationToken ct = default);

}