using System.Collections.Concurrent;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2792. The dead-session sweep and the delivery watchdog judge a session by the runner that owns it. The local
/// runner is the desktop's; <c>runner-a</c> and <c>runner-b</c> are remote. Every case runs the whole dispatcher tick.
/// </summary>
public partial class DelegationDispatchRecoveryBoundaryTests
{
    private const string DeadRow = "process vanished";
    private static readonly TimeSpan PastGrace = TimeSpan.FromMinutes(3) + TimeSpan.FromSeconds(1);

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task C2883_Repair_a_silent_local_launch_tells_the_caller_once_and_waits_for_proof(bool running)
    {
        await using var world = await OwnerWorld.OpenAsync();
        var task = await world.SeedAsync(null, null, session: SessionStatus.Starting);
        world.Runner.ThrowOnList = new TaskCanceledException("deadline");

        await world.TickAsync();
        await world.TickAsync();
        (await world.TaskAsync(task)).Status.ShouldBe(AgentTaskStatus.Dispatched);
        world.Stopper.Killed.ShouldBeEmpty();
        var note = (await world.NotesAsync(task)).ShouldHaveSingleItem();
        note.ShouldContain("runner does not answer");
        note.ShouldNotContain("has ended");
        (await world.AttentionAsync(task)).Headline.ShouldContain("runner does not answer");

        world.Runner.ThrowOnList = null;
        if (running)
            world.OwnerLists(null, Listed(task.SessionId, "Running", task.StartedAt, null, task.StartedAt));
        await world.TickAsync();
        world.State.HoldOf(task.TaskId).ShouldBeNull();
        (await world.TaskAsync(task)).Status.ShouldBe(running ? AgentTaskStatus.Dispatched : AgentTaskStatus.Failed);
        if (running)
            (await world.AttentionAsync(task)).Headline.ShouldNotContain("runner does not answer");
    }

    [Test]
    [Arguments(AgentTaskStatus.Dispatched, 1)]
    // Past the delivery deadline the watchdog has an opinion too.
    [Arguments(AgentTaskStatus.Dispatched, 20)]
    [Arguments(AgentTaskStatus.Working, 1)]
    public async Task C2792_A_live_remote_session_with_a_dead_row_keeps_its_task(AgentTaskStatus status, int age)
    {
        await using var world = await OwnerWorld.OpenAsync();
        var task = await world.SeedAsync("runner-a", DeadRow, status, age: age);
        world.Directory.Lists("runner-a", Listed(task.SessionId, "Running", task.StartedAt, null, task.StartedAt));

        for (var i = 0; i < 5; i++)
            await world.PassGraceAsync();

        (await world.TaskAsync(task)).Status.ShouldBe(status);
        world.Stopper.Killed.ShouldBeEmpty();
        // Nothing else ends this wait, so the caller hears of it once, with the way out. The board says the same.
        var note = (await world.NotesAsync(task)).ShouldHaveSingleItem();
        note.ShouldContain(DelegationReportFormatter.Short(task.TaskId));
        note.ShouldContain("runner 'runner-a' still runs");
        note.ShouldContain($"POST /api/agent-tasks/{task.TaskId:D}/cancel");
        var row = await world.AttentionAsync(task);
        row.Kind.ShouldBe(AttentionKind.DeadSession);
        row.Headline.ShouldContain("runner 'runner-a' still runs");
        row.Headline.ShouldContain("Cancel");
    }

    [Test]
    [Arguments("living")]
    [Arguments("silent")]
    public async Task C2792_A_report_in_the_transcript_settles_a_task_that_is_held(string why)
    {
        await using var world = await OwnerWorld.OpenAsync();
        var task = await world.SeedAsync("runner-a", DeadRow, AgentTaskStatus.Working);
        await world.AddReportAsync(task);
        if (why == "living")
            world.Directory.Lists("runner-a", Listed(task.SessionId, "Running", task.StartedAt, null, task.StartedAt));
        else
            world.Directory.Silent("runner-a", "unavailable", world.Clock);

        // Only the dead-session sweep: the sweep for deferred reports finds a marked one too.
        await world.SweepAsync();
        world.Clock.Advance(PastGrace);
        await world.SweepAsync();

        (await world.TaskAsync(task)).Status.ShouldBe(AgentTaskStatus.Succeeded, await world.HistoryAsync(task));
        (await world.NotesAsync(task)).ShouldHaveSingleItem().ShouldContain("Shipped the work");
    }

