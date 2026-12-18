using System.ComponentModel.DataAnnotations;

namespace Bank.Shared.DTOs.SubscriptionDTOs;

public class BroadcastNotificationDto
{
    [MaxLength(200, ErrorMessage = "عنوان الإشعار يجب ألا يتجاوز 200 حرف.")]
    public string? Title
    {
        get;
        init => field = string.IsNullOrWhiteSpace(value) ? null : value;
    }

    [Required(ErrorMessage = "نص الإشعار مطلوب.")]
    [MaxLength(1000, ErrorMessage = "نص الإشعار يجب ألا يتجاوز 1000 حرف.")]
    public string Message { get; init; } = null!;
}
