using Bank.DAL.Context;
using Bank.DAL.Models.SystemModels;
using Bank.Services.Interfaces;
using Bank.Shared.Enums;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Bank.Services.HangFireJobs;

public class CertificateNotificationJob
{
    private readonly AppDbContext _db;
    private readonly IUserNotifier _notifier;
    private readonly ILogger<CertificateNotificationJob> _logger;

    public CertificateNotificationJob(AppDbContext db, IUserNotifier notifier, ILogger<CertificateNotificationJob> logger)
    {
        _db = db;
        _notifier = notifier;
        _logger = logger;
    }

    [AutomaticRetry(Attempts = 0)]
    public async Task SendBatchSummariesAsync(CancellationToken ct)
    {
        await FinalizeReadyBatchesAsync(ct);

        // Claim one recipient at a time so a restart leaves the rest of the batch queued.
        for (var i = 0; i < 100; i++)
        {
            ct.ThrowIfCancellationRequested();
            var delivery = await ClaimDeliveryAsync(ct);
            if (delivery is null) break;

            try
            {
                // Recheck access after a possible delay in the outbox. Once claimed, finish
                // this attempt even if Hangfire requests shutdown. FCM has no idempotency key.
                var eligible = await _db.Users.AnyAsync(u => u.Id == delivery.UserId &&
                    u.IsActive && u.Role == UserRole.SuperAdmin && u.FcmToken != null && u.FcmToken.Trim() != "");
                if (!eligible) continue;

                var title = $"اكتمل استخراج شهادات الدفعة رقم {delivery.BatchNo}";
                var body = $"تم استخراج {delivery.Extracted} بنجاح، وفشل استخراج {delivery.Failed}، " +
                           $"وتحتاج {delivery.NeedsReview} إلى مراجعة.";
                await _notifier.SendAsync(delivery.UserId, title, body, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not confirm certificate summary delivery for batch {BatchNo}", delivery.BatchNo);
            }
        }
    }

    // A single snapshot covers completion, counts and recipients. Pending includes future retries.
    // Finalize clean batches too, so later manual edits or retries cannot reopen them.
    private Task FinalizeReadyBatchesAsync(CancellationToken ct) =>
        _db.Database.ExecuteSqlRawAsync("""
            WITH ready AS (
                SELECT b.batch_no
                FROM certificate_batch_notifications b
                WHERE b.finalized_at IS NULL
                  AND NOT EXISTS (
                      SELECT 1 FROM certificates c
                      WHERE c.batch_no = b.batch_no AND c.status IN ('Pending', 'Processing'))
                ORDER BY b.batch_no
                LIMIT 100
                FOR UPDATE SKIP LOCKED
            ), finalized AS (
                UPDATE certificate_batch_notifications b SET finalized_at = now()
                FROM ready r WHERE b.batch_no = r.batch_no
                RETURNING b.batch_no
            ), summaries AS MATERIALIZED (
                SELECT b.batch_no, counts.*
                FROM finalized b
                CROSS JOIN LATERAL (
                    SELECT count(*) FILTER (WHERE status = 'Extracted') AS extracted,
                           count(*) FILTER (WHERE status = 'Failed') AS failed,
                           count(*) FILTER (WHERE status = 'NeedsReview') AS needs_review
                    FROM certificates WHERE batch_no = b.batch_no
                ) counts
            )
            INSERT INTO certificate_batch_deliveries (batch_no, user_id, extracted, failed, needs_review)
            SELECT s.batch_no, u.id, s.extracted, s.failed, s.needs_review
            FROM summaries s CROSS JOIN users u
            WHERE (s.failed > 0 OR s.needs_review > 0)
              AND u.role = 'SuperAdmin' AND u.is_active AND btrim(u.fcm_token) <> ''
            """, ct);

    private async Task<CertificateBatchDelivery?> ClaimDeliveryAsync(CancellationToken ct)
    {
        // DELETE ... RETURNING commits before the external send. Never replay an uncertain push.
        var claimed = await _db.CertificateBatchDeliveries.FromSqlRaw("""
            DELETE FROM certificate_batch_deliveries
            WHERE (batch_no, user_id) = (
                SELECT batch_no, user_id FROM certificate_batch_deliveries
                ORDER BY batch_no, user_id LIMIT 1 FOR UPDATE SKIP LOCKED)
            RETURNING *
            """).AsNoTracking().ToListAsync(ct);
        return claimed.SingleOrDefault();
    }

    // محاولة تانية بس: الإرسال مش idempotent، والتكرار معناه إشعار مزدوج
    [AutomaticRetry(Attempts = 1)]
    public async Task SendNewCertificatesNotificationAsync(int newCertificatesCount, int? batchNo, CancellationToken ct)
    {
        if (newCertificatesCount <= 0) return;

        // اللي عنده token بس: بيوفّر query لكل يوزر ومابيملاش اللوج
        var userIds = await _db.Users
            .Where(u => u.IsActive && u.Role != UserRole.SuperAdmin && u.FcmToken != null)
            .Select(u => u.Id)
            .ToListAsync(ct);

        if (userIds.Count == 0) return;

        var title = "شهادات جديدة";
        var message = FormatMessage(newCertificatesCount, batchNo);

        _logger.LogInformation(
            "Sending new certificate notification (batch {Batch}, {Count} certs) to {UserCount} users",
            batchNo, newCertificatesCount, userIds.Count);

        // بالتتابع: الـ notifier بيستخدم DbContext واحد مش thread-safe، فماتعملش Parallel هنا
        foreach (var userId in userIds)
        {
            try
            {
                await _notifier.SendAsync(userId, title, message, ct);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to send new certificate notification to user {UserId}", userId);
            }
        }
    }

    private static string FormatMessage(int count, int? batchNo)
    {
        var countPhrase = count switch
        {
            1 => "شهادة واحدة",
            2 => "شهادتان",
            >= 3 and <= 10 => $"{count} شهادات",
            _ => $"{count} شهادة"
        };

        return batchNo.HasValue
            ? $"نزلت دفعة جديدة (رقم {batchNo}) فيها {countPhrase}."
            : $"نزلت دفعة جديدة فيها {countPhrase}.";
    }
}