    [Test]
    [Arguments("Stopping", null, AgentTaskStatus.Dispatched)]
    [Arguments("Running", 0, AgentTaskStatus.Failed)]
    public async Task C2792_Only_an_exit_ends_a_listed_process(string listed, int? exitCode, AgentTaskStatus expected)
    {
        await using var world = await OwnerWorld.OpenAsync();
        var task = await world.SeedAsync("runner-a", DeadRow);
        world.Directory.Lists("runner-a",
            Listed(task.SessionId, listed, task.StartedAt, null, task.StartedAt) with { ExitCode = exitCode });

        await world.PassGraceAsync();

        (await world.TaskAsync(task)).Status.ShouldBe(expected);
    }

    [Test]
    public async Task C2792_A_retirement_before_the_session_started_proves_nothing_about_it()
    {
        await using var world = await OwnerWorld.OpenAsync();
        var task = await world.SeedAsync("runner-a", DeadRow);
        world.Directory.Lists("runner-a", Listed(task.SessionId, "Running", task.StartedAt, null, task.StartedAt));
        world.Directory.Retired["runner-a"] = (task.StartedAt.AddMinutes(-5), "forced:replaced");

        await world.PassGraceAsync();

        (await world.TaskAsync(task)).Status.ShouldBe(AgentTaskStatus.Dispatched);
        world.Directory.Asked.ShouldBe(["runner-a"]);
    }

    [Test]
    public async Task C2792_A_runner_that_refuses_quickly_is_asked_again_on_the_next_tick()
    {
        await using var world = await OwnerWorld.OpenAsync();
        var task = await world.SeedAsync("runner-a", null, session: SessionStatus.Starting);
        world.Directory.Silent("runner-a", "unavailable", world.Clock);
        await world.TickAsync();

        // No time passes: only a runner that let the time limit pass gets a rest.
        world.Directory.Lists("runner-a");
        await world.TickAsync();

        (await world.TaskAsync(task)).Status.ShouldBe(AgentTaskStatus.Failed);
    }

    /// <summary>The runner alarm knows neither a slow runner nor one whose outages are shorter than its own grace.</summary>
    [Test]
    [Arguments("unavailable", SessionStatus.Failed)]
    [Arguments("hangs", SessionStatus.Failed)]
    [Arguments("unavailable", SessionStatus.Starting)]
    public async Task C2792_A_long_silence_is_told_to_the_caller_once(string silence, SessionStatus session)
    {
        await using var world = await OwnerWorld.OpenAsync();
        var task = await world.SeedAsync("runner-a", DeadRow, session: session);
        world.Directory.Silent("runner-a", silence, world.Clock);

        await world.PassGraceAsync();
        await world.PassGraceAsync();
        (await world.NotesAsync(task)).ShouldBeEmpty("a short outage is no news");
        for (var i = 0; i < 6; i++)
            await world.PassGraceAsync();

        (await world.TaskAsync(task)).Status.ShouldBe(AgentTaskStatus.Dispatched);
        var note = (await world.NotesAsync(task)).ShouldHaveSingleItem();
        note.ShouldContain("runner-a");
        note.ShouldContain($"POST /api/agent-tasks/{task.TaskId:D}/cancel");
        if (session == SessionStatus.Failed)
            (await world.AttentionAsync(task)).Headline.ShouldContain("runner 'runner-a' does not answer");
    }

    [Test]
    public async Task C2792_An_answer_ends_the_silence_that_is_counted()
    {
        await using var world = await OwnerWorld.OpenAsync();
        var task = await world.SeedAsync("runner-a", null, session: SessionStatus.Starting);
        for (var i = 0; i < 4; i++)
        {
            world.Directory.Silent("runner-a", "unavailable", world.Clock);
            await world.PassGraceAsync();
            world.Directory.Lists("runner-a", Listed(task.SessionId, "Running", task.StartedAt, null, task.StartedAt));
            await world.TickAsync();
        }

        (await world.NotesAsync(task)).ShouldBeEmpty();
    }

