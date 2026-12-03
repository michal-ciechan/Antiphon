using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

public interface IRefOnlyPreparationStore
{
    Task<bool> IsCurrentQueuedAttemptAsync(AgentTask task, CancellationToken ct);

    Task<int> AdvanceBindingAsync(Guid? bindingId, Guid taskId, long? revision,
        TaskRefWorkspacePreparationState? current, TaskRefWorkspacePreparationState next, CancellationToken ct);

    void StageProgressBaseline(AgentTask task, string baselineJson);
}
