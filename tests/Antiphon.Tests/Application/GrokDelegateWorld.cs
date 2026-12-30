using Antiphon.TestSupport;
using Microsoft.Extensions.DependencyInjection.Extensions;
using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Antiphon.Agents.Pty;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.Pty;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;
using TUnit.Core.Exceptions;

namespace Antiphon.Tests.Application;

/// <summary>The dispatcher, the launch queue and a real session runner in process, for a delegate from the request to its settlement.</summary>
internal static class GrokDelegateWorld
{
    /// <summary>
    /// The backend this deployment runs, and the one that makes the test mean something: on the
    /// inbox conhost every brief already spills at 900 bytes, so "the Grok brief spilled" would pass
    /// with S1 reverted. The modern ceiling is 43 200 bytes — room to type this whole brief — so the
    /// spill can only come from the kind.
    /// </summary>
    private const string ModernBackend = "modern";

    internal static Harness BuildHarness(
        string workspacePath,
        string grokHome,
        string grokExe,
        string? claudeExe = null,
        Action<DelegationSettings>? configure = null,
        bool fakeReportLine = true,
        Dictionary<string, string>? grokEnvironment = null,
        string[]? grokArgs = null)
    {
        var sessionLogPath = Path.Combine(Path.GetTempPath(), $"antiphon-e2e-runner-{Guid.NewGuid():N}");
        var runner = new RecordingRunnerClient(new DirectSessionRunnerClient(sessionLogPath, ptyBackend: ModernBackend));

        var delegation = new DelegationSettings
        {
            // The fixture database is shared: leftover Dispatched rows from other suites must never
            // eat this harness's dispatch budget (CLAUDE.md — never assert on a global count).
            MaxConcurrentTasks = 512,
            AllowedRoots = [],
            PoolReservedForCallerMinutes = 0,
            PoolIdleRetireMinutes = 600,
            // A delegate that reports in seconds must not be swept as stalled mid-test.
            SubagentGraceMinutes = 0,
            CheckEnabled = false,
        };
        configure?.Invoke(delegation);

        var services = new ServiceCollection();
        // Warning-and-up to the console, which TUnit captures per test: OnTurnEndAsync swallows any
        // settlement exception as a Warning, so with no sink a settle that threw is indistinguishable
        // from one that never fired - both tests here sat red for four days reading "never settled"
        // with the real cause (a missing DI registration) logged into nothing (CARD-0230).
        services.AddLogging(b => b.AddConsole().SetMinimumLevel(LogLevel.Warning));
        services.AddDbContext<AppDbContext>(options =>
            options.UseNpgsql(TestDbFixture.ConnectionString, npgsql =>
            {
                npgsql.MigrationsAssembly(AppDbContext.MigrationsAssembly);
                npgsql.SetPostgresVersion(16, 0);
            }));
        services.AddSingleton<IEventBus, MockEventBus>();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(Options.Create(new AgentSessionSettings()));
        services.AddSingleton(Options.Create(new SupervisionSettings
        {
            DeliveryVerification = new DeliveryVerificationSettings
            {
                PollIntervalMs = 200,
                TranscriptConfirmTimeoutSeconds = 25,
            },
        }));
        services.AddSingleton(Options.Create(new ChannelBridgeSettings()));
        services.AddSingleton(Options.Create(delegation));
        services.AddOptions<AgentRegistrySettings>().Configure(s =>
        {
            s.DefaultDefinition = "claude";
            s.GrokCredentialProbeEnabled = false;
            s.Definitions["claude"] = new AgentDefinition
            {
                Kind = "ClaudeCode",
                // Unresolvable unless a test asks for a real one: the Grok capstone must not be able
                // to start a Claude by accident, and a launch that tried would fail loudly.
                Exe = claudeExe ?? "claude-not-configured-for-this-test",
            };
            s.Definitions["grok"] = new AgentDefinition
            {
                Kind = "Grok",
                Exe = grokExe,
                ArgsTemplate = grokArgs?.ToList() ?? ["--always-approve", "--no-alt-screen"],
                // Where fakegrok writes its session files, and — the same value, read off the launch
                // env — where the runner's GrokTranscriptTailer looks for updates.jsonl.
                Env = grokEnvironment ?? GrokLaunchEnv(grokHome, fakeReportLine),
            };
        });
        services.AddSingleton<AgentRegistry>();
        services.AddSingleton<ISessionRunnerClient>(runner);
        services.AddSingleton<IAgentProtocolAdapterFactory, AgentProtocolAdapterFactory>();
        services.AddSingleton<IWorkspaceHookRunner, Antiphon.Server.Infrastructure.WorkspaceHooks.WorkspaceHookRunner>();
        services.AddScoped<WorkspaceHookService>();
        services.AddSingleton<AgentSessionLaunchQueue>();
        services.TryAddScoped<IAgentSessionLaunchQueueStore, AgentSessionLaunchQueueStore>();
        // Without this, PersistTranscriptAsync returns empty and the Grok rules ack is never
        // stored, so rules init waits out its deadline (CARD-0870).
        services.AddSingleton(Options.Create(new SessionStateSettings()));
        services.AddSingleton<ISessionStateLoader, SessionStateLoader>();
        services.AddSingleton<SessionStateStore>();
        services.TryAddScoped<ISessionRuntimeActionStore, SessionRuntimeActionStore>();
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        services.AddSingleton<SessionRuntimeActionCoordinator>();
        services.AddSingleton<AgentSessionRuntime>();
        services.TryAddScoped<IAgentSessionRuntimeStore, AgentSessionRuntimeStore>();
        services.TryAddScoped<ISessionMessageQueueStore, SessionMessageQueueStore>();
        services.AddSingleton<SessionMessageQueueService>();
        services.TryAddScoped<IAgentTaskReplyStore, AgentTaskReplyStore>();
        services.AddSingleton<AgentTaskReplyService>();
        services.AddSingleton<IDelegateSessionStopper, RecordingSessionStopper>();
        services.AddSingleton<DelegationWorkspaceResolver>();
        // Settlement resolves the report's deliverable pointer through GitWorkspaceService since
        // c4d7e0d (2026-08-26); without it SettleAsync throws before SaveChanges and the task stays
        // Dispatched forever (CARD-0230). The helper is the one registration (CARD-0297).
        services.AddDelegationWorktreeGraph(new GitSettings
        {
            WorktreeBasePath = Path.Combine(Path.GetTempPath(), $"antiphon-e2e-wt-{Guid.NewGuid():N}"),
        });
        services.TryAddScoped<IAgentTaskStore, AgentTaskStore>();
        services.AddScoped<AgentTaskService>();
        services.TryAddScoped<IAgentSessionStore, AgentSessionStore>();
        services.AddScoped<AgentSessionService>();
        services.AddPhase9DispatcherStore();
        services.AddScoped<AgentTaskDispatcher>();
        // The deployment's own backend, stated rather than inherited: the brief ceilings are
        // conditional on it (CARD-0037) and this whole file turns on which ones are in force.
        services.AddSingleton(sp => new PtyDeliveryProfile(
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<ILogger<PtyDeliveryProfile>>(),
            sp.GetRequiredService<IOptions<DelegationSettings>>(),
            TimeProvider.System,
            backendOverride: ModernBackend));

        var provider = services.BuildServiceProvider();
        return new Harness(
            provider,
            runner,
            provider.GetRequiredService<AgentSessionLaunchQueue>(),
            delegation,
            workspacePath);
    }

