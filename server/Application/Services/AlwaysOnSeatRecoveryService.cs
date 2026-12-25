using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// GitHub #188: the "recover AlwaysOn seats" operator action (<c>POST /api/operator/always-on/recover</c>, the
/// <c>recover-always-on</c> command). For every AlwaysOn Herdr seat it applies <see cref="AlwaysOnSeatRecoveryPolicy"/>:
/// live, launching, suspended and decision-held seats are left alone; a seat whose native history is missing is held
/// (NativeSessionMissing, an attention item) and never retried; every other seat with a prior conversation is started
/// with that session id (and its Herdr failure hold acknowledged unless the request says not to). It never kills a
/// session, never starts one fresh, and never retries a seat whose Start refused (409): it reports per seat what it did.
/// </summary>
public sealed class AlwaysOnSeatRecoveryService
{
    private readonly IAlwaysOnSeatRecoveryStore _store;
    private readonly ILaunchOwnership _launches;
    private readonly Func<Guid, StartAgentRequest, CancellationToken, Task> _start;
    private readonly Func<Guid, Guid, CancellationToken, Task> _holdNativeMissing;
    private readonly Action _discard;
    private readonly TimeProvider _clock;

    public AlwaysOnSeatRecoveryService(
        IAlwaysOnSeatRecoveryStore store, ILaunchOwnership launches, AgentControlService control,
        IStandingContinuityStore continuity, IUnitOfWork work, TimeProvider clock)
        : this(store, launches,
            (agentId, request, ct) => control.StartAsync(agentId, request, ct),
            (agentId, sessionId, ct) => new StandingContinuityState(continuity, work, clock)
                .HoldAsync(agentId, sessionId, StandingContinuityReason.NativeSessionMissing, ct),
            work.Discard, clock)
    {
    }

    internal AlwaysOnSeatRecoveryService(
        IAlwaysOnSeatRecoveryStore store, ILaunchOwnership launches,
        Func<Guid, StartAgentRequest, CancellationToken, Task> start,
        Func<Guid, Guid, CancellationToken, Task> holdNativeMissing,
        Action discard, TimeProvider clock)
    {
        _store = store;
        _launches = launches;
        _start = start;
        _holdNativeMissing = holdNativeMissing;
        _discard = discard;
        _clock = clock;
    }

    public async Task<AlwaysOnRecoveryReportDto> RecoverAsync(AlwaysOnRecoveryRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var seats = await _store.ListHerdrSeatsAsync(ct);
        var rows = new List<AlwaysOnSeatRecoveryDto>(seats.Count);
        foreach (var seat in seats)
        {
            ct.ThrowIfCancellationRequested();
            var owned = seat.PriorSessionId is { } prior && _launches.Owns(prior);
            var decision = AlwaysOnSeatRecoveryPolicy.Decide(seat, owned);
            rows.Add(await ApplyAsync(seat, decision, request, ct));
        }

        return new AlwaysOnRecoveryReportDto(_clock.GetUtcNow().UtcDateTime, request.DryRun, rows);
    }

    private async Task<AlwaysOnSeatRecoveryDto> ApplyAsync(
        AlwaysOnSeatSnapshot seat, AlwaysOnSeatDecision decision, AlwaysOnRecoveryRequest request, CancellationToken ct)
    {
        AlwaysOnSeatRecoveryDto Row(string outcome, string detail) => new(seat.AgentId, seat.Name, seat.PriorSessionId, outcome, detail);

        switch (decision.Action)
        {
            case AlwaysOnSeatAction.None:
                return Row(decision.Outcome, decision.Detail);

            case AlwaysOnSeatAction.HoldNativeSessionMissing:
                if (request.DryRun)
                    return Row(decision.Outcome, decision.Detail + " (dry run: would hold it.)");
                try
                {
                    await _holdNativeMissing(seat.AgentId, seat.PriorSessionId!.Value, ct);
                    return Row(decision.Outcome, decision.Detail + " Held now; see Attention.");
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    _discard();
                    return Row(AlwaysOnSeatRecoveryOutcomes.Failed, "Could not record the NativeSessionMissing hold: " + ex.Message);
                }

            case AlwaysOnSeatAction.Resume:
                var prior = seat.PriorSessionId!.Value;
                var held = seat.HerdrFailureHeldAt is not null;
                var why = Why(seat);
                if (request.DryRun)
                    return Row(AlwaysOnSeatRecoveryOutcomes.WouldResume,
                        $"Would resume session {prior:D}{why}" + (held ? (request.ResetHerdrFailureHold
                            ? " and acknowledge its Herdr failure hold." : "; its Herdr failure hold would refuse the start.") : "."));
                try
                {
                    await _start(seat.AgentId, new StartAgentRequest(ResumeSessionId: prior,
                        ResetHerdrFailureHold: request.ResetHerdrFailureHold), ct);
                    return Row(AlwaysOnSeatRecoveryOutcomes.Resumed,
                        $"Resume of session {prior:D} queued{why}" + (held && request.ResetHerdrFailureHold
                            ? "; Herdr failure hold acknowledged." : "."));
                }
                catch (ConflictException ex) when (!ct.IsCancellationRequested)
                {
                    // Never a fresh start after a refusal: the operator decides.
                    _discard();
                    return Row(AlwaysOnSeatRecoveryOutcomes.Refused, $"{ex.Code ?? "conflict"}: {ex.Message}");
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    _discard();
                    return Row(AlwaysOnSeatRecoveryOutcomes.Failed, ex.Message);
                }

            default:
                throw new InvalidOperationException("Unknown recovery action " + decision.Action);
        }
    }

    private static string Why(AlwaysOnSeatSnapshot seat) =>
        seat.SessionStatus is null ? "" : seat.LastHerdrFailureKind == HerdrSupervisionFailureKind.ServerUnreachable
            ? $" (it is {seat.SessionStatus}; it ended while the server was down)"
            : $" (it is {seat.SessionStatus})";
}
