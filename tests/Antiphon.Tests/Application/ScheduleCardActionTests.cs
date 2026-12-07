using System.Data.Common;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Antiphon.Server.Composition;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.Pty;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Files;
using Antiphon.Server.Infrastructure.WorkspaceHooks;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0057 S4 — card-kind fire arm, spend acknowledgement, skip reasons, last-word.
/// Isolated schema: last-word drives the global evidence sweep.
/// </summary>
[Category("Integration")]
[NotInParallel]
public class ScheduleCardActionTests
{
    [Test]
    public async Task start_none_moves_through_apply_automated_move_with_actor_scheduler_and_sets_the_hold()
    {
        await using var world = await World.CreateAsync();
        var card = await world.SeedCardAsync(CardStatus.Backlog);
        var schedule = await world.SeedDueCardAsync(card.Id, CardStatus.InProgress, ScheduleStart.None);

        await world.ClaimAndFireAsync(schedule.Id);

        var moved = await world.ReadCardAsync(card.Id);
        moved.Status.ShouldBe(CardStatus.InProgress);
        moved.AutoDispatchHeldAt.ShouldNotBeNull();
        (await world.SessionCountForAsync(card.Id)).ShouldBe(0);

        var revision = await world.LatestMoveAsync(card.Id);
        revision.EditedBy.ShouldBe("scheduler");
        revision.ToStatus.ShouldBe(CardStatus.InProgress);

        var fire = (await world.FiresAsync(schedule.Id)).ShouldHaveSingleItem();
        fire.Outcome.ShouldBe(ScheduleFireOutcome.Moved);
    }

    private static CreateScheduleRequest DelegateSchedule(bool acceptSpend, bool skipIfPreviousOpen = false) => new(
        Name: "weekly review",
        Kind: ScheduleKind.Delegate,
        Repeat: ScheduleRepeat.Interval,
        EveryMinutes: 10_080,
        AnchorAt: DateTime.UtcNow.AddDays(1),
        CreatedBy: "operator",
        AcceptSpend: acceptSpend,
        Delegate: new CreateAgentTaskRequest("Review last week's merged changes.", Title: "Weekly review", Role: AgentTaskRole.Review,
            WorkingDirectory: DelegateScriptRunner.RepoRoot),
        SkipIfPreviousOpen: skipIfPreviousOpen);

    [Test]
    public async Task delegate_fire_creates_the_task_records_its_id_and_skips_while_it_is_open()
    {
        var delegates = new FakeScheduledDelegates();
        await using var world = await World.CreateAsync(delegates: delegates);
        var created = await world.Schedules.CreateAsync(DelegateSchedule(acceptSpend: true, skipIfPreviousOpen: true), CancellationToken.None);

        await world.FireNowAndRunAsync(created.Id);
        var first = (await world.FiresAsync(created.Id)).ShouldHaveSingleItem();
        first.Outcome.ShouldBe(ScheduleFireOutcome.Delegated);
        first.CreatedTaskId.ShouldBe(delegates.Created.ShouldHaveSingleItem().Id);
        delegates.Created[0].Request.Role.ShouldBe(AgentTaskRole.Review);

        await world.FireNowAndRunAsync(created.Id);
        var second = (await world.FiresAsync(created.Id))[^1];
        second.Outcome.ShouldBe(ScheduleFireOutcome.SkippedPreviousOpen);
        second.Detail!.ShouldContain(first.CreatedTaskId!.Value.ToString("D"));
        delegates.Created.Count.ShouldBe(1, "the previous fire's task is still open");

        delegates.OpenTasks.Clear();
        await world.FireNowAndRunAsync(created.Id);
        (await world.FiresAsync(created.Id))[^1].Outcome.ShouldBe(ScheduleFireOutcome.Delegated);
        delegates.Created.Count.ShouldBe(2);
    }