    internal sealed record Harness(
        ServiceProvider Provider,
        RecordingRunnerClient Runner,
        AgentSessionLaunchQueue LaunchQueue,
        DelegationSettings Delegation,
        string WorkspacePath) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            foreach (var session in await Runner.ListAsync(CancellationToken.None))
                await NativePtyDiagnostics.CaptureAsync(Runner, session.SessionId, "grok-delegate");
            await Runner.DisposeAsync();
            await Provider.DisposeAsync();
        }
    }

    /// <summary>
    /// Stands in for <c>SessionRunnerEventPump</c> by driving the runtime's OWN catch-up, which is
    /// the same persistence the pump's reconnect path uses — and, because it is the real thing,
    /// carries the turn-boundary flush that settles the task with nothing in the test calling it.
    /// </summary>
    internal static async Task PumpTranscriptAsync(IServiceProvider provider, Guid sessionId, CancellationToken ct)
    {
        var runtime = provider.GetRequiredService<AgentSessionRuntime>();
        using var worker = new SessionRuntimeActionHostedService(provider.GetRequiredService<SessionRuntimeActionCoordinator>());
        await worker.StartAsync(CancellationToken.None);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try { await runtime.SyncTranscriptAsync(sessionId, CancellationToken.None); }
                catch (Exception) { /* the session may not be live yet, or already gone */ }
                try { await Task.Delay(150, ct); }
                catch (OperationCanceledException) { break; }
            }
        }
        finally { await worker.StopAsync(CancellationToken.None); }
    }

    internal static async Task WaitUntilAsync(
        Func<Task<bool>> condition, TimeSpan timeout, Func<Task<string>> failure)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
                return;
            await Task.Delay(250);
        }

        throw new ShouldAssertException(await failure());
    }

    private static Dictionary<string, string> GrokLaunchEnv(string grokHome, bool fakeReportLine)
    {
        var env = new Dictionary<string, string> { ["GROK_HOME"] = grokHome };
        if (fakeReportLine)
            env["ANTIPHON_FAKE_REPORT_LINE"] = "1";
        return env;
    }
}