    [Test]
    public async Task C2792_A_disabled_runner_counts_as_one_that_is_not_configured()
    {
        await using var world = await OwnerWorld.OpenAsync(services => services.AddSingleton(new PhoneHomeLaunchPolicy(
            Options.Create(new PhoneHomeRunnerSettings { Enabled = true, Runners = new() { ["runner-a"] = new() { Enabled = false } } }))));
        var task = await world.SeedAsync("runner-a", DeadRow);
        world.Directory.Silent("runner-a", "unavailable", world.Clock);

        await world.PassGraceAsync();

        (await world.NotesAsync(task)).ShouldHaveSingleItem().ShouldContain("disabled");
    }

    [Test]
    public async Task C2792_A_note_that_could_not_be_stored_is_sent_later()
    {
        await using var world = await OwnerWorld.OpenAsync();
        var task = await world.SeedAsync("runner-a", DeadRow);
        world.RefuseNotes.On = true;
        await world.PassGraceAsync();
        world.RefuseNotes.Refused.ShouldBeGreaterThan(0);
        (await world.NotesAsync(task)).ShouldBeEmpty();

        world.RefuseNotes.On = false;
        await world.PassGraceAsync();
        await world.PassGraceAsync();

        (await world.NotesAsync(task)).ShouldHaveSingleItem().ShouldContain("runner-a");
    }

    /// <summary>The queue stores the note first and then asks the caller's own runner whether it is idle.</summary>
    [Test]
    [Arguments("living")]
    [Arguments("unconfigured")]
    public async Task C2792_A_note_stored_while_the_caller_s_runner_is_down_is_not_repeated(string why)
    {
        await using var world = await OwnerWorld.OpenAsync();
        var task = await world.SeedAsync("runner-a", DeadRow);
        if (why == "living")
            world.Directory.Lists("runner-a", Listed(task.SessionId, "Running", task.StartedAt, null, task.StartedAt));
        await world.EditSessionAsync(task with { SessionId = task.ParentId!.Value }, row =>
        {
            row.Status = SessionStatus.Running;
            row.EndedAt = null;
        });
        world.Runner.Down = true;

        for (var i = 0; i < 5; i++)
            await world.PassGraceAsync();

        (await world.NotesAsync(task)).ShouldHaveSingleItem().ShouldContain("runner-a");
    }

    [Test]
    public async Task C2792_An_answer_ends_the_silence_even_when_the_task_stays_open()
    {
        await using var world = await OwnerWorld.OpenAsync();
        // This reason keeps the task open while the runner lists the session, except for the exit of this very process.
        var task = await world.SeedAsync("runner-a", SessionReconciliationService.RunnerUnknownSessionReason);
        world.Directory.Silent("runner-a", "unavailable", world.Clock);
        await world.PassGraceAsync();
        (await world.AttentionAsync(task)).Headline.ShouldContain("does not answer");

        world.Directory.Lists("runner-a", Listed(task.SessionId, "Exited", task.StartedAt, null, task.StartedAt.AddMinutes(5)));
        for (var i = 0; i < 5; i++)
            await world.PassGraceAsync();
        (await world.TaskAsync(task)).Status.ShouldBe(AgentTaskStatus.Dispatched);
        (await world.AttentionAsync(task)).Headline.ShouldNotContain("does not answer");

        world.Directory.Silent("runner-a", "unavailable", world.Clock);
        await world.PassGraceAsync();
        (await world.NotesAsync(task)).ShouldBeEmpty("this silence is a new one");
    }

    [Test]
    public async Task C2792_A_launch_that_waits_for_its_runner_is_logged_once_and_not_on_every_tick()
    {
        await using var world = await OwnerWorld.OpenAsync();
        await world.SeedAsync("runner-a", null, session: SessionStatus.Starting);
        world.Directory.Silent("runner-a", "unavailable", world.Clock);

        for (var i = 0; i < 5; i++)
            await world.TickAsync();

        world.Log.Lines.Count(line => line.Contains("runner-a", StringComparison.Ordinal)).ShouldBe(1);
    }

