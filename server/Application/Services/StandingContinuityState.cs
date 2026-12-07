using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

public sealed class StandingContinuityState(IStandingContinuityStore store, IUnitOfWork work, TimeProvider clock)
{
    public const string HeldCode = "standing_continuity_held";

    public Task HoldAsync(Guid agentId, Guid? sessionId, StandingContinuityReason reason, CancellationToken ct) =>
        HoldAsync(agentId, sessionId, reason, detail: null, ct);

    public async Task HoldAsync(
        Guid agentId, Guid? sessionId, StandingContinuityReason reason, string? detail, CancellationToken ct)
    {
        var state = await store.FindSupervisionStateAsync(agentId, ct);
        if (state is null)
        {
            state = new AgentSupervisionState { AgentId = agentId };
            store.AddSupervisionState(state);
        }
        var now = clock.GetUtcNow().UtcDateTime;
        var changed = state.ContinuityHeldAt is null || state.ContinuitySessionId != sessionId || state.ContinuityReason != reason;
        state.ContinuityHeldAt ??= now;
        state.ContinuitySessionId = sessionId;
        state.ContinuityReason = reason;
        // Metadata only: exception text can contain credentials or provider transcript output.
        var evidence =
            $"Standing conversation {sessionId?.ToString("D") ?? "unknown"}: {reason}: {Antiphon.Server.Application.Core.StandingContinuityText.Explain(reason)} "
            + "Inspect and repair, select an owned conversation, or explicitly start fresh.";
        state.ContinuityEvidence = string.IsNullOrEmpty(detail)
            ? evidence
            : ColumnText.Clip(evidence + " " + detail, 1000);
        state.NextRestartAt = null;
        state.UpdatedAt = now;
        if (changed) store.AddIncident(new AgentIncident
        {
            Id = Guid.NewGuid(), AgentId = agentId, SessionId = sessionId,
            Kind = AgentIncidentKind.StandingContinuityHeld, Severity = AlertSeverity.Info,
            Message = state.ContinuityEvidence, CreatedAt = now,
        });
        await work.SaveAsync(ct);
    }

    public static void Clear(AgentSupervisionState state)
    {
        state.ContinuityHeldAt = null;
        state.ContinuitySessionId = null;
        state.ContinuityReason = null;
        state.ContinuityEvidence = null;
    }
}
