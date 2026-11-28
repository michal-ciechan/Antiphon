using Microsoft.EntityFrameworkCore;

namespace Antiphon.Messaging.Service;

public sealed partial class EfInboxReceiptStore
{
    // The lease spans the provider call, while SENDING commits before it. A database transaction
    // spanning both would roll SENDING back on a worker crash and permit a second provider call.
    public async Task<IAsyncDisposable?> TryLockSendAsync(string operationId, CancellationToken ct)
    {
        var scope = scopeFactory.CreateAsyncScope();
        try
        {
            var db = scope.ServiceProvider.GetRequiredService<MessagingDbContext>();
            if (!db.Database.IsNpgsql()) return scope;
            await db.Database.OpenConnectionAsync(ct);
            if (await db.Database.SqlQuery<bool>($"""
                SELECT pg_try_advisory_lock(hashtextextended({operationId}, 2183101394)) AS "Value"
                """).SingleAsync(ct))
                return new OutboundLease(scope, db, operationId);
        }
        catch
        {
            await scope.DisposeAsync();
            throw;
        }
        await scope.DisposeAsync();
        return null;
    }

    private static Task<bool> TryLockOperatorDecisionAsync(MessagingDbContext db, string operationId, CancellationToken ct) =>
        db.Database.IsNpgsql()
            ? db.Database.SqlQuery<bool>($"""
                SELECT pg_try_advisory_xact_lock(hashtextextended({operationId}, 2183101394)) AS "Value"
                """).SingleAsync(ct)
            : Task.FromResult(true);

    private sealed class OutboundLease(AsyncServiceScope scope, MessagingDbContext db, string operationId) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await db.Database.SqlQuery<bool>($"""
                    SELECT pg_advisory_unlock(hashtextextended({operationId}, 2183101394)) AS "Value"
                    """).SingleAsync(CancellationToken.None);
            }
            finally { await scope.DisposeAsync(); }
        }
    }
}
