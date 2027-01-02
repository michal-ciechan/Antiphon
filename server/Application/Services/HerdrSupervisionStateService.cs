using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>Consumes durable attempt evidence under the agent row lock. No process operations.</summary>
public sealed class HerdrSupervisionStateService(
    IHerdrSupervisionStateStore store, IUnitOfWork unitOfWork, IRowLocks rowLocks,
    IOptions<SupervisionSettings> settings, TimeProvider clock,
    ILaunchOwnership queue, IEventBus? eventBus = null, ServerBootClock? boot = null)
{
    public const string HeldCode = IHerdrLane.HeldCode;

    public async Task<AgentSupervisionState> ObserveAsync(
        Guid agentId, bool reset, bool observeRunning, CancellationToken ct)
    {
        await using var transaction = await unitOfWork.BeginAsync(ct);
        if (!await rowLocks.LockAsync<Agent>(agentId, ct))
            throw new NotFoundException(nameof(Agent), agentId);
        var agent = await store.FindAgentAsync(agentId, ct)
            ?? throw new NotFoundException(nameof(Agent), agentId);
        var state = await store.LoadOrAddStateAsync(agentId, ct);

        // The detached read is essential: both same-row resume and timestamp precision must be
        // compared using the persisted generation, never a caller's cached entity.
        var session = Guid.TryParse(agent.PersistentSessionId, out var sessionId)
            ? await store.FindSessionAsync(sessionId, ct) : null;
        var now = clock.GetUtcNow().UtcDateTime;
        var before = Observed(state);
        var wasHeld = state.HerdrFailureHeldAt is not null;
        var eligible = agent.AlwaysOn && !agent.IsPoolDelegate && session is { CardId: null, SessionBackend: SessionBackend.Herdr };
        var live = session?.Status is SessionStatus.Starting or SessionStatus.Running or SessionStatus.Stopping;
        if (eligible && (!wasHeld || reset) && !queue.Owns(session!.Id))
        {
            if (session.Status is SessionStatus.Failed or SessionStatus.Stopped
                && session.HerdrSupervisionFailureKind is { } evidence
                && (state.LastHerdrObservedSessionId != session.Id || state.LastHerdrObservedStartedAt != session.StartedAt))
            {
                state.LastHerdrObservedSessionId = session.Id;
                state.LastHerdrObservedStartedAt = session.StartedAt;
                // GitHub #188: an attempt that ended while the server was down is the server's outage. It neither
                // counts toward the hold nor resets the streak; the supervisor resumes it with its prior session.
                var outage = evidence != HerdrSupervisionFailureKind.NonQualifying
                    && boot?.EndedWhileServerDown(session.StartedAt, session.EndedAt) == true;
                if (outage)
                    evidence = HerdrSupervisionFailureKind.ServerUnreachable;
                state.LastHerdrFailureKind = evidence;
                if (evidence != HerdrSupervisionFailureKind.ServerUnreachable)
                    state.HerdrConsecutiveFailures = evidence == HerdrSupervisionFailureKind.NonQualifying
                        ? 0 : state.HerdrConsecutiveFailures + 1;
                state.HerdrHealthySince = null;
                if (!reset && evidence != HerdrSupervisionFailureKind.ServerUnreachable
                    && state.HerdrConsecutiveFailures >= settings.Value.HerdrFailureLimit)
                {
                    state.HerdrFailureHeldAt = now;
                    AddIncident(AgentIncidentKind.HerdrSupervisionHeld, AlertSeverity.Error,
                        $"{Headline(agent.Name, state, settings.Value.HerdrFailureLimit)}. Agent {agent.Id}; "
                        + $"attempt {session.Id}/{session.StartedAt:O}; POST start with resetHerdrFailureHold:true.",
                        session.Id.ToString("D"));
                }
            }

            if (observeRunning && session.Status == SessionStatus.Running)
            {
                state.HerdrHealthySince ??= now;
                if (now - state.HerdrHealthySince >= TimeSpan.FromMinutes(settings.Value.HealthyUptimeResetMinutes))
                    state.HerdrConsecutiveFailures = 0;
            }
            else if (session.Status != SessionStatus.Running)
                state.HerdrHealthySince = null;
        }

        // A live idempotent Start is not an acknowledgement, even with the flag.
        if (reset && !live)
        {
            if (wasHeld)
                AddIncident(AgentIncidentKind.HerdrSupervisionRetried, AlertSeverity.Info,
                    $"Herdr retries acknowledged for {agent.Name}; normal launch guards still apply.", null);
            state.HerdrFailureHeldAt = null;
            state.HerdrConsecutiveFailures = 0;
            state.HerdrHealthySince = null;
        }
        if (state.HerdrFailureHeldAt is not null)
        {
            state.NextRestartAt = null;
            state.HerdrHealthySince = null;
        }
        // CARD-2941: most passes find the agent as it was; then there is nothing to write.
        if (state.UpdatedAt == default || Observed(state) != before)
            state.UpdatedAt = now;
        await unitOfWork.SaveAsync(ct);
        if (transaction.Owned)
        {
            await transaction.CommitAsync(ct);
            if (wasHeld != (state.HerdrFailureHeldAt is not null) && eventBus is not null)
                await eventBus.PublishToAllAsync("AgentChanged", new AgentChangedEventDto(agentId), ct);
        }
        return state;

        static (Guid?, DateTime?, HerdrSupervisionFailureKind?, int, DateTime?, DateTime?, DateTime?) Observed(AgentSupervisionState s) =>
            (s.LastHerdrObservedSessionId, s.LastHerdrObservedStartedAt, s.LastHerdrFailureKind, s.HerdrConsecutiveFailures,
                s.HerdrFailureHeldAt, s.HerdrHealthySince, s.NextRestartAt);

        void AddIncident(AgentIncidentKind kind, AlertSeverity severity, string message, string? reason) =>
            store.AddIncident(new AgentIncident
            {
                Id = Guid.NewGuid(), AgentId = agentId, SessionId = state.LastHerdrObservedSessionId,
                Kind = kind, Severity = severity, CreatedAt = now,
                Message = ColumnText.Clip(message, AgentIncident.MessageMaxLength), FailureReason = reason,
            });
    }

    public static string Headline(string name, AgentSupervisionState state, int limit) =>
        $"Herdr retries paused for {name}: {state.HerdrConsecutiveFailures} of {limit} attempts failed "
        + $"({state.LastHerdrFailureKind}); inspect, fix, then Retry and resume";

    public string HeldMessage(string name, AgentSupervisionState state) =>
        Headline(name, state, settings.Value.HerdrFailureLimit) + "; explicitly send resetHerdrFailureHold:true.";
}
