using Bank.DAL.Context;
using Bank.DAL.Models.SystemModels;
using Bank.Services.Implementations.CertificateServices;
using Bank.Services.Interfaces;
using Bank.Shared.Enums;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Bank.Services.HangFireJobs;

public class CertificateNotificationJob
{
    private readonly AppDbContext _db;
    private readonly CertificateIndexStore _store;
    private readonly IUserNotifier _notifier;
    private readonly ILogger<CertificateNotificationJob> _logger;

    public CertificateNotificationJob(AppDbContext db, CertificateIndexStore store, IUserNotifier notifier, ILogger<CertificateNotificationJob> logger)
    {
        _db = db;
        _store = store;
        _notifier = notifier;
        _logger = logger;
    }

    [AutomaticRetry(Attempts = 0)]
    public async Task SendBatchSummariesAsync(CancellationToken ct)
    {
        await _store.RegisterDiscoveredBatchesAsync(ct);
        await FinalizeReadyBatchesAsync(ct);

        // Advance past failed recipients so they retry on a later poll, not in a tight loop.
        var lastBatch = 0;
        var lastUser = Guid.Empty;
        for (var i = 0; i < 100; i++)
        {
            ct.ThrowIfCancellationRequested();
            await using var transaction = await _db.Database.BeginTransactionAsync(ct);
            var delivery = await ClaimDeliveryAsync(lastBatch, lastUser, ct);
            if (delivery is null) break;
            lastBatch = delivery.BatchNo;
            lastUser = delivery.UserId;

            var eligible = await _db.Users.AnyAsync(u => u.Id == delivery.UserId &&
                u.IsActive && u.Role == UserRole.SuperAdmin && u.FcmToken != null && u.FcmToken.Trim() != "", ct);
            if (eligible)
            {
                var title = $"اكتمل استخراج شهادات الدفعة رقم {delivery.BatchNo}";
                var body = $"تم استخراج {delivery.Extracted} بنجاح، وفشل استخراج {delivery.Failed}، " +
                           $"وتحتاج {delivery.NeedsReview} إلى مراجعة.";
                try
                {
                    await _notifier.SendAsync(delivery.UserId, title, body, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Will retry certificate summary delivery for batch {BatchNo}", delivery.BatchNo);
                    continue; // Disposing the transaction restores this recipient's delivery.
                }
            }

            // Finish the acknowledgement even during shutdown. FCM acceptance and commit
            // cannot be atomic, so a crash between them can still result in a repeat push.
            await transaction.CommitAsync(CancellationToken.None);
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

    private async Task<CertificateBatchDelivery?> ClaimDeliveryAsync(int lastBatch, Guid lastUser, CancellationToken ct)
    {
        var claimed = await _db.CertificateBatchDeliveries.FromSqlInterpolated($"""
            DELETE FROM certificate_batch_deliveries
            WHERE (batch_no, user_id) = (
                SELECT batch_no, user_id FROM certificate_batch_deliveries
                WHERE (batch_no, user_id) > ({lastBatch}, {lastUser})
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
        return $"نزلت دفعة جديدة فيها {countPhrase}.";
        //return batchNo.HasValue
        //    ? $"نزلت دفعة جديدة (رقم {batchNo}) فيها {countPhrase}."
        //    : $"نزلت دفعة جديدة فيها {countPhrase}.";
    }
}
