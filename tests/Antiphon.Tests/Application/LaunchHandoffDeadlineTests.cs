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
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2145 S2. The warm Running reuse reaches <c>SendInputAsync</c> and holds the tick until
/// the post-commit deadline. A cold Grok worker launch carries a rules payload and skips
/// <c>EnsureLaunchBriefAsync</c>, so the cold task is a specialist Check: that composes no rules,
/// inserts the brief, and returns from <c>DeliverNextLockedAsync</c> while the session is Starting.
/// </summary>
[Category("Integration")]
[NotInParallel("AgentQueue")]
public class LaunchHandoffDeadlineTests
{
    private static readonly TimeSpan WallCap = TimeSpan.FromSeconds(15);

    [Test]
    public async Task Stuck_running_send_returns_the_pass()
    {
        await using var harness = await HandoffHarness.StartAsync();
        var now = harness.Clock.GetUtcNow().UtcDateTime;
        var warm = await harness.SeedWarmAsync();
        var earlier = await harness.SeedQueuedAsync(harness.WarmDirectory, AgentTaskRole.Docs, now);
        var later = await harness.SeedQueuedAsync(harness.ColdDirectory, AgentTaskRole.Check, now.AddSeconds(1));
        var warmAdapter = harness.Stick(warm.SessionId);

        await using var scope = harness.Provider.CreateAsyncScope();
        var pass = await HandoffPass.RunAsync(
            scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>(),
            harness.Clock,
            warmAdapter,
            HandoffAct.AdvanceAfterEntry);

        pass.Entered.ShouldBeTrue("the adapter was entered");
        pass.Completed.ShouldBeTrue(pass.Fault is null
            ? "the tick completed"
            : $"the tick completed ({pass.Fault.GetType().Name}: {pass.Fault.Message})");
        pass.Result!.Dispatched.ShouldBe(2);

        await using var verify = harness.Open();
        var warmTask = await verify.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == earlier.Id);
        warmTask.Status.ShouldBe(AgentTaskStatus.Dispatched);
        warmTask.AgentSessionId.ShouldBe(warm.SessionId);
        (await verify.SessionQueuedMessages.AsNoTracking().AnyAsync(m =>
            m.ExecutionTaskId == earlier.Id && m.AgentSessionId == warm.SessionId)).ShouldBeTrue();

