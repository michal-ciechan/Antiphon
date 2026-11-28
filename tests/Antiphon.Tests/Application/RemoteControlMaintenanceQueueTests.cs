using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[NotInParallel("RemoteControlRecovery")]
[Category("Slow")]
public class RemoteControlMaintenanceQueueTests
{
    // The 30s per-test ceiling follows the existing cold-DI/EF bound; pass cancellation
    // into recovery so a missing composer deadline is attributed without leaving a live loop.
    // The per-test bound covers recovery, not cold shared-store startup in a narrow selection.
    [Before(Class)]
    public static Task WarmSharedStoreAsync() => TestDbFixture.Lifecycle.EnsureReadyAsync();

    [Test]
    [Timeout(30_000)]
    public async Task C514_Executor_rechecks_kind(CancellationToken ct)
    {
        await using var h = await RemoteControlRecoveryHarness.CreateAsync();
        await h.ArmProbeAfterWriteAsync();
        await h.SetKindAsync(AgentKind.Grok);
        var result = await h.ReserveAndExecuteAsync(ct: ct);
        result.ShouldBe(RemoteControlArmResult.WithheldCapability);
        h.Adapter.ConditionalInputs.ShouldBeEmpty();
        await h.SetKindAsync(AgentKind.ClaudeCode);
        var allowed = await h.ReserveAndExecuteAsync(ct: ct);
        allowed.ShouldBe(RemoteControlArmResult.ArmedObserved);
        h.Adapter.ConditionalInputs.ShouldContain("/remote-control");
    }

    [Test]
    [Timeout(30_000)]
    public async Task C514_Bridge_arms_between_enqueue_and_delivery(CancellationToken ct)
    {
        await using var h = await RemoteControlRecoveryHarness.CreateAsync();
        var id = await h.ReserveAsync();
        id.ShouldNotBeNull();
        h.Probe.Armed = true;
        h.Probe.Connections = 0;
        var result = await h.ExecuteAsync(id!.Value, ct);
        result.ShouldBe(RemoteControlArmResult.SuppressedAlreadyArmed);
        h.Adapter.ConditionalInputs.Count(i => i.Contains("/remote-control", StringComparison.Ordinal))
            .ShouldBe(0);
    }

    [Test]
    [Timeout(30_000)]
    public async Task C514_Unknown_never_authorizes_automatic_arm(CancellationToken ct)
    {
        await using var h = await RemoteControlRecoveryHarness.CreateAsync();
        h.Probe.Throw = true;
        (await h.ReserveAndExecuteAsync(ct: ct)).ShouldBe(RemoteControlArmResult.WithheldUnknown);
        h.Adapter.ConditionalInputs.ShouldBeEmpty();

        h.Probe.Throw = false;
        h.Probe.StateFileFound = false;
        (await h.ReserveAndExecuteAsync(ct: ct)).ShouldBe(RemoteControlArmResult.WithheldUnknown);
        h.Adapter.ConditionalInputs.ShouldBeEmpty();

        h.Probe.StateFileFound = true;
        h.Runner.Pid = null;
        (await h.ReserveAndExecuteAsync(ct: ct)).ShouldBe(RemoteControlArmResult.WithheldUnknown);
        h.Adapter.ConditionalInputs.ShouldBeEmpty();

        await using var noCap = await RemoteControlRecoveryHarness.CreateAsync(advertiseConditional: false);
        (await noCap.ReserveAndExecuteAsync()).ShouldBe(RemoteControlArmResult.WithheldTransport);
        noCap.Adapter.ConditionalInputs.ShouldBeEmpty();
        noCap.Runner.RawInputs.ShouldBeEmpty();
    }

    [Test]
    [Timeout(30_000)]
    public async Task C514_Current_menu_independently_suppresses_arm(CancellationToken ct)
    {
        await using var h = await RemoteControlRecoveryHarness.CreateAsync();
        h.Probe.Armed = false;
        h.Probe.StateFileFound = true;
        h.Adapter.RemoteControlMenuOpen = true;
        var result = await h.ReserveAndExecuteAsync(ct: ct);
        result.ShouldBe(RemoteControlArmResult.WithheldMenuPresent);
        h.Adapter.ConditionalInputs.ShouldBeEmpty();
    }

    [Test]
    [Timeout(30_000)]
    public async Task C514_Stale_request_is_superseded_before_transport(CancellationToken ct)
    {
        await using var h = await RemoteControlRecoveryHarness.CreateAsync();
        var id = await h.ReserveAsync();
        id.ShouldNotBeNull();
        await h.ReplaceGenerationAsync();
        var result = await h.ExecuteAsync(id!.Value, ct);
        result.ShouldBe(RemoteControlArmResult.SupersededGeneration);
        h.Adapter.ConditionalInputs.ShouldBeEmpty();
        h.Runner.ConditionalCalls.ShouldBeEmpty();
        await using var db = h.CreateDb();
        var row = await db.SessionQueuedMessages.SingleAsync(m => m.Id == id);
        row.MaintenanceResult.ShouldBe(RemoteControlArmResult.SupersededGeneration);
    }