    [Test]
    [Arguments("absent")]
    [Arguments("exited")]
    public async Task C2792_A_remote_session_its_runner_no_longer_runs_fails_its_task(string answer)
    {
        await using var world = await OwnerWorld.OpenAsync();
        var task = await world.SeedAsync("runner-a", DeadRow);
        world.Directory.Lists("runner-a", answer == "exited"
            ? [Listed(task.SessionId, "Exited", task.StartedAt, null, task.StartedAt)] : []);
        // The other runners say nothing about this session, whatever they list.
        world.Runner.Sessions.Add(Listed(task.SessionId, "Running", task.StartedAt, null, task.StartedAt));

        await world.PassGraceAsync();

        (await world.TaskAsync(task)).Status.ShouldBe(AgentTaskStatus.Failed);
        (await world.NotesAsync(task)).ShouldHaveSingleItem().ShouldContain(DeadRow);
    }

    [Test]
    [Arguments("unavailable")]
    [Arguments("throws")]
    [Arguments("hangs")]
    public async Task C2792_A_silent_runner_is_no_proof_of_death(string silence)
    {
        await using var world = await OwnerWorld.OpenAsync();
        var task = await world.SeedAsync("runner-a", DeadRow);
        world.Directory.Silent("runner-a", silence, world.Clock);

        await world.PassGraceAsync();
        (await world.TaskAsync(task)).Status.ShouldBe(AgentTaskStatus.Dispatched);

        // It answers again: a report that arrives now still gets its whole grace.
        world.Directory.Lists("runner-a");
        world.Clock.Advance(TimeSpan.FromMinutes(1));
        await world.TickAsync();
        (await world.TaskAsync(task)).Status.ShouldBe(AgentTaskStatus.Dispatched);
        await world.PassGraceAsync();
        (await world.TaskAsync(task)).Status.ShouldBe(AgentTaskStatus.Failed);
    }

    [Test]
    [Arguments("unconfigured", SessionStatus.Failed)]
    [Arguments("retired", SessionStatus.Failed)]
    [Arguments("unconfigured", SessionStatus.Starting)]
    [Arguments("retired", SessionStatus.Starting)]
    public async Task C2792_A_runner_that_cannot_answer_again_holds_the_task_and_tells_the_caller_once(
        string why, SessionStatus session)
    {
        await using var world = await OwnerWorld.OpenAsync();
        var task = await world.SeedAsync("runner-a", DeadRow, session: session);
        if (why == "retired")
        {
            world.Directory.Silent("runner-a", "unavailable", world.Clock);
            world.Directory.Retired["runner-a"] = (task.StartedAt.AddMinutes(5), RunnerRetireService.IdleDisconnected);
        }

        for (var i = 0; i < 3; i++)
            await world.PassGraceAsync();

        (await world.TaskAsync(task)).Status.ShouldBe(AgentTaskStatus.Dispatched);
        var note = (await world.NotesAsync(task)).ShouldHaveSingleItem();
        note.ShouldContain("runner-a");
        note.ShouldContain(DelegationReportFormatter.Short(task.TaskId));
        note.ShouldContain("cancel");
        world.Stopper.Killed.ShouldBeEmpty();
    }

    [Test]
    [Arguments("exit-code")]
    [Arguments("exit-signal")]
    [Arguments("runner-proof")]
    [Arguments("retired-by-operator")]
    [Arguments("runner-retired")]
    public async Task C2792_A_row_that_proves_its_end_asks_no_runner(string proof)
    {
        await using var world = await OwnerWorld.OpenAsync();
        var task = await world.SeedAsync("runner-a", DeadRow);
        world.Directory.Silent("runner-a", "unavailable", world.Clock);
        if (proof == "runner-retired")
            world.Directory.Retired["runner-a"] = (task.StartedAt.AddMinutes(5), "forced:replaced");
        await world.EditSessionAsync(task, row =>
        {
            if (proof == "exit-code") row.ExitCode = 1;
            if (proof == "exit-signal") row.ExitSignal = 9;
            if (proof == "runner-proof") row.FailureReason = SessionEndProof.Runner;
            if (proof == "retired-by-operator") row.FailureReason = RunnerRetireService.RetiredByOperator("runner-a") + " replaced";
        });

        await world.PassGraceAsync();

        (await world.TaskAsync(task)).Status.ShouldBe(AgentTaskStatus.Failed);
        world.Directory.Asked.ShouldBeEmpty();
    }