    [Test]
    public async Task legacy_delegate_at_the_absolute_cap_defers_until_the_next_occurrence()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero));
        await using var world = await World.CreateAsync(realDelegates: true, maxOpenTasks: 1, clock: clock);
        var request = DelegateSchedule(acceptSpend: true) with
        {
            EveryMinutes = 60,
            AnchorAt = clock.GetUtcNow().UtcDateTime.AddHours(1),
        };
        var openTaskId = await world.CreateManualTaskAsync(request.Delegate! with
        {
            Goal = "Already occupying the absolute cap",
            Title = "Occupied seat",
            Role = AgentTaskRole.Plan,
            Workspace = WorkspaceMode.Shared,
        });
        var scheduledTask = request.Delegate! with { Role = AgentTaskRole.Code, Workspace = WorkspaceMode.Shared };
        var schedule = await world.SeedLegacyDelegateAsync(request with { Delegate = scheduledTask },
            scheduledTask with { IgnoreConcurrencyLimit = true });

        clock.Advance(TimeSpan.FromHours(1));
        await world.ClaimAndFireAsync(schedule.Id);

        var fire = (await world.FiresAsync(schedule.Id)).ShouldHaveSingleItem();
        fire.Outcome.ShouldBe(ScheduleFireOutcome.Refused);
        var shortId = openTaskId.ToString("N")[..8];
        fire.Detail.ShouldBe($"concurrency_limit: 1 task already in flight (limit 1): {shortId}"
            + " Plan Queued. Re-send with ignoreConcurrencyLimit=true only when axis=absolute and no listed "
            + "occupant is in the stage you are dispatching; a same-stage collision defers.");
        fire.CreatedTaskId.ShouldBeNull();
        (await world.TasksAsync()).ShouldHaveSingleItem().Id.ShouldBe(openTaskId);
        var afterRefusal = await world.ReloadScheduleAsync(schedule.Id);
        afterRefusal.Enabled.ShouldBeTrue();
        afterRefusal.NextFireAt.ShouldBe(clock.GetUtcNow().UtcDateTime.AddHours(1));

        await world.SetTaskStatusAsync(openTaskId, AgentTaskStatus.Succeeded);
        await world.ClaimAndFireAsync(schedule.Id);
        (await world.FiresAsync(schedule.Id)).ShouldHaveSingleItem();
        (await world.TasksAsync()).ShouldHaveSingleItem().Id.ShouldBe(openTaskId);

        clock.Advance(TimeSpan.FromHours(1));
        await world.ClaimAndFireAsync(schedule.Id);

        var fires = await world.FiresAsync(schedule.Id);
        fires.Count.ShouldBe(2);
        fires[1].Outcome.ShouldBe(ScheduleFireOutcome.Delegated, fires[1].Detail);
        var created = (await world.TasksAsync()).Where(task => task.Id != openTaskId).ShouldHaveSingleItem();
        fires[1].CreatedTaskId.ShouldBe(created.Id);
        created.Goal.ShouldBe(scheduledTask.Goal);
        created.Role.ShouldBe(scheduledTask.Role);
    }

    [Test]
    public async Task legacy_delegate_with_a_model_hold_override_still_records_the_model_refusal()
    {
        await using var world = await World.CreateAsync(realDelegates: true);
        var request = DelegateSchedule(acceptSpend: true);
        var scheduledTask = request.Delegate! with
        {
            Role = AgentTaskRole.Code,
            AgentKind = AgentKind.ClaudeCode,
            ModelLevel = AgentModelLevel.High,
            Workspace = WorkspaceMode.Shared,
        };
        await world.SeedModelHoldAsync(AgentKind.ClaudeCode, "opus");
        var schedule = await world.SeedLegacyDelegateAsync(request with { Delegate = scheduledTask },
            scheduledTask with { IgnoreModelDisabled = true });

        await world.FireNowAndRunAsync(schedule.Id);

        var fire = (await world.FiresAsync(schedule.Id)).ShouldHaveSingleItem();
        fire.Outcome.ShouldBe(ScheduleFireOutcome.Refused);
        fire.Detail!.ShouldStartWith("model_disabled:");
        fire.CreatedTaskId.ShouldBeNull();
        (await world.TasksAsync()).ShouldBeEmpty();
    }

    [Test]
    public async Task round_two_disables_a_legacy_delegate_before_its_next_due_sweep()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero));
        await using var world = await World.CreateAsync(realDelegates: true, clock: clock);
        var request = DelegateSchedule(acceptSpend: true) with
        {
            AnchorAt = clock.GetUtcNow().UtcDateTime.AddHours(1),
        };
        var schedule = await world.SeedLegacyDelegateAsync(request, request.Delegate! with { IgnoreConcurrencyLimit = true });

        var disabled = await world.Schedules.PatchAsync(schedule.Id,
            new PatchScheduleRequest(schedule.ConcurrencyToken, Enabled: false), CancellationToken.None);

        disabled.Enabled.ShouldBeFalse();
        disabled.SpendAcceptedAt.ShouldBe(schedule.SpendAcceptedAt);
        clock.Advance(TimeSpan.FromHours(1));
        await world.ClaimAndFireAsync(schedule.Id);
        (await world.FiresAsync(schedule.Id)).ShouldBeEmpty();
        (await world.TasksAsync()).ShouldBeEmpty();

        var refused = await Should.ThrowAsync<ValidationException>(() => world.Schedules.PatchAsync(schedule.Id,
            new PatchScheduleRequest(disabled.ConcurrencyToken, Enabled: true, AcceptSpend: true), CancellationToken.None));
        refused.Errors.Keys.ShouldContain("delegate.ignoreConcurrencyLimit");
        (await world.ReloadScheduleAsync(schedule.Id)).Enabled.ShouldBeFalse();
    }

    [Test]
    [Arguments("recurrence")]
    [Arguments("skipIfPreviousOpen")]
    public async Task mixed_disable_of_a_legacy_delegate_validates_the_stored_request(string edit)
    {
        await using var world = await World.CreateAsync(realDelegates: true);
        var request = DelegateSchedule(acceptSpend: true);
        var schedule = await world.SeedLegacyDelegateAsync(request, request.Delegate! with { IgnoreConcurrencyLimit = true });
        var before = await world.ReloadScheduleAsync(schedule.Id);
        var patch = edit == "recurrence"
            ? new PatchScheduleRequest(before.ConcurrencyToken, Enabled: false, EveryMinutes: 60)
            : new PatchScheduleRequest(before.ConcurrencyToken, Enabled: false, SkipIfPreviousOpen: true);

        var refused = await Should.ThrowAsync<ValidationException>(() =>
            world.Schedules.PatchAsync(schedule.Id, patch, CancellationToken.None));

        refused.StatusCode.ShouldBe(422);
        refused.Errors.Keys.ShouldContain("delegate.ignoreConcurrencyLimit");
        var after = await world.ReloadScheduleAsync(schedule.Id);
        after.Enabled.ShouldBeTrue();
        after.EveryMinutes.ShouldBe(before.EveryMinutes);
        after.NextFireAt.ShouldBe(before.NextFireAt);
        after.SkipIfPreviousOpen.ShouldBeFalse();
        after.DelegateRequestJson.ShouldBe(before.DelegateRequestJson);
        after.ConcurrencyToken.ShouldBe(before.ConcurrencyToken);
    }

    [Test]
    [Arguments("followUpOnTask")]
    [Arguments("role")]
    public async Task round_two_refuses_a_legacy_delegate_that_could_bypass_the_absolute_cap(string field)
    {
        await using var world = await World.CreateAsync(realDelegates: true, maxOpenTasks: 1);
        var request = DelegateSchedule(acceptSpend: true);
        var worker = request.Delegate! with { Role = AgentTaskRole.Code, Workspace = WorkspaceMode.Shared };
        var occupied = await world.CreateManualTaskAsync(worker with { Goal = "Occupy the absolute cap" });
        var stored = field == "followUpOnTask"
            ? worker with { FollowUpOnTask = (await world.SeedLiveFollowUpSourceAsync()).ToString("D") }
            : worker with { Role = AgentTaskRole.Check };
        var originalTaskIds = (await world.TasksAsync()).Select(task => task.Id).ToHashSet();
        originalTaskIds.ShouldContain(occupied);
        var schedule = await world.SeedLegacyDelegateAsync(request with { Delegate = worker }, stored);

        await world.FireNowAndRunAsync(schedule.Id);

        (await world.TasksAsync()).Select(task => task.Id).ToHashSet().SetEquals(originalTaskIds).ShouldBeTrue();
        var fire = (await world.FiresAsync(schedule.Id)).ShouldHaveSingleItem();
        fire.Outcome.ShouldBe(ScheduleFireOutcome.Refused, fire.Detail);
        fire.CreatedTaskId.ShouldBeNull();
        fire.Detail!.ShouldStartWith($"scheduled_delegate_request_invalid: delegate.{field}");
    }

    [Test]
    public async Task round_two_refuses_a_legacy_explicit_alias_forbidden_by_the_stage_pin()
    {
        await using var world = await World.CreateAsync(realDelegates: true);
        var request = DelegateSchedule(acceptSpend: true) with
        {
            Delegate = new CreateAgentTaskRequest("Plan on the permitted tier", Role: AgentTaskRole.Plan,
                AgentKind: AgentKind.ClaudeCode, ModelLevel: AgentModelLevel.High,
                Workspace: WorkspaceMode.Shared, WorkingDirectory: DelegateScriptRunner.RepoRoot),
        };
        var schedule = await world.SeedLegacyDelegateAsync(request, request.Delegate! with { Model = "fable" });
        await world.SeedRoutingPinAsync(new PutRoutingPinRequest(AgentTaskRole.Plan,
            Provenance: RoutingPinProvenance.Human, ForbiddenAliases: ["fable"], Reason: "Plan may use opus, never fable"));

        await world.FireNowAndRunAsync(schedule.Id);

        (await world.TasksAsync()).ShouldBeEmpty();
        var fire = (await world.FiresAsync(schedule.Id)).ShouldHaveSingleItem();
        fire.Outcome.ShouldBe(ScheduleFireOutcome.Refused, fire.Detail);
        fire.CreatedTaskId.ShouldBeNull();
        fire.Detail!.ShouldStartWith("scheduled_delegate_request_invalid: delegate.model");
    }

    [Test]
    [Arguments("stage prohibition")]
    [Arguments("stage pin")]
    [Arguments("Human card pin")]
    [Arguments("Auto card pin")]
    public async Task scheduled_delegate_refuses_a_routing_pin_and_admits_once_after_removal(string policy)
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var clock = new FakeTimeProvider(now.AddHours(-2));
        var launches = policy == "Human card pin" ? new DispatcherAdmissionFixture.RecordingSink() : null;
        await using var world = await World.CreateAsync(realDelegates: true, clock: clock, launchSink: launches);
        var card = await world.SeedCardAsync(CardStatus.Backlog);
        var schedule = await world.Schedules.CreateAsync(DelegateSchedule(acceptSpend: true) with
        {
            EveryMinutes = 60,
            AnchorAt = clock.GetUtcNow().UtcDateTime.AddHours(1),
            Delegate = new CreateAgentTaskRequest("Plan the scheduled work", Role: AgentTaskRole.Plan,
                Workspace: WorkspaceMode.Shared, Card: card.Id.ToString("D"),
                WorkingDirectory: launches is null ? DelegateScriptRunner.RepoRoot : world.WorkspaceDirectory),
        }, CancellationToken.None);

        Guid? autoCardPin = null;
        if (policy is "stage prohibition" or "Auto card pin")
        {
            // The standing agent has no TUI profile. Admission used to check fable even though
            // a fresh launch uses the task's High tier (opus).
            var agentId = await world.SeedAgentAsync(keepSix: false, modelId: "fable");
            autoCardPin = await world.SeedRoutingPinAsync(new PutRoutingPinRequest(AgentTaskRole.Plan,
                Card: card.Id.ToString("D"), Provenance: RoutingPinProvenance.Auto,
                AgentId: agentId, ModelLevel: AgentModelLevel.High));
        }
        if (policy == "Auto card pin")
            await world.SeedModelHoldAsync(AgentKind.ClaudeCode, "opus", clock.GetUtcNow().UtcDateTime.AddMinutes(90));

        var pin = policy == "Auto card pin" ? autoCardPin!.Value : await world.SeedRoutingPinAsync(policy switch
        {
            "stage prohibition" => new(AgentTaskRole.Plan, Provenance: RoutingPinProvenance.Human,
                ForbiddenAliases: ["opus"], Reason: "Plan may use fable, never opus"),
            "stage pin" => new(AgentTaskRole.Plan, Provenance: RoutingPinProvenance.Human,
                AgentKind: AgentKind.ClaudeCode, ModelLevel: AgentModelLevel.High, Reason: "Plan stage pin"),
            "Human card pin" => new(AgentTaskRole.Plan, Card: card.Id.ToString("D"),
                Provenance: RoutingPinProvenance.Human, Strength: RoutingPinStrength.Required,
                AgentKind: AgentKind.ClaudeCode, ModelLevel: AgentModelLevel.Frontier, Reason: "Plan this card on fable"),
            _ => throw new ArgumentOutOfRangeException(nameof(policy)),
        });

        clock.Advance(TimeSpan.FromHours(1));
        await world.ClaimAndFireAsync(schedule.Id);

        var refused = (await world.FiresAsync(schedule.Id)).ShouldHaveSingleItem();
        refused.Outcome.ShouldBe(ScheduleFireOutcome.Refused, refused.Detail);
        refused.Detail!.ShouldStartWith("routing_pin_applies:");
        refused.CreatedTaskId.ShouldBeNull();
        (await world.TasksAsync()).ShouldBeEmpty();
        var afterRefusal = await world.ReloadScheduleAsync(schedule.Id);
        afterRefusal.Enabled.ShouldBeTrue();
        afterRefusal.NextFireAt.ShouldBe(clock.GetUtcNow().UtcDateTime.AddHours(1));

        await world.ClearRoutingPinAsync(pin);
        if (autoCardPin is Guid autoPin && autoPin != pin)
            await world.ClearRoutingPinAsync(autoPin);
        await world.ClaimAndFireAsync(schedule.Id);
        (await world.FiresAsync(schedule.Id)).ShouldHaveSingleItem();
        (await world.TasksAsync()).ShouldBeEmpty();

        clock.Advance(TimeSpan.FromHours(1));
        await world.ClaimAndFireAsync(schedule.Id);
        await world.ClaimAndFireAsync(schedule.Id);

        var fires = await world.FiresAsync(schedule.Id);
        fires.Count.ShouldBe(2);
        fires[1].Outcome.ShouldBe(ScheduleFireOutcome.Delegated, fires[1].Detail);
        var created = (await world.TasksAsync()).ShouldHaveSingleItem();
        fires[1].CreatedTaskId.ShouldBe(created.Id);
        created.Role.ShouldBe(AgentTaskRole.Plan);
        created.CardId.ShouldBe(card.Id);

        if (launches is not null)
            await world.AssertFirstPromptAsync(created, launches);
    }

    [Test]
    public async Task scheduled_delegate_refuses_a_pin_committed_during_task_admission()
    {
        var probe = new BeforeCardAdmissionRead();
        await using var world = await World.CreateAsync(realDelegates: true, interceptor: probe);
        var card = await world.SeedCardAsync(CardStatus.Backlog);
        var schedule = await world.Schedules.CreateAsync(DelegateSchedule(acceptSpend: true) with
        {
            Delegate = new CreateAgentTaskRequest("Plan after the policy change", Role: AgentTaskRole.Plan,
                Workspace: WorkspaceMode.Shared, WorkingDirectory: DelegateScriptRunner.RepoRoot, Card: card.Id.ToString("D")),
        }, CancellationToken.None);

        // This database read sat between the scheduled pre-check and the ordinary pin resolver.
        // Wait for the pin write on a separate context to commit before letting admission continue.
        Guid? committedPin = null;
        probe.CommitPin = async () => committedPin = await world.SeedRoutingPinAsync(
            new PutRoutingPinRequest(AgentTaskRole.Plan, Card: card.Id.ToString("D"),
                Provenance: RoutingPinProvenance.Human, Strength: RoutingPinStrength.Required,
                AgentKind: AgentKind.ClaudeCode, ModelLevel: AgentModelLevel.Frontier));

        await world.FireNowAndRunAsync(schedule.Id);

        committedPin.ShouldNotBeNull();
        var refused = (await world.FiresAsync(schedule.Id)).ShouldHaveSingleItem();
        refused.Outcome.ShouldBe(ScheduleFireOutcome.Refused, refused.Detail);
        refused.Detail!.ShouldStartWith("routing_pin_applies:");
        refused.CreatedTaskId.ShouldBeNull();
        (await world.TasksAsync()).ShouldBeEmpty();
    }

    [Test]
    public async Task scheduled_delegate_and_outbound_conversion_both_commit_when_an_expired_pin_is_cleared()
    {
        var probe = new ConversionPinWriteBarrier();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var world = await World.CreateAsync(realDelegates: true, interceptor: probe, clock: clock);
        var schedule = await world.Schedules.CreateAsync(DelegateSchedule(acceptSpend: true) with
        {
            Delegate = new CreateAgentTaskRequest("Plan while a Custom pin expires", Role: AgentTaskRole.Plan,
                Workspace: WorkspaceMode.Shared, WorkingDirectory: DelegateScriptRunner.RepoRoot),
        }, CancellationToken.None);
        var pinId = await world.SeedRoutingPinAsync(new PutRoutingPinRequest(AgentTaskRole.Custom,
            Provenance: RoutingPinProvenance.Human, AgentKind: AgentKind.ClaudeCode, ModelLevel: AgentModelLevel.High,
            NotAfter: clock.GetUtcNow().AddMinutes(1)));
        clock.Advance(TimeSpan.FromMinutes(2));
        var deliveryId = await world.SeedOutboundConversionAsync();
        probe.Armed = true;

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var conversion = world.CreateOutboundConversionAsync(deliveryId, deadline.Token);
        var scheduled = FireWhenConversionHoldsPinWriteLockAsync();
        await Task.WhenAll(conversion, scheduled);

        var fire = (await world.FiresAsync(schedule.Id)).ShouldHaveSingleItem();
        fire.Outcome.ShouldBe(ScheduleFireOutcome.Delegated, fire.Detail);
        var tasks = await world.TasksAsync();
        tasks.Count.ShouldBe(2);
        var plan = tasks.Where(t => t.Role == AgentTaskRole.Plan).ShouldHaveSingleItem();
        fire.CreatedTaskId.ShouldBe(plan.Id);
        var worker = tasks.Where(t => t.Role == AgentTaskRole.Custom).ShouldHaveSingleItem();
        worker.Id.ShouldBe(await conversion);
        worker.OutboundDeliveryId.ShouldBe(deliveryId);
        await world.AssertConversionCommittedAsync(deliveryId, worker.Id, pinId);

        async Task FireWhenConversionHoldsPinWriteLockAsync()
        {
            await probe.ConversionHasPinWriteLock.Task.WaitAsync(deadline.Token);
            await world.FireNowAndRunAsync(schedule.Id, deadline.Token);
        }
    }

    [Test]
    public async Task scheduled_admission_retries_the_same_one_shot_after_a_real_lock_timeout()
    {
        var clock = new AdmissionRetryClock();
        var probe = new AdmissionLockProbe();
        await using var world = await World.CreateAsync(realDelegates: true, interceptor: probe, clock: clock);
        var schedule = await world.CreateDueOneShotDelegateAsync(clock);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        await using var blocker = new NpgsqlConnection(world.ConnectionString);
        await blocker.OpenAsync(ct);
        await using var held = await blocker.BeginTransactionAsync(ct);
        await using var command = new NpgsqlCommand("LOCK TABLE \"RoutingPins\" IN ROW EXCLUSIVE MODE", blocker, held);
        await command.ExecuteNonQueryAsync(ct);

        var firing = world.RunDueOneShotDelegateAsync(schedule.Id, ct);
        try
        {
            var delay = await clock.RetryDelayAsync(firing, ct);
            (await world.TasksAsync()).ShouldBeEmpty();
            probe.LockTimeouts.ShouldBe(1);
            if (delay is { } retry)
            {
                var claimed = (await world.FiresAsync(schedule.Id)).ShouldHaveSingleItem();
                claimed.Outcome.ShouldBe(ScheduleFireOutcome.Claimed, claimed.Detail);
                claimed.CreatedTaskId.ShouldBeNull();
                claimed.CompletedAt.ShouldBeNull();
                retry.ShouldBe(TimeSpan.FromSeconds(2));
                await held.RollbackAsync(ct);
                clock.Advance(retry);
            }

            await firing;
            await world.AssertOneShotDelegatedAsync(schedule.Id);
            probe.Attempts.ShouldBe(2);
        }
        finally
        {
            await deadline.CancelAsync();
            await firing;
        }
    }

    [Test]
    public async Task scheduled_admission_exhausts_retries_and_surfaces_admission_busy()
    {
        var clock = new AdmissionRetryClock();
        var probe = new AdmissionLockProbe();
        await using var world = await World.CreateAsync(realDelegates: true, interceptor: probe, clock: clock);
        var schedule = await world.CreateDueOneShotDelegateAsync(clock);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        await using var blocker = new NpgsqlConnection(world.ConnectionString);
        await blocker.OpenAsync(ct);
        await using var held = await blocker.BeginTransactionAsync(ct);
        await using var command = new NpgsqlCommand("LOCK TABLE \"RoutingPins\" IN ROW EXCLUSIVE MODE", blocker, held);
        await command.ExecuteNonQueryAsync(ct);

        var firing = world.RunDueOneShotDelegateAsync(schedule.Id, ct);
        try
        {
            foreach (var seconds in new[] { 2, 10, 30 })
            {
                if (await clock.RetryDelayAsync(firing, ct) is not { } delay)
                    break;

                delay.ShouldBe(TimeSpan.FromSeconds(seconds));
                clock.Advance(delay);
            }

            await firing;
            var failed = (await world.FiresAsync(schedule.Id)).ShouldHaveSingleItem();
            failed.FireNumber.ShouldBe(1);
            failed.Outcome.ShouldBe(ScheduleFireOutcome.Failed);
            failed.Detail!.ShouldStartWith("admission_busy:");
            failed.CompletedAt.ShouldNotBeNull();
            failed.CreatedTaskId.ShouldBeNull();
            (await world.TasksAsync()).ShouldBeEmpty();
            var item = await world.MisfireAsync(schedule.Name, ct);
            item.Evidence.ShouldBe(failed.Detail);

            clock.Advance(TimeSpan.FromMinutes(1));
            (await world.Schedules.ClaimDueAsync(ct)).ShouldBe(0);
            world.Queue.TryDequeue(out _).ShouldBeFalse();
            probe.Attempts.ShouldBe(4);
            probe.LockTimeouts.ShouldBe(4);
        }
        finally
        {
            await deadline.CancelAsync();
            await firing;
        }
    }

    [Test]
    public async Task scheduled_admission_rechecks_routing_pins_after_a_failed_attempt()
    {
        var clock = new AdmissionRetryClock();
        var probe = new AdmissionLockProbe();
        await using var world = await World.CreateAsync(realDelegates: true, interceptor: probe, clock: clock);
        var schedule = await world.CreateDueOneShotDelegateAsync(clock);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        await using var blocker = new NpgsqlConnection(world.ConnectionString);
        await blocker.OpenAsync(ct);
        await using var held = await blocker.BeginTransactionAsync(ct);
        await using var command = new NpgsqlCommand("LOCK TABLE \"RoutingPins\" IN ROW EXCLUSIVE MODE", blocker, held);
        await command.ExecuteNonQueryAsync(ct);

        var firing = world.RunDueOneShotDelegateAsync(schedule.Id, ct);
        try
        {
            if (await clock.RetryDelayAsync(firing, ct) is { } delay)
            {
                await held.RollbackAsync(ct);
                await world.SeedRoutingPinAsync(new PutRoutingPinRequest(AgentTaskRole.Plan,
                    Provenance: RoutingPinProvenance.Human, ForbiddenAliases: ["opus"], Reason: "New Plan prohibition"));
                clock.Advance(delay);
            }

            await firing;
            var refused = (await world.FiresAsync(schedule.Id)).ShouldHaveSingleItem();
            refused.FireNumber.ShouldBe(1);
            refused.Outcome.ShouldBe(ScheduleFireOutcome.Refused, refused.Detail);
            refused.Detail!.ShouldStartWith("routing_pin_applies:");
            refused.CreatedTaskId.ShouldBeNull();
            (await world.TasksAsync()).ShouldBeEmpty();
            probe.LockTimeouts.ShouldBe(1);
        }
        finally
        {
            await deadline.CancelAsync();
            await firing;
        }
    }

    [Test]
    public async Task scheduled_admission_retries_postgres_deadlock_after_rollback()
    {
        var clock = new AdmissionRetryClock();
        var probe = new AdmissionLockProbe(injectDeadlock: true);
        await using var world = await World.CreateAsync(realDelegates: true, interceptor: probe, clock: clock);
        var schedule = await world.CreateDueOneShotDelegateAsync(clock);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;

        var firing = world.RunDueOneShotDelegateAsync(schedule.Id, ct);
        try
        {
            if (await clock.RetryDelayAsync(firing, ct) is { } delay)
            {
                (await world.TasksAsync()).ShouldBeEmpty();
                clock.Advance(delay);
            }

            await firing;
            await world.AssertOneShotDelegatedAsync(schedule.Id);
            probe.Deadlocks.ShouldBe(1);
            probe.Attempts.ShouldBe(2);
        }
        finally
        {
            await deadline.CancelAsync();
            await firing;
        }
    }

    [Test]
    public async Task scheduled_admission_does_not_retry_a_lost_commit_ack()
    {
        var probe = new AdmissionLockProbe(loseCommitAck: true);
        await using var world = await World.CreateAsync(realDelegates: true, interceptor: probe);
        var schedule = await world.Schedules.CreateAsync(DelegateSchedule(acceptSpend: true), CancellationToken.None);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await world.FireNowAndRunAsync(schedule.Id, deadline.Token);

        probe.LostCommitAcks.ShouldBe(1);
        probe.Attempts.ShouldBe(1);
        var failed = (await world.FiresAsync(schedule.Id)).ShouldHaveSingleItem();
        failed.Outcome.ShouldBe(ScheduleFireOutcome.Failed);
        failed.Detail!.ShouldContain("injected lost task commit acknowledgment");
        failed.CompletedAt.ShouldNotBeNull();
        failed.CreatedTaskId.ShouldBeNull();
        (await world.TasksAsync()).ShouldHaveSingleItem();
        world.Queue.TryDequeue(out _).ShouldBeFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task delegate_save_rejects_a_pinned_stage(bool patch)
    {
        await using var world = await World.CreateAsync(realDelegates: true);
        var request = DelegateSchedule(acceptSpend: true);
        request = request with { Delegate = request.Delegate! with { Role = AgentTaskRole.Plan } };
        var existing = patch ? await world.Schedules.CreateAsync(request, CancellationToken.None) : null;
        await world.SeedRoutingPinAsync(new PutRoutingPinRequest(AgentTaskRole.Plan,
            Provenance: RoutingPinProvenance.Human, ForbiddenAliases: ["opus"], Reason: "Plan stage model policy"));

        var refused = await Should.ThrowAsync<ValidationException>(() => existing is null
            ? world.Schedules.CreateAsync(request, CancellationToken.None)
            : world.Schedules.PatchAsync(existing.Id,
                new PatchScheduleRequest(existing.ConcurrencyToken, EveryMinutes: 60), CancellationToken.None));

        refused.StatusCode.ShouldBe(422);
        refused.Errors["delegate.role"].ShouldHaveSingleItem().ShouldContain("routing pin");
        if (existing is not null)
        {
            var after = await world.ReloadScheduleAsync(existing.Id);
            after.EveryMinutes.ShouldBe(request.EveryMinutes);
            after.ConcurrencyToken.ShouldBe(existing.ConcurrencyToken);
            var disabled = await world.Schedules.PatchAsync(existing.Id,
                new PatchScheduleRequest(existing.ConcurrencyToken, Enabled: false), CancellationToken.None);
            disabled.Enabled.ShouldBeFalse();
        }
    }

    [Test]
    public async Task manual_task_creation_can_use_a_Human_card_pin_under_a_stage_prohibition()
    {
        await using var world = await World.CreateAsync(realDelegates: true);
        var card = await world.SeedCardAsync(CardStatus.Backlog);
        await world.SeedRoutingPinAsync(new PutRoutingPinRequest(AgentTaskRole.Plan,
            Provenance: RoutingPinProvenance.Human, ForbiddenAliases: ["fable"], Reason: "Plan stage model policy"));
        var pin = await world.SeedRoutingPinAsync(new PutRoutingPinRequest(AgentTaskRole.Plan, Card: card.Id.ToString("D"),
            Provenance: RoutingPinProvenance.Human, Strength: RoutingPinStrength.Required,
            Reason: "Plan this card on fable, then opus",
            Candidates: [new(AgentKind.ClaudeCode, AgentModelLevel.Frontier), new(AgentKind.ClaudeCode, AgentModelLevel.High)]));

        var taskId = await world.CreateManualTaskAsync(new CreateAgentTaskRequest("Plan this card", Role: AgentTaskRole.Plan,
            Workspace: WorkspaceMode.Shared, WorkingDirectory: DelegateScriptRunner.RepoRoot, Card: card.Id.ToString("D")));

        var created = (await world.TasksAsync()).ShouldHaveSingleItem();
        created.Id.ShouldBe(taskId);
        created.RoutingPinId.ShouldBe(pin);
        created.AgentKind.ShouldBe(AgentKind.ClaudeCode);
        created.ModelLevel.ShouldBe(AgentModelLevel.Frontier);
    }

    [Test]
    public async Task round_two_refuses_an_exhausted_chain_and_retries_at_the_next_occurrence()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero));
        await using var world = await World.CreateAsync(realDelegates: true, clock: clock);
        var request = DelegateSchedule(acceptSpend: true, skipIfPreviousOpen: true) with
        {
            EveryMinutes = 60,
            AnchorAt = clock.GetUtcNow().UtcDateTime.AddHours(1),
            Delegate = new CreateAgentTaskRequest("Plan once a model is available", Role: AgentTaskRole.Plan,
                Workspace: WorkspaceMode.Shared, WorkingDirectory: DelegateScriptRunner.RepoRoot, Complexity: TaskComplexity.Hard),
        };
        await world.SeedComplexityChainAsync(TaskComplexity.Hard,
            new(AgentKind.ClaudeCode, AgentModelLevel.Frontier), new(AgentKind.ClaudeCode, AgentModelLevel.High));
        await world.SeedModelHoldAsync(AgentKind.ClaudeCode, "fable", clock.GetUtcNow().UtcDateTime.AddMinutes(90));
        await world.SeedModelHoldAsync(AgentKind.ClaudeCode, "opus");
        var schedule = await world.Schedules.CreateAsync(request, CancellationToken.None);

        clock.Advance(TimeSpan.FromHours(1));
        await world.ClaimAndFireAsync(schedule.Id);

        (await world.TasksAsync()).ShouldBeEmpty();
        var refused = (await world.FiresAsync(schedule.Id)).ShouldHaveSingleItem();
        refused.Outcome.ShouldBe(ScheduleFireOutcome.Refused, refused.Detail);
        refused.CreatedTaskId.ShouldBeNull();
        refused.Detail!.ShouldStartWith("routing_exhausted:");
        (await world.ReloadScheduleAsync(schedule.Id)).NextFireAt.ShouldBe(clock.GetUtcNow().UtcDateTime.AddHours(1));

        clock.Advance(TimeSpan.FromHours(1));
        await world.ClaimAndFireAsync(schedule.Id);

        var fires = await world.FiresAsync(schedule.Id);
        fires.Count.ShouldBe(2);
        fires[1].Outcome.ShouldBe(ScheduleFireOutcome.Delegated, fires[1].Detail);
        fires[1].CreatedTaskId.ShouldBe((await world.TasksAsync()).ShouldHaveSingleItem().Id);
    }

    [Test]
    [Arguments("role", AgentTaskRole.Check)]
    [Arguments("role", AgentTaskRole.Distill)]
    [Arguments("role", AgentTaskRole.Diagnose)]
    [Arguments("role", (AgentTaskRole)999)]
    [Arguments("kind", AgentTaskRole.Code)]
    [Arguments("followUpOnTask", AgentTaskRole.Code)]
    [Arguments("model", AgentTaskRole.Code)]
    [Arguments("agent", AgentTaskRole.Code)]
    [Arguments("agentId", AgentTaskRole.Code)]
    public async Task round_two_rejects_non_plain_workers_on_create_and_patch(string field, AgentTaskRole role)
    {
        await using var world = await World.CreateAsync();
        var request = DelegateSchedule(acceptSpend: true);
        var task = request.Delegate!;
        var invalid = field switch
        {
            "role" => task with { Role = role },
            "kind" => task with { Kind = AgentTaskKind.Orchestrator },
            "followUpOnTask" => task with { FollowUpOnTask = Guid.NewGuid().ToString("D") },
            "model" => task with { Model = "fable" },
            "agent" => task with { Agent = "standing" },
            "agentId" => task with { AgentId = Guid.NewGuid() },
            _ => throw new ArgumentOutOfRangeException(nameof(field)),
        };
        var created = await world.Schedules.CreateAsync(request, CancellationToken.None);

        var patchRefusal = await Should.ThrowAsync<ValidationException>(() => world.Schedules.PatchAsync(created.Id,
            new PatchScheduleRequest(created.ConcurrencyToken, Enabled: false, Delegate: invalid, AcceptSpend: true),
            CancellationToken.None));
        patchRefusal.StatusCode.ShouldBe(422);
        patchRefusal.Errors.Keys.ShouldContain($"delegate.{field}");
        (await world.ReloadScheduleAsync(created.Id)).ConcurrencyToken.ShouldBe(created.ConcurrencyToken);

        var createRefusal = await Should.ThrowAsync<ValidationException>(() =>
            world.Schedules.CreateAsync(request with { Delegate = invalid }, CancellationToken.None));
        createRefusal.StatusCode.ShouldBe(422);
        createRefusal.Errors.Keys.ShouldContain($"delegate.{field}");
    }

    [Test]
    [Arguments("ignoreConcurrencyLimit")]
    [Arguments("ignoreSubscriptionQuota")]
    [Arguments("ignoreModelDisabled")]
    [Arguments("ignoreRoutingPin")]
    [Arguments("allowUnauthenticatedProvider")]
    public async Task delegate_create_rejects_manual_admission_overrides(string field)
    {
        await using var world = await World.CreateAsync();
        var request = DelegateSchedule(acceptSpend: true);
        var refused = await Should.ThrowAsync<ValidationException>(() => world.Schedules.CreateAsync(
            request with { Delegate = WithAdmissionOverride(request.Delegate!, field) }, CancellationToken.None));

        refused.StatusCode.ShouldBe(422);
        refused.Errors.Keys.ShouldContain($"delegate.{field}");
    }

    [Test]
    [Arguments("ignoreConcurrencyLimit")]
    [Arguments("ignoreSubscriptionQuota")]
    [Arguments("ignoreModelDisabled")]
    [Arguments("ignoreRoutingPin")]
    [Arguments("allowUnauthenticatedProvider")]
    public async Task delegate_patch_rejects_manual_admission_overrides(string field)
    {
        await using var world = await World.CreateAsync();
        var request = DelegateSchedule(acceptSpend: true);
        var created = await world.Schedules.CreateAsync(request, CancellationToken.None);
        var refused = await Should.ThrowAsync<ValidationException>(() => world.Schedules.PatchAsync(created.Id,
            new PatchScheduleRequest(created.ConcurrencyToken,
                Delegate: WithAdmissionOverride(request.Delegate!, field), AcceptSpend: true), CancellationToken.None));

        refused.StatusCode.ShouldBe(422);
        refused.Errors.Keys.ShouldContain($"delegate.{field}");
        (await world.ReloadScheduleAsync(created.Id)).ConcurrencyToken.ShouldBe(created.ConcurrencyToken);
    }

    private static CreateAgentTaskRequest WithAdmissionOverride(CreateAgentTaskRequest request, string field) => field switch
    {
        "ignoreConcurrencyLimit" => request with { IgnoreConcurrencyLimit = true },
        "ignoreSubscriptionQuota" => request with { IgnoreSubscriptionQuota = true },
        "ignoreModelDisabled" => request with { IgnoreModelDisabled = true },
        "ignoreRoutingPin" => request with { IgnoreRoutingPin = true },
        "allowUnauthenticatedProvider" => request with { AllowUnauthenticatedProvider = true },
        _ => throw new ArgumentOutOfRangeException(nameof(field)),
    };

    [Test]
    public async Task delegate_fire_through_the_real_adapter_creates_the_task_and_a_blocked_task_counts_as_open()
    {
        // GitHub #98 (CARD-2192): the production ScheduledDelegates over AgentTaskService, not the fake.
        await using var world = await World.CreateAsync(realDelegates: true);
        var request = DelegateSchedule(acceptSpend: true, skipIfPreviousOpen: true) with
        {
            Delegate = new CreateAgentTaskRequest("c2192 scheduled real-adapter task", Title: "c2192 real adapter", Role: AgentTaskRole.Code,
                Workspace: WorkspaceMode.Worktree, WorkingDirectory: DelegateScriptRunner.RepoRoot),
        };
        var created = await world.Schedules.CreateAsync(request, CancellationToken.None);

        await world.FireNowAndRunAsync(created.Id);
        var first = (await world.FiresAsync(created.Id)).ShouldHaveSingleItem();
        first.Outcome.ShouldBe(ScheduleFireOutcome.Delegated, first.Detail);
        var task = (await world.TasksAsync()).ShouldHaveSingleItem();
        first.CreatedTaskId.ShouldBe(task.Id);
        task.Goal.ShouldBe("c2192 scheduled real-adapter task");
        task.Role.ShouldBe(AgentTaskRole.Code);

        await world.SetTaskStatusAsync(task.Id, AgentTaskStatus.Blocked);
        await world.FireNowAndRunAsync(created.Id);
        (await world.FiresAsync(created.Id))[^1].Outcome.ShouldBe(ScheduleFireOutcome.SkippedPreviousOpen, "a Blocked task is still open");

        await world.SetTaskStatusAsync(task.Id, AgentTaskStatus.Succeeded);
        await world.FireNowAndRunAsync(created.Id);
        (await world.FiresAsync(created.Id))[^1].Outcome.ShouldBe(ScheduleFireOutcome.Delegated);
        (await world.TasksAsync()).Count.ShouldBe(2);
    }

    [Test]
    public async Task a_failed_task_create_leaves_no_task_behind_when_the_fire_records_its_failure()
    {
        // GitHub #98 (CARD-2194): the create runs in its own scope, so rows a failed create added are never saved by the
        // schedule's own fire record.
        var failOnce = new FailFirstTaskSave();
        await using var world = await World.CreateAsync(realDelegates: true, interceptor: failOnce);
        var request = DelegateSchedule(acceptSpend: true) with
        {
            Delegate = new CreateAgentTaskRequest("c2194 failing create", Role: AgentTaskRole.Code,
                Workspace: WorkspaceMode.Worktree, WorkingDirectory: DelegateScriptRunner.RepoRoot),
        };
        var created = await world.Schedules.CreateAsync(request, CancellationToken.None);

        await world.FireNowAndRunAsync(created.Id);

        failOnce.Fired.ShouldBeTrue("the injected save failure was hit");
        var fire = (await world.FiresAsync(created.Id)).ShouldHaveSingleItem();
        fire.Outcome.ShouldBeOneOf(ScheduleFireOutcome.Failed, ScheduleFireOutcome.Refused);
        fire.CreatedTaskId.ShouldBeNull();
        (await world.TasksAsync()).ShouldBeEmpty("the failed create's rows must not be written by the fire record's save");
    }

    [Test]
    public async Task delegate_patch_that_changes_the_task_request_or_re_enables_needs_a_fresh_accept_spend()
    {
        // GitHub #98 (CARD-2193).
        await using var world = await World.CreateAsync(delegates: new FakeScheduledDelegates());
        var created = await world.Schedules.CreateAsync(DelegateSchedule(acceptSpend: true), CancellationToken.None);
        var changed = created.Delegate! with { Role = AgentTaskRole.Code, AgentKind = AgentKind.Codex };

        var refused = await Should.ThrowAsync<SpendUnacknowledgedException>(() => world.Schedules.PatchAsync(created.Id,
            new PatchScheduleRequest(created.ConcurrencyToken, Delegate: changed), CancellationToken.None));
        refused.Preview.Spend.ShouldBe("immediate task");
        refused.Preview.Effect.ShouldContain("Code task");
        var unchanged = await world.ReloadScheduleAsync(created.Id);
        unchanged.DelegateRequestJson!.ShouldContain("\"Review\"", customMessage: "a refused patch changes nothing");
        unchanged.ConcurrencyToken.ShouldBe(created.ConcurrencyToken);

        var renamed = await world.Schedules.PatchAsync(created.Id,
            new PatchScheduleRequest(created.ConcurrencyToken, Name: "renamed weekly review"), CancellationToken.None);
        renamed.Name.ShouldBe("renamed weekly review", "a change that adds no spend needs no acceptance");

        var accepted = await world.Schedules.PatchAsync(created.Id,
            new PatchScheduleRequest(renamed.ConcurrencyToken, Delegate: changed, AcceptSpend: true), CancellationToken.None);
        accepted.Delegate!.Role.ShouldBe(AgentTaskRole.Code);
        accepted.SpendAcceptedAt.ShouldNotBeNull().ShouldBeGreaterThanOrEqualTo(created.SpendAcceptedAt!.Value);

        var disabled = await world.Schedules.PatchAsync(created.Id,
            new PatchScheduleRequest(accepted.ConcurrencyToken, Enabled: false), CancellationToken.None);
        await Should.ThrowAsync<SpendUnacknowledgedException>(() => world.Schedules.PatchAsync(created.Id,
            new PatchScheduleRequest(disabled.ConcurrencyToken, Enabled: true), CancellationToken.None));
        (await world.ReloadScheduleAsync(created.Id)).Enabled.ShouldBeFalse();
        var enabled = await world.Schedules.PatchAsync(created.Id,
            new PatchScheduleRequest(disabled.ConcurrencyToken, Enabled: true, AcceptSpend: true), CancellationToken.None);
        enabled.Enabled.ShouldBeTrue();
    }

    [Test]
    public async Task a_non_http_exception_at_a_delegate_fire_records_failed()
    {
        // GitHub #98 (CARD-2193).
        var delegates = new FakeScheduledDelegates { Refusal = new InvalidOperationException("c2193 boom") };
        await using var world = await World.CreateAsync(delegates: delegates);
        var created = await world.Schedules.CreateAsync(DelegateSchedule(acceptSpend: true), CancellationToken.None);

        await world.FireNowAndRunAsync(created.Id);

        var fire = (await world.FiresAsync(created.Id)).ShouldHaveSingleItem();
        fire.Outcome.ShouldBe(ScheduleFireOutcome.Failed);
        fire.Detail!.ShouldContain("c2193 boom");
        fire.CreatedTaskId.ShouldBeNull();
    }

    [Test]
    public async Task a_prompt_schedule_to_a_keep_six_orchestrator_previews_spend_possible()
    {
        // GitHub #98 (CARD-2193).
        await using var world = await World.CreateAsync(delegates: new FakeScheduledDelegates());
        var plain = await world.SeedAgentAsync(keepSix: false);
        var orchestrator = await world.SeedAgentAsync(keepSix: true);
        CreateScheduleRequest Prompt(Guid agent) => new(
            Name: "nudge", Kind: ScheduleKind.Prompt, Repeat: ScheduleRepeat.Once, FireAt: DateTime.UtcNow.AddHours(1),
            Agent: agent.ToString(), PromptText: "Check the board.");

        (await world.Schedules.PreviewRequestAsync(Prompt(plain), CancellationToken.None)).Spend.ShouldBe("none");
        var preview = await world.Schedules.PreviewRequestAsync(Prompt(orchestrator), CancellationToken.None);
        preview.Spend.ShouldBe("possible");
        preview.Warnings.ShouldContain(w => w.Contains("is an orchestrator"));
    }

    /// <summary>Throws on the first save that adds an agent task (CARD-2194), as a failed admission save would.</summary>
    private sealed class FailFirstTaskSave : SaveChangesInterceptor
    {
        public bool Fired { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!Fired && eventData.Context!.ChangeTracker.Entries<AgentTask>().Any(e => e.State == EntityState.Added))
            {
                Fired = true;
                throw new DbUpdateException("c2194 injected save failure");
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class BeforeCardAdmissionRead : DbCommandInterceptor
    {
        public Func<Task>? CommitPin { get; set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (CommitPin is { } commit
                && command.CommandText.Contains("FROM \"Cards\"", StringComparison.Ordinal)
                && command.CommandText.Contains("\"CodeVerificationPolicy\"", StringComparison.Ordinal))
            {
                CommitPin = null;
                await commit();
            }

            return result;
        }
    }

    private sealed class ConversionPinWriteBarrier : DbCommandInterceptor
    {
        public bool Armed { get; set; }
        public TaskCompletionSource ConversionHasPinWriteLock { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _scheduleRequestsPinLock = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _conversionReachedGate;

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText == "LOCK TABLE \"RoutingPins\" IN SHARE MODE")
            {
                _scheduleRequestsPinLock.SetResult();
            }
            else if (Armed && !_conversionReachedGate && command.CommandText.StartsWith("SELECT pg_advisory_xact_lock(hashtext(", StringComparison.Ordinal)
                && command.Parameters.Cast<DbParameter>().Any(p => Equals(p.Value, DelegationOpenGate.AdvisoryLockKey)))
            {
                _conversionReachedGate = true;
                // Inspect the conversion's own transaction before allowing it to request the gate.
                await using var locks = command.Connection!.CreateCommand();
                locks.Transaction = command.Transaction;
                locks.CommandText = """
                    SELECT EXISTS (SELECT 1 FROM pg_locks
                        WHERE pid = pg_backend_pid() AND relation = '"RoutingPins"'::regclass
                          AND mode = 'RowExclusiveLock' AND granted)
                    """;
                (await locks.ExecuteScalarAsync(cancellationToken)).ShouldBe(true);
                ConversionHasPinWriteLock.SetResult();
                await _scheduleRequestsPinLock.Task.WaitAsync(cancellationToken);
            }

            return result;
        }
    }

    private sealed class AdmissionRetryClock : FakeTimeProvider
    {
        private readonly Channel<TimeSpan> _timers = Channel.CreateUnbounded<TimeSpan>();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            _timers.Writer.TryWrite(dueTime);
            return timer;
        }

        public async Task<TimeSpan?> RetryDelayAsync(Task firing, CancellationToken ct)
        {
            var next = _timers.Reader.ReadAsync(ct).AsTask();
            if (await Task.WhenAny(firing, next) == firing)
            {
                await firing;
                return null;
            }

            return await next;
        }
    }

    private sealed class AdmissionLockProbe(bool injectDeadlock = false, bool loseCommitAck = false)
        : DbCommandInterceptor, IDbTransactionInterceptor
    {
        private const string PinShare = "LOCK TABLE \"RoutingPins\" IN SHARE MODE";

        public int Attempts { get; private set; }
        public int LockTimeouts { get; private set; }
        public int Deadlocks { get; private set; }
        public int LostCommitAcks { get; private set; }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText != PinShare)
                return result;

            Attempts++;
            await using var setup = command.Connection!.CreateCommand();
            setup.Transaction = command.Transaction;
            setup.CommandText = "SET LOCAL lock_timeout = '100ms'";
            await setup.ExecuteNonQueryAsync(cancellationToken);
            if (injectDeadlock && Attempts == 1)
            {
                setup.CommandText = "DO $$ BEGIN RAISE EXCEPTION 'injected admission deadlock' USING ERRCODE = '40P01'; END $$";
                await setup.ExecuteNonQueryAsync(cancellationToken);
            }

            return result;
        }

        public override Task CommandFailedAsync(DbCommand command, CommandErrorEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText == PinShare && eventData.Exception is PostgresException postgres)
            {
                if (postgres.SqlState == PostgresErrorCodes.LockNotAvailable)
                    LockTimeouts++;
                if (postgres.SqlState == PostgresErrorCodes.DeadlockDetected)
                    Deadlocks++;
            }

            return Task.CompletedTask;
        }

        public Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (loseCommitAck && LostCommitAcks == 0 && eventData.Context!.ChangeTracker.Entries<AgentTask>().Any())
            {
                LostCommitAcks++;
                throw new NpgsqlException("injected lost task commit acknowledgment", new IOException("connection lost"));
            }

            return Task.CompletedTask;
        }
    }

    private static CreateScheduleRequest ReviewRunSchedule(bool acceptSpend, ScheduledReviewRunRequest? request = null) => new(
        Name: "nightly main review",
        Kind: ScheduleKind.ReviewRun,
        Repeat: ScheduleRepeat.Interval,
        EveryMinutes: 1_440,
        AnchorAt: DateTime.UtcNow.AddDays(1),
        CreatedBy: "operator",
        AcceptSpend: acceptSpend,
        ReviewRun: request ?? new ScheduledReviewRunRequest(ReviewHost.Local, "antiphon", BaseSha: "main~20", HeadSha: "main", DryRun: true),
        SkipIfPreviousOpen: true);

    [Test]
    public async Task review_run_schedule_needs_accept_spend_validates_its_target_and_starts_a_run_each_fire()
    {
        // GitHub #69: a cron trigger for a review workflow.
        var runs = new FakeScheduledReviewRuns();
        await using var world = await World.CreateAsync(reviewRuns: runs);
        var ex = await Should.ThrowAsync<SpendUnacknowledgedException>(() =>
            world.Schedules.CreateAsync(ReviewRunSchedule(acceptSpend: false), CancellationToken.None));
        ex.Preview.Spend.ShouldBe("immediate review run");
        ex.Preview.Effect.ShouldContain("will start a dry-run review of antiphon main~20..main each fire");
        await Should.ThrowAsync<ValidationException>(() => world.Schedules.CreateAsync(
            ReviewRunSchedule(acceptSpend: true, new ScheduledReviewRunRequest(ReviewHost.GitHub, "acme/widgets")), CancellationToken.None));

        var created = await world.Schedules.CreateAsync(ReviewRunSchedule(acceptSpend: true), CancellationToken.None);
        created.ReviewRun.ShouldNotBeNull().BaseSha.ShouldBe("main~20");

        await world.FireNowAndRunAsync(created.Id);
        var first = (await world.FiresAsync(created.Id)).ShouldHaveSingleItem();
        first.Outcome.ShouldBe(ScheduleFireOutcome.ReviewStarted);
        first.CreatedReviewRunId.ShouldBe(runs.Created.ShouldHaveSingleItem().Id);
        runs.Created[0].Trigger.ShouldBe($"schedule:{created.Id:N}");

        await world.FireNowAndRunAsync(created.Id);
        (await world.FiresAsync(created.Id))[^1].Outcome.ShouldBe(ScheduleFireOutcome.SkippedPreviousOpen, "the previous run is still running");
        runs.Open.Clear();
        await world.FireNowAndRunAsync(created.Id);
        (await world.FiresAsync(created.Id))[^1].Outcome.ShouldBe(ScheduleFireOutcome.ReviewStarted);
        runs.Created.Count.ShouldBe(2);
    }

    private sealed class FakeScheduledReviewRuns : IScheduledReviewRuns
    {
        public List<(Guid Id, ScheduledReviewRunRequest Request, string Trigger)> Created { get; } = [];
        public HashSet<Guid> Open { get; } = [];

        public Task<Guid> CreateAsync(ScheduledReviewRunRequest request, string trigger, CancellationToken ct)
        {
            var id = Guid.NewGuid();
            Created.Add((id, request, trigger));
            Open.Add(id);
            return Task.FromResult(id);
        }

        public Task<bool> IsOpenAsync(Guid runId, CancellationToken ct) => Task.FromResult(Open.Contains(runId));
    }

    private sealed class FakeScheduledDelegates : IScheduledDelegates
    {
        public List<(Guid Id, CreateAgentTaskRequest Request)> Created { get; } = [];
        public HashSet<Guid> OpenTasks { get; } = [];
        public Exception? Refusal { get; init; }

        public Task<Guid> CreateAsync(CreateAgentTaskRequest request, CancellationToken ct)
        {
            if (Refusal is not null)
                throw Refusal;
            var id = Guid.NewGuid();
            Created.Add((id, request));
            OpenTasks.Add(id);
            return Task.FromResult(id);
        }

        public Task<bool> IsOpenAsync(Guid taskId, CancellationToken ct) => Task.FromResult(OpenTasks.Contains(taskId));
    }

    [Test]
    public async Task start_release_clears_the_hold_and_the_orchestrator_candidate_query_sees_the_card()
    {
        await using var world = await World.CreateAsync();
        var card = await world.SeedCardAsync(CardStatus.Backlog);
        var schedule = await world.SeedDueCardAsync(card.Id, CardStatus.InProgress, ScheduleStart.Release);

        await world.ClaimAndFireAsync(schedule.Id);

        var released = await world.ReadCardAsync(card.Id);
        released.Status.ShouldBe(CardStatus.InProgress);
        released.AutoDispatchHeldAt.ShouldBeNull();
        released.OwnerSessionId.ShouldBeNull();
        released.ArchivedAt.ShouldBeNull();

        (await world.OrchestratorWouldSeeAsync(card.Id)).ShouldBeTrue();

        var fire = (await world.FiresAsync(schedule.Id)).ShouldHaveSingleItem();
        fire.Outcome.ShouldBe(ScheduleFireOutcome.Released);
        fire.Detail.ShouldNotBeNull();
        fire.Detail!.ShouldContain("auto-dispatch hold released");
    }

    [Test]
    public async Task start_spawn_without_accept_spend_is_422_with_the_preview()
    {
        await using var world = await World.CreateAsync();
        var card = await world.SeedCardAsync(CardStatus.Backlog);

        var ex = await Should.ThrowAsync<SpendUnacknowledgedException>(() =>
            world.Schedules.CreateAsync(
                new CreateScheduleRequest(
                    Name: "spawn thursday",
                    Kind: ScheduleKind.Card,
                    Repeat: ScheduleRepeat.Once,
                    FireAt: DateTime.UtcNow.AddHours(1),
                    CardId: card.Id.ToString(),
                    TargetStatus: CardStatus.InProgress,
                    Start: ScheduleStart.Spawn,
                    AcceptSpend: false),
                CancellationToken.None));

        ex.Code.ShouldBe("spend_unacknowledged");
        ex.Preview.Spend.ShouldBe("immediate-session");
        ex.Preview.WillStartSession.ShouldBeTrue();
        ex.Preview.Target.CardId.ShouldBe(card.Id);
        (await world.CountSchedulesForAsync(card.Id)).ShouldBe(0);
    }

    [Test]
    public async Task start_spawn_with_accept_spend_calls_spawn_async()
    {
        var fake = new RecordingScheduledCardActions();
        await using var world = await World.CreateAsync(cardActions: fake);
        var card = await world.SeedCardAsync(CardStatus.Backlog);
        var created = await world.Schedules.CreateAsync(
            new CreateScheduleRequest(
                Name: "spawn now",
                Kind: ScheduleKind.Card,
                Repeat: ScheduleRepeat.Once,
                FireAt: DateTime.UtcNow.AddMinutes(-5),
                CardId: card.Id.ToString(),
                TargetStatus: CardStatus.InProgress,
                Start: ScheduleStart.Spawn,
                AcceptSpend: true,
                CreatedBy: "operator"),
            CancellationToken.None);
        created.SpendAcceptedAt.ShouldNotBeNull();

        await world.ClaimAndFireAsync(created.Id);

        fake.SpawnCalls.ShouldBe(1);
        fake.LastSpawnCardId.ShouldBe(card.Id);
        var fire = (await world.FiresAsync(created.Id)).ShouldHaveSingleItem();
        fire.Outcome.ShouldBe(ScheduleFireOutcome.Spawned);
        fire.SpawnedSessionId.ShouldBe(fake.SpawnedSessionId);
    }

    [Test]
    public async Task an_archived_owned_terminal_or_needs_decision_card_is_skipped_target_gone()
    {
        await using var world = await World.CreateAsync();
        var archived = await world.SeedCardAsync(CardStatus.Backlog, archived: true);
        var owned = await world.SeedCardAsync(CardStatus.InProgress, owned: true);
        var done = await world.SeedCardAsync(CardStatus.Done);
        var decided = await world.SeedCardAsync(CardStatus.NeedsDecision);

        foreach (var card in new[] { archived, owned, done, decided })
        {
            var schedule = await world.SeedDueCardAsync(card.Id, CardStatus.InProgress, ScheduleStart.None);
            await world.ClaimAndFireAsync(schedule.Id);
            var fire = (await world.FiresAsync(schedule.Id)).ShouldHaveSingleItem();
            fire.Outcome.ShouldBe(ScheduleFireOutcome.SkippedTargetGone, card.Status.ToString());
        }
    }

    [Test]
    public async Task a_once_card_action_that_skips_is_disabled()
    {
        await using var world = await World.CreateAsync();
        var card = await world.SeedCardAsync(CardStatus.Backlog, archived: true);
        var schedule = await world.SeedDueCardAsync(
            card.Id, CardStatus.InProgress, ScheduleStart.None, repeat: ScheduleRepeat.Once);

        await world.ClaimAndFireAsync(schedule.Id);

        var after = await world.ReloadScheduleAsync(schedule.Id);
        after.Enabled.ShouldBeFalse();
        after.LastOutcome.ShouldBe(ScheduleFireOutcome.SkippedTargetGone);
        after.NextFireAt.ShouldBeNull();
    }

    [Test]
    public async Task the_evidence_sweep_does_not_undo_a_scheduler_move()
    {
        await using var world = await World.CreateAsync();
        var card = await world.SeedCardAsync(CardStatus.Backlog);
        await world.SeedTaskAsync(
            card.Id, AgentTaskStatus.Dispatched, dispatchedAt: world.Now.AddHours(-1));

        var schedule = await world.SeedDueCardAsync(card.Id, CardStatus.Review, ScheduleStart.None);
        await world.ClaimAndFireAsync(schedule.Id);
        (await world.ReadCardAsync(card.Id)).Status.ShouldBe(CardStatus.Review);

        (await world.ScanTransitionsAsync()).ShouldBe(0);
        (await world.ReadCardAsync(card.Id)).Status.ShouldBe(CardStatus.Review);
    }

    [Test]
    public async Task a_quota_409_at_spawn_records_refused_and_never_reroutes()
    {
        var fake = new RecordingScheduledCardActions
        {
            SpawnException = new SubscriptionQuotaLowException(
                new SubscriptionQuotaVerdict(
                    AgentKind.ClaudeCode,
                    "claude:default",
                    "Pro",
                    RemainingPercent: 2,
                    ResetsAt: DateTime.UtcNow.AddHours(3),
                    TimeToReset: TimeSpan.FromHours(3),
                    ObservedAt: DateTime.UtcNow,
                    RuleName: "warn-below-5")),
        };
        await using var world = await World.CreateAsync(cardActions: fake);
        var card = await world.SeedCardAsync(CardStatus.Backlog);
        var schedule = await world.SeedDueCardAsync(card.Id, CardStatus.InProgress, ScheduleStart.Spawn);

        await world.ClaimAndFireAsync(schedule.Id);

        fake.SpawnCalls.ShouldBe(1);
        fake.RerouteCalls.ShouldBe(0);
        var fire = (await world.FiresAsync(schedule.Id)).ShouldHaveSingleItem();
        fire.Outcome.ShouldBe(ScheduleFireOutcome.Refused);
        fire.Detail.ShouldNotBeNull();
        fire.Detail!.ShouldContain(SubscriptionQuotaLowException.ErrorCode);
        fire.SpawnedSessionId.ShouldBeNull();
        (await world.ReadCardAsync(card.Id)).Status.ShouldBe(CardStatus.Backlog);
    }

    private sealed class RecordingScheduledCardActions : IScheduledCardActions
    {
        public int SpawnCalls { get; private set; }
        public int RerouteCalls { get; private set; }
        public Guid? LastSpawnCardId { get; private set; }
        public Guid SpawnedSessionId { get; } = Guid.NewGuid();
        public Exception? SpawnException { get; init; }

        public Task<bool> ApplyAutomatedMoveAsync(
            Guid cardId, CardStatus target, string reason, string movedBy, CancellationToken ct) =>
            Task.FromResult(false);

        public Task<bool> ReleaseAutoDispatchHoldAsync(
            Guid cardId, string reason, string actor, CancellationToken ct) =>
            Task.FromResult(false);

        public Task<SpawnCardResult> SpawnAsync(Guid cardId, SpawnCardRequest request, CancellationToken ct)
        {
            SpawnCalls++;
            LastSpawnCardId = cardId;
            if (SpawnException is not null)
                throw SpawnException;
            return Task.FromResult(new SpawnCardResult(cardId, SpawnedSessionId));
        }
    }

    private sealed class World : IAsyncDisposable
    {
        private readonly IsolatedTestSchema _schema;
        private readonly ServiceProvider _provider;
        private readonly string _tempRoot;
        private int _cardNumber;

        private World(IsolatedTestSchema schema, ServiceProvider provider, string tempRoot, Guid boardId)
        {
            _schema = schema;
            _provider = provider;
            _tempRoot = tempRoot;
            BoardId = boardId;
            Schedules = provider.CreateScope().ServiceProvider.GetRequiredService<ScheduleService>();
            Queue = provider.GetRequiredService<ScheduleFireQueue>();
        }

        public Guid BoardId { get; }
        public DateTime Now { get; } = DateTime.UtcNow;
        public string WorkspaceDirectory => _tempRoot;
        public ScheduleService Schedules { get; }
        public ScheduleFireQueue Queue { get; }

        public string ConnectionString => _schema.ConnectionString;

        public async Task<ScheduleDto> CreateDueOneShotDelegateAsync(AdmissionRetryClock clock)
        {
            var fireAt = clock.GetUtcNow().AddMinutes(1);
            var request = new CreateScheduleRequest("One-shot Plan admission", Kind: ScheduleKind.Delegate,
                FireAt: fireAt.UtcDateTime, AcceptSpend: true,
                Delegate: new CreateAgentTaskRequest("Plan the one-shot occurrence", Role: AgentTaskRole.Plan,
                    Workspace: WorkspaceMode.Shared, WorkingDirectory: DelegateScriptRunner.RepoRoot));
            var schedule = await Schedules.CreateAsync(request, CancellationToken.None);
            clock.Advance(TimeSpan.FromMinutes(1));
            return schedule;
        }

        public async Task RunDueOneShotDelegateAsync(Guid scheduleId, CancellationToken ct)
        {
            (await Schedules.ClaimDueAsync(ct)).ShouldBe(1);
            Queue.TryDequeue(out var claim).ShouldBeTrue();
            claim.ScheduleId.ShouldBe(scheduleId);
            claim.FireNumber.ShouldBe(1);
            claim.Manual.ShouldBeFalse();
            await using var scope = _provider.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ScheduleService>().FireAsync(claim, ct);
        }

        public async Task AssertOneShotDelegatedAsync(Guid scheduleId)
        {
            var fire = (await FiresAsync(scheduleId)).ShouldHaveSingleItem();
            fire.FireNumber.ShouldBe(1);
            fire.Manual.ShouldBeFalse();
            fire.Outcome.ShouldBe(ScheduleFireOutcome.Delegated, fire.Detail);
            fire.CompletedAt.ShouldNotBeNull();
            var task = (await TasksAsync()).ShouldHaveSingleItem();
            fire.CreatedTaskId.ShouldBe(task.Id);
            var schedule = await ReloadScheduleAsync(scheduleId);
            schedule.FireCount.ShouldBe(1);
            schedule.NextFireAt.ShouldBeNull();
        }

        public async Task<AttentionItemDto> MisfireAsync(string scheduleName, CancellationToken ct)
        {
            await using var scope = _provider.CreateAsyncScope();
            var provider = scope.ServiceProvider;
            var attention = new AttentionService(provider.GetRequiredService<AppDbContext>(),
                new AttentionServiceTests.FakeRunnerClient(), provider.GetRequiredService<IOptions<SupervisionSettings>>(),
                provider.GetRequiredService<IOptions<DelegationSettings>>(), provider.GetRequiredService<TimeProvider>(),
                NullLogger<AttentionService>.Instance, schedules: provider.GetRequiredService<IOptions<ScheduleSettings>>());
            var feed = await attention.GetAsync(ct, includeProgressProbe: false);
            return feed.Items.Where(item => item.Kind == AttentionKind.ScheduleMisfired && item.Title == scheduleName).ShouldHaveSingleItem();
        }

        public static async Task<World> CreateAsync(
            IScheduledCardActions? cardActions = null,
            IScheduledDelegates? delegates = null,
            IScheduledReviewRuns? reviewRuns = null,
            bool realDelegates = false,
            IInterceptor? interceptor = null,
            int maxOpenTasks = 6,
            TimeProvider? clock = null,
            IAgentTaskLaunchSink? launchSink = null)
        {
            var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
            var tempRoot = Path.Combine(Path.GetTempPath(), $"antiphon-sched-card-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempRoot);

            var services = new ServiceCollection();
            services.AddDbContext<AppDbContext>(options =>
            {
                options.UseNpgsql(schema.ConnectionString, npgsql =>
                {
                    npgsql.MigrationsAssembly("Antiphon.Server.Persistence");
                    npgsql.SetPostgresVersion(16, 0);
                });
                if (interceptor is not null)
                    options.AddInterceptors(interceptor);
            });
            var eventBus = new MockEventBus();
            services.AddSingleton(eventBus);
            services.AddSingleton<IEventBus>(eventBus);
            services.AddSingleton(clock ?? TimeProvider.System);
            services.AddSingleton(Options.Create(new AgentSessionSettings
            {
                FirstDeltaTimeoutMs = 1_000,
                KillGraceMs = 100,
                SignalRMaxChunkChars = 16 * 1024,
                ReplayBufferMaxChars = 128 * 1024,
                SessionLogPath = Path.Combine(tempRoot, "session-logs"),
            }));
            services.AddSingleton(Options.Create(new OrchestratorSettings
            {
                InternalTrackerRepositoryPathPrefix = tempRoot,
            }));
            var delegation = new DelegationSettings
            {
                AllowedRoots = [DelegateScriptRunner.RepoRoot, tempRoot],
                MaxOpenTasks = maxOpenTasks,
            };
            if (launchSink is not null)
            {
                // Use the modern inline envelope on both sides of the test transport.
                delegation.BriefInlineMaxBytes = delegation.ModernPtyBriefInlineMaxBytes;
                delegation.PtySingleChunkBytes = delegation.ModernPtySingleWriteMaxBytes;
            }
            services.AddSingleton(Options.Create(delegation));
            services.AddSingleton(Options.Create(new SupervisionSettings()));
            services.AddSingleton(Options.Create(new ChannelBridgeSettings()));
            services.AddSingleton(Options.Create(new CardWorkTransitionSettings { Enabled = true }));
            services.AddSingleton(Options.Create(new ScheduleSettings()));
            services.AddSingleton(Options.Create(new DigestSettings { TimeZone = "Europe/London" }));
            services.AddSingleton<IOptionsMonitor<AgentRegistrySettings>>(
                new TransitionOptionsMonitor<AgentRegistrySettings>(new AgentRegistrySettings
                {
                    DefaultDefinition = "fake",
                    Definitions =
                    {
                        ["fake"] = new AgentDefinition
                        {
                            Kind = "Raw",
                            Exe = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                        },
                        ["claude"] = new AgentDefinition { Kind = "ClaudeCode", Exe = "claude" },
                    },
                }));
            services.AddSingleton<AgentRegistry>();
            services.AddSingleton<IWorktreeManager>(new NoWorktreeManager());
            services.AddSingleton<IAgentProtocolAdapterFactory>(new NoAdapterFactory());
            services.AddSingleton<IWorkspaceHookRunner>(
                new WorkspaceHookRunner(NullLogger<WorkspaceHookRunner>.Instance));
            services.AddScoped<WorkspaceHookService>();
            services.AddSingleton<AgentSessionRuntime>();
            services.AddSingleton<SessionMessageQueueService>();
            services.AddScoped<AgentSessionService>();
            services.AddScoped<AgentSessionLaunchComposer>();
            services.AddScoped<RetryScheduler>();
            services.AddScoped<IExternalTrackerSyncStore, ExternalTrackerSyncStore>();
            services.AddScoped<ExternalTrackerSyncService>();
            services.AddSingleton<OrchestratorControlState>();
            services.AddSingleton<AgentSessionLaunchQueue>();
            services.TryAddScoped<IOrchestratorStore, OrchestratorStore>();
            services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
            services.AddScoped<OrchestratorService>();
            services.AddScoped<CardWorkflowRunFactory>();
            services.AddScoped<AgentService>();
            services.AddSingleton<IDirectoryWriter>(
                new Antiphon.Server.Infrastructure.FileSystem.FileSystemDirectoryWriter(
                    new System.IO.Abstractions.FileSystem()));
            services.AddScoped<IBoardStore, BoardStore>();
            services.AddScoped<IBoardRuntimeStore, BoardRuntimeStore>();
            services.AddScoped<BoardService>();
            services.AddGitWorkspaceService();
            services.AddScoped<AgentReviewCheckpointService>();
            services.AddScoped<CardService>();
            services.TryAddScoped<ICardStore, CardStore>();
            services.TryAddScoped<ICardContextUsageReader, CardContextUsageReader>();
            services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
            services.TryAddScoped<IRowLocks, EfRowLocks>();
            services.TryAddScoped<IAdvisoryLocks, EfAdvisoryLocks>();
            if (cardActions is not null)
                services.AddSingleton(cardActions);
            else
                services.AddScoped<IScheduledCardActions>(sp => sp.GetRequiredService<CardService>());
            services.AddScoped<ICardWorkTransitionStore, CardWorkTransitionStore>();
            services.AddScoped<CardWorkTransitionService>();
            if (delegates is not null)
                services.AddSingleton(delegates);
            if (realDelegates)
            {
                // GitHub #98 (CARD-2192): the production adapter over a minimal AgentTaskService, as RolePolicyInvalidValuesCreateTests builds it.
                services.AddSingleton<DelegationWorkspaceResolver>();
                services.AddSingleton<IDelegateSessionStopper, RecordingSessionStopper>();
                services.AddScoped<IDispatchConcurrencySettingsStore, DispatchConcurrencySettingsStore>();
                services.AddScoped<DispatchConcurrencySettingsService>();
                services.AddScoped<IDelegationOpenGateStore, DelegationOpenGateStore>();
                services.AddScoped<DelegationOpenGate>();
                services.AddScoped<IModelAvailabilityStore, ModelAvailabilityStore>();
                services.AddScoped<ModelAvailability>();
                services.AddScoped<IRoutingPinStore, RoutingPinStore>();
                services.AddScoped<RoutingPinService>();
                services.AddScoped<IComplexityChainStore, ComplexityChainStore>();
                services.AddScoped<ComplexityRoutingService>();
                services.AddScoped(sp => new AgentTaskService(
                    sp.GetRequiredService<AppDbContext>(), sp.GetRequiredService<DelegationWorkspaceResolver>(),
                    sp.GetRequiredService<IOptions<DelegationSettings>>(), sp.GetRequiredService<IEventBus>(),
                    sp.GetRequiredService<IDelegateSessionStopper>(), sp.GetRequiredService<TimeProvider>(),
                    NullLogger<AgentTaskService>.Instance,
                    modelAvailability: sp.GetRequiredService<ModelAvailability>(),
                    routingPins: sp.GetRequiredService<RoutingPinService>(),
                    complexityRouting: sp.GetRequiredService<ComplexityRoutingService>(),
                    openGate: sp.GetRequiredService<DelegationOpenGate>(),
                    dispatchConcurrency: sp.GetRequiredService<DispatchConcurrencySettingsService>()));
                services.AddScoped<IScheduledDelegatesStore, ScheduledDelegatesStore>();
                services.AddScoped<IScheduledDelegates, ScheduledDelegates>();
            }
            if (launchSink is not null)
            {
                services.AddSingleton(launchSink);
                services.AddDelegationWorktreeGraph(new GitSettings { WorktreeBasePath = tempRoot });
                services.AddScoped<AgentTaskDispatcher>();
            }
            if (reviewRuns is not null)
                services.AddSingleton(reviewRuns);
            services.AddSingleton<ScheduleFireQueue>();
            services.AddScoped<IScheduleStore, ScheduleStore>();
            services.AddScoped<IUnitOfWork, EfUnitOfWork>();
            services.AddScoped<ScheduleService>();
            services.AddLogging();

            var provider = services.BuildServiceProvider();
            var boardId = await SeedBoardAsync(provider, tempRoot);
            return new World(schema, provider, tempRoot, boardId);
        }

        /// <summary>A manual fire, run at once (GitHub #98 tests fire one schedule several times).</summary>
        public async Task FireNowAndRunAsync(Guid scheduleId, CancellationToken ct = default)
        {
            await Schedules.FireNowAsync(scheduleId, ct);
            while (Queue.TryDequeue(out var claim))
            {
                if (claim.ScheduleId == scheduleId)
                    await Schedules.FireAsync(claim, ct);
            }
        }

        public async Task<Guid> SeedOutboundConversionAsync()
        {
            var ct = CancellationToken.None;
            var inboundId = await SeedAgentAsync(keepSix: false);
            await using var scope = _provider.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<DispatchConcurrencySettingsService>().EnsureInitializedAsync(ct);
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var board = await db.Boards.SingleAsync(b => b.Id == BoardId, ct);
            var converter = new Agent
            {
                Id = Guid.NewGuid(), BoardId = BoardId, Name = "converter", Slug = "converter",
                WorkingDirectory = _tempRoot, Kind = AgentKind.ClaudeCode, ModelLevel = AgentModelLevel.High,
            };
            var channel = new ChatChannel
            {
                Id = Guid.NewGuid(), Provider = "fake", ExternalId = "schedule-conversion", AgentId = inboundId,
                CreatedAt = Now, UpdatedAt = Now,
            };
            var id = Guid.NewGuid();
            var snapshot = await new ChannelOutboundFileStore(Path.Combine(_tempRoot, "outbound")).StageAsync(id,
                new Antiphon.Messaging.ChannelReply { Channel = "fake", ConversationId = channel.ExternalId, Text = "Source" }, ct);
            db.Agents.Add(converter);
            db.ChatChannels.Add(channel);
            db.ChannelOutboundDeliveries.Add(new ChannelOutboundDelivery
            {
                Id = id, SourceKey = id.ToString("N"), ChannelId = channel.Id, ProjectId = board.ProjectId,
                InboundAgentId = inboundId, ConverterAgentId = converter.Id, SourceSessionId = Guid.NewGuid(),
                SendKind = "main", ProfileName = "test", PromptRevision = new string('a', 64),
                PromptText = "Prepare this delivery.", Trigger = "MarkdownSources",
                InputPath = snapshot.ReplyPath, InputSha256 = snapshot.ReplySha256,
                State = ChannelOutboundDeliveryState.Pending, CreatedAt = Now, DeadlineAt = Now.AddMinutes(3),
                LeaseOwner = Guid.NewGuid(), LeaseUntil = Now.AddMinutes(3),
            });
            await db.SaveChangesAsync(ct);
            return id;
        }

        public async Task<Guid> CreateOutboundConversionAsync(Guid deliveryId, CancellationToken ct)
        {
            await using var scope = _provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var runner = new OutboundConversionTaskRunner(new OutboundConversionTaskStore(db), new EfUnitOfWork(db),
                scope.ServiceProvider.GetRequiredService<AgentTaskService>());
            return await runner.CreateAsync(await db.ChannelOutboundDeliveries.SingleAsync(d => d.Id == deliveryId, ct), ct);
        }

        public async Task AssertConversionCommittedAsync(Guid deliveryId, Guid taskId, Guid pinId)
        {
            await using var scope = _provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var delivery = await db.ChannelOutboundDeliveries.SingleAsync(d => d.Id == deliveryId);
            delivery.State.ShouldBe(ChannelOutboundDeliveryState.Converting);
            delivery.ConversionTaskId.ShouldBe(taskId);
            delivery.ConversionOutcome.ShouldBeNull();
            (await db.RoutingPins.SingleAsync(p => p.Id == pinId)).ClearedAt.ShouldNotBeNull();
        }

        public async Task ClaimAndFireAsync(Guid scheduleId)
        {
            await Schedules.ClaimDueAsync(CancellationToken.None);
            while (Queue.TryDequeue(out var claim))
            {
                if (claim.ScheduleId == scheduleId)
                    await Schedules.FireAsync(claim, CancellationToken.None);
            }
        }

        public async Task AssertFirstPromptAsync(AgentTask created, DispatcherAdmissionFixture.RecordingSink launches)
        {
            var ct = CancellationToken.None;
            created.Status.ShouldBe(AgentTaskStatus.Queued);
            created.AgentId.ShouldBeNull();
            created.AgentSessionId.ShouldBeNull();

            await using var scope = _provider.CreateAsyncScope();
            var dispatcher = scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>();
            (await dispatcher.TickAsync(ct)).Dispatched.ShouldBe(1);

            var sessionId = launches.Sessions.ShouldHaveSingleItem();
            var dispatched = (await TasksAsync()).ShouldHaveSingleItem();
            dispatched.Id.ShouldBe(created.Id);
            dispatched.Status.ShouldBe(AgentTaskStatus.Dispatched);
            dispatched.AgentSessionId.ShouldBe(sessionId);
            dispatched.AgentId.ShouldNotBeNull();

            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var brief = await db.SessionQueuedMessages.AsNoTracking()
                .SingleAsync(m => m.ExecutionTaskId == created.Id, ct);
            brief.AgentSessionId.ShouldBe(sessionId);
            brief.Status.ShouldBe(QueuedMessageStatus.Pending);
            brief.Body.ShouldContain(DelegationReportFormatter.TaskMarker(created.Id));
            brief.Body.ShouldContain(created.Goal);

            // Attach the test transport to the exact session allocated by the dispatcher.
            await using var transport = await BridgeQueueHarness.CreateAsync(new BridgeQueueHarness.HarnessOptions
            {
                ConnectionString = _schema.ConnectionString,
                PreserveDatabaseOnDispose = true,
                AttachSessionId = sessionId,
                AttachAgentId = dispatched.AgentId,
                ClaudeDialogObservation = true,
                Delegation = scope.ServiceProvider.GetRequiredService<IOptions<DelegationSettings>>().Value,
            });
            await transport.Queue.FlushSessionAsync(sessionId, ct);
            transport.Adapter.SubmittedBodies.ShouldBeEmpty();
            (await db.AgentSessions.Where(s => s.Id == sessionId && s.Status == SessionStatus.Starting)
                .ExecuteUpdateAsync(update => update.SetProperty(s => s.Status, SessionStatus.Running), ct)).ShouldBe(1);

            await transport.Queue.FlushSessionAsync(sessionId, ct);
            await transport.Queue.FlushSessionAsync(sessionId, ct);
            var prompt = (await db.TranscriptEntries.AsNoTracking()
                .Where(t => t.AgentSessionId == sessionId && t.Kind == TranscriptKinds.UserPrompt)
                .Select(t => t.Text)
                .ToListAsync(ct)).ShouldHaveSingleItem();
            PromptSubmissionMatch.IsCompleteIn(brief.Body, prompt!).ShouldBeTrue();
            (await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.Id == brief.Id, ct))
                .DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
        }

        public async Task<ScheduleDto> SeedLegacyDelegateAsync(CreateScheduleRequest request, CreateAgentTaskRequest storedTask)
        {
            await using var scope = _provider.CreateAsyncScope();
            var schedule = await scope.ServiceProvider.GetRequiredService<ScheduleService>()
                .CreateAsync(request, CancellationToken.None);
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var storedJson = JsonSerializer.Serialize(storedTask, ScheduledDelegates.Json);
            (await db.Schedules.Where(s => s.Id == schedule.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(row => row.DelegateRequestJson, storedJson))).ShouldBe(1);
            return schedule;
        }

        public async Task<Guid> CreateManualTaskAsync(CreateAgentTaskRequest request)
        {
            await using var scope = _provider.CreateAsyncScope();
            var task = await scope.ServiceProvider.GetRequiredService<AgentTaskService>()
                .CreateAsync(request, new AgentTaskService.Caller(null, null, string.Empty), CancellationToken.None);
            return task.Id;
        }

        public async Task<Guid> SeedLiveFollowUpSourceAsync()
        {
            var agentId = await SeedAgentAsync(keepSix: false);
            var prior = await SeedTaskAsync(null, AgentTaskStatus.Succeeded, Now, agentId);
            return prior.Id;
        }

        public async Task<Guid> SeedRoutingPinAsync(PutRoutingPinRequest request)
        {
            await using var scope = _provider.CreateAsyncScope();
            return (await scope.ServiceProvider.GetRequiredService<RoutingPinService>()
                .UpsertAsync(request, null, CancellationToken.None)).Id;
        }

        public async Task ClearRoutingPinAsync(Guid id)
        {
            await using var scope = _provider.CreateAsyncScope();
            (await scope.ServiceProvider.GetRequiredService<RoutingPinService>()
                .ClearAsync(id, CancellationToken.None)).ShouldBeTrue();
        }

        public async Task SeedComplexityChainAsync(TaskComplexity complexity, params ComplexityCandidatePair[] candidates)
        {
            await using var scope = _provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.ComplexityChains.Add(new ComplexityChain
            {
                Id = Guid.NewGuid(),
                Complexity = complexity,
                CandidatesJson = ComplexityChain.SerializeCandidates(candidates),
                Provenance = RoutingPinProvenance.Human,
                Reason = "Scheduled delegate exhaustion witness",
                CreatedAt = Now,
                UpdatedAt = Now,
            });
            await db.SaveChangesAsync();
        }

        public async Task SeedModelHoldAsync(AgentKind kind, string modelAlias, DateTime? disabledUntil = null)
        {
            await using var scope = _provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.ModelAvailabilityHolds.Add(new ModelAvailabilityHold
            {
                Id = Guid.NewGuid(),
                Kind = kind,
                ModelAlias = modelAlias,
                Source = ModelAvailabilitySource.Manual,
                HitAt = scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime,
                DisabledUntil = disabledUntil,
                Reason = "Scheduled delegate hold witness",
            });
            await db.SaveChangesAsync();
        }

        public async Task<int> ScanTransitionsAsync()
        {
            await using var scope = _provider.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<CardWorkTransitionService>()
                .ScanAsync(CancellationToken.None);
        }

        private static async Task<Guid> SeedBoardAsync(ServiceProvider provider, string tempRoot)
        {
            await using var scope = provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = DateTime.UtcNow;
            var project = new Project
            {
                Id = Guid.NewGuid(),
                Name = "Schedule card project",
                GitRepositoryUrl = "https://example.test/sched-card.git",
                LocalRepositoryPath = Path.Combine(tempRoot, "repo"),
                BaseBranch = "main",
                CreatedAt = now,
                UpdatedAt = now,
            };
            var board = new Board
            {
                Id = Guid.NewGuid(),
                ProjectId = project.Id,
                Name = "Schedule cards",
                MaxConcurrentSessions = 1,
                CreatedAt = now,
                UpdatedAt = now,
            };
            db.AddRange(project, board);
            var columns = new (string Key, string Name, CardStatus Status, bool Active, bool Terminal)[]
            {
                ("backlog", "Backlog", CardStatus.Backlog, false, false),
                ("in-progress", "In Progress", CardStatus.InProgress, true, false),
                ("review", "Review", CardStatus.Review, false, false),
                ("needs-decision", "Needs decision", CardStatus.NeedsDecision, false, false),
                ("done", "Done", CardStatus.Done, false, true),
                ("canceled", "Canceled", CardStatus.Canceled, false, true),
            };
            for (var i = 0; i < columns.Length; i++)
            {
                var (key, name, status, active, terminal) = columns[i];
                db.BoardColumns.Add(new BoardColumn
                {
                    Id = Guid.NewGuid(),
                    BoardId = board.Id,
                    StateKey = key,
                    Name = name,
                    ColumnOrder = i,
                    CardStatus = status,
                    IsActive = active,
                    IsTerminal = terminal,
                    CreatedAt = now,
                    UpdatedAt = now,
                });
            }

            await db.SaveChangesAsync();
            return board.Id;
        }

        public async Task<Card> SeedCardAsync(
            CardStatus status,
            bool archived = false,
            bool owned = false)
        {
            await using var scope = _provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var column = await db.BoardColumns.FirstAsync(c => c.BoardId == BoardId && c.CardStatus == status);

            Guid? ownerSessionId = null;
            if (owned)
            {
                var session = new AgentSession
                {
                    Id = Guid.NewGuid(),
                    DefinitionName = "fake",
                    AgentKind = AgentKind.ClaudeCode,
                    Status = SessionStatus.Running,
                    Cwd = _tempRoot,
                    Cols = 120,
                    Rows = 30,
                    CreatedAt = Now,
                    StartedAt = Now,
                    LastSeenAt = Now,
                };
                db.AgentSessions.Add(session);
                await db.SaveChangesAsync();
                ownerSessionId = session.Id;
            }

            var card = new Card
            {
                Id = Guid.NewGuid(),
                BoardId = BoardId,
                BoardColumnId = column.Id,
                Identifier = $"CARD-{Interlocked.Increment(ref _cardNumber):0000}",
                Title = $"Schedule card {status}",
                Description = "S4 test.",
                Status = status,
                OwnerSessionId = ownerSessionId,
                ArchivedAt = archived ? Now : null,
                ArchivedReason = archived ? "S4 test." : null,
                CreatedAt = Now.AddDays(-30),
                UpdatedAt = Now.AddDays(-30),
            };
            db.Cards.Add(card);
            await db.SaveChangesAsync();
            return card;
        }

        public async Task<AgentTask> SeedTaskAsync(Guid? cardId, AgentTaskStatus status, DateTime? dispatchedAt, Guid? agentId = null)
        {
            await using var scope = _provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var id = Guid.NewGuid();
            db.AgentTasks.Add(new AgentTask
            {
                Id = id,
                RootTaskId = id,
                Depth = 0,
                Title = "Bound task",
                Goal = "S4 last-word.",
                Kind = AgentTaskKind.Worker,
                Role = AgentTaskRole.Code,
                CardId = cardId,
                AgentId = agentId,
                ModelLevel = AgentModelLevel.High,
                WorkingDirectory = _tempRoot,
                Status = status,
                DispatchedAt = dispatchedAt,
                CreatedAt = dispatchedAt ?? Now,
            });
            await db.SaveChangesAsync();
            return await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == id);
        }

        public async Task<Schedule> SeedDueCardAsync(
            Guid cardId,
            CardStatus target,
            ScheduleStart start,
            ScheduleRepeat repeat = ScheduleRepeat.Once)
        {
            await using var scope = _provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var dueAt = DateTime.UtcNow.AddMinutes(-5);
            var schedule = new Schedule
            {
                Id = Guid.NewGuid(),
                Name = $"card-{start}",
                Kind = ScheduleKind.Card,
                Repeat = repeat,
                TimeZoneId = "Europe/London",
                NextFireAt = dueAt,
                Enabled = true,
                MissedGraceMinutes = ScheduleRecurrence.DefaultMissedGraceMinutes(repeat, null),
                CreatedAt = Now,
                UpdatedAt = Now,
                ConcurrencyToken = Guid.NewGuid(),
                CardId = cardId,
                TargetStatus = target,
                Start = start,
                FireAt = repeat == ScheduleRepeat.Once ? dueAt : null,
                SpendAcceptedAt = start is ScheduleStart.Release or ScheduleStart.Spawn ? Now : null,
                SpendAcceptedBy = start is ScheduleStart.Release or ScheduleStart.Spawn ? "operator" : null,
            };
            db.Schedules.Add(schedule);
            await db.SaveChangesAsync();
            return schedule;
        }

        public async Task<List<AgentTask>> TasksAsync()
        {
            await using var scope = _provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await db.AgentTasks.AsNoTracking().OrderBy(t => t.CreatedAt).ToListAsync();
        }

        public async Task SetTaskStatusAsync(Guid taskId, AgentTaskStatus status)
        {
            await using var scope = _provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.AgentTasks.Where(t => t.Id == taskId).ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, status))).ShouldBe(1);
        }

        public async Task<Guid> SeedAgentAsync(bool keepSix, string? modelId = null)
        {
            await using var scope = _provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var id = Guid.NewGuid();
            db.Agents.Add(new Agent
            {
                Id = id,
                Name = $"sched-{id:N}"[..20],
                Slug = $"sched-{id:N}"[..16],
                WorkingDirectory = _tempRoot,
                Details = string.Empty,
                Status = AgentStatus.Idle,
                Kind = AgentKind.ClaudeCode,
                ModelId = modelId,
                AlwaysOn = true,
                CreatedAt = Now,
                UpdatedAt = Now,
            });
            if (keepSix)
                db.KeepSixOrchestrators.Add(new KeepSixOrchestrator { AgentId = id, Enabled = true, UpdatedAt = Now });
            await db.SaveChangesAsync();
            return id;
        }

        public async Task<Card> ReadCardAsync(Guid cardId)
        {
            await using var scope = _provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await db.Cards.AsNoTracking().FirstAsync(c => c.Id == cardId);
        }

        public async Task<Schedule> ReloadScheduleAsync(Guid id)
        {
            await using var scope = _provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await db.Schedules.AsNoTracking().SingleAsync(s => s.Id == id);
        }

        public async Task<List<ScheduleFire>> FiresAsync(Guid scheduleId)
        {
            await using var scope = _provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await db.ScheduleFires.AsNoTracking()
                .Where(f => f.ScheduleId == scheduleId)
                .OrderBy(f => f.FireNumber)
                .ToListAsync();
        }

        public async Task<CardRevision> LatestMoveAsync(Guid cardId)
        {
            await using var scope = _provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await db.CardRevisions.AsNoTracking()
                .Where(r => r.CardId == cardId && r.Kind == CardRevisionKind.Move)
                .OrderByDescending(r => r.RevisionNumber)
                .FirstAsync();
        }

        public async Task<int> SessionCountForAsync(Guid cardId)
        {
            await using var scope = _provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await db.AgentSessions.AsNoTracking().CountAsync(s => s.CardId == cardId);
        }

        public async Task<int> CountSchedulesForAsync(Guid cardId)
        {
            await using var scope = _provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await db.Schedules.CountAsync(s => s.CardId == cardId);
        }

        public async Task<bool> OrchestratorWouldSeeAsync(Guid cardId)
        {
            await using var scope = _provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await db.Cards.AsNoTracking()
                .Where(c => c.Id == cardId)
                .Where(c => c.BoardColumn.IsActive && !c.BoardColumn.IsTerminal)
                .Where(c => c.ArchivedAt == null)
                .Where(c => c.AutoDispatchHeldAt == null)
                .Where(c => c.OwnerSessionId == null)
                .AnyAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await _provider.DisposeAsync();
            await _schema.DisposeAsync();
            try { Directory.Delete(_tempRoot, recursive: true); }
            catch (IOException) { }
        }
    }

    private sealed class NoAdapterFactory : IAgentProtocolAdapterFactory
    {
        public IAgentProtocolAdapter Create(AgentKind kind) =>
            throw new InvalidOperationException("S4 card-action tests must not launch a session.");
    }

    private sealed class NoWorktreeManager : IWorktreeManager
    {
        public Task<WorktreeInfo> CreateAsync(string repoPath, string cardId, string baseRef, CancellationToken ct) =>
            throw new InvalidOperationException("S4 card-action tests must not create a worktree.");

        public Task<IReadOnlyList<WorktreeInfo>> ListAsync(string repoPath, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<WorktreeInfo>>([]);

        public Task RemoveAsync(string repoPath, string worktreePath, CancellationToken ct) => Task.CompletedTask;

        public Task TouchAsync(string worktreePath, CancellationToken ct) => Task.CompletedTask;

        public Task<int> PruneStaleAsync(CancellationToken ct) => Task.FromResult(0);
    }

    private sealed class TransitionOptionsMonitor<T> : IOptionsMonitor<T>
    {
        public TransitionOptionsMonitor(T currentValue) => CurrentValue = currentValue;

        public T CurrentValue { get; }

        public T Get(string? name) => CurrentValue;

        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
