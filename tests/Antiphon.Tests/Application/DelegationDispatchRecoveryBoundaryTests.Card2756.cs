using System.Data.Common;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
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
    public async Task C2756_Unreadable_transcript_defers_typing()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var seed = await SeedCurrentAsync(schema.ConnectionString, "Wait for transcript evidence.");
        var runner = new RecoveryRunner(seed.SessionId) { AcceptedStartedAt = seed.StartedAt, TranscriptReady = false };
        var adapter = new FakeAgentProtocolAdapter();
        await using var world = await OpenRecoveryAsync(schema.ConnectionString, adapter, runner, null);
        WirePrompt(adapter, world, seed.SessionId);
        world.Harness.Runtime.SetTestAcceptedStartedAt(seed.SessionId, seed.StartedAt);
        await world.ResumeAsync(seed);
        adapter.SubmittedBodies.ShouldBeEmpty();
        runner.TranscriptReady = true;
        await world.ResumeAsync(seed);
        await AssertSingleSubmissionAsync(world, adapter, seed);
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
            await host.NeverStartedAsync();
            wire.Stops.ShouldBeEmpty();
            clock.Advance(TimeSpan.FromSeconds(1));
            await host.NeverStartedAsync();
            wire.Stops.ShouldBe([(seed.SessionId, seed.StartedAt)]);
            var launch = wire.Launches.ShouldHaveSingleItem();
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
        }

        await using var restarted = wire.Open(clock);
        clock.Advance(TimeSpan.FromMinutes(5));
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
    [Arguments("generation-only")]
    [Arguments("stored-prompt")]
    [Arguments("queued-prompt")]
    [Arguments("wrong-owner")]
    [Arguments("wrong-generation")]
    [Arguments("starting")]
    [Arguments("launch-owned")]
    [Arguments("standing")]
    [Arguments("unreadable")]
    [Arguments("stop-refused")]
    public async Task C2756_Never_replace_unproven_dispatch(string scenario)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var seed = await SeedCurrentAsync(schema.ConnectionString, "Do not repeat.");
        var wire = new BriefRunner(schema.ConnectionString);
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        await wire.BindAsync(db, seed);
        switch (scenario)
        {
            case "typed":
            case "generation-only":
                var row = HealthyRow(seed, seed.Goal);
                row.LastDeliveryGeneration = seed.StartedAt;
                if (scenario == "typed")
                {
                    row.DeliveryAttempts = 1;
                    row.LastDeliveryStartedAt = seed.StartedAt;
                    row.Status = QueuedMessageStatus.Sent;
                }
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
            case "unreadable": wire.Runner.ReadTranscript = _ => throw new IOException(); break;
            case "stop-refused": wire.RefuseStop = true; break;
        }
        await db.SaveChangesAsync();
        var clock = new FakeTimeProvider(seed.DispatchedAt.AddMinutes(scenario == "typed" ? 11 : 5));
        await using var host = wire.Open(clock);
        if (scenario == "launch-owned") host.Queue.TryRegister(seed.SessionId).ShouldBeTrue();
        await host.NeverStartedAsync();
        wire.Launches.ShouldBeEmpty();
        wire.Stops.Count.ShouldBe(scenario == "stop-refused" ? 1 : 0);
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
        if (attempted)
        {
            var row = HealthyRow(seed, seed.Goal);
            row.Status = QueuedMessageStatus.Sent;
            row.DeliveryAttempts = 1;
            db.SessionQueuedMessages.Add(row);
            await db.SaveChangesAsync();
        }
        var clock = new FakeTimeProvider(seed.DispatchedAt.AddSeconds(456));
        await using var host = new BriefRunner(schema.ConnectionString).Open(clock);
        async Task<JsonElement> Detail() => JsonSerializer.SerializeToElement(
            (await host.DetailAsync(seed.TaskId)).Session, JsonSerializerOptions.Web);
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

        public SweepHost Open(FakeTimeProvider clock) =>
            OpenSweep(connection, Runner, new RecordingSessionStopper(), clock, new DeadSessionFirstSeenState(),
                directory: this, admission: new(), configure: services =>
                {
                    services.AddSingleton<RemoteSpillCourier>();
                    services.AddSingleton<IDelegateSessionStopper>(this);
                    services.AddSingleton<IAgentTaskLaunchSink>(this);
                    services.Configure<AgentRegistrySettings>(s => s.Definitions["claude"] = new AgentDefinition
                    {
                        Kind = "ClaudeCode", Exe = "claude", ArgsTemplate = ["--test-argument"],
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
            Runner.Sessions.Add(Listed(id, "Running", startedAt, null, startedAt));
            Runner.ReadTranscript = sid => Task.FromResult(new SessionRunnerTranscriptDto(
                sid, [], 0, AcceptedStartedAt: startedAt, Readiness: new("Ready", "fixture", 0, 0)));
        }

        public void Enqueue(Guid sessionId, Guid agentId, DateTime generation, AgentLaunchSpec spec) =>
            Launches.Add((sessionId, agentId, spec));

        public Task KillAsync(Guid sessionId, CancellationToken ct) => throw new InvalidOperationException("Unfenced stop");

        public async Task<bool> KillGenerationAsync(Guid sessionId, DateTime generation, SessionTerminationSource source, CancellationToken ct)
        {
            Stops.Add((sessionId, generation));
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
            Task.FromResult<RunnerInventory>(new RunnerInventory.Available(Runner.Sessions));
        public IReadOnlyList<string> KnownRunnerIds => [Owner.RunnerId];
        public Guid? GetLiveStoreId(string? runnerId) => Owner.RunnerStoreId;
    }
}