    [Test]
    public async Task C2792_A_silent_local_runner_holds_only_its_own_tasks()
    {
        await using var world = await OwnerWorld.OpenAsync();
        var local = await world.SeedAsync(null, DeadRow);
        var remote = await world.SeedAsync("runner-a", DeadRow);
        world.Directory.Lists("runner-a");
        world.Runner.ThrowOnList = new HttpRequestException("connection refused");

        await world.PassGraceAsync();

        (await world.TaskAsync(local)).Status.ShouldBe(AgentTaskStatus.Dispatched);
        (await world.TaskAsync(remote)).Status.ShouldBe(AgentTaskStatus.Failed);
    }

    [Test]
    public async Task C2792_One_question_per_runner_and_grace_answers_all_its_tasks()
    {
        await using var world = await OwnerWorld.OpenAsync();
        var gone = await world.SeedAsync("runner-a", DeadRow);
        var alive = await world.SeedAsync("runner-a", DeadRow);
        world.Directory.Lists("runner-a", Listed(alive.SessionId, "Running", alive.StartedAt, null, alive.StartedAt));

        for (var i = 0; i < 5; i++)
            await world.TickAsync();
        world.Directory.Asked.ShouldBeEmpty("nothing is judged inside the grace");
        await world.PassGraceAsync();
        for (var i = 0; i < 5; i++)
            await world.TickAsync();

        world.Directory.Asked.ShouldBe(["runner-a"]);
        (await world.TaskAsync(gone)).Status.ShouldBe(AgentTaskStatus.Failed);
        (await world.TaskAsync(alive)).Status.ShouldBe(AgentTaskStatus.Dispatched);
    }

    [Test]
    [Arguments(SessionStatus.Failed)]
    [Arguments(SessionStatus.Starting)]
    public async Task C2792_Slow_runners_cost_the_tick_one_short_wait_and_then_rest(SessionStatus session)
    {
        await using var world = await OwnerWorld.OpenAsync();
        var a = await world.SeedAsync("runner-a", DeadRow, session: session);
        var b = await world.SeedAsync("runner-b", DeadRow, session: session);
        foreach (var id in new[] { "runner-a", "runner-b" })
            world.Directory.Silent(id, "hangs", world.Clock, advance: id == "runner-b" ? TimeSpan.FromSeconds(5) : TimeSpan.Zero);

        if (session == SessionStatus.Starting)
            await world.TickAsync();
        else
            await world.PassGraceAsync();
        // Both were asked before the one time limit passed.
        world.Directory.Asked.Order().ShouldBe(["runner-a", "runner-b"]);
        for (var i = 0; i < 5; i++)
            await world.TickAsync();

        world.Directory.Asked.Count.ShouldBe(2, "a runner that let the limit pass is left alone for a while");
        (await world.TaskAsync(a)).Status.ShouldBe(AgentTaskStatus.Dispatched);
        (await world.TaskAsync(b)).Status.ShouldBe(AgentTaskStatus.Dispatched);
    }

    [Test]
    public async Task C2792_An_interrupted_remote_launch_is_deferred_by_the_watchdog()
    {
        await using var world = await OwnerWorld.OpenAsync();
        var task = await world.SeedAsync("runner-a", null, session: SessionStatus.Starting);
        world.Directory.Lists("runner-a", Listed(task.SessionId, "Running", task.StartedAt, null, task.StartedAt));

        await world.TickAsync();

        (await world.TaskAsync(task)).Status.ShouldBe(AgentTaskStatus.Dispatched);
        world.Stopper.Killed.ShouldBeEmpty();
    }

