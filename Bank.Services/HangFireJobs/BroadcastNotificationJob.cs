using Bank.DAL.Context;
using Bank.Services.Interfaces;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Bank.Services.HangFireJobs;

public class BroadcastNotificationJob(
    AppDbContext db, IUserNotifier notifier, ILogger<BroadcastNotificationJob> logger)
{
    // Retrying the whole broadcast could send duplicate notifications.
    [AutomaticRetry(Attempts = 0)]
    public async Task SendAsync(string title, string message, CancellationToken ct)
    {
        var userIds = await db.Users
            .Where(u => !string.IsNullOrWhiteSpace(u.FcmToken))
            .Select(u => u.Id)
            .ToListAsync(ct);

        foreach (var userId in userIds)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await notifier.SendAsync(userId, title, message, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogError(ex, "Failed to send broadcast notification to user {UserId}", userId);
            }
        }
    }
}
