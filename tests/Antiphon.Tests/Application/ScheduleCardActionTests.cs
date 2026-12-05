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
using Antiphon.Server.Infrastructure.WorkspaceHooks;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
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
    public async Task delegate_fire_records_a_concurrency_refusal_and_never_reroutes()
    {
        var delegates = new FakeScheduledDelegates { Refusal = new ConflictException("Review is at its stage cap.", "concurrency_limit") };
        await using var world = await World.CreateAsync(delegates: delegates);
        var created = await world.Schedules.CreateAsync(DelegateSchedule(acceptSpend: true), CancellationToken.None);

        await world.FireNowAndRunAsync(created.Id);

        var fire = (await world.FiresAsync(created.Id)).ShouldHaveSingleItem();
        fire.Outcome.ShouldBe(ScheduleFireOutcome.Refused);
        fire.Detail.ShouldBe("concurrency_limit: Review is at its stage cap.");
        fire.CreatedTaskId.ShouldBeNull();
        delegates.Created.ShouldBeEmpty();
    }

    [Test]
    public async Task a_one_shot_delegate_retries_the_same_fire_after_disk_recovery()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        var delegates = new FakeScheduledDelegates
        {
            Refusal = new ConflictException("disk_floor_below: runner=desktop free=25 floor=30", "disk_floor_below"),
        };
        await using var world = await World.CreateAsync(delegates: delegates, clock: clock);
        var due = clock.GetUtcNow().UtcDateTime.AddMinutes(10);
        var request = DelegateSchedule(acceptSpend: true) with
        {
            Repeat = ScheduleRepeat.Once, EveryMinutes = null, AnchorAt = null, FireAt = due, MissedGraceMinutes = 0,
        };
        var created = await world.Schedules.CreateAsync(request, CancellationToken.None);
        clock.Advance(TimeSpan.FromMinutes(10));
        await world.ClaimAndFireAsync(created.Id);
        var original = (await world.FiresAsync(created.Id)).ShouldHaveSingleItem();
        original.CreatedTaskId.ShouldBeNull();
        original.Detail.ShouldContain("disk_floor_below");
        (await world.ReloadScheduleAsync(created.Id)).NextFireAt.ShouldBeNull();

        clock.Advance(TimeSpan.FromMinutes(1));
        await world.ClaimAndFireAsync(created.Id);
        var deferred = (await world.FiresAsync(created.Id)).ShouldHaveSingleItem();
        deferred.Id.ShouldBe(original.Id);
        deferred.Outcome.ShouldBe(ScheduleFireOutcome.DeferredForDisk);
        deferred.CompletedAt.ShouldBe(clock.GetUtcNow().UtcDateTime);

        delegates.Refusal = null;
        clock.Advance(TimeSpan.FromSeconds(5));
        await world.ClaimAndFireAsync(created.Id);
        delegates.Created.ShouldBeEmpty("the disk deferral backs off even if the next sweep sees recovery");

        clock.Advance(TimeSpan.FromMinutes(1));
        await world.ClaimAndFireAsync(created.Id);
        await world.ClaimAndFireAsync(created.Id);
        var recovered = (await world.FiresAsync(created.Id)).ShouldHaveSingleItem();
        recovered.Id.ShouldBe(original.Id);
        recovered.FireNumber.ShouldBe(original.FireNumber);
        recovered.DueAt.ShouldBe(original.DueAt);
        recovered.Outcome.ShouldBe(ScheduleFireOutcome.Delegated, recovered.Detail);
        recovered.CreatedTaskId.ShouldBe(delegates.Created.ShouldHaveSingleItem().Id);
        (await world.ReloadScheduleAsync(created.Id)).FireCount.ShouldBe(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_definitive_create_failure_completes_the_disk_retry_and_stops_the_sweep(bool repeat)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        var delegates = new FakeScheduledDelegates
        {
            Refusal = new ConflictException("disk_floor_below: runner=desktop free=25 floor=30", "disk_floor_below"),
        };
        await using var world = await World.CreateAsync(delegates: delegates, clock: clock);
        var due = clock.GetUtcNow().UtcDateTime.AddMinutes(1);
        var request = DelegateSchedule(acceptSpend: true) with
        {
            Repeat = repeat ? ScheduleRepeat.Interval : ScheduleRepeat.Once,
            EveryMinutes = repeat ? 10 : null,
            AnchorAt = repeat ? due : null,
            FireAt = repeat ? null : due,
        };
        var created = await world.Schedules.CreateAsync(request, CancellationToken.None);
        clock.Advance(TimeSpan.FromMinutes(1));
        await world.RestartAndSweepAsync();
        var original = (await world.FiresAsync(created.Id)).ShouldHaveSingleItem();
        original.Outcome.ShouldBe(ScheduleFireOutcome.DeferredForDisk);

        delegates.Refusal = new IOException("database connection interrupted");
        clock.Advance(TimeSpan.FromMinutes(1));
        await world.RestartAndSweepAsync();
        (await world.FiresAsync(created.Id)).ShouldHaveSingleItem().Outcome.ShouldBe(ScheduleFireOutcome.Claimed);

        var missing = Guid.NewGuid();
        delegates.Refusal = new NotFoundException(nameof(AgentTask), missing);
        clock.Advance(TimeSpan.FromMinutes(6));
        await world.RestartAndSweepAsync();
        var failed = (await world.FiresAsync(created.Id)).ShouldHaveSingleItem();
        failed.Id.ShouldBe(original.Id);
        failed.Outcome.ShouldBe(ScheduleFireOutcome.Failed, "a missing follow-up task cannot become retryable again");
        failed.Detail.ShouldContain(missing.ToString());

        delegates.Refusal = null;
        clock.Advance(TimeSpan.FromMinutes(10));
        await world.RestartAndSweepAsync();
        var final = await world.FiresAsync(created.Id);
        final.Single(fire => fire.Id == original.Id).Outcome.ShouldBe(ScheduleFireOutcome.Failed);
        if (repeat)
            final.Single(fire => fire.FireNumber == 2).CreatedTaskId.ShouldBe(delegates.Created.ShouldHaveSingleItem().Id);
        else
            delegates.Created.ShouldBeEmpty();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task a_disk_retry_recovers_across_restart_on_either_side_of_task_creation(bool afterCreate)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        var fault = new InterruptDiskRetry(afterCreate);
        await using var world = await World.CreateAsync(realDelegates: true, interceptor: fault, clock: clock);
        var due = clock.GetUtcNow().UtcDateTime.AddMinutes(1);
        var request = DelegateSchedule(acceptSpend: true) with
        {
            Repeat = ScheduleRepeat.Once, EveryMinutes = null, AnchorAt = null, FireAt = due, MissedGraceMinutes = 0,
            Delegate = new CreateAgentTaskRequest("recover the disk retry", Title: "Disk retry", Role: AgentTaskRole.Code,
                Workspace: WorkspaceMode.Worktree, WorkingDirectory: DelegateScriptRunner.RepoRoot),
        };
        var created = await world.Schedules.CreateAsync(request, CancellationToken.None);
        clock.Advance(TimeSpan.FromMinutes(1));
        await world.ClaimAndFireAsync(created.Id);
        var deferred = (await world.FiresAsync(created.Id)).ShouldHaveSingleItem();
        deferred.Outcome.ShouldBe(ScheduleFireOutcome.DeferredForDisk, deferred.Detail);
        (await world.ReloadScheduleAsync(created.Id)).NextFireAt.ShouldBeNull();

        clock.Advance(TimeSpan.FromMinutes(1));
        await Should.ThrowAsync<OperationCanceledException>(() => world.ClaimAndFireAsync(created.Id));
        var interrupted = (await world.FiresAsync(created.Id)).ShouldHaveSingleItem();
        interrupted.Outcome.ShouldBe(ScheduleFireOutcome.Claimed);
        interrupted.CreatedTaskId.ShouldBeNull();
        var tasksBeforeRestart = await world.TasksAsync();
        tasksBeforeRestart.Count.ShouldBe(afterCreate ? 1 : 0);

        await world.RestartAndSweepAsync();
        (await world.FiresAsync(created.Id)).ShouldHaveSingleItem().Outcome.ShouldBe(ScheduleFireOutcome.Claimed);
        clock.Advance(TimeSpan.FromHours(1));
        await world.RestartAndSweepAsync();
        await world.RestartAndSweepAsync();

        var recovered = (await world.FiresAsync(created.Id)).ShouldHaveSingleItem();
        recovered.Outcome.ShouldBe(ScheduleFireOutcome.Delegated, recovered.Detail);
        recovered.Id.ShouldBe(deferred.Id);
        recovered.DueAt.ShouldBe(due);
        recovered.FireNumber.ShouldBe(1);
        var task = (await world.TasksAsync()).ShouldHaveSingleItem();
        recovered.CreatedTaskId.ShouldBe(task.Id);
        if (afterCreate)
            task.Id.ShouldBe(tasksBeforeRestart.ShouldHaveSingleItem().Id);
    }

    private sealed class InterruptDiskRetry(bool afterCreate) : SaveChangesInterceptor
    {
        private bool _deferred;
        private bool _interrupted;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var createsTask = eventData.Context!.ChangeTracker.Entries<AgentTask>()
                .Any(entry => entry.State == EntityState.Added);
            if (createsTask && !_deferred)
            {
                _deferred = true;
                throw new ConflictException("disk_floor_below: runner=desktop free=25 floor=30", "disk_floor_below");
            }

            var linksTask = eventData.Context.ChangeTracker.Entries<ScheduleFire>()
                .Any(entry => entry.State == EntityState.Modified && entry.Entity.Outcome == ScheduleFireOutcome.Delegated);
            if (!_interrupted && (afterCreate ? linksTask : createsTask))
            {
                _interrupted = true;
                throw new OperationCanceledException("schedule worker stopped");
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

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
        public Exception? Refusal { get; set; }

        public Task<Guid> CreateAsync(Guid fireId, CreateAgentTaskRequest request, CancellationToken ct)
        {
            if (Refusal is not null)
                throw Refusal;
            Created.Add((fireId, request));
            OpenTasks.Add(fireId);
            return Task.FromResult(fireId);
        }

        public Task<bool> WasCreatedAsync(Guid fireId, CancellationToken ct) =>
            Task.FromResult(Created.Any(task => task.Id == fireId));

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
        public ScheduleService Schedules { get; }
        public ScheduleFireQueue Queue { get; }

        public static async Task<World> CreateAsync(
            IScheduledCardActions? cardActions = null,
            IScheduledDelegates? delegates = null,
            IScheduledReviewRuns? reviewRuns = null,
            bool realDelegates = false,
            IInterceptor? interceptor = null,
            TimeProvider? clock = null)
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
            services.AddSingleton(Options.Create(new DelegationSettings { AllowedRoots = [DelegateScriptRunner.RepoRoot] }));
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
            if (cardActions is not null)
                services.AddSingleton(cardActions);
            else
                services.AddScoped<IScheduledCardActions>(sp => sp.GetRequiredService<CardService>());
            services.AddScoped<CardWorkTransitionService>();
            if (delegates is not null)
                services.AddSingleton(delegates);
            if (realDelegates)
            {
                // GitHub #98 (CARD-2192): the production adapter over a minimal AgentTaskService, as RolePolicyInvalidValuesCreateTests builds it.
                services.AddSingleton<DelegationWorkspaceResolver>();
                services.AddSingleton<IDelegateSessionStopper, RecordingSessionStopper>();
                services.AddScoped(sp => new AgentTaskService(
                    sp.GetRequiredService<AppDbContext>(), sp.GetRequiredService<DelegationWorkspaceResolver>(),
                    sp.GetRequiredService<IOptions<DelegationSettings>>(), sp.GetRequiredService<IEventBus>(),
                    sp.GetRequiredService<IDelegateSessionStopper>(), TimeProvider.System, NullLogger<AgentTaskService>.Instance));
                services.AddScoped<IScheduledDelegates, ScheduledDelegates>();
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
        public async Task FireNowAndRunAsync(Guid scheduleId)
        {
            await Schedules.FireNowAsync(scheduleId, CancellationToken.None);
            while (Queue.TryDequeue(out var claim))
            {
                if (claim.ScheduleId == scheduleId)
                    await Schedules.FireAsync(claim, CancellationToken.None);
            }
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

        public async Task RestartAndSweepAsync()
        {
            var queue = new ScheduleFireQueue();
            await using (var scope = _provider.CreateAsyncScope())
                await ActivatorUtilities.CreateInstance<ScheduleService>(scope.ServiceProvider, queue)
                    .ClaimDueAsync(CancellationToken.None);

            while (queue.TryDequeue(out var claim))
            {
                await using var scope = _provider.CreateAsyncScope();
                await ActivatorUtilities.CreateInstance<ScheduleService>(scope.ServiceProvider, queue)
                    .FireAsync(claim, CancellationToken.None);
            }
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

        public async Task<AgentTask> SeedTaskAsync(Guid cardId, AgentTaskStatus status, DateTime? dispatchedAt)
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

        public async Task<Guid> SeedAgentAsync(bool keepSix)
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