    [Test]
    [Arguments("unavailable")]
    [Arguments("throws")]
    [Arguments("hangs")]
    public async Task C2792_The_watchdog_fails_no_launch_while_its_runner_is_silent(string silence)
    {
        await using var world = await OwnerWorld.OpenAsync();
        var task = await world.SeedAsync("runner-a", null, session: SessionStatus.Starting);
        world.Directory.Silent("runner-a", silence, world.Clock);

        await world.TickAsync();

        (await world.TaskAsync(task)).Status.ShouldBe(AgentTaskStatus.Dispatched);
        world.Stopper.Killed.ShouldBeEmpty();

        // The runner is back and has no such process: the launch was lost, as today.
        world.Directory.Lists("runner-a");
        world.Clock.Advance(TimeSpan.FromMinutes(1));
        await world.TickAsync();
        (await world.TaskAsync(task)).Status.ShouldBe(AgentTaskStatus.Failed);
    }

    [Test]
    [Arguments("runner-a")]
    [Arguments("local")]
    public async Task C2790_The_watchdog_asks_the_session_s_own_runner_whether_it_reads_the_transcript(string blind)
    {
        await using var world = await OwnerWorld.OpenAsync();
        var task = await world.SeedAsync("runner-a", null, session: SessionStatus.Running, age: 20, deliveryAttempts: 1);
        await world.EditTaskAsync(task, row => row.AgentKind = AgentKind.Codex);
        // A reused session: the recovery of a missing first brief has no say here.
        await world.EditSessionAsync(task, row => row.StartedAt = row.StartedAt.AddMinutes(-1));
        world.Directory.Lists("runner-a", Listed(task.SessionId, "Running", task.StartedAt, null, task.StartedAt));
        (blind == "local" ? world.Runner : world.Directory.Clients["runner-a"]).Blind = blind;

        await world.TickAsync();

        var failed = await world.TaskAsync(task);
        failed.Status.ShouldBe(AgentTaskStatus.Failed, await world.HistoryAsync(task));
        if (blind == "local")
            failed.FailureReason.ShouldNotBeNull().ShouldContain("Boot prompt was never delivered");
        else
            failed.FailureReason.ShouldBe("runner-a is blind");
        // A session that nobody could read may have done the work.
        if (blind != "local")
            world.Stopper.Killed.ShouldBeEmpty();
    }

    private sealed class OwnerWorld : IAsyncDisposable
    {
        private readonly IsolatedTestSchema _schema;
        private readonly SweepHost _host;

        private readonly DeadSessionFirstSeenState _state = new();

        private OwnerWorld(IsolatedTestSchema schema, Action<IServiceCollection>? configure)
        {
            _schema = schema;
            _host = OpenSweep(schema.ConnectionString, Runner, Stopper, Clock, _state, RefuseNotes,
                directory: Directory, replies: true, transcriptState: true, configure: services =>
                {
                    services.AddSingleton(Options.Create(
                        new SessionReconciliationSettings { Enabled = true, LaunchResumeEnabled = true }));
                    services.AddLogging(logging => logging.AddProvider(Log));
                    configure?.Invoke(services);
                });
        }

        public string ConnectionString => _schema.ConnectionString;
        public DeadSessionFirstSeenState State => _state;
        public NoteRefusal RefuseNotes { get; } = new();
        public InformationLog Log { get; } = new();

        public CountingRunner Runner { get; } = new();
        public RecordingSessionStopper Stopper { get; } = new();
        public FakeTimeProvider Clock { get; } = new(DateTimeOffset.UtcNow);
        public OwnerDirectory Directory { get; } = new();

        public static async Task<OwnerWorld> OpenAsync(Action<IServiceCollection>? configure = null) =>
            new(await TestDbFixture.CreateIsolatedSchemaAsync(), configure);

        public Task<SeededAbsent> SeedAsync(string? runnerId, string? reason,
            AgentTaskStatus status = AgentTaskStatus.Dispatched, SessionStatus session = SessionStatus.Failed, int age = 1,
            int deliveryAttempts = 0)
        {
            var id = Guid.NewGuid();
            return DelegationDispatchRecoveryBoundaryTests.SeedAsync(_schema.ConnectionString, new AbsentShape
            {
                TaskId = id, Body = DelegationReportFormatter.TaskMarker(id) + "\n\nDo the thing.",
                RunnerId = runnerId, SessionReason = reason, Status = status, LiveStatus = session, Parent = true,
                DeliveryAttempts = deliveryAttempts, AgeMinutes = session == SessionStatus.Starting ? 20 : age,
            });
        }

