using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Composition;

internal sealed class TaskParkPublicationPersistence(AppDbContext db, TimeProvider clock, IOptions<BlockedTaskParkingOptions> options)
    : TaskParkPublicationStore(db), ITaskParkPublicationStore
{
    private BlockedTaskParkingService Parks => new(new BlockedTaskParkingStore(Context), new EfUnitOfWork(Context),
        new EfRowLocks(Context), new TaskWorkspaceContextResolver(new TaskWorkspaceContextStore(Context), new EfUnitOfWork(Context), new EfRowLocks(Context)), clock, options);

    public async Task<bool> HasUnresolvedCommitAsync(Guid taskId, CancellationToken ct) =>
        (await CommitRecoveryObligations.LoadUnresolvedAsync(new CommitRecoveryObligationsStore(Context), taskId, ct)).Count > 0;

    public Task<bool> MatchesWorkspaceAsync(AgentTask task, AgentTaskPark park, CancellationToken ct) =>
        SettlementSyncWorkspaceSnapshot.MatchesParkAsync(new TaskWorkspaceContextResolver(new TaskWorkspaceContextStore(db), new EfUnitOfWork(db), new EfRowLocks(db)), task, park, resumed: false, ct);

    public Task<string?> ReadHandoffDigestAsync(AgentTask task, long? sequence, CancellationToken ct) =>
        new BlockedTaskParkingStore(Context).ReadHandoffDigestAsync(task, sequence, ct);

    public Task StampUnloadedHeldAsync(AgentTaskPark park, CancellationToken ct) =>
        Parks.StampUnloadedHeldAttemptAsync(park.Id, park.Revision, park.NextAttemptAt, ct);

    public Task HoldAsync(AgentTaskPark park, string reason, DateTime? backoff, CancellationToken ct) =>
        park.State == AgentTaskParkState.Held
            ? Parks.StampHeldAttemptAsync(park.Id, park.Revision, backoff, reason, ct)
            : Parks.PersistStateAsync(park.Id, park.Revision, park.State, AgentTaskParkState.Held, reason, ct, backoff);
}