    [Test]
    [Timeout(30_000)]
    public async Task C514_Busy_at_delivery_holds_until_fresh_TurnEnd(CancellationToken ct)
    {
        await using var h = await RemoteControlRecoveryHarness.CreateAsync();
        await h.ArmProbeAfterWriteAsync();
        await h.MarkWorkingAsync();
        var id = await h.ReserveAsync();
        var held = await h.ExecuteAsync(id!.Value, ct);
        held.ShouldBe(RemoteControlArmResult.WithheldNotIdle);
        h.Adapter.ConditionalInputs.ShouldBeEmpty();
        await using (var db = h.CreateDb())
        {
            var row = await db.SessionQueuedMessages.SingleAsync(m => m.Id == id);
            row.MaintenanceSlotActive.ShouldBeTrue();
        }

        await h.MarkIdleAsync();
        var after = await h.ExecuteAsync(id.Value, ct);
        after.ShouldBe(RemoteControlArmResult.ArmedObserved);
        h.Adapter.ConditionalInputs.ShouldContain("/remote-control");
    }

    [Test]
    [Timeout(30_000)]
    public async Task C514_Running_launch_owner_excludes_health_delivery(CancellationToken ct)
    {
        await using var h = await RemoteControlRecoveryHarness.CreateAsync();
        await h.ArmProbeAfterWriteAsync();
        h.LaunchQueue.TryRegister(h.SessionId).ShouldBeTrue();
        try
        {
            var result = await h.ReserveAndExecuteAsync(QueuedMessageOrigin.Supervision, ct);
            result.ShouldBe(RemoteControlArmResult.WithheldLaunchOwner);
            h.Adapter.ConditionalInputs.ShouldBeEmpty();
        }
        finally
        {
            h.LaunchQueue.Unregister(h.SessionId);
        }

        var allowed = await h.ReserveAndExecuteAsync(QueuedMessageOrigin.Supervision, ct);
        allowed.ShouldBe(RemoteControlArmResult.ArmedObserved);
    }

    [Test]
    [Timeout(30_000)]
    public async Task C514_Stopping_without_launch_owner_excludes_health_delivery(CancellationToken ct)
    {
        await using var h = await RemoteControlRecoveryHarness.CreateAsync();
        await h.SetStatusAsync(SessionStatus.Stopping);
        var result = await h.ReserveAndExecuteAsync(ct: ct);
        result.ShouldBe(RemoteControlArmResult.WithheldStopping);
        h.Adapter.ConditionalInputs.ShouldBeEmpty();
    }

    [Test]
    [Timeout(30_000)]
    public async Task C514_Producer_identity_survives_reload(CancellationToken ct)
    {
        await using var h = await RemoteControlRecoveryHarness.CreateAsync();
        var boot = await h.ReserveAsync(QueuedMessageOrigin.System);
        await using (var db = h.CreateDb())
        {
            var row = await db.SessionQueuedMessages.SingleAsync(m => m.Id == boot);
            row.Origin.ShouldBe(QueuedMessageOrigin.System);
            row.MaintenanceKind.ShouldBe(RemoteControlMaintenanceKind.AutomaticArm);
            row.MaintenanceAcceptedStartedAt.ShouldBe(h.Generation);
            row.Body.ShouldBe("/remote-control");
            row.MaintenanceSlotActive = false;
            await db.SaveChangesAsync();
        }

        var health = await h.ReserveAsync(QueuedMessageOrigin.Supervision);
        await using var verify = h.CreateDb();
        var healthRow = await verify.SessionQueuedMessages.SingleAsync(m => m.Id == health);
        healthRow.Origin.ShouldBe(QueuedMessageOrigin.Supervision);
        healthRow.MaintenanceKind.ShouldBe(RemoteControlMaintenanceKind.AutomaticArm);
        healthRow.MaintenanceAcceptedStartedAt.ShouldBe(h.Generation);
    }

    [Test]
    [Timeout(30_000)]
    public async Task C514_Arm_intent_commit_precedes_first_byte(CancellationToken ct)
    {
        await using var h = await RemoteControlRecoveryHarness.CreateAsync();
        h.Recovery.BeforePersist = name => Task.FromResult(name == "submission-started");
        var result = await h.ReserveAndExecuteAsync(ct: ct);
        result.ShouldBe(RemoteControlArmResult.Requested);
        h.Adapter.ConditionalInputs.ShouldBeEmpty();
    }