        /// <summary>A tick that waits for a stuck runner fails here instead of hanging the run.</summary>
        public Task TickAsync() => _host.TickAsync().WaitAsync(TimeSpan.FromSeconds(30));

        public Task SweepAsync() => _host.SweepAsync().WaitAsync(TimeSpan.FromSeconds(30));

        /// <summary>The first tick starts the grace, the second one is past it.</summary>
        public async Task PassGraceAsync()
        {
            await TickAsync();
            Clock.Advance(PastGrace);
            await TickAsync();
        }

        public async Task<AgentTask> TaskAsync(SeededAbsent seeded)
        {
            await using var db = Db();
            return await db.AgentTasks.SingleAsync(t => t.Id == seeded.TaskId);
        }

        /// <summary>What the session's own runner lists, the local one when it has none.</summary>
        public void OwnerLists(string? runnerId, params SessionRunnerSessionDto[] sessions)
        {
            if (runnerId is null)
                Runner.Sessions.AddRange(sessions);
            else
                Directory.Lists(runnerId, sessions);
        }

        public async Task<List<SessionQueuedMessage>> BriefsAsync(SeededAbsent seeded)
        {
            await using var db = Db();
            return await db.SessionQueuedMessages.Where(m => m.AgentSessionId == seeded.SessionId).ToListAsync();
        }

        public async Task<List<string>> NotesAsync(SeededAbsent seeded)
        {
            await using var db = Db();
            return await db.SessionQueuedMessages.Where(m => m.AgentSessionId == seeded.ParentId).Select(m => m.Body).ToListAsync();
        }

        public async Task EditSessionAsync(SeededAbsent seeded, Action<AgentSession> edit)
        {
            await using var db = Db();
            edit(await db.AgentSessions.SingleAsync(s => s.Id == seeded.SessionId));
            await db.SaveChangesAsync();
        }

        public async Task<string> HistoryAsync(SeededAbsent seeded)
        {
            await using var db = Db();
            return string.Join("\n", await db.AgentTaskEvents.Where(e => e.AgentTaskId == seeded.TaskId)
                .OrderBy(e => e.At).Select(e => e.Type + ": " + e.Detail).ToListAsync());
        }

        /// <summary>What the attention feed shows for the task.</summary>
        public async Task<AttentionItemDto> AttentionAsync(SeededAbsent seeded)
        {
            await using var db = Db();
            var feed = await new AttentionService(new AttentionStore(db), Runner, Options.Create(new SupervisionSettings()),
                Options.Create(new DelegationSettings()), Clock, NullLogger<AttentionService>.Instance,
                deadSessions: _state).GetAsync(CancellationToken.None);
            return feed.Items.Single(item => item.TaskId == seeded.TaskId);
        }

        /// <summary>The delegate answered the brief and marked its report as done.</summary>
        public async Task AddReportAsync(SeededAbsent seeded)
        {
            await using var db = Db();
            var at = DateTime.UtcNow.AddSeconds(-30);
            var sequence = 0;
            void Add(string kind, string role, string? text, string? stop = null) => db.TranscriptEntries.Add(new TranscriptEntry
            {
                Id = Guid.NewGuid(), AgentSessionId = seeded.SessionId, Sequence = ++sequence, Kind = kind, Role = role,
                Uuid = Guid.NewGuid().ToString("N"), Text = text, StopReason = stop, Timestamp = at, CreatedAt = at,
                ApiCallId = role == "assistant" ? "msg_c2792" : null,
            });
            Add(TranscriptKinds.UserPrompt, "user", DelegationReportFormatter.TaskMarker(seeded.TaskId) + "\n\nDo the thing.");
            Add(TranscriptKinds.AssistantText, "assistant",
                "Shipped the work.\n" + DelegationReportFormatter.ReportToken(seeded.TaskId, "done"));
            Add(TranscriptKinds.TurnEnd, "assistant", null, TranscriptKinds.StopReasons.EndTurn);
            await db.SaveChangesAsync();
        }