/// <summary>
/// The launch spec, kept, for every session the runner is asked to start — the argv the delegate
/// process really received, observed at the last seam before the OS rather than recomposed from the
/// dispatcher afterwards. Everything else forwards verbatim to a real
/// <see cref="DirectSessionRunnerClient"/>.
/// </summary>
internal sealed class RecordingRunnerClient : ISessionRunnerClient, IAsyncDisposable
{
    private readonly DirectSessionRunnerClient _inner;
    private readonly Dictionary<Guid, AgentLaunchSpec> _specs = [];
    private readonly object _gate = new();

    public RecordingRunnerClient(DirectSessionRunnerClient inner) => _inner = inner;
    public Func<Guid, string, CancellationToken, Task>? AfterInputAsync { get; set; }

    public AgentLaunchSpec? SpecFor(Guid sessionId)
    {
        lock (_gate)
            return _specs.TryGetValue(sessionId, out var spec) ? spec : null;
    }

    public Task<SessionRunnerSessionDto> StartAsync(Guid sessionId, AgentLaunchSpec spec, CancellationToken ct)
    {
        lock (_gate)
            _specs[sessionId] = spec;
        return _inner.StartAsync(sessionId, spec, ct);
    }

    public Task<RunnerCapabilitiesDto?> GetCapabilitiesAsync(CancellationToken ct) =>
        // Through the interface: the in-proc client does not override this default member, and its
        // "cannot say" answer is what leaves PtyDeliveryProfile's local decision standing.
        ((ISessionRunnerClient)_inner).GetCapabilitiesAsync(ct);

    public Task<IReadOnlyList<SessionRunnerSessionDto>> ListAsync(CancellationToken ct) => _inner.ListAsync(ct);

    public Task<SessionRunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct) =>
        _inner.GetAsync(sessionId, ct);

    public Task<SessionRunnerBufferDto> GetBufferAsync(Guid sessionId, CancellationToken ct) =>
        _inner.GetBufferAsync(sessionId, ct);

    public Task<SessionRunnerSnapshotDto> GetSnapshotAsync(Guid sessionId, CancellationToken ct) =>
        _inner.GetSnapshotAsync(sessionId, ct);

    public Task<SessionRunnerTranscriptDto> GetTranscriptAsync(Guid sessionId, CancellationToken ct) =>
        _inner.GetTranscriptAsync(sessionId, ct);

    public async Task SendInputAsync(Guid sessionId, string input, CancellationToken ct)
    {
        await _inner.SendInputAsync(sessionId, input, ct);
        if (AfterInputAsync is { } after) await after(sessionId, input, ct);
    }

    public Task<RunnerConditionalInputResult> SendConditionalInputAsync(
        Guid sessionId, RunnerConditionalInputRequest request, CancellationToken ct) =>
        _inner.SendConditionalInputAsync(sessionId, request, ct);

    public Task ClearLiveBufferAsync(Guid sessionId, CancellationToken ct) =>
        _inner.ClearLiveBufferAsync(sessionId, ct);

    public Task ResizeAsync(Guid sessionId, int cols, int rows, CancellationToken ct) =>
        _inner.ResizeAsync(sessionId, cols, rows, ct);

    public Task<SessionRunnerSessionDto> KillAsync(Guid sessionId, CancellationToken ct) =>
        _inner.KillAsync(sessionId, ct);

    public IAsyncEnumerable<SessionRunnerEvent> StreamEventsAsync(CancellationToken ct) =>
        _inner.StreamEventsAsync(ct);

    public ValueTask DisposeAsync() => _inner.DisposeAsync();

    public Task<RunnerKillGenerationResult> KillGenerationAsync(Guid sessionId, DateTime expectedAcceptedStartedAt, CancellationToken ct) =>
        Task.FromResult(new RunnerKillGenerationResult(sessionId, false, KillGenerationOutcomes.Missing, null));
    public Task<IReadOnlyList<RunnerTaskConversation>> GetTaskTranscriptRangesAsync(Guid sessionId, Guid taskId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<RunnerTaskConversation>>([]);
    public Task<RunnerTranscriptRangePage?> ReadTaskTranscriptRangeAsync(Guid sessionId, RunnerTranscriptRangeRequest request, CancellationToken ct) =>
        Task.FromResult<RunnerTranscriptRangePage?>(null);
    public Task<HerdrPlacementCheckResult> CheckHerdrPlacementAsync(HerdrPlacementCheckRequest request, CancellationToken ct) =>
        Task.FromResult(new HerdrPlacementCheckResult("create"));
}