    [Test]
    [Timeout(30_000)]
    public async Task C514_Terminal_ambiguous_arm_veto_survives_restart(CancellationToken ct)
    {
        await using var h = await RemoteControlRecoveryHarness.CreateAsync();
        h.Adapter.ConditionalOutcomeOverride = ConditionalInputOutcomes.Unknown;
        var first = await h.ReserveAndExecuteAsync(ct: ct);
        first.ShouldBe(RemoteControlArmResult.ArmUnconfirmed);
        h.Adapter.ConditionalInputs.Count.ShouldBe(1);

        h.Adapter.ConditionalOutcomeOverride = null;
        h.Adapter.ConditionalInputs.Clear();
        var second = await h.ReserveAsync();
        second.ShouldBeNull();
        await h.Queue.FlushSessionAsync(h.SessionId, CancellationToken.None);
        h.Adapter.ConditionalInputs.ShouldBeEmpty();
    }

    [Test]
    [Timeout(30_000)]
    public async Task C514_No_composer_evidence_withholds_arm_Enter(CancellationToken ct)
    {
        await using var h = await RemoteControlRecoveryHarness.CreateAsync();
        h.Adapter.EchoTypedInputToScreen = false;
        var result = await h.ReserveAndExecuteAsync(ct: ct);
        result.ShouldBe(RemoteControlArmResult.ArmUnconfirmed);
        h.Adapter.ConditionalInputs.ShouldBe(["/remote-control"]);
        h.Adapter.ConditionalInputs.ShouldNotContain("\r");
    }

    [Test]
    [Timeout(30_000)]
    public async Task C514_Composer_redraw_before_Enter_reobserves_without_retyping(CancellationToken ct)
    {
        await using var h = await RemoteControlRecoveryHarness.CreateAsync();
        await h.ArmProbeAfterWriteAsync();
        var generation = h.Generation;
        var redraws = 0;
        h.Runner.SnapshotOverride = sessionId =>
        {
            var snapshot = new SessionRunnerSnapshotDto(sessionId,
                h.Adapter.SnapshotRawOutput(), h.Adapter.SnapshotRenderedScreen(),
                h.Adapter.SnapshotSequence, generation, generation);
            // The command is visible, but the terminal emits the rest of its frame after this
            // snapshot and before AgentSessionRuntime's separate dialog observation. No input
            // changed and the first guarded Enter must be refused with zero backend bytes.
            if (h.Adapter.ConditionalInputs.SequenceEqual(["/remote-control"]) && redraws++ == 0)
                h.Adapter.SnapshotSequence++;
            return Task.FromResult(snapshot);
        };

        var result = await h.ReserveAndExecuteAsync(ct: ct);

        result.ShouldBe(RemoteControlArmResult.ArmedObserved);
        redraws.ShouldBeGreaterThan(1, "the refused Enter must obtain a new observation");
        h.Adapter.ConditionalInputs.ShouldBe(["/remote-control", "\r"]);
        h.Adapter.SubmittedBodies.ShouldBe(["/remote-control"]);
        h.Runner.RawInputs.ShouldBeEmpty();
        await using var db = h.CreateDb();
        (await db.TranscriptEntries.CountAsync(t => t.AgentSessionId == h.SessionId
            && t.Kind == TranscriptKinds.UserPrompt)).ShouldBe(0);
    }

    [Test]
    [Timeout(30_000)]
    public async Task RV514_Unreadable_frame_at_fence_sequence_is_refreshed_not_terminal(CancellationToken ct)
    {
        await using var h = await RemoteControlRecoveryHarness.CreateAsync();
        await h.ArmProbeAfterWriteAsync();
        var generation = h.Generation;
        var stage = 0;
        var partialUses = 0;
        h.Adapter.BeforeRenderedSnapshot = () =>
        {
            if (h.Adapter.RenderedScreenOverride is not null && ++partialUses > 2)
            {
                h.Adapter.RenderedScreenOverride = null;
                h.Adapter.SnapshotSequence++;
            }
        };
        h.Runner.SnapshotOverride = sessionId =>
        {
            if (h.Adapter.ConditionalInputs.SequenceEqual(["/remote-control"]) && stage == 0)
            {
                stage = 1;
                h.Adapter.SnapshotSequence++;
                h.Adapter.RenderedScreenOverride = "Crunched for 1s\n\n";
            }
            return Task.FromResult(new SessionRunnerSnapshotDto(sessionId,
                h.Adapter.SnapshotRawOutput(), h.Adapter.SnapshotRenderedScreen(),
                h.Adapter.SnapshotSequence, generation, generation));
        };

        var result = await h.ReserveAndExecuteAsync(ct: ct);

        result.ShouldBe(RemoteControlArmResult.ArmedObserved);
        stage.ShouldBe(1);
        partialUses.ShouldBeGreaterThan(2);
        h.Adapter.ConditionalInputs.ShouldBe(["/remote-control", "\r"]);
        h.Adapter.SubmittedBodies.ShouldBe(["/remote-control"]);
        h.Runner.RawInputs.ShouldBeEmpty();
    }

