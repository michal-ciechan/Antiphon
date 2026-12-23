using System.Reflection;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Files;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.Agents;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

public sealed partial class TaskTimingEndpointTests
{
    private static TaskTimingObserver Observer(TimingWorld w, bool fail = false)
    {
        var settings = Options.Create(new DelegationSettings { ReportStorageRoot = w.Root });
        var store = fail ? new TaskTimingStore(w.Options, w.Clock) { BeforeCommit = _ => throw new IOException() } : w.Store;
        return new(store, new TaskTimingEvidence(settings, w.Clock), w.Clock);
    }

    private sealed class Launcher(TimingWorld w, bool refuse) : IAgentTaskLaunchSink
    {
        internal readonly List<Guid> Sessions = [];
        public void Enqueue(Guid sessionId, Guid agentId, DateTime acceptedGeneration, AgentLaunchSpec spec)
        {
            Sessions.Add(sessionId);
            w.Clock.Advance(TimeSpan.FromSeconds(2));
            if (refuse && Sessions.Count == 1) throw new IOException("refused");
        }
    }

    private sealed class Factory : IAgentProtocolAdapterFactory
    {
        public IAgentProtocolAdapter Create(AgentKind kind) => new FakeAgentProtocolAdapter { ReadyResult = true };
    }

    private static async Task<AgentTask> Dispatch(TimingWorld w, TaskTimingObserver observer, bool retry)
    {
        var sink = new Launcher(w, retry);
        var settings = new DelegationSettings { MaxConcurrentTasks = 16 };
        await using var h = await BridgeQueueHarness.CreateAsync(new()
        {
            ConnectionString = w.Connection, AlwaysOn = false, Delegation = settings, PreserveDatabaseOnDispose = true,
            TimeProvider = w.Clock, QueueClockOptIn = QueueTestClock.WithoutQueueTimers("only queues the dispatch brief"),
            ConfigureServices = services =>
            {
                services.AddSingleton(observer);
                services.AddSingleton<IAgentProtocolAdapterFactory, Factory>();
                services.AddSingleton<IAgentTaskLaunchSink>(sink);
                services.AddSingleton<IDelegateSessionStopper, RecordingSessionStopper>();
                services.AddSingleton<DelegationWorkspaceResolver>();
                services.AddSingleton(DispatchProxy.Create<IGitWorkspace, OutsideRepository>());
                services.AddSingleton<ITaskProgressGit>(new FakeTaskProgressGit());
                services.AddDelegationWorktreeGraph();
                services.TryAddScoped<IAgentTaskStore, AgentTaskStore>();
                services.AddScoped<AgentTaskService>();
                services.AddPhase9DispatcherStore();
                services.AddScoped<AgentTaskDispatcher>();
                services.AddSingleton<IOptionsMonitor<AgentRegistrySettings>>(
                    new BridgeQueueHarness.OptionsMonitorStub<AgentRegistrySettings>(new AgentRegistrySettings
                    {
                        DefaultDefinition = "claude",
                        Definitions = { ["claude"] = new AgentDefinition { Kind = "ClaudeCode", Exe = "fixture" } },
                    }));
            },
        });
        settings.AllowedRoots = [h.TempRoot];
        var directory = Directory.CreateDirectory(Path.Combine(h.TempRoot, "worker")).FullName;
        var agent = Guid.NewGuid();
        var id = Guid.NewGuid();
        await using (var db = w.Db())
        {
            var board = await db.Agents.Where(a => a.Id == h.AgentId).Select(a => a.BoardId).SingleAsync();
            db.Agents.Add(new Agent { Id = agent, BoardId = board, Name = "timing worker", Slug = "worker-" + agent.ToString("N")[..12],
                Kind = AgentKind.ClaudeCode, WorkingDirectory = directory });
            db.AgentTasks.Add(new AgentTask
            {
                Id = id, RootTaskId = id, Title = "timed launch", Goal = "timed task",
                AgentKind = AgentKind.ClaudeCode, ModelLevel = AgentModelLevel.Frontier, Role = AgentTaskRole.Custom,
                Workspace = WorkspaceMode.Shared, CommitOnSettle = CommitOnSettlePolicy.Never,
                WorkingDirectory = directory, AgentId = agent, Status = AgentTaskStatus.Queued,
                CreatedAt = h.Now.AddSeconds(-3), ExecutionDeadlineAt = h.Now.AddMinutes(10),
            });
            await db.SaveChangesAsync();
        }
        async Task Tick()
        {
            await using var scope = h.Provider.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>().TickAsync(default);
            await observer.FlushAsync(TestContext.Current!.Execution.CancellationToken);
        }
        await Tick();
        sink.Sessions.Count.ShouldBe(1);
        if (retry)
        {
            w.Clock.Advance(TimeSpan.FromSeconds(91));
            await using (var db = w.Db())
            {
                var sweep = SessionReconciliationServiceTests.BuildService(db,
                    new SessionReconciliationServiceTests.FakeRunnerClient { Sessions = [] }, h.EventBus, time: w.Clock);
                await sweep.ScanAsync(default);
                (await db.AgentSessions.SingleAsync(s => s.Id == sink.Sessions[0])).Status.ShouldBe(SessionStatus.Failed);
            }
            await using (var scope = h.Provider.CreateAsyncScope())
                await scope.ServiceProvider.GetRequiredService<AgentTaskService>().RetryAsync(id, default);
            await Tick();
            sink.Sessions.Distinct().Count().ShouldBe(2);
        }
        await using var fresh = w.Db();
        var task = await fresh.AgentTasks.SingleAsync(t => t.Id == id);
        task.Status.ShouldBe(AgentTaskStatus.Dispatched);
        task.AgentSessionId.ShouldBe(sink.Sessions.Last());
        return task;
    }

