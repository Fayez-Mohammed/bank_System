using Bank.Shared.DTOs.SubscriptionDTOs;
using Bank.Services.HangFireJobs;
using Bank.Shared.DTOs;
using Hangfire;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;

namespace Bank.API.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    [Authorize]
    public class NotificationsController : ControllerBase
    {
        private readonly IDeviceTokenService _service;
        public NotificationsController(IDeviceTokenService service) => _service = service;

        private Guid CurrentUserId => Guid.Parse(User.FindFirst(ClaimTypes.NameIdentifier)!.Value);

        /// <summary>Queues a push notification for all registered users with an FCM token.</summary>
        /// <remarks>
        /// Message is required (up to 1,000 characters). Title is optional (up to 200 characters).
        /// An omitted, null, empty, or whitespace-only title defaults to the application name (Car Find).
        /// </remarks>
        [HttpPost("broadcast")]
        [Authorize(Roles = "SuperAdmin")]
        [ProducesResponseType(typeof(ApiResponse), StatusCodes.Status202Accepted)]
        [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
        [ProducesResponseType(typeof(ApiResponse), StatusCodes.Status503ServiceUnavailable)]
        public IActionResult Broadcast([FromBody] BroadcastNotificationDto dto, [FromServices] IBackgroundJobClient jobs)
        {
            var title = dto.Title?.Trim() ?? "CarFind";
            var message = dto.Message.Trim();
            var jobId = jobs.Enqueue<BroadcastNotificationJob>(job =>
                job.SendAsync(title, message, CancellationToken.None));

            if (string.IsNullOrWhiteSpace(jobId))
                return StatusCode(503, ApiResponse.Fail("تعذر جدولة الإشعار.", statusCode: 503));

            return Accepted(ApiResponse.SuccessResponse("تمت جدولة إرسال الإشعار لجميع المستخدمين.", 202));
        }

        /// <summary>Registers or refreshes the device's FCM token. Call after login and on token refresh.</summary>
        [HttpPost("device-token")]
        public async Task<IActionResult> Register([FromBody] RegisterDeviceTokenDto dto, CancellationToken ct)
        {
            var result = await _service.RegisterAsync(CurrentUserId, dto, ct);
            return StatusCode(result.StatusCode, result);
        }

        /// <summary>Removes the device's FCM token (e.g. when the user turns notifications off).</summary>
        [HttpPost("device-token/remove")]
        public async Task<IActionResult> Remove([FromBody] RemoveDeviceTokenDto dto, CancellationToken ct)
        {
            var result = await _service.RemoveAsync(CurrentUserId, dto.Token, ct);
            return StatusCode(result.StatusCode, result);
        }
    }
}