    [Test]
    [Timeout(30_000)]
    public async Task R605_Unreadable_redraw_after_composer_snapshot_is_refreshed(CancellationToken ct)
    {
        await using var h = await RemoteControlRecoveryHarness.CreateAsync();
        await h.ArmProbeAfterWriteAsync();
        var generation = h.Generation;
        var triggered = 0;
        var partialRenders = 0;
        h.Adapter.BeforeRenderedSnapshot = () =>
        {
            if (h.Adapter.RenderedScreenOverride is not null && ++partialRenders > 3)
            {
                h.Adapter.RenderedScreenOverride = null;
                h.Adapter.SnapshotSequence++;
            }
        };
        h.Runner.SnapshotOverride = sessionId =>
        {
            var dto = new SessionRunnerSnapshotDto(sessionId, h.Adapter.SnapshotRawOutput(),
                h.Adapter.SnapshotRenderedScreen(), h.Adapter.SnapshotSequence, generation, generation);
            if (h.Adapter.ConditionalInputs.SequenceEqual(["/remote-control"]) && triggered == 0
                && Antiphon.Agents.Pty.ClaudeScreen.TryReadComposer(dto.RenderedScreen, out var c) && c == "/remote-control")
            {
                triggered = 1;                       // the composer frame is superseded by a mid-redraw frame
                h.Adapter.SnapshotSequence++;
                h.Adapter.RenderedScreenOverride = "Crunched for 1s\n\n";
            }
            return Task.FromResult(dto);
        };
        var result = await h.ReserveAndExecuteAsync(ct: ct);
        result.ShouldBe(RemoteControlArmResult.ArmedObserved);   // (c2): ArmUnconfirmed, evidence observation-unknown
        triggered.ShouldBe(1);
        partialRenders.ShouldBeGreaterThan(3);
        h.Adapter.ConditionalInputs.ShouldBe(["/remote-control", "\r"]);
        h.Adapter.SubmittedBodies.ShouldBe(["/remote-control"]);
        h.Runner.RawInputs.ShouldBeEmpty();
    }

