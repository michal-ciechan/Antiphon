using System.Net;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;
using Polly.RateLimiting;

namespace Antiphon.Tests.Application;

internal enum GrokRulesReadSite
{
    PrepareLaunch,
    Adapter,
    HttpStart,
}

/// <summary>
/// CARD-2445: a Grok rules launch whose capability read is limiter-refused. The queue must retry
/// the same Starting generation. The session is stopped once that retry is visible so the queue
/// can return; driving the launch to Running would wait on rules initialization.
/// </summary>
internal sealed class GrokRulesLaunchReadRefusalFixture : IAsyncDisposable
{
    private readonly BridgeQueueHarness _harness;
    private readonly IServiceScope _launchScope;
    private readonly CapabilityProbeHandler _handler;
    private readonly CapabilityProbeHttp.ProbeTransport _transport;
    private readonly CountingFactory _factory;
    private int _stopped;

    private GrokRulesLaunchReadRefusalFixture(
        BridgeQueueHarness harness,
        IServiceScope launchScope,
        CapabilityProbeHandler handler,
        CapabilityProbeHttp.ProbeTransport transport,
        CountingFactory factory,
        Guid sessionId,
        Guid agentId,
        DateTime generation,
        AgentLaunchSpec spec)
    {
        _harness = harness;
        _launchScope = launchScope;
        _handler = handler;
        _transport = transport;
        _factory = factory;
        SessionId = sessionId;
        AgentId = agentId;
        Generation = generation;
        Spec = spec;
    }

    public Guid SessionId { get; }
    public Guid AgentId { get; }
    public DateTime Generation { get; }
    public AgentLaunchSpec Spec { get; }
    public int CapabilityReads => _handler.CapabilityReads;
    public int SessionPosts => _handler.SessionPosts;
    public int StartAttempts => _factory.StartAttempts;
    public bool Killed => _factory.Killed;
    public bool AdmissionDeferred =>
        _launchScope.ServiceProvider.GetRequiredService<AgentSessionLaunchQueue>()
            .IsWorkspaceAdmissionDeferred(SessionId);

    public static async Task<GrokRulesLaunchReadRefusalFixture> CreateAsync(GrokRulesReadSite site, bool limiter)
    {
        var handler = new CapabilityProbeHandler(limiter
            ? CapabilityProbeHandler.Answer.Limiter
            : CapabilityProbeHandler.Answer.MissingGrokRules);
        var transport = CapabilityProbeHttp.Open(handler);
        var refusing = site switch
        {
            GrokRulesReadSite.Adapter => (ISessionRunnerClient)new RunnerScopedSessionRunnerClient(
                new LocalRunnerDirectory(transport.Runner), "remote"),
            _ => transport.Runner,
        };
        var factory = new CountingFactory(site, refusing);
        var harness = await BridgeQueueHarness.CreateAsync(new BridgeQueueHarness.HarnessOptions
        {
            AlwaysOn = false,
            ConfigureServices = services =>
            {
                services.AddSingleton(Options.Create(new GrokRulesSettings()));
                services.AddSingleton<GrokRulesRefreshService>();
                services.AddSingleton<IAgentProtocolAdapterFactory>(factory);
                ISessionRunnerClient registered = site == GrokRulesReadSite.PrepareLaunch
                    ? new RoutingSessionRunnerClient(new LocalRunnerDirectory(transport.Runner))
                    : new FakeSessionRunnerClient { AdvertiseGrokRules = true };
                services.AddSingleton(registered);
            },
        });

        var workspace = Path.Combine(harness.TempRoot, "grok-rules-read");
        Directory.CreateDirectory(workspace);
        var sessionId = Guid.NewGuid();
        var generation = SessionGeneration.Normalize(DateTime.UtcNow);
        await using (var db = harness.CreateObserverContext())
        {
            db.AgentSessions.Add(new AgentSession
            {
                Id = sessionId,
                CardId = null,
                DefinitionName = "fake",
                AgentKind = AgentKind.Grok,
                Status = SessionStatus.Starting,
                Cwd = workspace,
                Cols = 120,
                Rows = 30,
                CreatedAt = generation,
                StartedAt = generation,
                LastSeenAt = generation,
            });
            await db.SaveChangesAsync();
            await db.Agents.Where(a => a.Id == harness.AgentId).ExecuteUpdateAsync(u => u
                .SetProperty(a => a.Status, AgentStatus.Running)
                .SetProperty(a => a.PersistentSessionId, sessionId.ToString("D")));
        }

        return new GrokRulesLaunchReadRefusalFixture(
            harness,
            harness.Provider.CreateScope(),
            handler,
            transport,
            factory,
            sessionId,
            harness.AgentId,
            generation,
            new AgentLaunchSpec(
                "fake",
                AgentKind.Grok,
                "grok",
                [],
                new Dictionary<string, string>(),
                workspace,
                120,
                30,
                GrokRulesPayload: new GrokRulesPayload("standing rules", GrokRulesTransport.Version, Guid.NewGuid())));
    }

