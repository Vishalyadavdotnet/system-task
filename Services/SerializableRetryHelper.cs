using System.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using SRAAS.Api.Data;

namespace SRAAS.Api.Services;

public static class SerializableRetryHelper
{
    public static async Task<T> ExecuteAsync<T>(
        SraasDbContext db,
        Func<Task<T>> action,
        int maxAttempts = 3,
        CancellationToken ct = default)
    {
        for (var attempt = 1; ; attempt++)
        {
            using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            try
            {
                var result = await action();
                await tx.CommitAsync(ct);
                return result;
            }
            catch (Exception ex) when (attempt < maxAttempts && IsSerializationFailure(ex))
            {
                try { await tx.RollbackAsync(ct); } catch { /* ignore rollback failure */ }
                db.ChangeTracker.Clear();
                await Task.Delay(Random.Shared.Next(30, 110) * attempt, ct);
            }
            catch
            {
                try { await tx.RollbackAsync(ct); } catch { /* ignore rollback failure */ }
                throw;
            }
        }
    }

    public static bool IsSerializationFailure(Exception ex)
    {
        for (Exception? cur = ex; cur != null; cur = cur.InnerException)
        {
            if (cur is PostgresException pg && pg.SqlState == PostgresErrorCodes.SerializationFailure)
                return true;
        }
        return false;
    }
}
