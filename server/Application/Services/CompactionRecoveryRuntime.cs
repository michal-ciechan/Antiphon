using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;

namespace Antiphon.Server.Application.Services;

internal sealed class CompactionRecoveryRuntime(
    IServiceProvider services, SessionMessageQueueService queue) : ICompactionRecoveryRuntime
{
    public Task<string?> ReadInstructionsNoteAsync(AgentSession session, CancellationToken ct) =>
        OrchestratorInstructionsService.ReadCompactionInstructionsNoteAsync(services, session, ct);

    public Task EnqueueAsync(Guid sessionId, string body, string actionKey, CancellationToken ct) =>
        queue.EnqueueAsync(sessionId, body, MessageSendMode.WhenIdle, ct,
            origin: QueuedMessageOrigin.System, deliverIfIdle: false, runtimeActionKey: actionKey);

    public Task RecordIncidentAsync(Guid agentId, Guid sessionId, long sequence, CancellationToken ct) =>
        services.GetRequiredService<AgentSupervisorService>().RecordIncidentAsync(agentId, sessionId,
            AgentIncidentKind.ContextCompacted, AlertSeverity.Info,
            $"Context compacted (transcript boundary seq {sequence}).", raiseAlert: false, ct: ct);
}
