using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface IDispatchBaseWarningIntentStore
{
    Task<AgentTaskDispatchWarningIntent?> FindCapturedAsync(Guid dispatchEventId, string warningKey, CancellationToken ct);
    Task<AgentTaskDispatchWarningIntent> ReloadAsync(Guid intentId, CancellationToken ct);
    Task<Guid?> FindDispatchOwnerAsync(Guid dispatchEventId, CancellationToken ct);
    Task<bool> WarningExistsAsync(Guid warningId, CancellationToken ct);
    Task<bool> NotificationExistsAsync(Guid notificationId, CancellationToken ct);
    void AddIntent(AgentTaskDispatchWarningIntent intent);
    void AddProjection(AgentTaskEvent warning, AgentTaskLandNotification notification);
}