    private sealed class Sync(TimingWorld w) : IRemoteSettlementSync
    {
        public int Calls;
        public Task<RemoteSettlementSyncResult> SyncAsync(AgentTask task, CancellationToken ct,
            IReadOnlyCollection<string>? reportedTips = null)
        {
            Calls++;
            w.Clock.Advance(TimeSpan.FromSeconds(4));
            return Task.FromResult(new RemoteSettlementSyncResult(RemoteSettlementSyncState.Unavailable,
                RemoteSettlementSyncReasons.LeaseBusy, "refs/heads/" + task.WorktreeBranch, task.WorktreeBaseSha,
                new string('b', 40), task.WorktreeBaseSha));
        }
    }

    // A configured private root with no repository. The real report writer checks bytes and
    // publishes there. No test shells out to discover the enclosing checkout.
    public class OutsideRepository : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name switch
        {
            nameof(IGitWorkspace.GetWorkspaceInfoAsync) => Task.FromResult(new WorkspaceGitInfoDto((string)args![0]!, false, null, null, false)),
            nameof(IGitWorkspace.GetRepoToplevelAsync) => Task.FromResult<string?>(null),
            nameof(IGitWorkspace.CountRangeAsync) => Task.FromResult<(int?, int?)>((null, null)),
            _ => throw new NotSupportedException(method.Name),
        };
    }

    private static async Task<(AgentTaskStatus Status, string Digest, int Notes, int Debts)> Settle(
        TimingWorld w, AgentTask task, TaskTimingObserver observer, bool success, Guid? caller = null, ReportWorkspace? retained = null, int expectedNotes = 1)
    {
        await using var owned = retained == null ? new ReportWorkspace() : null;
        var workspace = retained ?? owned!;
        var settings = new DelegationSettings { ReportStorageRoot = workspace.Main, DistillMinChars = 1 };
        var git = DispatchProxy.Create<IGitWorkspace, OutsideRepository>();
        var progress = new FakeTaskProgressGit();
        var storage = new RecordingLogger<AgentReportStore>();
        var store = new AgentReportStore(git, Options.Create(settings), storage)
        {
            BeforePublishAsync = _ => { w.Clock.Advance(TimeSpan.FromSeconds(1)); return Task.CompletedTask; },
        };
        var sync = new Sync(w);
        using var services = new AgentTaskReplyIntegrationTests.TestScopeFactory(delegation: settings,
            connectionString: w.Connection, configureServices: collection =>
            {
                collection.AddSingleton(observer);
                collection.AddSingleton(git);
                collection.AddSingleton<ITaskProgressGit>(progress);
                collection.AddSingleton<IRemoteSettlementSync>(sync);
                collection.AddSingleton<IAgentReportStore>(store);
            });
        var session = task.AgentSessionId!.Value;
        var parent = caller ?? await AgentTaskReplyIntegrationTests.SeedSessionAsync(w.Root, w.Connection);
        const string report = "Work complete. The retained result is available for inspection.";
        await using (var db = w.Db())
        {
            var row = await db.AgentTasks.SingleAsync(t => t.Id == task.Id);
            row.WorkingDirectory = w.Root;
            row.Workspace = WorkspaceMode.Worktree;
            row.RunnerId = "fixture";
            row.RepoPath = w.Root;
            row.WorktreePath = workspace.Worktree;
            row.RemoteWorktreePath = w.Root;
            row.WorktreeBranch = RemoteWorkspaceService.OwnedBranch(row.Id);
            row.WorktreeBaseSha = new string('a', 40);
            var baseline = new ProgressSourceBaseline(w.Root, Path.Combine(w.Root, ".git"),
                row.Id, row.WorktreePath, "refs/heads/" + row.WorktreeBranch, row.WorktreeBaseSha,
                new ProgressRemoteBaseline(ProgressRemoteState.Present, row.WorktreeBaseSha));
            row.ProgressBaselineJson = TaskProgressJson.SerializeBaseline(new ProgressBaselineSnapshot(1,
                row.DispatchedAt!.Value, row.CreatedAt, baseline, null));
            row.ParentSessionId = parent;
            row.ReplyTo = AgentTaskReplyTo.Session;
            row.VerificationProfileVersion = 1;
            row.VerificationRound = VerificationRound.Final;
            var child = await db.AgentSessions.SingleAsync(s => s.Id == session);
            child.Status = SessionStatus.Running;
            await db.SaveChangesAsync();
        }
        var prompt = DelegationReportFormatter.TaskMarker(task.Id) + "\nComplete the task.";
        await BridgeQueueHarness.InsertEntryAsync(session, TranscriptKinds.UserPrompt, prompt, connectionString: w.Connection);
        await BridgeQueueHarness.InsertEntryAsync(session, TranscriptKinds.AssistantText,
            report + "\n" + DelegationReportFormatter.ReportToken(task.Id, success ? "done" : "failed"), connectionString: w.Connection);
        await BridgeQueueHarness.InsertEntryAsync(session, TranscriptKinds.TurnEnd, stopReason: TranscriptKinds.StopReasons.EndTurn,
            connectionString: w.Connection);
        await AgentTaskReplyIntegrationTests.CreateService(services, settings, w.Clock).OnTurnEndAsync(session, default);
        await using var fresh = w.Db();
        var saved = await fresh.AgentTasks.SingleAsync(t => t.Id == task.Id);
        saved.Status.ShouldBe(success ? AgentTaskStatus.Succeeded : AgentTaskStatus.Failed, saved.Result);
        saved.ResultFilePath.ShouldNotBeNull(string.Join(", ", storage.Entries.Select(e => e.Message)));
        (await store.IsUsableAsync(saved.ResultFilePath, saved.Result!, default)).ShouldBeTrue();
        var notes = await fresh.AgentTaskLandNotifications.CountAsync(n => n.TaskId == task.Id && n.Kind == LandNotificationKind.TaskCompletion);
        notes.ShouldBe(expectedNotes);
        sync.Calls.ShouldBe(success ? 1 : 0);
        var debts = await fresh.AgentTaskSyncDebts.Where(d => d.TaskId == task.Id && d.Attempt == task.Attempt).ToListAsync();
        debts.Count.ShouldBe(success ? 1 : 0);
        if (success)
        {
            progress.Trace.ShouldContain(call => call.Contains(new string('b', 40)), "source object checked in memory");
            debts.Single().State.ShouldBe(AgentTaskSyncDebtState.Pending);
            debts.Single().SourceSha.ShouldBe(new string('b', 40));
        }
        return (saved.Status, Path.GetFileNameWithoutExtension(saved.ResultFilePath), notes, debts.Count);
    }

    [Test]
    public async Task LifecycleWithoutRows()
    {
        await using var w = await fixture.WorldAsync();
        await using var observer = Observer(w);
        var task = await Dispatch(w, observer, retry: true);
        await Settle(w, task, observer, true);
        var op = new AgentTaskLanding { Id = Guid.NewGuid(), TaskId = task.Id, PushStartedAt = w.Now.UtcDateTime,
            RemoteConfirmedAt = w.Now.AddSeconds(6).UtcDateTime };
        observer.Landing(task, op, Guid.NewGuid());
        await observer.FlushAsync(TestContext.Current!.Execution.CancellationToken);
        var events = Events(await w.Get(task));
        var launches = events.Where(e => e.Phase == "launch").ToArray();
        launches.Select(e => e.Outcome).ShouldBe(new[] { "refused", "accepted" });
        launches.Select(e => e.Attempt).ShouldBe(new int?[] { 1, 2 });
        launches.Select(e => e.AttemptId).Distinct().Count().ShouldBe(2);
        launches.Last().DurationSeconds.ShouldBe(2);
        events.Single(e => e.Phase == "queue").DurationSeconds.ShouldBe(3);
        events.Single(e => e.Phase == "sync").DurationSeconds.ShouldBe(4);
        events.Single(e => e.Phase == "report-store").DurationSeconds.ShouldBe(1);
        events.Single(e => e.Phase == "push-to-confirmation" && e.OperationId == op.Id).DurationSeconds.ShouldBe(6);
        events.ShouldAllBe(e => e.Producer == "server" && e.RunId == null);
    }

    [Test]
    public async Task ObserverFault()
    {
        foreach (var success in new[] { true, false })
        {
            async Task<(AgentTaskStatus, string, int, int)> Run(bool fail)
            {
                await using var w = await fixture.WorldAsync();
                await using var observer = Observer(w, fail);
                var task = await Dispatch(w, observer, retry: false);
                var outcome = await Settle(w, task, observer, success);
                await observer.FlushAsync(TestContext.Current!.Execution.CancellationToken);
                var view = await w.Get(task);
                if (fail)
                {
                    view.GetProperty("coverage").GetString().ShouldBe("missing");
                    Directory.EnumerateFiles(Path.Combine(w.Root, "timing", task.Id.ToString())).Count().ShouldBeGreaterThanOrEqualTo(success ? 4 : 3);
                }
                else Events(view).ShouldContain(e => e.Phase == "settlement");
                return outcome;
            }
            (await Run(true)).ShouldBe(await Run(false));
        }
    }

    private sealed class Validation(TimingWorld w, bool accept) : ICheckpointReceiptValidator
    {
        public Task<ImportedCheckpointEvidence> ImportAsync(ReviewEvidenceCorrectionRequest request, CancellationToken ct)
        {
            w.Clock.Advance(TimeSpan.FromSeconds(7));
            return Task.FromResult(new ImportedCheckpointEvidence("test", "{}", accept ? [] : ["CP-1"]));
        }
    }

    [Test]
    public async Task ValidationIndependent()
    {
        await using var w = await fixture.WorldAsync();
        var task = await w.Seed();
        using var client = w.Client(task);
        (await TimingWorld.Post(client, task, TimingWorld.Batch(w.Span(task)))).Code.ShouldBe(System.Net.HttpStatusCode.OK);
        async Task<bool> Credit(AgentTask target, bool accept)
        {
            await using var timing = accept ? null : Observer(w);
            var service = new ReviewEvidenceCorrectionService(null!, null!, null!, null!, new Validation(w, accept),
                w.Clock, new LandDeliveryBoundary(), timing);
            var result = await service.ValidateAsync(target, new(Guid.NewGuid(), "", task.Id, "", "", "", null!, "", "", ""), default);
            if (timing != null) await timing.FlushAsync(TestContext.Current!.Execution.CancellationToken);
            return result.MissingRows.Length == 0;
        }
        (await Credit(task, false)).ShouldBeFalse();
        var measured = Events(await w.Get(task)).Single(e => e.Producer == "server");
        measured.Phase.ShouldBe("validation");
        measured.Outcome.ShouldBe("refused");
        measured.DurationSeconds.ShouldBe(7);
        var other = await w.Seed();
        (await Credit(other, true)).ShouldBeTrue();
        (await w.Read(other.Id)).ShouldBeNull();
    }
}
