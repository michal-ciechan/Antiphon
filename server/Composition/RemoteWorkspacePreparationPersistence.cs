using Antiphon.Server.Application.Dtos;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Logging;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;

namespace Antiphon.Server.Composition;

internal sealed class RemoteWorkspacePreparationPersistence(AppDbContext db, RemoteWorkspaceService remote)
    : EfRemoteWorkspacePreparationStore(db), IRemoteWorkspacePreparationStore
{
    public Task<MirrorBindingExpectation?> BeginMirrorPreparationAsync(AgentTask task, string sha, string repository, CancellationToken ct) =>
        remote.BeginMirrorPreparationAsync(Context, task, sha, repository, ct);

    public Task<WorkspaceSlotDecision> ResolveSlotDecisionAsync(AgentTask task, MirrorBindingExpectation? expectation, DateTime at, CancellationToken ct) =>
        remote.ResolveSlotDecisionAsync(Context, task, expectation, at, ct);

    public Task<bool> CaptureMirrorBindingAsync(CompletedCardWorkspaceBinding binding, CancellationToken ct, string? slotId, int? slotGeneration) =>
        RemoteWorkspaceService.CaptureMirrorBindingAsync(Context, binding, ct, slotId, slotGeneration);

    public Task<bool> RecordPathAsync(Guid taskId, int attempt, string? runnerId, string? path, CancellationToken ct, string? slotId, int? slotGeneration) =>
        RemoteWorkspaceReadiness.RecordPathAsync(Context, taskId, attempt, runnerId, path, ct, slotId, slotGeneration);

    public Task PublishReadyAsync(Guid taskId, int attempt, string? runnerId, IEventBus events, ILogger logger, CancellationToken ct) =>
        RemoteWorkspaceReadiness.PublishAsync(Context, taskId, attempt, runnerId, events, logger, ct);

    public void RecordSlotDecisionCleared(Guid taskId, MirrorBindingExpectation expectation, WorkspaceSlotDecision decision, string refusal, DateTime now) =>
        RemoteWorkspaceService.RecordSlotDecisionCleared(Context, taskId, expectation, decision, refusal, now);
}
