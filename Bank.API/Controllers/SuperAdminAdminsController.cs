using Bank.Services.Interfaces;
using Bank.Shared.DTOs;
using Bank.Shared.DTOs.AdminDTOs;
using Bank.Shared.DTOs.SubscriptionDTOs;
using Bank.Shared.DTOs.SuperAdminDTOs;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using System.Security.Claims;

namespace Bank.API.Controllers;

[ApiController]
[Route("api/super-admin/admins")]
[Authorize(Roles = "SuperAdmin")]
public class SuperAdminAdminsController : ControllerBase
{
    private readonly ISuperAdminService _superAdminService;
    private readonly ILogger<SuperAdminAdminsController> _logger;
    private readonly IAuthService _authService;


    public SuperAdminAdminsController(ISuperAdminService superAdminService, ILogger<SuperAdminAdminsController> logger, IAuthService authService)
    {
        _superAdminService = superAdminService;
        _logger = logger;
        _authService = authService;
    }
    private Guid CurrentUserId => Guid.Parse(User.FindFirst(ClaimTypes.NameIdentifier)!.Value);
    /// <summary>Sets or extends a user's subscription (months, exact date, or unlimited).</summary>
    [HttpPut("{id:guid}/subscription")]
    [ProducesResponseType(typeof(ApiResponse<DateTime?>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> SetUserSubscription(Guid id, [FromBody] SetUserSubscriptionDto dto, CancellationToken cancellationToken)
    {
        var result = await _superAdminService.SetUserSubscriptionAsync(id, dto, cancellationToken);
        return StatusCode(result.StatusCode, result);
    }

    /// <summary>Enables or disables recording and checking features for an admin.</summary>
    [HttpPatch("{id:guid}/features")]
    [ProducesResponseType(typeof(ApiResponse<UpdateUserFeaturesDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateAdminFeatures(Guid id, [FromBody] UpdateUserFeaturesDto dto, CancellationToken cancellationToken)
    {
        var result = await _superAdminService.UpdateUserFeaturesAsync(id, dto, cancellationToken);
        return StatusCode(result.StatusCode, result);
    }
    [HttpPost("{id:guid}/reset-device")]
    [ProducesResponseType(typeof(ApiResponse<bool>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ResetUserDevice(Guid id, CancellationToken cancellationToken)
    {
        var result = await _authService.ResetUserDeviceAsync(CurrentUserId, id, cancellationToken);
        return StatusCode(result.StatusCode, result);
    }
    /// <summary>
    /// Creates a new admin.
    /// </summary>
    [HttpPost]
    [ProducesResponseType(typeof(ApiResponse<AdminResponseDto>), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> CreateAdmin(
        [FromBody] CreateAdminDto dto, CancellationToken cancellationToken)
    {
        var result = await _superAdminService.CreateAdminAsync(dto, cancellationToken);
        return StatusCode(result.StatusCode, result);
    }

    /// <summary>
    /// Retrieves a paginated list of admins.
    /// </summary>
    [HttpGet]
    [ProducesResponseType(typeof(ApiResponse<PagedResult<AdminResponseDto>>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> GetAdmins(
        [FromQuery] PaginationParams pagination, CancellationToken cancellationToken)
    {
        var result = await _superAdminService.GetAdminsAsync(pagination, cancellationToken);
        return StatusCode(result.StatusCode, result);
    }

    /// <summary>
    /// Retrieves an admin by their unique identifier.
    /// </summary>
    [HttpGet("{id:guid}")]
    [ProducesResponseType(typeof(ApiResponse<AdminResponseDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetAdminById(
        Guid id, CancellationToken cancellationToken)
    {
        var result = await _superAdminService.GetAdminByIdAsync(id, cancellationToken);
        return StatusCode(result.StatusCode, result);
    }

    /// <summary>
    /// Updates an existing admin's details.
    /// </summary>
    [HttpPut("{id:guid}")]
    [ProducesResponseType(typeof(ApiResponse<AdminResponseDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateAdmin(
        Guid id, [FromBody] UpdateAdminDto dto, CancellationToken cancellationToken)
    {
        var result = await _superAdminService.UpdateAdminAsync(id, dto, cancellationToken);
        return StatusCode(result.StatusCode, result);
    }

    /// <summary>
    /// Toggles the active status of an admin account.
    /// </summary>
    [HttpPatch("{id:guid}/toggle-active")]
    [ProducesResponseType(typeof(ApiResponse<bool>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ToggleAdminActiveStatus(Guid id, CancellationToken cancellationToken)
    {
        var result = await _superAdminService.SetAdminToggleActiveStatusAsync(id, cancellationToken);
        return StatusCode(result.StatusCode, result);
    }

    /// <summary>
    /// Demotes an admin who does not administer any group back to a solo User role.
    /// </summary>
    [HttpPost("{id:guid}/demote-to-user")]
    [ProducesResponseType(typeof(ApiResponse<UserResponseDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DemoteAdminToUser(
        Guid id,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] UpdateUserPermissionDto? permissions = null,
        CancellationToken cancellationToken = default)
    {
        var result = await _superAdminService.DemoteAdminToUserAsync(id, permissions, cancellationToken);
        return StatusCode(result.StatusCode, result);
    }
}