    public void Enqueue() =>
        _launchScope.ServiceProvider.GetRequiredService<AgentSessionLaunchQueue>()
            .EnqueueInteractiveSession(SessionId, AgentId, Generation, Spec, remoteControlName: null);

    public async Task<SessionObservation> WaitForRetryOrFailureAsync()
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(25);
        while (DateTime.UtcNow < deadline)
        {
            var row = await ReadSessionAsync();
            if (CapabilityReads >= 6 || row.FailureReason is not null || row.Status == SessionStatus.Failed)
                return row;
            await Task.Delay(50);
        }

        throw new TimeoutException(
            $"Grok rules launch neither retried nor failed (reads={CapabilityReads}, posts={SessionPosts}).");
    }

    public async Task StopSessionAsync()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
            return;
        await using var db = _harness.CreateObserverContext();
        await db.AgentSessions.Where(s => s.Id == SessionId)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SessionStatus.Stopped));
    }

    public Task IdleAsync() =>
        _launchScope.ServiceProvider.GetRequiredService<AgentSessionLaunchQueue>()
            .WaitForIdleAsync(TimeSpan.FromSeconds(30), CancellationToken.None);

    public async Task<SessionObservation> ReadSessionAsync()
    {
        await using var db = _harness.CreateObserverContext();
        var row = await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == SessionId);
        return new SessionObservation(row.Status, row.FailureReason, row.GrokRulesGeneration);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await StopSessionAsync();
            await IdleAsync();
        }
        catch (Exception)
        {
            // The caller's assertions own the failure. Disposal still releases the harness.
        }

        await using (var db = _harness.CreateObserverContext())
        {
            await db.AgentIncidents.Where(i => i.SessionId == SessionId).ExecuteDeleteAsync();
            await db.Alerts.Where(a => a.SessionId == SessionId).ExecuteDeleteAsync();
            await db.SessionQueuedMessages.Where(m => m.AgentSessionId == SessionId).ExecuteDeleteAsync();
            await db.TranscriptEntries.Where(t => t.AgentSessionId == SessionId).ExecuteDeleteAsync();
            await db.AgentSessions.Where(s => s.Id == SessionId).ExecuteDeleteAsync();
        }

        _launchScope.Dispose();
        await _harness.DisposeAsync();
        _transport.Dispose();
    }

    internal readonly record struct SessionObservation(SessionStatus Status, string? FailureReason, Guid? RulesGeneration);

    private sealed class CountingFactory(GrokRulesReadSite site, ISessionRunnerClient refusing) : IAgentProtocolAdapterFactory
    {
        private int _starts;
        private int _killed;

        public int StartAttempts => Volatile.Read(ref _starts);
        public bool Killed => Volatile.Read(ref _killed) != 0;

        public IAgentProtocolAdapter Create(AgentKind kind)
        {
            Interlocked.Increment(ref _starts);
            IAgentProtocolAdapter inner = site switch
            {
                GrokRulesReadSite.HttpStart => new DirectHttpStart(refusing),
                GrokRulesReadSite.Adapter => new RunnerGrokAdapter(
                    refusing,
                    Options.Create(new AgentRegistrySettings()),
                    rulesSettings: Options.Create(new GrokRulesSettings())),
                _ => new UnusedStart(),
            };
            return new KillSpy(inner, () => Interlocked.Exchange(ref _killed, 1));
        }
    }

    private sealed class KillSpy(IAgentProtocolAdapter inner, Action onKill) : IAgentProtocolAdapter
    {
        public Task StartAsync(AgentLaunchSpec spec, CancellationToken ct) => inner.StartAsync(spec, ct);

        public Task<bool> KillAsync(TimeSpan timeout, CancellationToken ct)
        {
            onKill();
            return inner.KillAsync(timeout, ct);
        }

        public Task<AdapterGenerationKill> KillGenerationAsync(
            DateTime expectedAcceptedStartedAt, TimeSpan timeout, CancellationToken ct)
        {
            onKill();
            return inner.KillGenerationAsync(expectedAcceptedStartedAt, timeout, ct);
        }

        public Task<int> Exited => inner.Exited;
        public int? Pid => inner.Pid;
        public AgentExitReason ExitReason => inner.ExitReason;
        public Task SendPromptAsync(string prompt, CancellationToken ct) => inner.SendPromptAsync(prompt, ct);
        public Task<bool> WaitForFirstPromptOutputAsync(TimeSpan timeout, CancellationToken ct) =>
            inner.WaitForFirstPromptOutputAsync(timeout, ct);
        public Task SendInputAsync(string input, CancellationToken ct) => inner.SendInputAsync(input, ct);
        public Task ResizeAsync(int cols, int rows, CancellationToken ct) => inner.ResizeAsync(cols, rows, ct);
        public event Action<string>? OnTextDelta
        {
            add => inner.OnTextDelta += value;
            remove => inner.OnTextDelta -= value;
        }
        public Task<bool> WaitForReadyAsync(CancellationToken ct) => inner.WaitForReadyAsync(ct);
        public Task<AgentTurnResult> WaitForTurnCompleteAsync(CancellationToken ct) => inner.WaitForTurnCompleteAsync(ct);
        public string SnapshotRawOutput() => inner.SnapshotRawOutput();
        public Task<string> SnapshotRawOutputAsync(CancellationToken ct) => inner.SnapshotRawOutputAsync(ct);
        public string SnapshotRenderedScreen() => inner.SnapshotRenderedScreen();
        public string? AuditDirectory => inner.AuditDirectory;
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    /// <summary>PrepareLaunch must refuse before an adapter exists. A start here is a broken witness.</summary>
    private sealed class UnusedStart : IAgentProtocolAdapter
    {
        public Task StartAsync(AgentLaunchSpec spec, CancellationToken ct) =>
            throw new InvalidOperationException("PrepareLaunch refused after creating an adapter.");
        public Task<bool> KillAsync(TimeSpan timeout, CancellationToken ct) => Task.FromResult(false);
        public Task<int> Exited => Task.FromResult(-1);
        public int? Pid => null;
        public AgentExitReason ExitReason => AgentExitReason.Unknown;
        public Task SendPromptAsync(string prompt, CancellationToken ct) => Task.CompletedTask;
        public Task<bool> WaitForFirstPromptOutputAsync(TimeSpan timeout, CancellationToken ct) => Task.FromResult(false);
        public Task SendInputAsync(string input, CancellationToken ct) => Task.CompletedTask;
        public Task ResizeAsync(int cols, int rows, CancellationToken ct) => Task.CompletedTask;
        public event Action<string>? OnTextDelta { add { } remove { } }
        public Task<bool> WaitForReadyAsync(CancellationToken ct) => Task.FromResult(false);
        public Task<AgentTurnResult> WaitForTurnCompleteAsync(CancellationToken ct) =>
            throw new NotSupportedException();
        public string SnapshotRawOutput() => "";
        public Task<string> SnapshotRawOutputAsync(CancellationToken ct) => Task.FromResult("");
        public string SnapshotRenderedScreen() => "";
        public string? AuditDirectory => null;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>Calls <see cref="SessionRunnerHttpClient.StartAsync"/> without the adapter's own capability check.</summary>
    private sealed class DirectHttpStart(ISessionRunnerClient client) : IAgentProtocolAdapter
    {
        public Task StartAsync(AgentLaunchSpec spec, CancellationToken ct)
        {
            var sessionId = spec.SessionId ?? throw new InvalidOperationException("launch spec has no session id");
            return client.StartAsync(sessionId, spec, ct);
        }

        public Task<bool> KillAsync(TimeSpan timeout, CancellationToken ct) => Task.FromResult(false);
        public Task<int> Exited => Task.FromResult(-1);
        public int? Pid => null;
        public AgentExitReason ExitReason => AgentExitReason.Unknown;
        public Task SendPromptAsync(string prompt, CancellationToken ct) => Task.CompletedTask;
        public Task<bool> WaitForFirstPromptOutputAsync(TimeSpan timeout, CancellationToken ct) => Task.FromResult(false);
        public Task SendInputAsync(string input, CancellationToken ct) => Task.CompletedTask;
        public Task ResizeAsync(int cols, int rows, CancellationToken ct) => Task.CompletedTask;
        public event Action<string>? OnTextDelta { add { } remove { } }
        public Task<bool> WaitForReadyAsync(CancellationToken ct) => Task.FromResult(false);
        public Task<AgentTurnResult> WaitForTurnCompleteAsync(CancellationToken ct) =>
            throw new NotSupportedException();
        public string SnapshotRawOutput() => "";
        public Task<string> SnapshotRawOutputAsync(CancellationToken ct) => Task.FromResult("");
        public string SnapshotRenderedScreen() => "";
        public string? AuditDirectory => null;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

internal sealed class LocalRunnerDirectory(ISessionRunnerClient local) : ISessionRunnerDirectory
{
    public ISessionRunnerClient Local => local;
    public ISessionRunnerClient Resolve(string? runnerId) => local;
    public IReadOnlyList<string> KnownRunnerIds => [];
    public Guid? GetLiveStoreId(string? runnerId) => null;
    public Task<SessionRunnerOwner?> GetOwnerAsync(Guid sessionId, CancellationToken ct) =>
        Task.FromResult<SessionRunnerOwner?>(null);
    public Task<SessionRunnerBinding> GetBindingAsync(Guid sessionId, CancellationToken ct) =>
        Task.FromResult<SessionRunnerBinding>(SessionRunnerBinding.Local.Instance);
    public Task<RunnerInventory> GetInventoryAsync(string? runnerId, CancellationToken ct) =>
        Task.FromResult<RunnerInventory>(new RunnerInventory.Unavailable("unused"));
}

internal static class CapabilityProbeHttp
{
    internal static HttpRequestException LimiterRefusal() =>
        new("The read attempt limit was reached.", new RateLimiterRejectedException());

    internal static ProbeTransport Open(HttpMessageHandler handler) => new(handler);

    internal sealed class ProbeTransport : IDisposable
    {
        internal ProbeTransport(HttpMessageHandler handler)
        {
            Http = new HttpClient(handler);
            Runner = new SessionRunnerHttpClient(
                Http,
                new UnusedClientFactory(),
                Options.Create(new SessionRunnerSettings { BaseUrl = "http://runner.test" }));
        }

        internal HttpClient Http { get; }
        internal SessionRunnerHttpClient Runner { get; }
        public void Dispose() => Http.Dispose();
    }

    internal static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(
            JsonSerializer.Serialize(value, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            Encoding.UTF8,
            "application/json"),
    };

    internal static RunnerCapabilitiesDto GrokCaps(bool advertised) => new(
        "InboxConhost",
        "inbox",
        "test",
        false,
        TranscriptFormats: ["grok"],
        SessionBackends: [SessionBackends.PtyHost],
        Features: advertised ? [GrokRulesTransport.Capability] : []);

    private sealed class UnusedClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }
}

internal sealed class CapabilityProbeHandler : HttpMessageHandler
{
    internal enum Answer
    {
        Limiter,
        MissingGrokRules,
        MissingNamedTab,
        CachedHerdrThenLimiter,
    }

    private readonly Answer _answer;
    private readonly List<string> _paths = [];
    private int _capabilities;

    internal CapabilityProbeHandler(Answer answer) => _answer = answer;

    internal int CapabilityReads
    {
        get { lock (_paths) return _paths.Count(p => p == "/capabilities"); }
    }

    internal int SessionPosts
    {
        get { lock (_paths) return _paths.Count(p => p.StartsWith("/sessions", StringComparison.Ordinal)); }
    }

    internal IReadOnlyList<string> Paths
    {
        get { lock (_paths) return _paths.ToList(); }
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        lock (_paths)
            _paths.Add(path);
        if (path == "/capabilities")
        {
            var n = Interlocked.Increment(ref _capabilities);
            return Task.FromResult(Capabilities(n));
        }

        if (path.StartsWith("/herdr/panes/", StringComparison.Ordinal))
        {
            return Task.FromResult(CapabilityProbeHttp.Json(new HerdrPaneInspectDto(
                "pane-1",
                "ws",
                "tab",
                null,
                null,
                HerdrAgentKinds.Grok,
                null,
                null,
                null,
                [new HerdrForegroundProcessDto(1, "grok", null, "/tmp", null)],
                null,
                null,
                null,
                null)));
        }

        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private HttpResponseMessage Capabilities(int read)
    {
        switch (_answer)
        {
            case Answer.Limiter:
                throw CapabilityProbeHttp.LimiterRefusal();
            case Answer.MissingGrokRules:
                return CapabilityProbeHttp.Json(CapabilityProbeHttp.GrokCaps(advertised: false));
            case Answer.MissingNamedTab:
                return CapabilityProbeHttp.Json(new RunnerCapabilitiesDto(
                    "InboxConhost", "inbox", "test", false,
                    SessionBackends: [SessionBackends.PtyHost, SessionBackends.Herdr],
                    Features: []));
            case Answer.CachedHerdrThenLimiter when read == 1:
                return CapabilityProbeHttp.Json(new RunnerCapabilitiesDto(
                    "InboxConhost", "inbox", "test", false,
                    SessionBackends: [SessionBackends.PtyHost, SessionBackends.Herdr],
                    Features: [RunnerCapabilityFeatures.HerdrAttach]));
            case Answer.CachedHerdrThenLimiter:
                throw CapabilityProbeHttp.LimiterRefusal();
            default:
                throw new InvalidOperationException($"Unhandled capability answer {_answer}.");
        }
    }
}