/// <summary>
/// <c>POST /api/agent-tasks</c> over real HTTP, answered by the real
/// <see cref="AgentTaskService.CreateAsync"/>.
///
/// <para>An <see cref="HttpListener"/> rather than a test host because the point is to run
/// the delegate command exactly as an agent runs it — and because booting the whole application would
/// bring its hosted dispatcher with it, which would race this test for its own task.</para>
///
/// <para>The one thing this relay decides for itself is the CALLER, and it decides it the way the
/// mapped route does for a request with no task token: no parent, no reply routing, the caller's
/// working directory (<c>AgentTaskEndpoints.ResolveCallerAsync</c>). Everything after that —
/// validation, the role policy, the kind allowlist, tier resolution, the stored row and its events —
/// is the shipped service.</para>
/// </summary>
internal sealed class DelegateTaskApiRelay : IDisposable
{
    // Mirrors the application's own configuration (Program.cs: web defaults + string enums), so a
    // body the real endpoint would reject cannot quietly succeed here.
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly HttpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _pump;
    private readonly string _callerDirectory;
    private readonly DelegationSettings _settings;

    public DelegateTaskApiRelay(string callerDirectory, DelegationSettings settings)
    {
        _callerDirectory = callerDirectory;
        _settings = settings;
        BaseUrl = EphemeralHttpListener.BindLoopback(out _listener);
        _pump = Task.Run(PumpAsync);
    }

    public string BaseUrl { get; }

    /// <summary>Whatever the service threw, so a failed script run can say why rather than "exit 1".</summary>
    public Exception? LastFailure { get; private set; }

    private async Task PumpAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext context;
            try { context = await _listener.GetContextAsync(); }
            catch (Exception) { return; /* stopped */ }

            try
            {
                await HandleAsync(context);
            }
            catch (Exception ex)
            {
                LastFailure = ex;
                var problem = Encoding.UTF8.GetBytes(
                    JsonSerializer.Serialize(new { detail = ex.Message }, Json));
                context.Response.StatusCode = 500;
                context.Response.ContentType = "application/json";
                try
                {
                    await context.Response.OutputStream.WriteAsync(problem);
                    context.Response.Close();
                }
                catch (Exception) { /* the client may already be gone */ }
            }
        }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
        var raw = await reader.ReadToEndAsync();
        var request = JsonSerializer.Deserialize<CreateAgentTaskRequest>(raw, Json)
            ?? throw new InvalidOperationException($"the delegate command posted a body that is not a create request: {raw}");

        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions());
        var service = new AgentTaskService(
            new AgentTaskStore(db),
            new DelegationWorkspaceResolver(NullLogger<DelegationWorkspaceResolver>.Instance),
            Options.Create(_settings),
            new MockEventBus(),
            new RecordingSessionStopper(),
            TimeProvider.System,
            NullLogger<AgentTaskService>.Instance);

        var created = await service.CreateAsync(
            request,
            new AgentTaskService.Caller(null, null, _callerDirectory),
            CancellationToken.None);

        var payload = JsonSerializer.SerializeToUtf8Bytes(created, Json);
        context.Response.StatusCode = 201;
        context.Response.ContentType = "application/json";
        await context.Response.OutputStream.WriteAsync(payload);
        context.Response.Close();
    }

    public void Dispose()
    {
        EphemeralHttpListener.Shutdown(_listener, _cts, _pump);
        _cts.Dispose();
    }
}
