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
using Microsoft.Extensions.DependencyInjection;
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
    [Arguments(AgentTaskStatus.Dispatched, 1)]
    // Past the delivery deadline the watchdog has an opinion too.
    [Arguments(AgentTaskStatus.Dispatched, 20)]
    [Arguments(AgentTaskStatus.Working, 1)]
    public async Task C2792_A_live_remote_session_with_a_dead_row_keeps_its_task(AgentTaskStatus status, int age)
    {
        await using var world = await OwnerWorld.OpenAsync();
        var task = await world.SeedAsync("runner-a", DeadRow, status, age: age);
        world.Directory.Lists("runner-a", Listed(task.SessionId, "Running", task.StartedAt, null, task.StartedAt));

        await world.PassGraceAsync();
        await world.PassGraceAsync();

        (await world.TaskAsync(task)).Status.ShouldBe(status);
        (await world.NotesAsync(task)).ShouldBeEmpty();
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

        private OwnerWorld(IsolatedTestSchema schema)
        {
            _schema = schema;
            _host = OpenSweep(schema.ConnectionString, Runner, Stopper, Clock, new DeadSessionFirstSeenState(),
                directory: Directory, configure: services => services.AddSingleton(
                    Options.Create(new SessionReconciliationSettings { Enabled = true, LaunchResumeEnabled = true })));
        }

        public CountingRunner Runner { get; } = new();
        public RecordingSessionStopper Stopper { get; } = new();
        public FakeTimeProvider Clock { get; } = new(DateTimeOffset.UtcNow);
        public OwnerDirectory Directory { get; } = new();

        public static async Task<OwnerWorld> OpenAsync() => new(await TestDbFixture.CreateIsolatedSchemaAsync());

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
