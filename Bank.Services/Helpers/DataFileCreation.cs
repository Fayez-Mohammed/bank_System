using Bank.DAL.Context;
using Bank.DAL.Models.SystemModels;
using Bank.Shared.Enums;
using Microsoft.EntityFrameworkCore;

namespace Bank.Services.Helpers;

internal static class DataFileCreation
{
    // Only seed grants on insert. Re-running this on import or append would undo revocations.
    public static async Task SaveNewDataFileAsync(this AppDbContext db, DataFile file, CancellationToken ct)
    {
        db.DataFiles.Add(file);
        if (file.GroupId is not Guid groupId)
        {
            await db.SaveChangesAsync(ct);
            return;
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.SaveChangesAsync(ct);

        // The group admin is the grantor even when a member owns the file.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO user_data_file_permissions (user_id, data_file_id, granted_by_admin_id)
            SELECT u.id, {file.Id}, g.admin_id
            FROM users u
            JOIN groups g ON g.id = u.group_id
            JOIN user_permissions p ON p.user_id = u.id
            WHERE u.group_id = {groupId} AND u.role = {nameof(UserRole.User)} AND p.can_sort
            ON CONFLICT (user_id, data_file_id) DO NOTHING
            """, ct);

        await transaction.CommitAsync(ct);
    }
}
