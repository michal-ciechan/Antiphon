using Antiphon.Server.Application.Dtos;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Logging;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;

namespace Antiphon.Server.Composition;

internal sealed class RemoteWorkspacePreparationPersistence(AppDbContext db, RemoteWorkspaceService remote, RemoteWorkspaceReadiness readiness)
    : EfRemoteWorkspacePreparationStore(db), IRemoteWorkspacePreparationStore
{
    public Task<MirrorBindingExpectation?> BeginMirrorPreparationAsync(AgentTask task, string sha, string repository, CancellationToken ct) =>
        remote.BeginMirrorPreparationAsync(new RemoteWorkspaceStore(Context), new EfUnitOfWork(Context), task, sha, repository, ct);

    public Task<WorkspaceSlotDecision> ResolveSlotDecisionAsync(AgentTask task, MirrorBindingExpectation? expectation, DateTime at, CancellationToken ct) =>
        remote.ResolveSlotDecisionAsync(new RemoteWorkspaceStore(Context), new EfUnitOfWork(Context), task, expectation, at, ct);

    public Task<bool> CaptureMirrorBindingAsync(CompletedCardWorkspaceBinding binding, CancellationToken ct, string? slotId, int? slotGeneration) =>
        RemoteWorkspaceService.CaptureMirrorBindingAsync(new RemoteWorkspaceStore(Context), new EfUnitOfWork(Context),
            new RemoteWorkspaceReadiness(new RemoteWorkspaceReadinessStore(Context), new EfUnitOfWork(Context)), binding, ct, slotId, slotGeneration);

    public Task<bool> RecordPathAsync(Guid taskId, int attempt, string? runnerId, string? path, CancellationToken ct,
        string? slotId, int? slotGeneration, Guid? preparationId) =>
        readiness.RecordPathAsync(taskId, attempt, runnerId, path, ct, slotId, slotGeneration, preparationId);

    public Task PublishReadyAsync(Guid taskId, int attempt, string? runnerId, IEventBus events, ILogger logger, CancellationToken ct) =>
        readiness.PublishAsync(taskId, attempt, runnerId, events, logger, ct);

    public void RecordSlotDecisionCleared(Guid taskId, MirrorBindingExpectation expectation, WorkspaceSlotDecision decision, string refusal, DateTime now) =>
        RemoteWorkspaceService.RecordSlotDecisionCleared(new RemoteWorkspaceStore(Context), taskId, expectation, decision, refusal, now);
}
