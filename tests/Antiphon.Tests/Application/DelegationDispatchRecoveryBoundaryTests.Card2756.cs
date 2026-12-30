using System.Data.Common;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.WorkspaceHooks;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.Agents;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

public partial class DelegationDispatchRecoveryBoundaryTests
{
    private static SessionRunnerTranscriptDto UnboundTranscript(Guid id, DateTime? accepted) =>
        new(id, [], 0, AcceptedStartedAt: accepted, Readiness: new("Unknown", null, 0, 0, "unbound_or_revoked"));

    private static Exception DroppedConnection() => new InvalidOperationException("execution strategy",
        new Npgsql.NpgsqlException("connection dropped", new System.Net.Sockets.SocketException()));

    [Test]
    public void C2756_Wrapped_database_read_refunds_the_handoff()
    {
        var admission = new DispatchBriefRecoveryAdmission();
        var session = Guid.NewGuid();
        var task = Guid.NewGuid();
        var now = DateTime.UtcNow;
        for (var i = 0; i < 4; i++)
        {
            admission.Decide(session, task, now, now.AddMinutes(i)).ShouldBe(DispatchBriefRecoveryDecision.Admit);
            admission.ReadFailed(session, DroppedConnection());
        }
    }

    [Test]
    public async Task C2756_Wrapped_database_write_still_costs_a_handoff()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var seed = await SeedCurrentAsync(schema.ConnectionString, "Count every failed write.");
        var runner = new RecoveryRunner(seed.SessionId) { AcceptedStartedAt = seed.StartedAt };
        var adapter = new FakeAgentProtocolAdapter();
        var admission = new DispatchBriefRecoveryAdmission();
        var fault = new OnceQueuedInsertFault(DroppedConnection());
        var clock = new FakeTimeProvider(seed.DispatchedAt);
        await using var world = await OpenRecoveryAsync(schema.ConnectionString, adapter, runner, fault, admission);
        world.Harness.Runtime.SetTestAcceptedStartedAt(seed.SessionId, seed.StartedAt);
        for (var i = 0; i < 3; i++)
        {
            fault.Armed = true;
            await world.DiscoverAsync(seed, clock);
            adapter.ReadyWaits.ShouldBe(i + 1);
            fault.Armed.ShouldBeFalse($"insert {i + 1}");
            clock.Advance(TimeSpan.FromMinutes(1));
        }
        await world.DiscoverAsync(seed, clock);
        admission.AdmitCount.ShouldBe(3);
        adapter.SubmittedBodies.ShouldBeEmpty();
    }

    [Test]
    [Arguments(3)]
    [Arguments(5)]
    public async Task C2756_Read_timeouts_back_off_then_type_once(int failures)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var seed = await SeedCurrentAsync(schema.ConnectionString, "Type once after the reads succeed.");
        var runner = new RecoveryRunner(seed.SessionId) { AcceptedStartedAt = seed.StartedAt };
        var adapter = new FakeAgentProtocolAdapter();
        var admission = new DispatchBriefRecoveryAdmission();
        var fault = new BriefReadTimeouts(failures);
        var clock = new FakeTimeProvider(seed.DispatchedAt.AddSeconds(15));
        await using var world = await OpenRecoveryAsync(schema.ConnectionString, adapter, runner, fault, admission);
        WirePrompt(adapter, world, seed.SessionId);
        world.Harness.Runtime.SetTestAcceptedStartedAt(seed.SessionId, seed.StartedAt);
        for (var i = 0; i < failures; i++)
        {
            await world.DiscoverAsync(seed, clock);
            fault.Failures.ShouldBe(i + 1);
            adapter.SubmittedBodies.ShouldBeEmpty();
            var wait = Math.Min(120, 15 << i);
            clock.Advance(TimeSpan.FromSeconds(wait - 1));
            await world.DiscoverAsync(seed, clock);
            admission.AdmitCount.ShouldBe(i + 1);
            clock.Advance(TimeSpan.FromSeconds(1));
        }
        await world.DiscoverAsync(seed, clock);
        await world.DiscoverAsync(seed, clock);
        await AssertSingleSubmissionAsync(world, adapter, seed);
    }

    private static async Task AssertSingleSubmissionAsync(RecoveryWorld world, FakeAgentProtocolAdapter adapter, CurrentBrief seed)
    {
        await using var db = world.Read();
        var brief = await db.SessionQueuedMessages.SingleAsync(m => m.ExecutionTaskId == seed.TaskId);
        AssertRecoveredBrief(brief, seed.Goal, "retained payload");
        brief.DeliveryAttempts.ShouldBe(1);
        PromptSubmissionMatch.IsCompleteIn(brief.Body, adapter.SubmittedBodies.ShouldHaveSingleItem()).ShouldBeTrue();
        var prompt = await db.TranscriptEntries.SingleAsync(e => e.AgentSessionId == seed.SessionId
            && e.Kind == TranscriptKinds.UserPrompt);
        PromptSubmissionMatch.IsCompleteIn(brief.Body, prompt.Text!).ShouldBeTrue();
    }

    private sealed class BriefReadTimeouts(int count) : DbCommandInterceptor
    {
        public int Failures { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData data, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (Failures < count && command.CommandText.Contains("FROM \"TranscriptEntries\"")
                && command.CommandText.Contains("marker", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("\"Sequence\""))
            {
                Failures++;
                throw new TimeoutException("Brief transcript read timed out.");
            }
            return base.ReaderExecutingAsync(command, data, result, cancellationToken);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C2756_Unreadable_transcript_defers_typing_until_unbound_answer(bool alreadyQueued)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var seed = await SeedCurrentAsync(schema.ConnectionString, "Wait for transcript evidence.");
        var runner = new RecoveryRunner(seed.SessionId) { AcceptedStartedAt = seed.StartedAt, TranscriptUnavailable = true };
        var adapter = new FakeAgentProtocolAdapter();
        await using var world = await OpenRecoveryAsync(schema.ConnectionString, adapter, runner, null);
        await using var db = world.Read();
        var brief = HealthyRow(seed, seed.Goal);
        if (alreadyQueued)
        {
            db.SessionQueuedMessages.Add(brief);
            await db.SaveChangesAsync();
        }
        WirePrompt(adapter, world, seed.SessionId);
        world.Harness.Runtime.SetTestAcceptedStartedAt(seed.SessionId, seed.StartedAt);
        await world.ResumeAsync(seed);
        adapter.SubmittedBodies.ShouldBeEmpty();
        runner.TranscriptUnavailable = false;
        await world.ResumeAsync(seed);
        await AssertSingleSubmissionAsync(world, adapter, seed);
        if (alreadyQueued) (await db.SessionQueuedMessages.SingleAsync()).Id.ShouldBe(brief.Id);
        runner.Kills.ShouldBe(0);
        runner.GenerationStops.ShouldBe(0);
        runner.Starts.ShouldBe(0);
    }

    [Test]
    [Arguments(AgentKind.Codex, "idle")]
    [Arguments(AgentKind.Grok, "idle")]
    [Arguments(AgentKind.Codex, "prompt-since-dispatch")]
    [Arguments(AgentKind.Codex, "working")]
    public async Task C2756_No_readiness_on_reused_session(AgentKind kind, string scenario)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var seed = await SeedCurrentAsync(schema.ConnectionString, "Deliver the second task once.");
        seed = seed with { StartedAt = seed.DispatchedAt.AddHours(-1) };
        var at = seed.DispatchedAt.AddMinutes(scenario == "prompt-since-dispatch" ? 1 : -1);
        List<SessionRunnerTranscriptEvent> history =
        [
            new(seed.SessionId, 1, TranscriptKinds.UserPrompt, "other", null, at, "user", "Another task",
                null, null, null, null, null),
        ];
        if (scenario != "working")
            history.Add(new(seed.SessionId, 2, TranscriptKinds.TurnEnd, "end", null, at.AddSeconds(1),
                null, null, null, null, null, null, "end_turn"));
        var runner = new RecoveryRunner(seed.SessionId)
        {
            AcceptedStartedAt = seed.StartedAt,
            Transcript = new(seed.SessionId, history, history.Count, AcceptedStartedAt: seed.StartedAt),
        };
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        (await db.Agents.SingleAsync()).Kind = kind;
        (await db.AgentTasks.SingleAsync()).AgentKind = kind;
        var session = await db.AgentSessions.SingleAsync();
        session.AgentKind = kind;
        session.StartedAt = seed.StartedAt;
        session.GrokRulesState.ShouldBe(GrokRulesState.None);
        await db.SaveChangesAsync();
        var adapter = new FakeAgentProtocolAdapter { CodexComposerChrome = kind == AgentKind.Codex };
        await using var world = await OpenRecoveryAsync(schema.ConnectionString, adapter, runner, null);
        WirePrompt(adapter, world, seed.SessionId, history.Count);
        world.Harness.Runtime.SetTestAcceptedStartedAt(seed.SessionId, seed.StartedAt);

        await world.ResumeAsync(seed);
        await world.ResumeAsync(seed);

        runner.Kills.ShouldBe(0);
        runner.GenerationStops.ShouldBe(0);
        runner.Starts.ShouldBe(0);
        if (scenario != "idle")
        {
            adapter.SubmittedBodies.ShouldBeEmpty();
            (await db.SessionQueuedMessages.AnyAsync()).ShouldBeFalse();
            adapter.ReadyWaits.ShouldBe(0);
            (await db.TranscriptEntries.CountAsync()).ShouldBe(history.Count);
            (await SessionMessageQueueStore.IsWorkingAsync(db, seed.SessionId, default)).ShouldBe(scenario == "working");
            return;
        }
        adapter.ReadyWaits.ShouldBe(1);
        var brief = await db.SessionQueuedMessages.SingleAsync(m => m.ExecutionTaskId == seed.TaskId);
        AssertRecoveredBrief(brief, seed.Goal, scenario);
        brief.DeliveryAttempts.ShouldBe(1);
        PromptSubmissionMatch.IsCompleteIn(brief.Body, adapter.SubmittedBodies.ShouldHaveSingleItem()).ShouldBeTrue();
        var prompts = await db.TranscriptEntries.Where(e => e.Kind == TranscriptKinds.UserPrompt)
            .OrderBy(e => e.Sequence).Select(e => e.Text).ToListAsync();
        prompts.Count.ShouldBe(2);
        prompts[0].ShouldBe("Another task");
        PromptSubmissionMatch.IsCompleteIn(brief.Body, prompts[1]!).ShouldBeTrue();
    }

    [Test]
    public async Task C2756_No_readiness_with_entries_refuses_stop()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var seed = await SeedCurrentAsync(schema.ConnectionString, "Require proof before stopping.");
        var wire = new BriefRunner(schema.ConnectionString);
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        await wire.BindAsync(db, seed);
        (await db.Agents.SingleAsync()).Kind = AgentKind.Codex;
        (await db.AgentSessions.SingleAsync()).AgentKind = AgentKind.Codex;
        (await db.AgentTasks.SingleAsync()).AgentKind = AgentKind.Codex;
        await db.SaveChangesAsync();
        await using var host = wire.Open(new FakeTimeProvider(seed.DispatchedAt.AddMinutes(5)));
        await wire.HandoffAsync(host, seed);
        wire.Adapter.ReadyWaits.ShouldBe(1);
        // Idle, no prompt, same generation and awaiting-input. Only the nonempty snapshot rules out a stop.
        wire.Runner.ReadTranscript = id => Task.FromResult(new SessionRunnerTranscriptDto(id,
            [new(id, 1, TranscriptKinds.TurnEnd, "end", null, seed.StartedAt, null, null, null, null, null, null, "end_turn")],
            1, AcceptedStartedAt: seed.StartedAt));
        await host.NeverStartedAsync();
        wire.Stops.ShouldBeEmpty();
        wire.Launches.ShouldBeEmpty();
        (await db.AgentTasks.AsNoTracking().SingleAsync()).Status.ShouldBe(AgentTaskStatus.Dispatched);
    }

    [Test]
    [Arguments(AgentKind.Grok, null)]
    [Arguments(AgentKind.Codex, "awaiting-input")]
    [Arguments(AgentKind.ClaudeCode, "locating")]
    [Arguments(AgentKind.ClaudeCode, "refused")]
    public async Task C2756_Only_awaiting_input_permits_an_unbound_stop(AgentKind kind, string? reason)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var seed = await SeedCurrentAsync(schema.ConnectionString, "Require proof for a stop.");
        var wire = new BriefRunner(schema.ConnectionString);
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        await wire.BindAsync(db, seed);
        (await db.Agents.SingleAsync()).Kind = kind;
        (await db.AgentSessions.SingleAsync()).AgentKind = kind;
        (await db.AgentTasks.SingleAsync()).AgentKind = kind;
        await db.SaveChangesAsync();
        wire.Runner.Sessions[0] = wire.Runner.Sessions[0] with { TranscriptUnboundReason = reason };
        if (kind != AgentKind.ClaudeCode)
            wire.Runner.ReadTranscript = id => Task.FromResult(new SessionRunnerTranscriptDto(
                id, [], 0, AcceptedStartedAt: seed.StartedAt));
        var clock = new FakeTimeProvider(seed.DispatchedAt.AddMinutes(5));
        await using var host = wire.Open(clock);
        await wire.HandoffAsync(host, seed);
        wire.Adapter.ReadyWaits.ShouldBe(1);
        await host.NeverStartedAsync();
        if (reason == "awaiting-input")
        {
            wire.Stops.ShouldBe([(seed.SessionId, seed.StartedAt)]);
            wire.Launches.Count.ShouldBe(1);
            return;
        }
        clock.Advance(TimeSpan.FromMinutes(6));
        await host.NeverStartedAsync();
        wire.Stops.ShouldBeEmpty();
        wire.Launches.ShouldBeEmpty();
        (await db.AgentTasks.AsNoTracking().SingleAsync()).Status.ShouldBe(AgentTaskStatus.Blocked);
    }

    [Test]
    public async Task C2756_Five_minutes_relaunches_once_across_restart_then_fails()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var connection = schema.ConnectionString;
        var seed = await SeedCurrentAsync(connection, "Preserve the original arguments.");
        var clock = new FakeTimeProvider(seed.DispatchedAt.AddSeconds(299));
        var wire = new BriefRunner(connection);
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(connection));
        await wire.BindAsync(db, seed);
        await using (var host = wire.Open(clock))
        {
            await wire.HandoffAsync(host, seed);
            wire.Adapter.ReadyWaits.ShouldBe(1);
            await host.NeverStartedAsync();
            wire.Stops.ShouldBeEmpty();
            clock.Advance(TimeSpan.FromSeconds(1));
            await host.NeverStartedAsync();
            wire.Stops.ShouldBe([(seed.SessionId, seed.StartedAt)]);
            var launch = wire.Launches.ShouldHaveSingleItem();
            (await db.AgentTaskEvents.AnyAsync(e => e.AgentTaskId == seed.TaskId
                && e.Detail!.Contains("missing brief relaunch"))).ShouldBeTrue();
            launch.Spec.TaskLaunch!.TaskId.ShouldBe(seed.TaskId);
            launch.Spec.TaskLaunch.Attempt.ShouldBe(1);
            launch.Spec.Args.ShouldContain("--test-argument");
            launch.AgentId.ShouldBe(seed.AgentId);
            launch.SessionId.ShouldNotBe(seed.SessionId);
            var next = await db.AgentSessions.SingleAsync(s => s.Id == launch.SessionId);
            next.RunnerId.ShouldBe(wire.Owner.RunnerId);
            next.RunnerStoreId.ShouldBe(wire.Owner.RunnerStoreId);
            next.RunnerCwd.ShouldBe(wire.Owner.RunnerCwd);
            var pending = await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == next.Id);
            AssertRecoveredBrief(pending, seed.Goal, "relaunched");
            pending.DeliveryAttempts.ShouldBe(0);
            next.Status = SessionStatus.Running;
            await db.SaveChangesAsync();
            wire.List(next.Id, next.StartedAt);
            seed = seed with { SessionId = next.Id, StartedAt = next.StartedAt, DispatchedAt = next.StartedAt };
        }

        await using var restarted = wire.Open(clock);
        clock.Advance(TimeSpan.FromMinutes(5));
        (await restarted.NeverStartedAsync()).ShouldBe(0);
        wire.Stops.Count.ShouldBe(1);
        await wire.HandoffAsync(restarted, seed);
        wire.Adapter.ReadyWaits.ShouldBe(2);
        (await restarted.NeverStartedAsync()).ShouldBe(1);
        await restarted.NeverStartedAsync();
        wire.Launches.Count.ShouldBe(1);
        wire.Stops.Count.ShouldBe(2);
        wire.Stops[1].Id.ShouldBe(wire.Launches[0].SessionId);
        var task = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == seed.TaskId);
        task.Status.ShouldBe(AgentTaskStatus.Failed);
        task.FailureReason!.ShouldContain("brief not delivered");
        task.BootWedgeRelaunchCount.ShouldBe(1);
    }

    [Test]
    [Arguments("typed")]
    [Arguments("exhausted")]
    [Arguments("follow-up")]
    [Arguments("unreadable")]
    public async Task C2756_Delivery_watchdog_still_decides_at_eleven_minutes(string scenario)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var seed = await SeedCurrentAsync(schema.ConnectionString, "Decide the original delivery debt.");
        var wire = new BriefRunner(schema.ConnectionString);
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        await wire.BindAsync(db, seed);
        var brief = HealthyRow(seed, seed.Goal);
        db.SessionQueuedMessages.Add(brief);
        switch (scenario)
        {
            case "typed":
                brief.LastDeliveryGeneration = seed.StartedAt;
                brief.LastDeliveryStartedAt = seed.StartedAt;
                brief.DeliveryAttempts = 1;
                brief.Status = QueuedMessageStatus.Sent;
                break;
            case "exhausted": brief.DeliveryAttempts = 3; break;
            case "follow-up":
                db.SessionQueuedMessages.Add(new SessionQueuedMessage
                {
                    Id = Guid.NewGuid(), AgentSessionId = seed.SessionId, Body = "A second request.",
                    Sequence = 2, CreatedAt = seed.DispatchedAt.AddMinutes(1), Status = QueuedMessageStatus.Pending,
                });
                break;
            case "unreadable": wire.Runner.ReadTranscript = _ => throw new IOException(); break;
        }
        await db.SaveChangesAsync();
        var clock = new FakeTimeProvider(seed.DispatchedAt.AddMinutes(11));
        await using var host = wire.Open(clock);
        await host.NeverStartedAsync();
        var task = await db.AgentTasks.AsNoTracking().SingleAsync();
        task.Status.ShouldBe(scenario == "typed" ? AgentTaskStatus.Failed : AgentTaskStatus.Blocked);
        if (scenario == "typed") task.FailureReason!.ShouldContain("Boot prompt was never delivered");
        else task.FailureReason.ShouldBe(AgentTaskDispatcher.DispatchBriefRecoveryHeldReason);
        wire.Launches.ShouldBeEmpty();
        wire.Stops.ShouldBeEmpty();
        wire.Runner.Inputs.ShouldBe(0);
        (await db.AgentSessions.AsNoTracking().SingleAsync()).Status.ShouldBe(SessionStatus.Running);
    }

    [Test]
    public async Task C2756_Deferred_attach_counts_toward_the_three_handoff_cap()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var seed = await SeedCurrentAsync(schema.ConnectionString, "Keep the reused agent.");
        var wire = new BriefRunner(schema.ConnectionString);
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        await wire.BindAsync(db, seed);
        (await db.AgentSessions.SingleAsync()).StartedAt = seed.StartedAt.AddHours(-1);
        await db.SaveChangesAsync();
        wire.List(seed.SessionId, seed.StartedAt.AddHours(-1));
        var clock = new FakeTimeProvider(seed.DispatchedAt.AddMinutes(11));
        await using var host = wire.Open(clock);
        for (var minute = 0; minute <= 60; minute++)
        {
            await host.NeverStartedAsync();
            if (minute == 2)
                await AssertCapRowAsync(schema.ConnectionString, seed, AgentTaskStatus.Dispatched, "third handoff");
            clock.Advance(TimeSpan.FromMinutes(1));
        }
        wire.Adapter.ReadyWaits.ShouldBe(3);
        await AssertCapRowAsync(schema.ConnectionString, seed, AgentTaskStatus.Blocked, "cap holds for an hour");
        (await ReadFailureReasonAsync(schema.ConnectionString, seed.TaskId))
            .ShouldBe(AgentTaskDispatcher.DispatchBriefRecoveryHeldReason);
        wire.Stops.ShouldBeEmpty();
        wire.Runner.Inputs.ShouldBe(0);
    }

    [Test]
    public async Task C2756_Handoff_registered_during_sweep_defers_without_losing_signal()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var seed = await SeedCurrentAsync(schema.ConnectionString, "Let the launch queue finish.");
        var wire = new BriefRunner(schema.ConnectionString);
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        await wire.BindAsync(db, seed);
        await using var host = wire.Open(new FakeTimeProvider(seed.DispatchedAt.AddMinutes(11)));
        await wire.HandoffAsync(host, seed);
        wire.Adapter.ReadyWaits.ShouldBe(1);
        // The store lookup runs inside the queue gate, after the sweep's first ownership check.
        wire.OnStoreLookup = () => host.Queue.TryRegister(seed.SessionId, seed.StartedAt).ShouldBeTrue();
        await host.NeverStartedAsync();
        host.Queue.Owns(seed.SessionId).ShouldBeTrue();
        (await db.AgentTasks.AsNoTracking().SingleAsync()).Status.ShouldBe(AgentTaskStatus.Dispatched);
        wire.Stops.ShouldBeEmpty();
        host.Queue.Unregister(seed.SessionId);
        await host.NeverStartedAsync();
        wire.Stops.ShouldBe([(seed.SessionId, seed.StartedAt)]);
    }

    [Test]
    [Arguments("outage")]
    [Arguments("outage-after-handoff")]
    [Arguments("early-outage")]
    [Arguments("restart")]
    [Arguments("slow-start")]
    public async Task C2756_Requires_a_completed_handoff_since_contact(string scenario)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var seed = await SeedCurrentAsync(schema.ConnectionString, "Try recovery before a stop.");
        var wire = new BriefRunner(schema.ConnectionString);
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        await wire.BindAsync(db, seed);
        db.SessionQueuedMessages.Add(HealthyRow(seed, seed.Goal));
        await db.SaveChangesAsync();
        var clock = new FakeTimeProvider(seed.DispatchedAt.AddMinutes(4));
        if (scenario == "restart")
        {
            await using var old = wire.Open(clock);
            await wire.HandoffAsync(old, seed);
            wire.Adapter.ReadyWaits.ShouldBe(1);
        }
        var fault = new BriefReadTimeouts(1);
        await using var host = wire.Open(clock, scenario == "slow-start" ? fault : null);
        if (scenario == "early-outage")
        {
            await wire.HandoffAsync(host, seed);
            wire.Adapter.ReadyWaits.ShouldBe(1);
            wire.Offline = true;
            await wire.ReconcileAsync(host);
            wire.Offline = false;
        }
        if (scenario == "outage-after-handoff")
            await wire.HandoffAsync(host, seed);
        clock.Advance(TimeSpan.FromMinutes(1));
        if (scenario is "outage" or "outage-after-handoff")
        {
            wire.Offline = true;
            await host.NeverStartedAsync();
            wire.Stops.ShouldBeEmpty();
            clock.Advance(TimeSpan.FromMinutes(1));
            wire.Offline = false;
        }
        if (scenario == "slow-start")
        {
            wire.Adapter.ReadyResult = true;
            await wire.HandoffAsync(host, seed);
            fault.Failures.ShouldBe(1);
            wire.Adapter.ReadyResult = false;
        }
        clock.Advance(TimeSpan.FromSeconds(5));
        await host.NeverStartedAsync();
        wire.Stops.ShouldBeEmpty();
        wire.Launches.ShouldBeEmpty();
        wire.Runner.Inputs.ShouldBe(0);
        await AssertCapRowAsync(schema.ConnectionString, seed, AgentTaskStatus.Dispatched, "no completed recovery");
        clock.Advance(TimeSpan.FromSeconds(10));
        await wire.HandoffAsync(host, seed);
        wire.Adapter.ReadyWaits.ShouldBe(scenario == "outage" ? 1 : 2);
        await host.NeverStartedAsync();
        wire.Stops.ShouldBe([(seed.SessionId, seed.StartedAt)]);
        wire.Launches.Count.ShouldBe(1);
    }

    [Test]
    [Arguments("generation-only")]
    [Arguments("stored-prompt")]
    [Arguments("queued-prompt")]
    [Arguments("wrong-owner")]
    [Arguments("wrong-generation")]
    [Arguments("wrong-transcript-generation")]
    [Arguments("starting")]
    [Arguments("launch-owned")]
    [Arguments("standing")]
    [Arguments("unreadable")]
    [Arguments("stop-refused")]
    [Arguments("stop-timeout")]
    public async Task C2756_Never_replace_unproven_dispatch(string scenario)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var seed = await SeedCurrentAsync(schema.ConnectionString, "Do not repeat.");
        var wire = new BriefRunner(schema.ConnectionString);
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        await wire.BindAsync(db, seed);
        var clock = new FakeTimeProvider(seed.DispatchedAt.AddMinutes(5));
        await using var host = wire.Open(clock);
        await wire.HandoffAsync(host, seed);
        wire.Adapter.ReadyWaits.ShouldBe(1);
        switch (scenario)
        {
            case "generation-only":
                var row = HealthyRow(seed, seed.Goal);
                row.LastDeliveryGeneration = seed.StartedAt;
                db.SessionQueuedMessages.Add(row);
                break;
            case "stored-prompt":
            case "queued-prompt":
                var prompt = Prompt(seed, "another request", 1);
                prompt.Timestamp = null;
                if (scenario == "queued-prompt") prompt.Kind = TranscriptKinds.QueuedUserPrompt;
                db.TranscriptEntries.Add(prompt);
                break;
            case "standing": (await db.Agents.SingleAsync()).IsPoolDelegate = false; break;
            case "wrong-owner": (await db.Agents.SingleAsync()).PersistentSessionId = null; break;
            case "starting": (await db.AgentSessions.SingleAsync()).Status = SessionStatus.Starting; break;
            case "wrong-generation": wire.List(seed.SessionId, seed.StartedAt.AddSeconds(1)); break;
            case "wrong-transcript-generation":
                wire.Runner.ReadTranscript = id => Task.FromResult(UnboundTranscript(id, seed.StartedAt.AddSeconds(1)));
                break;
            case "unreadable": wire.Runner.ReadTranscript = _ => throw new IOException(); break;
            case "stop-refused": wire.RefuseStop = true; break;
            case "stop-timeout": wire.StopTimeout = true; break;
        }
        await db.SaveChangesAsync();
        if (scenario == "launch-owned") host.Queue.TryRegister(seed.SessionId).ShouldBeTrue();
        await host.NeverStartedAsync();
        wire.Launches.ShouldBeEmpty();
        wire.Stops.Count.ShouldBe(scenario is "stop-refused" or "stop-timeout" ? 1 : 0);
        wire.Runner.Inputs.ShouldBe(0);
        (await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == seed.TaskId)).Status
            .ShouldBe(AgentTaskStatus.Dispatched);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C2756_Detail_reports_dispatch_age_until_prompt(bool attempted)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var seed = await SeedCurrentAsync(schema.ConnectionString, "Expose delivery debt.");
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var ready = seed.DispatchedAt;
        if (attempted)
        {
            ready = seed.DispatchedAt.AddMinutes(3);
            (await db.AgentSessions.SingleAsync()).InteractiveLaunchCompletedAt = ready;
            var row = HealthyRow(seed, seed.Goal);
            row.Status = QueuedMessageStatus.Sent;
            row.DeliveryAttempts = 1;
            db.SessionQueuedMessages.Add(row);
            await db.SaveChangesAsync();
        }
        var clock = new FakeTimeProvider(ready.AddSeconds(59));
        await using var host = new BriefRunner(schema.ConnectionString).Open(clock);
        async Task<JsonElement> Detail() => JsonSerializer.SerializeToElement(
            (await host.DetailAsync(seed.TaskId)).Session, JsonSerializerOptions.Web);
        (await Detail()).GetProperty("briefWaitingMinutes").ValueKind.ShouldBe(JsonValueKind.Null);
        clock.Advance(TimeSpan.FromSeconds(1));
        (await Detail()).GetProperty("briefWaitingMinutes").GetInt32().ShouldBe(1);
        clock.Advance(TimeSpan.FromSeconds(396));
        var session = await Detail();
        session.GetProperty("briefWaitingMinutes").GetInt32().ShouldBe(7);
        session.GetProperty("briefAttempted").GetBoolean().ShouldBe(attempted);
        db.TranscriptEntries.Add(Prompt(seed, DelegationReportFormatter.TaskMarker(seed.TaskId) + seed.Goal, 1));
        await db.SaveChangesAsync();
        (await Detail()).GetProperty("briefWaitingMinutes").ValueKind.ShouldBe(JsonValueKind.Null);
    }

    private sealed class BriefRunner(string connection) : IAgentTaskLaunchSink, IDelegateSessionStopper, ISessionRunnerDirectory
    {
        public CountingRunner Runner { get; } = new();
        public SessionRunnerOwner Owner { get; } = new("fixture", Guid.NewGuid(), "/fixture/work");
        public List<(Guid Id, DateTime Generation)> Stops { get; } = [];
        public List<(Guid SessionId, Guid AgentId, AgentLaunchSpec Spec)> Launches { get; } = [];
        public bool RefuseStop { get; set; }
        public bool StopTimeout { get; set; }
        public bool Offline { get; set; }
        public Action? OnStoreLookup { get; set; }
        public FakeAgentProtocolAdapter Adapter { get; } = new() { ReadyResult = false };
        private DispatchBriefRecoveryAdmission _admission = new();

        public async Task ReconcileAsync(SweepHost host)
        {
            await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(connection));
            await SessionReconciliationFixture.BuildService(db, Runner, new MockEventBus(),
                time: host.Clock, directory: this, ownership: host.Queue, admission: _admission).ScanAsync(CancellationToken.None);
        }

        public async Task HandoffAsync(SweepHost host, CurrentBrief seed)
        {
            _admission.Decide(seed.SessionId, seed.TaskId, seed.DispatchedAt, host.Clock.GetUtcNow().UtcDateTime)
                .ShouldBe(DispatchBriefRecoveryDecision.Admit);
            host.Queue.ResumeInterrupted(seed.SessionId, seed.AgentId);
            await WaitForLaunchIdleAsync(host.Queue);
        }

        public SweepHost Open(FakeTimeProvider clock, IInterceptor? fault = null) =>
            OpenSweep(connection, Runner, new RecordingSessionStopper(), clock, new DeadSessionFirstSeenState(), fault,
                directory: this, admission: _admission = new(), configure: services =>
                {
                    services.AddSingleton<IAgentProtocolAdapterFactory>(new RecoveryAdapterFactory(Adapter));
                    services.AddSingleton<IWorkspaceHookRunner, WorkspaceHookRunner>();
                    services.AddScoped<WorkspaceHookService>();
                    services.AddScoped<IAgentSessionStore, AgentSessionStore>();
                    services.AddScoped<AgentSessionService>();
                    services.AddSingleton<RemoteSpillCourier>();
                    if (Runner.StopGeneration is null)
                        services.AddSingleton<IDelegateSessionStopper>(this);
                    else
                        services.AddScoped<IDelegateSessionStopper>(sp => sp.GetRequiredService<AgentSessionService>());
                    services.AddSingleton<IAgentTaskLaunchSink>(this);
                    services.Configure<AgentRegistrySettings>(s => s.Definitions["claude"] = new AgentDefinition
                    {
                        Kind = "ClaudeCode", Exe = "claude", ArgsTemplate = ["--test-argument"],
                    });
                    services.Configure<AgentRegistrySettings>(s => s.Definitions["codex"] = new AgentDefinition
                    {
                        Kind = "Codex", Exe = "codex", ArgsTemplate = [],
                    });
                });

        public async Task BindAsync(AppDbContext db, CurrentBrief seed)
        {
            var agent = await db.Agents.SingleAsync();
            agent.IsPoolDelegate = true;
            agent.Status = AgentStatus.Running;
            agent.PersistentSessionId = seed.SessionId.ToString("D");
            var session = await db.AgentSessions.SingleAsync();
            session.DefinitionName = "claude";
            session.RunnerId = Owner.RunnerId;
            session.RunnerStoreId = Owner.RunnerStoreId;
            session.RunnerCwd = Owner.RunnerCwd;
            (await db.AgentTasks.SingleAsync()).RunnerId = Owner.RunnerId;
            await db.SaveChangesAsync();
            List(seed.SessionId, seed.StartedAt);
        }

        public void List(Guid id, DateTime startedAt)
        {
            Runner.Sessions.Clear();
            Runner.Sessions.Add(Listed(id, "Running", startedAt, null, startedAt) with
                { TranscriptBound = false, TranscriptUnboundReason = "awaiting-input" });
            Runner.ReadTranscript = sid => Task.FromResult(UnboundTranscript(sid, startedAt));
        }

        public void Enqueue(Guid sessionId, Guid agentId, DateTime generation, AgentLaunchSpec spec) =>
            Launches.Add((sessionId, agentId, spec));

        public Task KillAsync(Guid sessionId, CancellationToken ct) => throw new InvalidOperationException("Unfenced stop");

        public async Task<bool> KillGenerationAsync(Guid sessionId, DateTime generation, SessionTerminationSource source, CancellationToken ct)
        {
            Stops.Add((sessionId, generation));
            if (StopTimeout) throw new TaskCanceledException("generation stop deadline");
            if (RefuseStop) return false;
            await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(connection));
            return await db.AgentSessions.Where(s => s.Id == sessionId && s.StartedAt == generation)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SessionStatus.Stopped)
                    .SetProperty(s => s.EndedAt, generation.AddMinutes(5)), ct) == 1;
        }

        public ISessionRunnerClient Local => Runner;
        public ISessionRunnerClient Resolve(string? runnerId) => Runner;
        public Task<SessionRunnerOwner?> GetOwnerAsync(Guid id, CancellationToken ct) => Task.FromResult<SessionRunnerOwner?>(Owner);
        public Task<SessionRunnerBinding> GetBindingAsync(Guid id, CancellationToken ct) =>
            Task.FromResult<SessionRunnerBinding>(new SessionRunnerBinding.Remote(Owner));
        public Task<RunnerInventory> GetInventoryAsync(string? runnerId, CancellationToken ct) =>
            Offline ? Task.FromResult<RunnerInventory>(new RunnerInventory.Unavailable("runner unreachable"))
                : Task.FromResult<RunnerInventory>(new RunnerInventory.Available(Runner.Sessions));
        public IReadOnlyList<string> KnownRunnerIds => [Owner.RunnerId];
        public Guid? GetLiveStoreId(string? runnerId)
        {
            var lookup = OnStoreLookup;
            OnStoreLookup = null;
            lookup?.Invoke();
            return Owner.RunnerStoreId;
        }
    }
}