        var coldTask = await verify.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == later.Id);
        coldTask.Status.ShouldBe(AgentTaskStatus.Dispatched);
        var coldSession = await verify.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == coldTask.AgentSessionId);
        coldSession.Status.ShouldBe(SessionStatus.Starting);
        harness.Calls(coldSession.Id).ShouldBe(0);
        pass.ShutdownCancelled.ShouldBeFalse();
        DeadlineFollowsCommit();
    }

    [Test]
    public async Task Shutdown_during_the_send_still_stops_the_pass()
    {
        await using var harness = await HandoffHarness.StartAsync();
        var now = harness.Clock.GetUtcNow().UtcDateTime;
        var warm = await harness.SeedWarmAsync();
        await harness.SeedQueuedAsync(harness.WarmDirectory, AgentTaskRole.Docs, now);
        var warmAdapter = harness.Stick(warm.SessionId);

        await using var scope = harness.Provider.CreateAsyncScope();
        var pass = await HandoffPass.RunAsync(
            scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>(),
            harness.Clock,
            warmAdapter,
            HandoffAct.CancelAfterEntry);

        pass.Entered.ShouldBeTrue("the adapter was entered");
        pass.Canceled.ShouldBeTrue("the tick faulted");
        pass.Fault.ShouldBeOfType<OperationCanceledException>();
    }

    [Test]
    public async Task Cold_starting_launch_does_not_wait_on_the_send()
    {
        await using var harness = await HandoffHarness.StartAsync();
        var now = harness.Clock.GetUtcNow().UtcDateTime;
        var task = await harness.SeedQueuedAsync(harness.ColdDirectory, AgentTaskRole.Check, now);

        await using var scope = harness.Provider.CreateAsyncScope();
        var pass = await HandoffPass.RunAsync(
            scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>(),
            harness.Clock,
            warm: null,
            HandoffAct.ReturnWithoutEntry);

        pass.Completed.ShouldBeTrue(pass.Fault is null
            ? "the tick completed"
            : $"the tick completed ({pass.Fault.GetType().Name}: {pass.Fault.Message})");

        await using var verify = harness.Open();
        var dispatched = await verify.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == task.Id);
        dispatched.Status.ShouldBe(AgentTaskStatus.Dispatched);
        var session = await verify.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == dispatched.AgentSessionId);
        session.Status.ShouldBe(SessionStatus.Starting);
        harness.Calls(session.Id).ShouldBe(0);
        (await verify.SessionQueuedMessages.AsNoTracking().AnyAsync(m =>
            m.ExecutionTaskId == task.Id && m.AgentSessionId == session.Id)).ShouldBeTrue();
    }

    /// <summary>
    /// PC-6's oracle. The first deadline source in the post-commit method is textually after the
    /// brief commit, so a source that wraps the insert fails here while the send still returns.
    /// </summary>
    private static void DeadlineFollowsCommit()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Antiphon.sln")))
            dir = dir.Parent;
        var root = dir?.FullName ?? throw new DirectoryNotFoundException("Could not locate repo root (Antiphon.sln).");
        var text = File.ReadAllText(Path.Combine(
            root, "server", "Application", "Services", "SessionMessageQueueService.DispatchBrief.cs"));
        // The call inside EnsureDispatchBriefAsync and the InsertAbsentBriefAsync call inside
        // this method both precede the deadline. Slice the declaration through the next method.
        // A missing task commits and returns before any insert; the brief commit is the later one.
        var methodAt = text.IndexOf(
            "Task<DispatchBriefEnsureResult> EnsureDispatchBriefUnderLockAsync", StringComparison.Ordinal);
        var nextMethod = text.IndexOf("Task<(SessionQueuedMessage", methodAt + 1, StringComparison.Ordinal);
        var method = text[methodAt..nextMethod];
        var commit = method.LastIndexOf("tx.CommitAsync", StringComparison.Ordinal);
        var source = method.IndexOf("new CancellationTokenSource", StringComparison.Ordinal);
        (commit >= 0 && source > commit).ShouldBeTrue(
            "the first new CancellationTokenSource is textually after tx.CommitAsync");
    }

    private enum HandoffAct
    {
        AdvanceAfterEntry,
        CancelAfterEntry,
        ReturnWithoutEntry,
    }

    private sealed record PassSnapshot(
        bool Entered,
        bool Completed,
        bool Canceled,
        AgentTaskDispatcher.TickResult? Result,
        Exception? Fault,
        bool ShutdownCancelled);

    private static class HandoffPass
    {
        public static async Task<PassSnapshot> RunAsync(
            AgentTaskDispatcher dispatcher,
            FakeTimeProvider clock,
            StuckAdapter? warm,
            HandoffAct act)
        {
            using var shutdown = new CancellationTokenSource();
            var tick = dispatcher.TickAsync(shutdown.Token);
            try
            {
                var entered = warm is not null && await Task.WhenAny(warm.Entered.Task, Task.Delay(WallCap)) == warm.Entered.Task;
                if (act != HandoffAct.ReturnWithoutEntry && !entered)
                    return new PassSnapshot(false, false, false, null, null, shutdown.IsCancellationRequested);

                if (act == HandoffAct.AdvanceAfterEntry)
                    clock.Advance(TimeSpan.FromSeconds(60));
                else if (act == HandoffAct.CancelAfterEntry)
                    shutdown.Cancel();

                var finished = await Task.WhenAny(tick, Task.Delay(WallCap)) == tick;
                if (!finished)
                    return new PassSnapshot(entered, false, false, null, null, shutdown.IsCancellationRequested);

                try
                {
                    var result = await tick;
                    return new PassSnapshot(entered, true, false, result, null, shutdown.IsCancellationRequested);
                }
                catch (OperationCanceledException ex)
                {
                    return new PassSnapshot(entered, false, true, null, ex, shutdown.IsCancellationRequested);
                }
                catch (Exception ex)
                {
                    return new PassSnapshot(entered, false, false, null, ex, shutdown.IsCancellationRequested);
                }
            }
            finally
            {
                shutdown.Cancel();
                try
                {
                    await tick;
                }
                catch (Exception)
                {
                    // The cap already recorded the witness. Cancelling the shutdown token lets the
                    // hung send leave the dispatcher before the harness disposes its scope.
                }
            }
        }
    }

    private sealed class HandoffHarness : IAsyncDisposable
    {
        private readonly string _connectionString;
        private HandoffHarness(
            string connectionString,
            FakeTimeProvider clock,
            ServiceProvider provider,
            ConcurrentDictionary<Guid, StuckAdapter> adapters,
            string warmDirectory,
            string coldDirectory)
        {
            _connectionString = connectionString;
            Clock = clock;
            Provider = provider;
            Adapters = adapters;
            WarmDirectory = warmDirectory;
            ColdDirectory = coldDirectory;
        }

        public FakeTimeProvider Clock { get; }
        public ServiceProvider Provider { get; }
        public ConcurrentDictionary<Guid, StuckAdapter> Adapters { get; }
        public string WarmDirectory { get; }
        public string ColdDirectory { get; }

        public static async Task<HandoffHarness> StartAsync()
        {
            var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
            var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));
            var adapters = new ConcurrentDictionary<Guid, StuckAdapter>();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<AppDbContext>(o => o.UseNpgsql(schema.ConnectionString));
            services.AddSingleton<IEventBus, MockEventBus>();
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton(Options.Create(new SupervisionSettings()));
            services.AddSingleton(Options.Create(new ChannelBridgeSettings()));
            services.AddSingleton(Options.Create(new DelegationSettings
            {
                PoolReservedForCallerMinutes = 0,
                PoolIdleRetireMinutes = 600,
                PoolMaxIdlePerDirectory = 8,
                MaxConcurrentTasks = 512,
            }));
            services.AddOptions<AgentRegistrySettings>().Configure(s =>
            {
                s.DefaultDefinition = "claude";
                s.GrokCredentialProbeEnabled = false;
                s.Definitions["claude"] = new AgentDefinition { Kind = "ClaudeCode", Exe = "claude" };
                s.Definitions["grok"] = new AgentDefinition
                {
                    Kind = "Grok",
                    Exe = "grok",
                    ArgsTemplate = ["--always-approve", "--no-alt-screen"],
                };
            });
            services.AddSingleton<AgentRegistry>();
            services.AddSingleton<AgentSessionLaunchQueue>();
            services.TryAddScoped<IAgentSessionLaunchQueueStore, AgentSessionLaunchQueueStore>();
            services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
            services.AddSingleton<AgentSessionRuntime>();
            services.TryAddScoped<IAgentSessionRuntimeStore, AgentSessionRuntimeStore>();
            services.TryAddScoped<ISessionMessageQueueStore, SessionMessageQueueStore>();
            services.AddSingleton<SessionMessageQueueService>();
            services.AddSingleton<IDelegateSessionStopper>(new RecordingSessionStopper
            {
                StopsSessionsIn = schema.ConnectionString,
            });
            services.AddSingleton<DelegationWorkspaceResolver>();
            services.AddDelegationWorktreeGraph(new GitSettings
            {
                WorktreeBasePath = Path.Combine(Path.GetTempPath(), "antiphon-handoff-wt"),
            });
            // Reconcile sits between the two Running checks. This witness needs the flush to
            // reach SendInputAsync on a Ready session, and to return on Starting with no refresh.
            services.RemoveAll<GrokRulesRefreshService>();
            services.AddSingleton(adapters);
            services.AddSingleton<IAgentTaskLaunchSink>(sp => new StuckLaunchSink(
                sp, sp.GetRequiredService<ConcurrentDictionary<Guid, StuckAdapter>>()));
            services.TryAddScoped<IAgentTaskStore, AgentTaskStore>();
            services.AddScoped<AgentTaskService>();
            services.AddPhase9DispatcherStore();
            services.AddScoped<AgentTaskDispatcher>();

            return new HandoffHarness(
                schema.ConnectionString,
                clock,
                services.BuildServiceProvider(),
                adapters,
                Directory.CreateTempSubdirectory("antiphon-handoff-warm").FullName,
                Directory.CreateTempSubdirectory("antiphon-handoff-cold").FullName)
            {
                Schema = schema,
            };
        }

        private IsolatedTestSchema? Schema { get; init; }

        public AppDbContext Open() => new(TestDbFixture.CreateDbContextOptions(_connectionString));

        public StuckAdapter Stick(Guid sessionId)
        {
            var adapter = Adapters.GetOrAdd(sessionId, _ => new StuckAdapter());
            Provider.GetRequiredService<AgentSessionRuntime>().Register(sessionId, adapter);
            return adapter;
        }

        public int Calls(Guid sessionId) =>
            Adapters.TryGetValue(sessionId, out var adapter) ? adapter.Calls : 0;

        public async Task<(Guid AgentId, Guid SessionId)> SeedWarmAsync()
        {
            var sessionId = Guid.NewGuid();
            var agentId = Guid.NewGuid();
            var now = Clock.GetUtcNow().UtcDateTime;
            await using var db = Open();
            var rulesContent = InstructionBundleComposer.Compose(
                InstructionBundles.ForDelegate(AgentTaskKind.Worker, AgentTaskRole.Docs)).Text;
            var rulesBytes = System.Text.Encoding.UTF8.GetBytes(rulesContent);
            var receipt = new GrokRulesReceipt(
                $"C:\\runner\\instructions\\grok\\{sessionId:N}\\rules.md",
                GrokRulesTransport.Hash(rulesBytes),
                rulesBytes.Length,
                1,
                Guid.NewGuid());
            db.AgentSessions.Add(new AgentSession
            {
                Id = sessionId,
                DefinitionName = "grok",
                AgentKind = AgentKind.Grok,
                Status = SessionStatus.Running,
                Cwd = WarmDirectory,
                Cols = 120,
                Rows = 30,
                CreatedAt = now,
                StartedAt = now,
                LastSeenAt = now,
                GrokRulesReceiptJson = System.Text.Json.JsonSerializer.Serialize(receipt),
                GrokRulesGeneration = receipt.Generation,
                GrokRulesExpectedSha256 = receipt.Sha256,
                GrokRulesExpectedByteCount = receipt.ByteCount,
                GrokRulesState = GrokRulesState.Ready,
            });
            db.SessionQueuedMessages.Add(new SessionQueuedMessage
            {
                Id = Guid.NewGuid(),
                AgentSessionId = sessionId,
                Sequence = 1,
                CreatedAt = now,
                Origin = QueuedMessageOrigin.System,
                Status = QueuedMessageStatus.Sent,
                RulesRefreshKey = $"launch:{receipt.Generation:N}",
                RulesReceiptJson = System.Text.Json.JsonSerializer.Serialize(receipt),
                RulesAcknowledgedAt = now,
                Body = "historically acknowledged rules read",
            });
            db.Agents.Add(new Agent
            {
                Id = agentId,
                Name = $"task-{agentId:N}"[..13],
                Slug = $"task-{agentId:N}"[..13],
                WorkingDirectory = WarmDirectory,
                Details = "Warm pool delegate.",
                Status = AgentStatus.Idle,
                ModelLevel = AgentModelLevel.Medium,
                Kind = AgentKind.Grok,
                IsPoolDelegate = true,
                PoolIdleSince = now.AddMinutes(-5),
                PersistentSessionId = sessionId.ToString("D"),
                CreatedAt = now,
                UpdatedAt = now,
            });
            await db.SaveChangesAsync();
            return (agentId, sessionId);
        }

        public async Task<AgentTask> SeedQueuedAsync(string directory, AgentTaskRole role, DateTime createdAt)
        {
            var id = Guid.NewGuid();
            var task = new AgentTask
            {
                Id = id,
                RootTaskId = id,
                Title = "do the next piece of work",
                Goal = "do the next piece of work",
                Kind = AgentTaskKind.Worker,
                Role = role,
                AgentKind = AgentKind.Grok,
                ModelLevel = AgentModelLevel.Medium,
                Workspace = WorkspaceMode.Shared,
                WorkingDirectory = directory,
                Ephemeral = true,
                Status = AgentTaskStatus.Queued,
                CreatedAt = createdAt,
                ReplyTo = AgentTaskReplyTo.None,
            };
            await using var db = Open();
            db.AgentTasks.Add(task);
            await db.SaveChangesAsync();
            return task;
        }

        public async ValueTask DisposeAsync()
        {
            await Provider.DisposeAsync();
            if (Schema is not null)
                await Schema.DisposeAsync();
            TryDelete(WarmDirectory);
            TryDelete(ColdDirectory);
        }

        private static void TryDelete(string path)
        {
            try
            {
                Directory.Delete(path, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private sealed class StuckLaunchSink(IServiceProvider services, ConcurrentDictionary<Guid, StuckAdapter> adapters)
        : IAgentTaskLaunchSink
    {
        public void Enqueue(Guid sessionId, Guid agentId, DateTime acceptedGeneration, AgentLaunchSpec spec)
        {
            var adapter = adapters.GetOrAdd(sessionId, _ => new StuckAdapter());
            services.GetRequiredService<AgentSessionRuntime>().Register(sessionId, adapter);
        }
    }

    private sealed class StuckAdapter : IAgentProtocolAdapter
    {
        private int _calls;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls => Volatile.Read(ref _calls);
        public Task<int> Exited => Task.FromResult(0);
        public int? Pid => 1;
        public AgentExitReason ExitReason => AgentExitReason.Unknown;
        public string? AuditDirectory => null;
        public event Action<string>? OnTextDelta { add { } remove { } }
        public Task StartAsync(AgentLaunchSpec spec, CancellationToken ct) => Task.CompletedTask;
        public Task<bool> KillAsync(TimeSpan timeout, CancellationToken ct) => Task.FromResult(true);
        public Task SendPromptAsync(string prompt, CancellationToken ct) => Task.CompletedTask;
        public Task<bool> WaitForFirstPromptOutputAsync(TimeSpan timeout, CancellationToken ct) => Task.FromResult(true);
        public Task SendInputAsync(string input, CancellationToken ct)
        {
            var call = Interlocked.Increment(ref _calls);
            if (call == 1)
            {
                Entered.TrySetResult();
                return Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }

            return Task.CompletedTask;
        }
        public Task ResizeAsync(int cols, int rows, CancellationToken ct) => Task.CompletedTask;
        public Task<bool> WaitForReadyAsync(CancellationToken ct) => Task.FromResult(true);
        public Task<AgentTurnResult> WaitForTurnCompleteAsync(CancellationToken ct) =>
            Task.FromResult(new AgentTurnResult(true, null, false, ""));
        public string SnapshotRawOutput() => "";
        public Task<string> SnapshotRawOutputAsync(CancellationToken ct) => Task.FromResult("");
        public string SnapshotRenderedScreen() => "";
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