    [Test]
    [Timeout(30_000)]
    public async Task R605_Permission_dialog_after_composer_snapshot_is_never_entered(CancellationToken ct)
    {
        await using var h = await RemoteControlRecoveryHarness.CreateAsync();
        var generation = h.Generation;
        var triggered = false;
        h.Runner.SnapshotOverride = sessionId =>
        {
            var snapshot = new SessionRunnerSnapshotDto(sessionId, h.Adapter.SnapshotRawOutput(),
                h.Adapter.SnapshotRenderedScreen(), h.Adapter.SnapshotSequence, generation, generation);
            if (!triggered && h.Adapter.ConditionalInputs.SequenceEqual(["/remote-control"])
                && Antiphon.Agents.Pty.ClaudeScreen.TryReadComposer(snapshot.RenderedScreen, out var composer)
                && composer == "/remote-control")
            {
                triggered = true;
                h.Adapter.SnapshotSequence++;
                h.Adapter.RenderedScreenOverride = PermissionWaitFixture.CapturedFrame;
            }
            return Task.FromResult(snapshot);
        };

        (await h.ReserveAndExecuteAsync(ct: ct)).ShouldBe(RemoteControlArmResult.ArmUnconfirmed);
        triggered.ShouldBeTrue();
        h.Adapter.ConditionalInputs.ShouldBe(["/remote-control"]);
        h.Adapter.SubmittedBodies.ShouldBeEmpty();
        h.Runner.RawInputs.ShouldBeEmpty();
        await using var db = h.CreateDb();
        var row = await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId, ct);
        row.MaintenanceEvidence.ShouldNotBeNull();
        row.MaintenanceEvidence.ShouldContain("modal-blocked");
    }

    [Test]
    [Timeout(30_000)]
    public async Task C1833_Enter_is_withheld_when_the_highlighted_command_is_not_remote_control(CancellationToken ct)
    {
        await using var h = await RemoteControlRecoveryHarness.CreateAsync();
        var generation = h.Generation;
        var resume = C1833ResumePalette();
        h.Runner.SnapshotOverride = sessionId =>
        {
            if (h.Adapter.ConditionalInputs.Contains("/remote-control"))
                h.Adapter.RenderedScreenOverride = resume;
            return Task.FromResult(new SessionRunnerSnapshotDto(sessionId,
                h.Adapter.SnapshotRawOutput(), h.Adapter.SnapshotRenderedScreen(),
                h.Adapter.SnapshotSequence, generation, generation));
        };

        (await h.ReserveAndExecuteAsync(ct: ct)).ShouldBe(RemoteControlArmResult.ArmUnconfirmed);
        h.Adapter.ConditionalInputs.ShouldBe(["/remote-control"]);
        h.Adapter.SubmittedBodies.ShouldBeEmpty();
        h.Runner.RawInputs.ShouldBeEmpty();
    }

    private static string C1833ResumePalette()
    {
        var rule = new string('─', 40);
        const string highlighted = "/resume";
        var prefix = "  > " + highlighted;
        var highlight = prefix + new string(' ', Math.Max(2, 41 - prefix.Length))
            + "Control this session from your phone or claude.ai/code";
        return string.Join('\n',
            rule,
            ">\u00A0/remote-control",
            rule,
            highlight,
            "    /rc-status                             Show remote-control (bridge) health",
            "                                           / DROPPED / NO-RC (user)",
            "    /launch-remote                         Launch a new Claude Code remote-control session");
    }


    [Test]
    // Includes cold DI/EF setup: two narrow-run first cases exhausted 10s before recovery.
    [Timeout(30_000)]
    [Arguments("input")]
    [Arguments("menu")]
    [Arguments("working")]
    [Arguments("unknown")]
    [Arguments("redraw")]
    public async Task C514_Enter_refresh_preserves_custody_and_ambiguity_barriers(string change, CancellationToken ct)
    {
        await using var h = await RemoteControlRecoveryHarness.CreateAsync();
        var generation = h.Generation;
        var changed = false;
        h.Runner.SnapshotOverride = async sessionId =>
        {
            var snapshot = new SessionRunnerSnapshotDto(sessionId,
                h.Adapter.SnapshotRawOutput(), h.Adapter.SnapshotRenderedScreen(),
                h.Adapter.SnapshotSequence, generation, generation);
            if (h.Adapter.ConditionalInputs.SequenceEqual(["/remote-control"]) && (!changed || change == "redraw"))
            {
                changed = true;
                h.Adapter.SnapshotSequence++;
                switch (change)
                {
                    case "input":
                        await h.Runtime.SendInteractiveInputAsync(sessionId, "operator draft", CancellationToken.None,
                            trackManualTurn: false);
                        break;
                    case "menu": h.Adapter.RemoteControlMenuOpen = true; break;
                    case "working": await h.MarkWorkingAsync(); break;
                    case "unknown": h.Adapter.ConditionalOutcomeOverride = ConditionalInputOutcomes.Unknown; break;
                }
            }
            return snapshot;
        };

        (await h.ReserveAndExecuteAsync(ct: ct)).ShouldBe(RemoteControlArmResult.ArmUnconfirmed);
        changed.ShouldBeTrue();
        h.Adapter.ConditionalInputs.ShouldBe(change == "unknown" ? ["/remote-control", "\r"] : ["/remote-control"]);
        h.Adapter.SubmittedBodies.ShouldBeEmpty();
        h.Runner.RawInputs.ShouldBeEmpty();
        h.Adapter.ConditionalOutcomeOverride = null;
        (await h.ReserveAsync()).ShouldBeNull("an unconfirmed arm cannot replay later in the generation");
        await h.Queue.FlushSessionAsync(h.SessionId, CancellationToken.None);
        h.Adapter.SubmittedBodies.ShouldBeEmpty();
    }

    [Test]
    [Timeout(30_000)]
    public async Task C514_Pinned_arm_input_custody_cannot_be_replaced_by_a_fresh_dialog_read(CancellationToken ct)
    {
        await using var h = await RemoteControlRecoveryHarness.CreateAsync();
        var before = (await h.Runtime.ObserveDialogAsync(h.SessionId, CancellationToken.None))!;
        await h.Runtime.SendInteractiveInputAsync(h.SessionId, "operator draft", CancellationToken.None,
            trackManualTurn: false);

        var result = await h.Runtime.SendConditionalInputUnderQueueLockAsync(h.SessionId,
            new RunnerConditionalInputRequest(h.Generation, h.Adapter.SnapshotSequence, "\r",
                RequireClaudeDialogClear: true, ExpectedInputRevision: before.InputRevision,
                ExpectedRuntimeEpoch: before.RuntimeEpoch, ExpectedComposerDigest: ComposerInput.Digest("/remote-control"),
                RequireOwnedComposer: true), CancellationToken.None);

        result.Outcome.ShouldBe(ConditionalInputOutcomes.StaleObservation);
        h.Adapter.ConditionalInputs.ShouldBeEmpty();
        h.Adapter.SubmittedBodies.ShouldBeEmpty();
    }

    [Test]
    [Timeout(30_000)]
    public async Task C514_Arm_without_UserPrompt_submits_one_Enter(CancellationToken ct)
    {
        await using var h = await RemoteControlRecoveryHarness.CreateAsync();
        await h.ArmProbeAfterWriteAsync();
        var result = await h.ReserveAndExecuteAsync(ct: ct);
        result.ShouldBe(RemoteControlArmResult.ArmedObserved);
        h.Adapter.ConditionalInputs.ShouldBe(["/remote-control", "\r"]);
        await using var db = h.CreateDb();
        (await db.TranscriptEntries.CountAsync(t =>
            t.AgentSessionId == h.SessionId && t.Kind == TranscriptKinds.UserPrompt)).ShouldBe(0);
    }

    [Test]
    [Timeout(30_000)]
    public async Task C514_SendNow_and_amend_preserve_maintenance_policy(CancellationToken ct)
    {
        await using var h = await RemoteControlRecoveryHarness.CreateAsync();
        var id = await h.ReserveAsync();
        await Should.ThrowAsync<Antiphon.Server.Application.Exceptions.ConflictException>(
            () => h.Queue.SendNowAsync(h.SessionId, id!.Value, CancellationToken.None));
        (await h.Queue.AmendPendingBodyAsync(
            h.SessionId, id!.Value, "prefix", 4000, CancellationToken.None)).ShouldBeFalse();
        await using var db = h.CreateDb();
        var row = await db.SessionQueuedMessages.SingleAsync(m => m.Id == id);
        row.MaintenanceKind.ShouldBe(RemoteControlMaintenanceKind.AutomaticArm);
        row.Origin.ShouldBe(QueuedMessageOrigin.Supervision);
        row.Body.ShouldBe("/remote-control");
        h.Adapter.ConditionalInputs.ShouldBeEmpty();
    }

    [Test]
    [Timeout(30_000)]
    public async Task C514_Legacy_attempted_rows_are_never_retyped(CancellationToken ct)
    {
        await using var h = await RemoteControlRecoveryHarness.CreateAsync();
        await using (var db = h.CreateDb())
        {
            db.SessionQueuedMessages.Add(new SessionQueuedMessage
            {
                Id = Guid.NewGuid(),
                AgentSessionId = h.SessionId,
                Body = "/remote-control",
                Status = QueuedMessageStatus.Pending,
                Sequence = 9,
                Origin = QueuedMessageOrigin.Ui,
                CreatedAt = DateTime.UtcNow,
                DeliveryAttempts = 1,
                LastDeliveryBaselineSequence = 1,
                MaintenanceKind = RemoteControlMaintenanceKind.LegacyUnclassified,
            });
            await db.SaveChangesAsync();
        }

        await h.Queue.FlushSessionAsync(h.SessionId, CancellationToken.None);
        h.Adapter.Inputs.ShouldBeEmpty();
        h.Adapter.ConditionalInputs.ShouldBeEmpty();
    }

    [Test]
    [Timeout(30_000)]
    public async Task C514_Housekeeping_preserves_operator_and_attempted_rows(CancellationToken ct)
    {
        await using var h = await RemoteControlRecoveryHarness.CreateAsync();
        Guid operatorId;
        Guid attemptedId;
        await using (var db = h.CreateDb())
        {
            operatorId = Guid.NewGuid();
            attemptedId = Guid.NewGuid();
            db.SessionQueuedMessages.Add(new SessionQueuedMessage
            {
                Id = operatorId,
                AgentSessionId = h.SessionId,
                Body = "/remote-control",
                Status = QueuedMessageStatus.Pending,
                Sequence = 2,
                Origin = QueuedMessageOrigin.Ui,
                CreatedAt = DateTime.UtcNow,
            });
            db.SessionQueuedMessages.Add(new SessionQueuedMessage
            {
                Id = attemptedId,
                AgentSessionId = h.SessionId,
                Body = "/remote-control",
                Status = QueuedMessageStatus.Pending,
                Sequence = 3,
                Origin = QueuedMessageOrigin.Supervision,
                CreatedAt = DateTime.UtcNow,
                DeliveryAttempts = 1,
                LastDeliveryBaselineSequence = 4,
            });
            await db.SaveChangesAsync();
        }

        await h.Queue.CancelPendingRemoteControlAsync(h.SessionId, CancellationToken.None);
        await using var verify = h.CreateDb();
        var op = await verify.SessionQueuedMessages.SingleAsync(m => m.Id == operatorId);
        op.Status.ShouldBe(QueuedMessageStatus.Pending);
        var attempted = await verify.SessionQueuedMessages.SingleAsync(m => m.Id == attemptedId);
        attempted.Status.ShouldBe(QueuedMessageStatus.Pending);
        attempted.DeliveryAttempts.ShouldBe(1);
        attempted.LastDeliveryBaselineSequence.ShouldBe(4);
    }

    [Test]
    [Timeout(30_000)]
    public async Task C514_Boot_and_health_keep_their_explicit_origins(CancellationToken ct)
    {
        await using var h = await RemoteControlRecoveryHarness.CreateAsync();
        var boot = await h.ReserveAsync(QueuedMessageOrigin.System);
        await using (var db = h.CreateDb())
        {
            var row = await db.SessionQueuedMessages.SingleAsync(m => m.Id == boot);
            row.Origin.ShouldBe(QueuedMessageOrigin.System);
            row.MaintenanceSlotActive = false;
            await db.SaveChangesAsync();
        }

        var health = await h.ReserveAsync(QueuedMessageOrigin.Supervision);
        await using var verify = h.CreateDb();
        (await verify.SessionQueuedMessages.SingleAsync(m => m.Id == health))
            .Origin.ShouldBe(QueuedMessageOrigin.Supervision);
    }

    [Test]
    [Timeout(30_000)]
    public async Task C514_Arm_receipt_requires_observed_execution(CancellationToken ct)
    {
        await using var h = await RemoteControlRecoveryHarness.CreateAsync();
        await h.MarkWorkingAsync();
        var id = await h.ReserveAsync();
        await using (var db = h.CreateDb())
        {
            var row = await db.SessionQueuedMessages.SingleAsync(m => m.Id == id);
            row.MaintenanceResult.ShouldBe(RemoteControlArmResult.Requested);
            row.MaintenanceResult.ShouldNotBe(RemoteControlArmResult.ArmedObserved);
        }

        (await dbIncidents(h)).ShouldNotContain(AgentIncidentKind.RcReArmed);

        h.Probe.Armed = true;
        var suppressed = await h.ExecuteAsync(id!.Value, ct);
        suppressed.ShouldBe(RemoteControlArmResult.SuppressedAlreadyArmed);
        (await dbIncidents(h)).ShouldNotContain(AgentIncidentKind.RcReArmed);
    }

    [Test]
    [Timeout(30_000)]
    public async Task C514_Postflight_window_begins_at_execution(CancellationToken ct)
    {
        await using var h = await RemoteControlRecoveryHarness.CreateAsync();
        await h.ArmProbeAfterWriteAsync();
        var id = await h.ReserveAsync();
        await using (var db = h.CreateDb())
        {
            var row = await db.SessionQueuedMessages.SingleAsync(m => m.Id == id);
            row.CreatedAt = DateTime.UtcNow.AddMinutes(-10);
            await db.SaveChangesAsync();
        }

        var before = DateTime.UtcNow;
        await h.ExecuteAsync(id!.Value, ct);
        await using var verify = h.CreateDb();
        var executed = await verify.SessionQueuedMessages.SingleAsync(m => m.Id == id);
        executed.SubmissionStartedAt.ShouldNotBeNull();
        executed.SubmissionStartedAt!.Value.ShouldBeGreaterThan(before.AddSeconds(-2));
        executed.CreatedAt.ShouldBeLessThan(executed.SubmissionStartedAt.Value.AddMinutes(-1));
    }

    [Test]
    [Timeout(30_000)]
    public async Task C514_Maintenance_faults_reconcile_without_retyping(CancellationToken ct)
    {
        await using var h = await RemoteControlRecoveryHarness.CreateAsync();
        h.Adapter.ConditionalOutcomeOverride = ConditionalInputOutcomes.Unknown;
        await h.ReserveAndExecuteAsync(ct: ct);
        var bodies = h.Adapter.ConditionalInputs.Count(i => i == "/remote-control");
        bodies.ShouldBe(1);
        h.Adapter.ConditionalOutcomeOverride = null;
        h.Adapter.ConditionalInputs.Clear();
        await h.Queue.FlushSessionAsync(h.SessionId, CancellationToken.None);
        h.Adapter.ConditionalInputs.ShouldBeEmpty();
    }

    private static async Task<List<AgentIncidentKind>> dbIncidents(RemoteControlRecoveryHarness h)
    {
        await using var db = h.CreateDb();
        return await db.AgentIncidents
            .Where(i => i.SessionId == h.SessionId)
            .Select(i => i.Kind)
            .ToListAsync();
    }

    /// <summary>
    /// CARD-0514 R-13: a recording HTTP handler FORWARDS the conditional operation to the child and
    /// then loses its reply. The bytes landed; the server cannot know that, so the outcome is
    /// Unknown at the transport and ArmUnconfirmed on the request, and it stays there. Neither the
    /// missing acknowledgement, nor a snapshot read failure, nor a probe that later reports armed
    /// authorizes a repeat or a verification in that generation — only a new generation reopens the
    /// slot.
    /// </summary>
    [Test]
    [Timeout(30_000)]
    public async Task C514_Lost_write_reply_is_unknown_until_observed(CancellationToken ct)
    {
        var sessionId = Guid.NewGuid();
        var generation = SessionGeneration.Normalize(DateTime.UtcNow);
        var child = new List<string>();
        var handler = new RecordingLostReplyHandler(request =>
        {
            // The child really takes the bytes; only the reply is lost on the way back.
            child.Add(request.Input);
            return new RunnerConditionalInputResult(
                sessionId, ConditionalInputOutcomes.Written, generation, request.ExpectedLastSequence + 1);
        });
        var transport = new SessionRunnerHttpClient(
            new HttpClient(handler),
            new SingleClientFactory(),
            Options.Create(new SessionRunnerSettings { BaseUrl = "http://runner.test" }));

        var write = await transport.SendConditionalInputAsync(
            sessionId,
            new RunnerConditionalInputRequest(generation, 7, "/remote-control"),
            CancellationToken.None);

        write.Outcome.ShouldBe(ConditionalInputOutcomes.Unknown, string.Join(" | ", handler.Faults));
        child.ShouldBe(["/remote-control"], "a lost reply does not un-write the bytes");
        handler.Forwarded.Count.ShouldBe(1, "a lost reply is not a retry signal");

        // What that Unknown means for the request, on the production recovery graph.
        await using var h = await RemoteControlRecoveryHarness.CreateAsync();
        h.Adapter.ConditionalOutcomeOverride = ConditionalInputOutcomes.Unknown;
        (await h.ReserveAndExecuteAsync(ct: ct)).ShouldBe(RemoteControlArmResult.ArmUnconfirmed);
        h.Adapter.ConditionalInputs.Count(i => i == "/remote-control").ShouldBe(1);

        Guid rowId;
        await using (var db = h.CreateDb())
        {
            var row = await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId);
            row.MaintenanceResult.ShouldBe(RemoteControlArmResult.ArmUnconfirmed);
            row.SubmissionStartedAt.ShouldNotBeNull("intent is committed before the possible write");
            rowId = row.Id;
        }

        h.Adapter.ConditionalOutcomeOverride = null;

        // A screen that cannot be read is Unknown, not an empty screen, and not verification.
        h.Runner.HangSnapshot = true;
        h.Runner.HangDelay = TimeSpan.FromSeconds(5);
        (await h.ReserveAsync()).ShouldBeNull("an unresolved possible write blocks the next arm");
        h.Runner.HangSnapshot = false;

        // Absence of bridge data is not authority either way.
        h.Probe.StateFileFound = false;
        (await h.ReserveAsync()).ShouldBeNull();

        // Nor is a probe that now reports armed: it cannot say WHICH write armed it.
        h.Probe.StateFileFound = true;
        h.Probe.Armed = true;
        (await h.ReserveAsync()).ShouldBeNull();
        h.Adapter.ConditionalInputs.Count(i => i == "/remote-control")
            .ShouldBe(1, "no second automatic arm in this generation");
        await using (var db = h.CreateDb())
            (await db.SessionQueuedMessages.SingleAsync(m => m.Id == rowId))
                .MaintenanceResult.ShouldBe(RemoteControlArmResult.ArmUnconfirmed);

        // A proven replacement generation ends the old authority, so a fresh slot may open.
        await h.ReplaceGenerationAsync();
        (await h.ReserveAsync()).ShouldNotBeNull("the veto is generation-scoped, not permanent");
    }

    private sealed class SingleClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    /// <summary>
    /// Records the conditional operation and FORWARDS it (so the child really receives the bytes),
    /// then drops the reply — the shape where an acknowledgement never comes back but the write is
    /// not undone.
    /// </summary>
    private sealed class RecordingLostReplyHandler(
        Func<RunnerConditionalInputRequest, RunnerConditionalInputResult> forward) : HttpMessageHandler
    {
        public List<RunnerConditionalInputRequest> Forwarded { get; } = [];
        public List<string> Faults { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RunnerConditionalInputRequest? body;
            try
            {
                request.RequestUri!.AbsolutePath.ShouldEndWith("/conditional-input");
                body = await request.Content!.ReadFromJsonAsync<RunnerConditionalInputRequest>(
                    new JsonSerializerOptions(JsonSerializerDefaults.Web), cancellationToken);
                forward(body!);
            }
            catch (Exception ex)
            {
                Faults.Add(ex.ToString());
                throw;
            }

            Forwarded.Add(body!);
            throw new HttpRequestException("the reply was lost after the write");
        }
    }
}
