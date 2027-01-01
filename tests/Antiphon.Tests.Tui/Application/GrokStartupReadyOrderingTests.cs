using System.Text;
using Antiphon.Agents.Pty;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.Agents;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[Category("Slow")]
[NotInParallel("MessageQueue")]
public sealed class GrokStartupReadyOrderingTests
{
    private const string Nonce = "C778WHOLE";

    [Test]
    public async Task Work_waits_for_ready_rules_ack_and_complete_prompt()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var runner = new ScriptedRunner();
        // Readiness here is released only by ReleaseReady(), after the test has observed the
        // starting screen and flushed the queue. A short adapter deadline raced that DB work and
        // failed the launch on a loaded Windows host (rc run 557cdb63); keep the deadline past the
        // test budget so the 25 s token, not the clock, bounds a hang. Expiry is covered by
        // Unready_launch_cleans_up_and_keeps_work_pending.
        var factory = new Factory(runner) { MaxWaitMs = 60_000 };
        await using var h = await CreateHarness(schema.ConnectionString, runner, factory);
        factory.CaptureDirectory = h.TempRoot;
        await Prepare(h);
        var ordinary = await h.SeedPendingMessageAsync("Task nonce " + Nonce);
        var generation = Guid.NewGuid();
        var payload = new GrokRulesPayload("rules for c778\n", 1, generation);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        using var scope = h.Provider.CreateScope();
        var launch = scope.ServiceProvider.GetRequiredService<AgentSessionService>()
            .LaunchInteractiveAsync(h.SessionId, h.AgentId, Spec(h, payload), null, false, null, deadline.Token);
        try
        {
            await WaitUntil(() => runner.SnapshotReads >= 2 || launch.IsCompleted, deadline.Token);
            launch.IsCompleted.ShouldBeFalse();
            runner.Writes.ShouldBeEmpty();
            await h.Queue.FlushSessionAsync(h.SessionId, deadline.Token);
            runner.Writes.ShouldBeEmpty();
            runner.ReleaseReady();
            try { await launch; }
            catch (Exception ex)
            {
                await using var failedDb = new Antiphon.Server.Infrastructure.Data.AppDbContext(
                    TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
                var state = await failedDb.AgentSessions.AsNoTracking().Where(s => s.Id == h.SessionId)
                    .Select(s => new { s.Status, s.GrokRulesState, s.GrokRulesFailure }).SingleAsync();
                var rows = await failedDb.SessionQueuedMessages.AsNoTracking()
                    .Where(m => m.AgentSessionId == h.SessionId)
                    .Select(m => new { m.Status, m.RulesRefreshKey, m.RulesAcknowledgedAt, m.DeliveryAttempts })
                    .ToListAsync();
                throw new InvalidOperationException(
                    $"C778 ordering: writes={runner.Writes.Count} submits={runner.SubmittedBodies.Count} "
                    + $"state={state} rows={string.Join(';', rows)}", ex);
            }
            await h.Runtime.SyncTranscriptAsync(h.SessionId, deadline.Token);
            await using var db = new Antiphon.Server.Infrastructure.Data.AppDbContext(
                TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
            var session = await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == h.SessionId);
            session.Status.ShouldBe(SessionStatus.Running);
            session.GrokRulesState.ShouldBe(GrokRulesState.Ready);
            runner.SubmittedBodies.Count.ShouldBeGreaterThanOrEqualTo(2);
            runner.SubmittedBodies[0].ShouldStartWith("[antiphon-grok-rules:");
            runner.SubmittedBodies.Last().ShouldContain(Nonce);
            var message = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.Id == ordinary);
            message.Status.ShouldBe(QueuedMessageStatus.Sent);
            var prompts = await db.TranscriptEntries.AsNoTracking().Where(t => t.AgentSessionId == h.SessionId
                && t.Kind == TranscriptKinds.UserPrompt).ToListAsync();
            prompts.Count(t => t.Text?.Contains(Nonce, StringComparison.Ordinal) == true).ShouldBe(1);
            prompts.Single(t => t.Text?.Contains(Nonce, StringComparison.Ordinal) == true).Text
                .ShouldContain("Task nonce " + Nonce);
        }
        finally { deadline.Cancel(); try { await launch; } catch { } }
    }

    [Test]
    public async Task Unready_launch_cleans_up_and_keeps_work_pending()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var runner = new ScriptedRunner();
        var factory = new Factory(runner) { MaxWaitMs = 180 };
        await using var h = await CreateHarness(schema.ConnectionString, runner, factory);
        factory.CaptureDirectory = h.TempRoot;
        await Prepare(h);
        var ordinary = await h.SeedPendingMessageAsync("Task nonce " + Nonce);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var scope = h.Provider.CreateScope();
        await Should.ThrowAsync<Exception>(() => scope.ServiceProvider.GetRequiredService<AgentSessionService>()
            .LaunchInteractiveAsync(h.SessionId, h.AgentId, Spec(h), null, false, null, deadline.Token));
        await using var db = new Antiphon.Server.Infrastructure.Data.AppDbContext(
            TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        (await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == h.SessionId)).Status
            .ShouldBe(SessionStatus.Failed);
        var message = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.Id == ordinary);
        message.Status.ShouldBe(QueuedMessageStatus.Pending);
        message.DeliveryAttempts.ShouldBe(0);
        runner.Writes.ShouldBeEmpty();
        runner.KillGenerationCalls.ShouldBe(1);
        Directory.GetFiles(h.TempRoot, "grok-startup-*.txt").Length.ShouldBe(1);
    }

    [Test]
    [Arguments("ready")]
    [Arguments("again")]
    [Arguments("unconfirmed")]
    [Arguments("attempted")]
    [Arguments("late-prompt")]
    [Arguments("lost-binding")]
    [Arguments("other-screen")]
    public async Task C2925_Only_an_untouched_starting_session_with_a_confirmed_end_relaunches_once(string outcome)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var runner = new ScriptedRunner { RefuseKill = outcome == "unconfirmed", UnknownScreen = outcome == "other-screen" };
        var factory = new Factory(runner) { MaxWaitMs = 180 };
        await using var h = await CreateHarness(schema.ConnectionString, runner, factory, dispatch: true);
        runner.Spills = h.Provider.GetRequiredService<RemoteSpillCourier>();
        factory.CaptureDirectory = h.TempRoot;
        await Prepare(h);
        var id = Guid.NewGuid();
        await using var db = h.CreateObserverContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == h.SessionId);
        session.RunnerId = "runner-a";
        session.RunnerStoreId = runner.StoreId;
        session.RunnerCwd = "/work/remote";
        var agent = await db.Agents.SingleAsync(a => a.Id == h.AgentId);
        agent.Kind = AgentKind.Grok;
        agent.IsPoolDelegate = true;
        agent.Status = AgentStatus.Running;
        db.AgentTasks.Add(new AgentTask
        {
            Id = id, RootTaskId = id, AgentId = agent.Id, AgentSessionId = session.Id,
            Title = "Grok launch", Goal = Nonce, Kind = AgentTaskKind.Worker, Role = AgentTaskRole.Code,
            AgentKind = AgentKind.Grok, ModelLevel = AgentModelLevel.Frontier,
            Workspace = outcome is "ready" or "lost-binding" ? WorkspaceMode.Worktree : WorkspaceMode.Shared,
            WorktreePath = outcome is "ready" or "lost-binding" ? h.TempRoot : null,
            WorkingDirectory = session.Cwd, RunnerId = session.RunnerId, ReplyTo = AgentTaskReplyTo.None,
            Status = AgentTaskStatus.Dispatched, CreatedAt = session.StartedAt, DispatchedAt = session.StartedAt,
            ConcurrencyToken = Guid.NewGuid(), Attempt = 1,
        });
        await db.SaveChangesAsync();
        h.Provider.GetRequiredService<AgentRegistry>().Settings.Definitions["grok"] =
            new AgentDefinition { Kind = "Grok", Exe = "grok", ArgsTemplate = ["--always-approve"] };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        using (var scope = h.Provider.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<AgentSessionService>();
            await Should.ThrowAsync<InvalidOperationException>(() => service.LaunchInteractiveAsync(
                session.Id, agent.Id, Spec(h, new GrokRulesPayload("rules\n", 1, Guid.NewGuid())), null, false, null, ct));
        }
        runner.Writes.ShouldBeEmpty();
        runner.KillGenerationCalls.ShouldBe(1);
        var read = await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == session.Id, ct);
        read.DeliveryAttempts.ShouldBe(0);
        if (outcome == "lost-binding")
        {
            // The committed remote owner is no longer resolvable when the sweep tries to replace it.
            (await db.AgentTasks.SingleAsync(t => t.Id == id, ct)).DesktopWorkspaceKind = DesktopWorkspaceKind.RefOnly;
            await db.SaveChangesAsync(ct);
        }
        if (outcome == "attempted")
        {
            read.DeliveryAttempts = 1;
            await db.SaveChangesAsync(ct);
        }
        if (outcome == "late-prompt")
            runner.RecordLatePrompt();
        if (outcome == "ready")
        {
            runner.ReleaseReady();
            factory.MaxWaitMs = 60_000;
        }

        async Task SweepAsync(DateTime generation)
        {
            // Age the first observation without sleeping through the three-minute reconciliation grace.
            h.Provider.GetRequiredService<DeadSessionFirstSeenState>().Observe(id, generation,
                h.Clock.GetTimestamp() - 300 * h.Clock.TimestampFrequency);
            using var scope = h.Provider.CreateScope();
            await scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>().FailDeadSessionTasksAsync(ct);
            await h.Provider.GetRequiredService<AgentSessionLaunchQueue>().WaitForIdleAsync(TimeSpan.FromSeconds(25), ct);
        }

        await SweepAsync(session.StartedAt);
        var task = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == id, ct);
        if (outcome is not ("ready" or "again"))
        {
            runner.Starts.ShouldBe([session.Id]);
            runner.Writes.ShouldBeEmpty();
            task.BootWedgeRelaunchCount.ShouldBe(0);
            if (outcome == "lost-binding")
                task.Status.ShouldBe(AgentTaskStatus.Failed);
            return;
        }

        task.AgentSessionId.ShouldNotBe(session.Id, task.FailureReason);
        task.Attempt.ShouldBe(1);
        task.Status.ShouldBe(AgentTaskStatus.Dispatched);
        task.BootWedgeRelaunchCount.ShouldBe(1);
        var replacement = await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == task.AgentSessionId, ct);
        replacement.RunnerStoreId.ShouldBe(runner.StoreId);
        replacement.RunnerCwd.ShouldBe(session.RunnerCwd);
        await SweepAsync(replacement.StartedAt);
        runner.Starts.ShouldBe([session.Id, replacement.Id]);
        if (outcome == "again")
        {
            runner.KillGenerationCalls.ShouldBe(2);
            runner.Writes.ShouldBeEmpty();
            (await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == id, ct)).Status.ShouldBe(AgentTaskStatus.Failed);
            return;
        }
        replacement.GrokRulesState.ShouldBe(GrokRulesState.Ready, replacement.FailureReason);
        runner.SubmittedBodies.Count.ShouldBe(2);
        runner.SubmittedBodies[0].ShouldStartWith("[antiphon-grok-rules:");
        // Grok always gets a pointer. Check both its full payload at write time and its exact transcript receipt.
        var pointer = runner.SubmittedBodies[1];
        pointer.ShouldContain(DelegationReportFormatter.TaskMarker(id));
        runner.Brief.ShouldNotBeNull().ShouldContain(Nonce);
        await h.Runtime.SyncTranscriptAsync(replacement.Id, ct);
        (await db.TranscriptEntries.CountAsync(t => t.AgentSessionId == replacement.Id
            && t.Kind == TranscriptKinds.UserPrompt && t.Text == pointer, ct)).ShouldBe(1);
    }

    private static async Task<BridgeQueueHarness> CreateHarness(string connection,
        ScriptedRunner runner, Factory factory, bool dispatch = false) => await BridgeQueueHarness.CreateAsync(new()
        {
            ConnectionString = connection,
            AlwaysOn = !dispatch,
            ConfigureServices = services =>
            {
                services.AddSingleton<ISessionRunnerClient>(runner);
                services.AddSingleton<IAgentProtocolAdapterFactory>(factory);
                services.AddSingleton(Options.Create(new GrokRulesSettings()));
                services.AddSingleton<GrokRulesRefreshService>();
                if (!dispatch) return;
                services.AddSingleton<ISessionRunnerDirectory>(runner);
                services.AddSingleton<RemoteSpillCourier>();
                services.AddSingleton<DeadSessionFirstSeenState>();
                services.AddSingleton<IDelegateSessionStopper, RecordingSessionStopper>();
                services.AddSingleton<DelegationWorkspaceResolver>();
                services.AddDelegationWorktreeGraph(new GitSettings());
                services.AddScoped<IAgentTaskStore, AgentTaskStore>();
                services.AddScoped<AgentTaskService>();
                services.AddPhase9DispatcherStore();
                services.AddScoped<AgentTaskDispatcher>();
            },
        });

    private static async Task Prepare(BridgeQueueHarness h)
    {
        h.Runtime.TryRemove(h.SessionId, out var old).ShouldBeTrue();
        if (old is not null) await old.DisposeAsync();
        await using var db = new Antiphon.Server.Infrastructure.Data.AppDbContext(
            TestDbFixture.CreateDbContextOptions(h.ConnectionString));
        var session = await db.AgentSessions.SingleAsync(s => s.Id == h.SessionId);
        session.AgentKind = AgentKind.Grok;
        session.Status = SessionStatus.Starting;
        await db.SaveChangesAsync();
    }

    private static AgentLaunchSpec Spec(BridgeQueueHarness h, GrokRulesPayload? payload = null) =>
        new("grok", AgentKind.Grok, "grok", [], new Dictionary<string, string>(),
            h.TempRoot, 120, 30, GrokRulesPayload: payload);

    private static async Task WaitUntil(Func<bool> predicate, CancellationToken ct)
    {
        while (!predicate()) { ct.ThrowIfCancellationRequested(); await Task.Delay(20, ct); }
    }

    private sealed class Factory(ScriptedRunner runner) : IAgentProtocolAdapterFactory
    {
        public int MaxWaitMs { get; set; } = 1500;
        public string? CaptureDirectory { get; set; }
        public IAgentProtocolAdapter Create(AgentKind kind) => new RunnerGrokAdapter(runner,
            Options.Create(new AgentRegistrySettings
            {
                GrokReadyMaxWaitMs = MaxWaitMs, GrokReadyQuietPeriodMs = 80,
                GrokReadyMinTotalWaitMs = 0, GrokStartupCaptureDirectory = CaptureDirectory,
            }), Options.Create(new SupervisionSettings
            {
                DeliveryVerification = new DeliveryVerificationSettings { Enabled = false },
            }));
    }

    private sealed class ScriptedRunner : ISessionRunnerClient, ISessionRunnerDirectory
    {
        public Guid StoreId { get; } = Guid.NewGuid();
        public RemoteSpillCourier? Spills { get; set; }
        public string? Brief { get; private set; }
        public bool RefuseKill { get; init; }
        public bool UnknownScreen { get; init; }
        public List<Guid> Starts { get; } = [];
        public ISessionRunnerClient Local => this;
        public ISessionRunnerClient Resolve(string? runnerId) => this;
        public Guid? GetLiveStoreId(string? runnerId) => runnerId == "runner-a" ? StoreId : null;
        public IReadOnlyList<string> KnownRunnerIds => ["runner-a"];
        public IReadOnlyCollection<Guid> LiveRemoteSessionIds() => _id == Guid.Empty || _killed ? [] : [_id];
        public Task<SessionRunnerOwner?> GetOwnerAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult<SessionRunnerOwner?>(new("runner-a", StoreId, "/work/remote"));
        public async Task<SessionRunnerBinding> GetBindingAsync(Guid sessionId, CancellationToken ct) =>
            new SessionRunnerBinding.Remote((await GetOwnerAsync(sessionId, ct))!);
        public Task<RunnerInventory> GetInventoryAsync(string? runnerId, CancellationToken ct) =>
            Task.FromResult<RunnerInventory>(new RunnerInventory.Available([]));
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<SessionRunnerTranscriptEvent> _entries = [];
        private Guid _id;
        private DateTime _started;
        private GrokRulesReceipt? _receipt;
        private string? _body;
        private long _sequence;
        private bool _killed;
        public int SnapshotReads { get; private set; }
        public int KillGenerationCalls { get; private set; }
        public List<string> Writes { get; } = [];
        public List<string> SubmittedBodies { get; } = [];
        public void ReleaseReady() => _ready.TrySetResult();
        public void RecordLatePrompt() => Append(TranscriptKinds.UserPrompt, Nonce);
        public Task<RunnerCapabilitiesDto?> GetCapabilitiesAsync(CancellationToken ct) =>
            Task.FromResult<RunnerCapabilitiesDto?>(new("test", "test", "test", false,
                Features: [GrokRulesTransport.Capability]));
        public Task<SessionRunnerSessionDto> StartAsync(Guid id, AgentLaunchSpec spec, CancellationToken ct)
        {
            if (Starts.Count > 0) _killed.ShouldBeTrue("The old process must be gone before starting its replacement");
            Starts.Add(id);
            _killed = false;
            _id = id;
            _started = DateTime.UtcNow;
            if (spec.GrokRulesPayload is { } rules)
            {
                var bytes = Encoding.UTF8.GetBytes(rules.Content);
                _receipt = new GrokRulesReceipt($"C:\\remote\\instructions\\grok\\{id:N}\\rules.md",
                    GrokRulesTransport.Hash(bytes), bytes.Length, 1, rules.Generation);
            }
            return GetAsync(id, ct);
        }
        public async Task<IReadOnlyList<SessionRunnerSessionDto>> ListAsync(CancellationToken ct) =>
            _id == Guid.Empty || _killed ? [] : [await GetAsync(_id, ct)];
        public Task<SessionRunnerSessionDto> GetAsync(Guid id, CancellationToken ct) =>
            Task.FromResult(new SessionRunnerSessionDto(id, _killed ? null : 123,
                _started, _killed ? "Exited" : "Running", _killed ? 0 : null,
                _killed ? AgentExitReason.KilledByRequest : AgentExitReason.Unknown,
                _sequence, TranscriptBound: true, GrokRulesReceipt: _receipt));
        public Task<SessionRunnerBufferDto> GetBufferAsync(Guid id, CancellationToken ct) =>
            Task.FromResult(new SessionRunnerBufferDto(id, "", _sequence));
        public Task<SessionRunnerSnapshotDto> GetSnapshotAsync(Guid id, CancellationToken ct)
        {
            SnapshotReads++;
            _sequence++;
            var screen = UnknownScreen ? "unrecognized" : _ready.Task.IsCompleted ? GrokStartupFixture.ReadyScreen() : StartingScreen;
            if (_body is not null) screen += "\n" + _body;
            return Task.FromResult(new SessionRunnerSnapshotDto(id, screen, screen, _sequence, _started));
        }
        private static string StartingScreen
        {
            get
            {
                using var doc = GrokStartupFixture.Read();
                return GrokStartupFixture.Screen(GrokStartupFixture.Capture(doc, "startup-"), 15);
            }
        }
        public Task<SessionRunnerTranscriptDto> GetTranscriptAsync(Guid id, CancellationToken ct) =>
            Task.FromResult(new SessionRunnerTranscriptDto(id, _entries.ToArray(), _entries.LastOrDefault()?.Sequence ?? 0));
        public async Task SendInputAsync(Guid id, string input, CancellationToken ct)
        {
            Writes.Add(input);
            _sequence++;
            if (input != "\r")
            {
                _body = input.Replace("\x1b[200~", "").Replace("\x1b[201~", "");
                if (Spills is not null && await Spills.FindDurableAsync(id, input, ct) is { } staged)
                    Brief = staged.Spill.Body;
                return;
            }
            if (_body is null) return;
            var text = _body.Replace("\n", "");
            _body = null;
            SubmittedBodies.Add(text);
            Append(TranscriptKinds.UserPrompt, text);
            if (text.StartsWith("[antiphon-grok-rules:", StringComparison.Ordinal) && _receipt is not null)
            {
                var end = text.IndexOf(']');
                var promptId = text[21..end];
                Append(TranscriptKinds.AssistantText,
                    $"ANTIPHON_RULES_ACK id={promptId} generation={_receipt.Generation:N} sha256={_receipt.Sha256}");
            }
            Append(TranscriptKinds.TurnEnd, null, "end_turn");
        }
        private void Append(string kind, string? text, string? stop = null) => _entries.Add(
            new SessionRunnerTranscriptEvent(_id, _entries.Count + 1, kind, Guid.NewGuid().ToString("N"),
                null, DateTimeOffset.UtcNow, kind == TranscriptKinds.UserPrompt ? "user" : "assistant",
                text, null, null, null, null, stop));
        public Task ClearLiveBufferAsync(Guid id, CancellationToken ct) => Task.CompletedTask;
        public Task ResizeAsync(Guid id, int cols, int rows, CancellationToken ct) => Task.CompletedTask;
        public Task<SessionRunnerSessionDto> KillAsync(Guid id, CancellationToken ct)
        { _killed = true; return GetAsync(id, ct); }
        public Task<RunnerKillGenerationResult> KillGenerationAsync(Guid id,
            DateTime expectedAcceptedStartedAt, CancellationToken ct)
        {
            KillGenerationCalls++;
            if (RefuseKill) throw new IOException("Stop was not confirmed");
            _killed = true;
            return Task.FromResult(new RunnerKillGenerationResult(id, true,
                KillGenerationOutcomes.Killed, expectedAcceptedStartedAt));
        }
        public async IAsyncEnumerable<SessionRunnerEvent> StreamEventsAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        { await Task.CompletedTask; yield break; }

        public Task<IReadOnlyList<RunnerTaskConversation>> GetTaskTranscriptRangesAsync(Guid sessionId, Guid taskId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RunnerTaskConversation>>([]);

        public Task<RunnerTranscriptRangePage?> ReadTaskTranscriptRangeAsync(Guid sessionId, RunnerTranscriptRangeRequest request, CancellationToken ct) =>
            Task.FromResult<RunnerTranscriptRangePage?>(null);

        public Task<HerdrPlacementCheckResult> CheckHerdrPlacementAsync(HerdrPlacementCheckRequest request, CancellationToken ct) =>
            Task.FromResult(new HerdrPlacementCheckResult("create"));
    }
}
