using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Board and project deletion remove sessions with bulk SQL, outside the ingest path.
/// The affected gates are held across that transaction. A commit that lands reseeds
/// (a deleted session becomes Missing). A commit that does not land leaves the cache
/// alone. When rollback itself fails, the outcome is unknown and the cache reloads.
/// </summary>
internal static class SessionStateDeletion
{
    public static async Task RunAsync(
        ISessionStateDeletionStore store,
        IUnitOfWork work,
        SessionStateStore? states,
        IReadOnlyList<Guid> boardIds,
        Func<CancellationToken, Task> deleteWithinTransaction,
        Action onCommitted,
        CancellationToken ct)
    {
        if (work.InTransaction || System.Transactions.Transaction.Current is not null)
            throw new InvalidOperationException("Cascade deletion must own its commit boundary.");

        await using var transaction = await work.BeginAsync(ct, joinExisting: false);
        var mutation = await FenceAsync(store, states, boardIds, ct);
        try
        {
            try
            {
                await deleteWithinTransaction(ct);
                await transaction.CommitAsync(ct);
            }
            catch
            {
                if (!await RolledBackAsync(transaction))
                    await mutation.ReconcileAsync();
                throw;
            }

            // The delete is durable even if reloading the affected sessions fails.
            onCommitted();
            await mutation.PublishCommittedAsync(CancellationToken.None);
        }
        finally
        {
            await mutation.DisposeAsync();
        }
    }

    private static async Task<SessionStateStore.SessionStateMutation> FenceAsync(
        ISessionStateDeletionStore store, SessionStateStore? states, IReadOnlyList<Guid> boardIds, CancellationToken ct)
    {
        if (states is null)
            return SessionStateStore.InactiveMutation();

        for (var attempt = 0; attempt < 8; attempt++)
        {
            var ids = await store.SessionIdsAsync(boardIds, ct);
            var mutation = await states.BeginMutationAsync(ids, ct);
            var again = await store.SessionIdsAsync(boardIds, ct);
            if (Same(ids, again))
                return mutation;
            await mutation.DisposeAsync();
        }

        throw new InvalidOperationException("Session membership did not settle during cascade deletion.");
    }

    private static bool Same(Guid[] left, Guid[] right) =>
        left.Length == right.Length && new HashSet<Guid>(left).SetEquals(right);

    private static async Task<bool> RolledBackAsync(ITransactionScope transaction)
    {
        try
        {
            await transaction.RollbackAsync(CancellationToken.None);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