        public async Task EditTaskAsync(SeededAbsent seeded, Action<AgentTask> edit)
        {
            await using var db = Db();
            edit(await db.AgentTasks.SingleAsync(t => t.Id == seeded.TaskId));
            await db.SaveChangesAsync();
        }

        private AppDbContext Db() => new(TestDbFixture.CreateDbContextOptions(_schema.ConnectionString));

        public async ValueTask DisposeAsync()
        {
            await _host.DisposeAsync();
            await _schema.DisposeAsync();
        }
    }

    /// <summary>While on, no message for a session can be stored.</summary>
    private sealed class NoteRefusal : SaveChangesInterceptor
    {
        public bool On { get; set; }
        public int Refused { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!On || eventData.Context!.ChangeTracker.Entries<SessionQueuedMessage>().All(e => e.State != EntityState.Added))
                return ValueTask.FromResult(result);
            Refused++;
            throw new InvalidOperationException("no room for a note");
        }
    }

    /// <summary>The dispatcher's lines from Information upwards.</summary>
    private sealed class InformationLog : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Lines { get; } = new();
        public ILogger CreateLogger(string categoryName) =>
            categoryName.EndsWith(nameof(AgentTaskDispatcher), StringComparison.Ordinal) ? this : NullLogger.Instance;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
                Lines.Enqueue(formatter(state, exception));
        }
        public void Dispose() { }
    }

    /// <summary>Remote runners by id. One that has no answer set is not configured.</summary>
    private sealed class OwnerDirectory : ISessionRunnerDirectory
    {
        private readonly ConcurrentDictionary<string, Func<CancellationToken, Task<RunnerInventory>>> _answers = new();

        public ConcurrentQueue<string> Asked { get; } = new();
        public Dictionary<string, (DateTime At, string Reason)> Retired { get; } = [];

        public void Lists(string runnerId, params SessionRunnerSessionDto[] sessions) =>
            _answers[runnerId] = _ => Task.FromResult<RunnerInventory>(new RunnerInventory.Available(sessions));

        public void Silent(string runnerId, string how, FakeTimeProvider clock, TimeSpan? advance = null) =>
            _answers[runnerId] = how switch
            {
                "unavailable" => _ => Task.FromResult<RunnerInventory>(new RunnerInventory.Unavailable("disconnected")),
                "throws" => _ => throw new HttpRequestException("connection lost"),
                _ => ct =>
                {
                    // It ignores the cancellation, as a stuck transport does. Only the caller's own limit ends the wait.
                    _ = Task.Run(() => clock.Advance(advance ?? TimeSpan.FromSeconds(5)));
                    return new TaskCompletionSource<RunnerInventory>().Task;
                },
            };

        public Task<RunnerInventory> GetInventoryAsync(string? runnerId, CancellationToken ct)
        {
            Asked.Enqueue(runnerId!);
            return _answers.TryGetValue(runnerId!, out var answer)
                ? answer(ct) : Task.FromResult<RunnerInventory>(new RunnerInventory.Unavailable("not configured"));
        }

        public RunnerState? DrainState(string? runnerId) => runnerId is not null && Retired.TryGetValue(runnerId, out var retired)
            ? new RunnerState(true, retired.At, "replaced", null, false, null, new DateTimeOffset(retired.At, TimeSpan.Zero), retired.Reason) : null;

        public IReadOnlyList<string> KnownRunnerIds => [PhoneHomeProtocol.LocalRunnerId, .. _answers.Keys];
        public ISessionRunnerClient Local => throw new NotSupportedException();
        public Dictionary<string, CountingRunner> Clients { get; } = new() { ["runner-a"] = new() };
        public ISessionRunnerClient Resolve(string? runnerId) => Clients[runnerId!];
        public Task<SessionRunnerOwner?> GetOwnerAsync(Guid sessionId, CancellationToken ct) => Task.FromResult<SessionRunnerOwner?>(null);
        public Task<SessionRunnerBinding> GetBindingAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult<SessionRunnerBinding>(SessionRunnerBinding.Local.Instance);
        public Guid? GetLiveStoreId(string? runnerId) => null;
    }
}
