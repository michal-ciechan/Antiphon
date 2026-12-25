using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>Durable seat reconciliation only. Provider work stays in the existing launch/qualification owners.</summary>
public sealed class StandingSpecialistSeatService(
    IStandingSpecialistSeatStore store, IUnitOfWork unitOfWork, IRowLocks rowLocks, ISetBasedWriter writer,
    IOptions<DelegationSettings> options, TimeProvider time, IStandingSpecialistSeatRuntime runtime,
    IAgentKindIntegrations? kindIntegrations = null)
{
    private readonly IAgentKindIntegrations _kindIntegrations = kindIntegrations ?? AgentKindIntegrations.Default;

    public async Task ReconcileAsync(CancellationToken ct)
    {
        var settings = options.Value;
        var owners = await store.ReadOwnersAsync(CheckInterpreterProvisioner.Slug(settings), ct);
        foreach (var owner in owners)
            await ReconcileOwnerAsync(owner.Id, ct);

        // Removal/deletion stops admission immediately via the typed start guard. Drain first:
        // a busy or task-owned process remains owned, even when its logical owner was removed.
        var retained = await store.ReadAlternatesAsync(ct);
        foreach (var seat in retained)
        {
            if (await runtime.StartRefusalAsync(seat, settings, ct) is null)
                continue;
            // Capability/hold/quarantine refusal must never kill a seat. Only explicit lifecycle
            // removal/disable (including missing owner) retires an otherwise idle process.
            var owner = await store.FindOwnerAsync(seat.StandingSpecialistOwnerId, ct);
            var enabled = settings.Enabled && settings.CheckEnabled && settings.CheckInterpreterEnabled
                && owner is not null && owner.AlwaysOn
                && await store.HasEnabledRoutingAsync(owner.Id, ct)
                && await store.HasEnabledCandidateAsync(seat.Id, ct);
            if (enabled) continue;
            await CancelUnclaimedAsync(seat.Id, ct);
            if (!Guid.TryParse(seat.PersistentSessionId, out var sessionId)) continue;
            if (await store.HasOwnedWorkAsync(seat.Id, ct)) continue;
            if (await runtime.CatchUpAndIsWorkingAsync(sessionId, ct)) continue;
            if (await store.HasRunningSessionAsync(sessionId, ct))
                await runtime.KillAsync(sessionId, ct);
        }
    }

    public async Task ReconcileOwnerAsync(Guid ownerId, CancellationToken ct)
    {
        var directories = new List<string>();
        await using (var tx = await unitOfWork.BeginAsync(ct, joinExisting: false))
        {
            if (!await rowLocks.LockAsync<Agent>(ownerId, ct)) return;
            var owner = await store.ReadTrackedOwnerAsync(ownerId, ct);
            if (!StandingSpecialistSeatPolicy.IsCheck(owner, options.Value)) return;
            owner.StandingSpecialistOwnerId = owner.Id;
            owner.StandingSpecialistRole = StandingSpecialistSeatPolicy.Role;
            var now = time.GetUtcNow().UtcDateTime;
            var routing = await store.FindRoutingAsync(ownerId, ct);
            var pairs = routing is null ? new[] { new RoutingCandidate(owner.Kind, owner.ModelLevel) }
                : RoutingCandidate.Parse(routing.CandidatesJson).ToArray();
            var states = await store.ReadTrackedCandidatesAsync(ownerId, ct);
            // Do not guess a replacement head after an identity edit. The declaration owner
            // requires an explicit matching head; retained evidence describes the old pair.
            var validHead = pairs.Length > 0 && pairs[0] == new RoutingCandidate(owner.Kind, owner.ModelLevel);
            var enabled = options.Value.Enabled && options.Value.CheckEnabled && options.Value.CheckInterpreterEnabled
                && owner.AlwaysOn && !owner.IsPoolDelegate && routing?.Enabled != false && validHead;
            foreach (var state in states)
            {
                if (!enabled || !pairs.Contains(new(state.AgentKind, state.ModelLevel)))
                {
                    state.Enabled = false;
                    state.Status = StandingSpecialistCandidateStatus.Disabled;
                    state.Reason = validHead ? "Check service or candidate is disabled." : "The declared head no longer matches the primary; update routing.";
                    state.QualifiedAt = null;
                }
            }
            await unitOfWork.SaveAsync(ct);
            for (var index = 0; index < pairs.Length && validHead; index++)
            {
                var pair = pairs[index];
                var state = states.SingleOrDefault(c => c.AgentKind == pair.AgentKind && c.ModelLevel == pair.ModelLevel);
                if (state is null)
                {
                    state = new StandingSpecialistCandidateState
                    {
                        Id = Guid.NewGuid(), AgentId = ownerId, AgentKind = pair.AgentKind!.Value,
                        ModelLevel = pair.ModelLevel!.Value, Enabled = enabled, DeclaredAt = now,
                        ModelAlias = DispatchModelAlias.Resolve(pair.AgentKind.Value, pair.ModelLevel.Value, index == 0 ? owner.ModelId : null),
                        Status = enabled ? StandingSpecialistCandidateStatus.Unqualified : StandingSpecialistCandidateStatus.Disabled,
                        QualificationAuthorization = Guid.NewGuid(), UpdatedAt = now,
                    };
                    store.AddCandidate(state);
                    states.Add(state);
                }
                if (!enabled) continue;
                if (!state.Enabled)
                {
                    state.Enabled = true;
                    state.QualifiedAt = null;
                    state.Status = StandingSpecialistCandidateStatus.Unqualified;
                    state.QualificationAuthorization = Guid.NewGuid();
                }
                // A kind whose specialist execution is pending a dependency (Codex).
                if (pair.AgentKind is { } pairKind
                    && _kindIntegrations.For(pairKind).Specialist.PendingDependencyReason is { } pending)
                {
                    state.Status = StandingSpecialistCandidateStatus.PendingDependency;
                    state.Reason = pending;
                    continue;
                }
                if (index == 0) state.PhysicalAgentId = owner.Id;
                else if (state.PhysicalAgentId is null)
                {
                    var id = Guid.NewGuid();
                    var cwd = Path.Combine(Path.GetTempPath(), "antiphon", "standing-specialists", ownerId.ToString("N"), state.Id.ToString("N"));
                    store.AddAgent(new Agent
                    {
                        Id = id, Name = $"Check {pair.AgentKind}/{pair.ModelLevel}", Slug = "check-seat-" + state.Id.ToString("N"),
                        WorkingDirectory = cwd, Kind = pair.AgentKind!.Value, ModelLevel = pair.ModelLevel!.Value,
                        StandingSpecialistOwnerId = ownerId, StandingSpecialistRole = StandingSpecialistSeatPolicy.Role,
                        AlwaysOn = true, IsPoolDelegate = false, RemoteControlEnabled = false, AutoCompactEnabled = false,
                        SessionBackend = SessionBackend.PtyHost, SystemPromptAppend = CheckInterpretation.Contract,
                        Details = "Managed Check interpreter seat. Facts arrive inline; no tools.",
                        CreatedAt = now, UpdatedAt = now,
                    });
                    state.PhysicalAgentId = id;
                    state.UnprovisionedAt ??= now;
                    state.Status = StandingSpecialistCandidateStatus.DeclaredButUnprovisioned;
                    state.Reason = "Awaiting certified capability and standing-start admission; next eligibility unknown.";
                    directories.Add(cwd);
                }
            }
            await unitOfWork.SaveAsync(ct);
            await tx.CommitAsync(ct);
        }
        // No filesystem or process operation under the owner lock.
        foreach (var directory in directories) Directory.CreateDirectory(directory);
    }

    private async Task CancelUnclaimedAsync(Guid seatId, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        await writer.UpdateAsync<AgentTask>(t => t.Role == StandingSpecialistSeatPolicy.Role
                && t.AgentId == seatId && t.Status == AgentTaskStatus.Queued,
            [
                ColumnValue<AgentTask>.Of(t => t.Status, AgentTaskStatus.Canceled),
                ColumnValue<AgentTask>.Of(t => t.CompletedAt, now),
                ColumnValue<AgentTask>.Of(t => t.FailureReason, "Specialist candidate admission was disabled."),
            ], ct);
    }
}
