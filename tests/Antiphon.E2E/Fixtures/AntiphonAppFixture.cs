using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Infrastructure.Agents;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Security;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Testcontainers.PostgreSql;

namespace Antiphon.E2E.Fixtures;

/// <summary>
/// Fixture for E2E tests backed by a PostgreSQL testcontainer.
/// Starts the real Antiphon app on a random TCP port via Kestrel
/// so both HttpClient and Playwright can connect to it.
/// </summary>
public class AntiphonAppFixture
{
    /// <summary>The file name of a <c>dotnet user-secrets</c> configuration source (the machine's store, never a test's).</summary>
    public const string UserSecretsFileName = "secrets.json";

    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder()
        .WithImage("postgres:16-alpine")
        .WithDatabase("antiphon_e2e")
        .WithUsername("test")
        .WithPassword("test")
        .Build();

    private IHost? _kestrelHost;
    private WebApplicationFactory<Program>? _factory;
    private string? _workspacePath;
    private string? _webRoot;
    private TestDiagnostics? _diagnostics;
    private IsolatedSessionRunner? _isolatedSessionRunner;

    /// <summary>
    /// When true, the app serves the built React page: client/dist, or a page this run builds when that is missing or
    /// stale (<see cref="ClientPage"/>).
    /// </summary>
    public bool UsePrebuiltFrontend { get; set; }

    /// <summary>
    /// When true, replaces AgentExecutor with MockExecutor so stages complete
    /// immediately without requiring real LLM credentials. Use in tests that
    /// need completed stages/artifacts.
    /// </summary>
    public bool UseMockExecutor { get; set; }
    internal DistillerCanaryOptions? DistillerCanary { get; init; }
    internal LandDeliveryOptions? LandDelivery { get; init; }
    /// <summary>Fixture-owned configuration and registrations reapplied to every owned host generation.</summary>
    internal Action<Dictionary<string, string?>>? ConfigureOwnedHost { get; init; }
    internal Action<IServiceCollection>? ConfigureOwnedServices { get; init; }
    internal bool UseModernPty { get; init; }
    internal string OwnedRunnerUrl => _isolatedSessionRunner?.BaseUrl ?? throw new InvalidOperationException("Runner not started");
    internal string OwnedRunnerDirectory => _isolatedSessionRunner?.RunDirectory ?? throw new InvalidOperationException("Runner not started");
    internal string OwnedDatabase => _container.GetConnectionString();
    internal string OwnedWorkspace => _workspacePath ?? throw new InvalidOperationException("Workspace not created");
    internal bool RunnerCensusCompleted { get; private set; }

    /// <summary>The fixture's own Claude config, which the standing specialists seed trust into.</summary>
    internal static string OwnedClaudeConfigPath(string workspace) => Path.Combine(workspace, "claude", ".claude.json");

    /// <summary>
    /// Where the app writes its Serilog file sink. Defaults to the running test's
    /// <see cref="TestDiagnostics"/> directory, so every E2E test gets its own server log rather
    /// than one interleaved stream on stdout, and the console sink drops to Warning so a failing
    /// assertion stays visible. Set explicitly only to override the location.
    /// </summary>
    public string? DiagnosticsDirectory { get; set; }

    /// <summary>
    /// The real TCP address that both HttpClient and Playwright can use.
    /// </summary>
    public string BaseAddress { get; private set; } = null!;

    /// <summary>
    /// Alias for BaseAddress — a real TCP endpoint Playwright Chromium can navigate to.
    /// </summary>
    public string PlaywrightAddress => BaseAddress;

    public HttpClient HttpClient { get; private set; } = null!;

    /// <summary>
    /// True when <c>GET {SessionRunner:BaseUrl}/sessions</c> returned 2xx at fixture startup.
    /// </summary>
    public bool SessionRunnerReachable { get; private set; }

    /// <summary>
    /// Probe text (URL + status or exception) written to notes.log and thrown by
    /// <see cref="EnsureSessionRunnerReachable"/>.
    /// </summary>
    public string SessionRunnerReachabilityVerdict { get; private set; } =
        "[session-runner] reachability was not recorded";

    public async Task InitializeAsync()
    {
        using var span = TestTrace.ChunkSpan("AntiphonAppFixture initialize");
        DistillerCanary?.Validate();
        // Opt-out, not opt-in: a test that never thought about diagnostics still gets them.
        // Only adopt the running test when the caller did not choose a directory — a fixture shared
        // across tests (SharedApp) must not file its log under whichever test happened to start it.
        if (DiagnosticsDirectory is null)
        {
            _diagnostics = TestDiagnostics.ForCurrentTest();
            DiagnosticsDirectory = _diagnostics.Directory;
        }

        // First, so that a page that cannot be built fails before the runner, the database and the browser start.
        if (UsePrebuiltFrontend)
        {
            _webRoot = await ClientPage.ForThisRunAsync();
            _diagnostics?.Note($"[client-page] serving {_webRoot}");
        }

        _isolatedSessionRunner = new IsolatedSessionRunner(GetRandomAvailablePort, FindRepositoryRoot(), modernPty: UseModernPty || DistillerCanary is not null || LandDelivery is not null);
        var runnerStartup = _isolatedSessionRunner.StartAsync();
        var containerStartup = _container.StartAsync();
        try
        {
            await Task.WhenAll(runnerStartup, containerStartup);
        }
        catch
        {
            await _isolatedSessionRunner.DisposeAsync();
            throw;
        }

        var connectionString = _container.GetConnectionString();
        _workspacePath = Path.Combine(Path.GetTempPath(), "antiphon-e2e", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_workspacePath);
        // CARD-1797: the specialists seed Claude trust here, never in the runner user's real config.
        var claudeConfig = OwnedClaudeConfigPath(_workspacePath);
        Directory.CreateDirectory(Path.GetDirectoryName(claudeConfig)!);
        File.WriteAllText(claudeConfig, "{}");

        await StartHostAsync(connectionString);
    }

    private async Task StartHostAsync(string connectionString)
    {

        _factory = new KestrelWebApplicationFactory(
            _webRoot,
            connectionString,
            UseMockExecutor,
            _workspacePath!,
            DiagnosticsDirectory,
            _isolatedSessionRunner!.BaseUrl,
            DistillerCanary, LandDelivery, ConfigureOwnedHost, ConfigureOwnedServices
        );

        // Trigger host creation (WAF builds host on first access)
        // CreateClient() accesses the dummy TestServer host; we ignore its result.
        Exception? startupException = null;
        try
        {
            _factory.CreateClient();
        }
        catch (Exception ex)
        {
            // The dummy host has no real endpoints — that's fine.
            startupException = ex;
        }

        var kestrelFactory = (KestrelWebApplicationFactory)_factory;
        _kestrelHost = kestrelFactory.KestrelHost
            ?? throw new InvalidOperationException("Kestrel host was not started.", startupException);

        var addresses = _kestrelHost.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()
            ?? throw new InvalidOperationException("Kestrel did not expose server addresses.", startupException);
        var address = addresses.Addresses.FirstOrDefault()
            ?? throw new InvalidOperationException("Kestrel bound no address.", startupException);
        BaseAddress = $"http://127.0.0.1:{new Uri(address).Port}";
        HttpClient = CreateClient();

        if (DistillerCanary is { } canary)
        {
            var delegation = Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<Antiphon.Server.Application.Settings.DelegationSettings>>().Value;
            delegation.ApiBaseUrl = BaseAddress;
            delegation.AllowedRoots = [canary.Repo];
        }

        await RecordSessionRunnerReachabilityAsync();
    }

    internal async Task RestartOwnedHostAsync()
    {
        if (_kestrelHost is null || _factory is null)
            throw new InvalidOperationException("The owned host is not running.");
        HttpClient.Dispose();
        await _kestrelHost.StopAsync();
        _kestrelHost.Dispose();
        await _factory.DisposeAsync();
        _kestrelHost = null;
        _factory = null;
        await StartHostAsync(_container.GetConnectionString());
    }

    internal Task RestartCanaryHostAsync()
    {
        if (DistillerCanary is null)
            throw new InvalidOperationException("Only a canary may use the canary restart helper.");
        return RestartOwnedHostAsync();
    }

    internal async Task SuspendLandHostAsync()
    {
        if (LandDelivery is null) throw new InvalidOperationException("Only the owned Land fixture may retain resources.");
        HttpClient.Dispose();
        await _kestrelHost!.StopAsync();
        _kestrelHost.Dispose();
        await _factory!.DisposeAsync();
        _kestrelHost = null;
        _factory = null;
    }

    /// <summary>
    /// Fail immediately with the startup probe verdict when <c>/sessions</c> was not 2xx.
    /// Session-dependent tests call this instead of burning a 30–60s Running-status timeout.
    /// The runner is an isolated child process owned by this fixture.
    /// </summary>
    public void EnsureSessionRunnerReachable()
    {
        if (SessionRunnerReachable)
            return;

        throw new InvalidOperationException(SessionRunnerReachabilityVerdict);
    }

    /// <summary>
    /// Records whether the configured session runner is actually there.
    ///
    /// The fixture starts an isolated child runner before building the server host. The verdict is
    /// stored so <see cref="EnsureSessionRunnerReachable"/> can fail session-dependent tests in
    /// seconds with the child's URL and status or exception.
    /// </summary>
    private async Task RecordSessionRunnerReachabilityAsync()
    {
        var baseUrl = _kestrelHost?.Services
            .GetRequiredService<IConfiguration>()["SessionRunner:BaseUrl"];
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            SessionRunnerReachable = false;
            SessionRunnerReachabilityVerdict = "[session-runner] no SessionRunner:BaseUrl configured";
            _diagnostics?.Note(SessionRunnerReachabilityVerdict);
            return;
        }

        using var probe = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        try
        {
            var response = await probe.GetAsync($"{baseUrl.TrimEnd('/')}/sessions");
            if (response.IsSuccessStatusCode)
            {
                SessionRunnerReachable = true;
                SessionRunnerReachabilityVerdict =
                    $"[session-runner] our isolated child at {baseUrl} responding ({(int)response.StatusCode})";
            }
            else
            {
                SessionRunnerReachable = false;
                SessionRunnerReachabilityVerdict =
                    $"[session-runner] our isolated child at {baseUrl} answered {(int)response.StatusCode} for /sessions. "
                    + "Tests needing a live agent session will fail. Captured runner output tail: "
                    + GetIsolatedRunnerOutputTail();
            }

            _diagnostics?.Note(SessionRunnerReachabilityVerdict);
        }
        catch (Exception ex)
        {
            SessionRunnerReachable = false;
            SessionRunnerReachabilityVerdict =
                $"[session-runner] our isolated child at {baseUrl} unreachable ({ex.GetBaseException().Message}). "
                + "Tests needing a live agent session will fail. Captured runner output tail: "
                + GetIsolatedRunnerOutputTail();
            _diagnostics?.Note(SessionRunnerReachabilityVerdict);
        }
    }

    public async Task DisposeAsync()
    {
        using var span = TestTrace.ChunkSpan("AntiphonAppFixture dispose");
        // CARD-0102: stop what this fixture started, BEFORE the database and the host it needs to
        // identify those sessions are torn down. Sets SessionLeakVerdict rather than throwing here —
        // a leak must fail the run, and it must not do so by abandoning a Postgres container.
        await StopSessionsThisFixtureStartedAsync();

        // Covers the API-only tests, which have no page and so never called
        // CaptureOnCompletionAsync; a no-op when they did. Skipped for a fixture with a
        // caller-chosen directory, which is not tied to one test's pass/fail.
        if (_diagnostics is not null)
            await _diagnostics.CompleteFromContextAsync();

        HttpClient?.Dispose();

        if (_kestrelHost is not null)
        {
            await _kestrelHost.StopAsync();
            _kestrelHost.Dispose();
        }

        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }

        await _container.DisposeAsync();

        if (_workspacePath is not null && Directory.Exists(_workspacePath))
        {
            await DeleteDirectoryBestEffortAsync(_workspacePath);
        }

        // Last, so everything above has already been released. A leaked pty-host is a red test in
        // the run that caused it — which is the whole point of P2-2 item 1.
        if (SessionLeakVerdict is not null)
            throw new InvalidOperationException(SessionLeakVerdict);
    }

    /// <summary>
    /// Creates a new HttpClient pointed at the real Kestrel endpoint.
    /// </summary>
    public HttpClient CreateClient() => new(new SocketsHttpHandler { UseProxy = false })
    {
        BaseAddress = new Uri(BaseAddress)
    };

    /// <summary>
    /// Provides access to the DI container from the Kestrel host.
    /// </summary>
    public IServiceProvider Services => _kestrelHost?.Services
        ?? throw new InvalidOperationException("Host not initialized.");

    internal static string FindRepositoryRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir, "client")))
                return dir;
            dir = Directory.GetParent(dir)?.FullName;
        }

        throw new DirectoryNotFoundException(
            "Could not find the client/ directory of this checkout.");
    }

    private string GetIsolatedRunnerOutputTail() =>
        _isolatedSessionRunner?.GetOutputTail() ?? "(isolated runner was not started)";

    private static int GetRandomAvailablePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static async Task DeleteDirectoryBestEffortAsync(string path)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (!Directory.Exists(path))
                    return;

                foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                    File.SetAttributes(file, FileAttributes.Normal);

                Directory.Delete(path, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100 * (attempt + 1)));
            }
        }
    }

    /// <summary>
    /// How long a pty-host this fixture started may take to die after its session is killed before
    /// the run is failed. Generous: the kill is a frame to a detached process which then shuts its
    /// own host down, and a slow machine must not turn a clean teardown into a red run.
    /// </summary>
    private static readonly TimeSpan HostShutdownBudget = TimeSpan.FromSeconds(20);

    /// <summary>The detached pty-host, by process name — the pid-reuse guard for the census.</summary>
    private const string PtyHostProcessName = "Antiphon.PtyHost";

    /// <summary>
    /// Set when teardown found a pty-host this fixture started still alive. Thrown at the very END
    /// of <see cref="DisposeAsync"/>, never before: a leak must fail the run, and it must not do so
    /// by abandoning the Postgres container and the Kestrel host on the way out.
    /// </summary>
    public string? SessionLeakVerdict { get; private set; }

    /// <summary>
    /// CARD-0102, and item 1 of the coverage plan's P2-2: snapshot every session on this
    /// fixture-owned runner, use its bulk kill endpoint, then FAIL THE RUN if any named pty-host
    /// is still alive.
    ///
    /// <para>The fixture owns a dedicated runner, so its complete session list cannot contain an
    /// operator or delegate session. Database rows remain a diagnostic cross-check only: a runner
    /// session with no row is still ours and must be killed and censused.</para>
    ///
    /// <para><b>Ownership is now structural.</b> The fixture's private runner is configured with a
    /// per-run manifest root, so it cannot share pty-host state with the production daemon.</para>
    ///
    /// <para>Note this is why shortening <c>PtyHostLingerHours</c> — CARD-0102's own suggested
    /// remedy — would not have helped: <c>HostSession</c> starts the linger clock only after the
    /// child exits, and an interactive <c>cmd.exe</c> never does. Those hosts were not lingering
    /// orphans, they were live sessions nobody stopped. The fix is lifecycle, not TTL.</para>
    ///
    /// <para>An unreachable runner at teardown is NOT a leak verdict. It is the absence of evidence,
    /// and a suite that went red because a daemon was restarting would be worse than one that says
    /// nothing.</para>
    /// </summary>
    private async Task StopSessionsThisFixtureStartedAsync()
    {
        var runner = _isolatedSessionRunner;
        if (runner is null)
            return;

        var censusStarted = false;
        var censusCompleted = false;
        try
        {
            var listed = await IsolatedSessionRunnerTeardown.SnapshotKillAllThenCensusAsync(
                runner,
                RecordSessionDatabaseCrossCheckAsync,
                async hosts =>
                {
                    censusStarted = true;
                    await AssertNoLeakedPtyHostsAsync(hosts);
                    censusCompleted = true;
                    RunnerCensusCompleted = true;
                },
                ex => _diagnostics?.Note($"[session-cleanup] kill-all failed: {ex.Message}"),
                CancellationToken.None);

            _diagnostics?.Note(
                $"[session-cleanup] issued kill-all for {listed.Count} session(s) on this fixture's runner.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _diagnostics?.Note(
                $"[session-cleanup] our isolated runner was unreachable at teardown ({ex.Message}); "
                + "its sessions could not be verified. This is not a leak verdict.");
        }
        finally
        {
            // A runner tree-kill cannot reach detached hosts. It is safe only after the census
            // above, and is bounded inside IsolatedSessionRunner so teardown cannot hang forever.
            await runner.StopAsync();
            if ((!censusStarted || censusCompleted) && SessionLeakVerdict is null)
                await runner.DeleteRunDirectoryBestEffortAsync();
        }
    }

    private async Task RecordSessionDatabaseCrossCheckAsync(IReadOnlyList<RunnerSessionDto> listed)
    {
        if (_kestrelHost is null)
            return;

        try
        {
            using var scope = _kestrelHost.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var databaseSessionIds = await db.AgentSessions.Select(s => s.Id).ToListAsync();
            var missingRows = listed.Count(s => !databaseSessionIds.Contains(s.SessionId));
            _diagnostics?.Note(
                $"[session-cleanup] runner snapshot contained {listed.Count} session(s); the fixture database "
                + $"contained {databaseSessionIds.Count} row(s), with {missingRows} runner session(s) lacking a row.");
        }
        catch (Exception ex)
        {
            _diagnostics?.Note(
                $"[session-cleanup] could not cross-check the runner snapshot against this fixture's database: {ex.Message}");
        }
    }

    /// <summary>
    /// The census: every pty-host this fixture started must be gone. A leak becomes a red test in
    /// the run that caused it, rather than a process nobody notices for a day.
    ///
    /// <para>The process NAME is checked as well as the pid, because pids are reused: on a machine
    /// that has cycled through them, a bare "is this pid alive" would fail the run over some
    /// unrelated program that happened to inherit the number.</para>
    /// </summary>
    private async Task AssertNoLeakedPtyHostsAsync(IReadOnlyList<SessionHostSnapshot> hosts)
    {
        if (hosts.Count == 0)
            return;

        var deadline = DateTime.UtcNow + HostShutdownBudget;
        List<SessionHostSnapshot> alive;
        while (true)
        {
            alive = [.. hosts.Where(h => IsPtyHostAlive(h.HostPid))];
            if (alive.Count == 0 || DateTime.UtcNow >= deadline)
                break;
            await Task.Delay(500);
        }

        if (alive.Count == 0)
        {
            _diagnostics?.Note($"[session-cleanup] all {hosts.Count} pty-host(s) are gone.");
            return;
        }

        SessionLeakVerdict =
            $"CARD-0102: this E2E fixture leaked {alive.Count} of {hosts.Count} pty-host(s) in its "
            + $"isolated session-runner run directory. Still alive after {HostShutdownBudget.TotalSeconds:0}s: "
            + string.Join(", ", alive.Select(h => $"pid {h.HostPid} (session {h.SessionId})"))
            + ". Do not 'fix' this by widening the budget — find what started a session this "
            + "teardown could not stop.";
        _diagnostics?.Note("[session-cleanup] " + SessionLeakVerdict);
    }

    private static bool IsPtyHostAlive(int pid)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return !process.HasExited
                && string.Equals(process.ProcessName, PtyHostProcessName, StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            return false; // no such process — the good outcome
        }
        catch (InvalidOperationException)
        {
            return false; // exited between lookup and inspection
        }
    }

    /// <summary>
    /// Custom WebApplicationFactory that starts the real app on Kestrel
    /// instead of TestServer. WAF applies all ConfigureWebHost overrides
    /// (DB replacement etc.) to the host builder. In CreateHost, we override
    /// TestServer with Kestrel so the app listens on a real TCP port.
    /// A dummy TestServer host is returned to satisfy WAF internals.
    /// </summary>
    internal sealed class KestrelWebApplicationFactory : WebApplicationFactory<Program>
    {
        private readonly string? _webRoot;
        private readonly string _connectionString;
        private readonly bool _useMockExecutor;
        private readonly string _workspacePath;
        private readonly string? _diagnosticsDirectory;
        private readonly string _sessionRunnerBaseUrl;
        private readonly DistillerCanaryOptions? _canary;
        private readonly LandDeliveryOptions? _land;
        private readonly Action<Dictionary<string, string?>>? _configureOwnedHost;
        private readonly Action<IServiceCollection>? _configureOwnedServices;

        public IHost? KestrelHost { get; private set; }

        public KestrelWebApplicationFactory(
            string? webRoot,
            string connectionString,
            bool useMockExecutor,
            string workspacePath,
            string? diagnosticsDirectory,
            string sessionRunnerBaseUrl,
            DistillerCanaryOptions? canary = null, LandDeliveryOptions? land = null,
            Action<Dictionary<string, string?>>? configureOwnedHost = null,
            Action<IServiceCollection>? configureOwnedServices = null
        )
        {
            _webRoot = webRoot;
            _connectionString = connectionString;
            _useMockExecutor = useMockExecutor;
            _workspacePath = workspacePath;
            _diagnosticsDirectory = diagnosticsDirectory;
            _sessionRunnerBaseUrl = sessionRunnerBaseUrl;
            _canary = canary;
            _land = land;
            _configureOwnedHost = configureOwnedHost;
            _configureOwnedServices = configureOwnedServices;
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            if (_webRoot is not null)
            {
                builder.UseWebRoot(_webRoot);
            }

            // CARD-2818: this fixture does not link the assembly guard. Composition reads the key ring
            // before the in-memory collection below exists. UseSetting is the args CreateBuilder loads;
            // CreateHost also sets the same paths in the environment for that read.
            var keyRing = Path.Combine(_workspacePath, "data-protection-keys");
            var store = Path.Combine(_workspacePath, "store");
            var pushKey = Path.Combine(_workspacePath, "web-push-vapid.json");
            var operatorToken = Path.Combine(_workspacePath, "operator-token");
            var instructions = Path.Combine(
                _workspacePath, "orchestrator", AntiphonDataPaths.OrchestratorInstructionsFileName);
            builder.UseSetting("DataProtection:KeyRingPath", keyRing);
            builder.UseSetting("Store:Root", store);
            builder.UseSetting("TeamHome:Push:KeyPath", pushKey);
            builder.UseSetting(OperatorTokenFile.PathKey, operatorToken);
            builder.UseSetting("Delegation:OrchestratorInstructions:Path", instructions);

            builder.ConfigureAppConfiguration((_, config) =>
            {
                // CARD-2548 (rc runs 10c0fae6 and 691dca88): Program boots in Development, whose host defaults add the server
                // assembly's dotnet user-secrets store (antiphon-server). That store is the operator's machine state; its
                // Review:DefaultViewerLogin made every request act as that login, so the asks Page_story_contracts opened for
                // "admin" were never the viewer's. The service host drops it the same way (AntiphonWebAppFactory).
                RemoveUserSecrets(config);
                var settings = new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = _connectionString,
                    ["Git:WorkspacePath"] = _workspacePath,
                    ["Git:WorktreeBasePath"] = Path.Combine(_workspacePath, "worktrees"),
                    ["DataProtection:KeyRingPath"] = keyRing,
                    ["Store:Root"] = store,
                    ["TeamHome:Push:KeyPath"] = pushKey,
                    ["GitHub:Enabled"] = "false",
                    ["Agents:DefaultDefinition"] = "e2e-raw",
                    ["Agents:Definitions:e2e-raw:Kind"] = "Raw",
                    ["Agents:Definitions:e2e-raw:Exe"] = OperatingSystem.IsWindows()
                        ? Path.Combine(Environment.SystemDirectory, "cmd.exe")
                        : "/bin/sh",
                    ["SessionRunner:BaseUrl"] = _sessionRunnerBaseUrl,
                    // CARD-1795: server/appsettings.json carries Windows paths for these. On Linux the
                    // check interpreter's would be a relative name, provisioned as one directory called
                    // C:\logs\antiphon\check-interpreter inside the test output.
                    ["Delegation:CheckInterpreterWorkingDirectory"] = Path.Combine(_workspacePath, "check-interpreter"),
                    ["ZombieCensus:SessionLogPath"] = Path.Combine(_workspacePath, "session-runner"),
                    ["ZombieCensus:Enabled"] = "false",
                    ["Delegation:DiagnoseEnabled"] = "false",
                    ["Delegation:DiagnoseWorkingDirectory"] = Path.Combine(_workspacePath, "diagnose"),
                    ["Delegation:OutputDistillerEnabled"] = "false",
                    ["Delegation:OutputDistillerWorkingDirectory"] = Path.Combine(_workspacePath, "output-distiller"),
                    // CARD-0676 F-2: this host's own operator token, never the machine's real file.
                    [OperatorTokenFile.PathKey] = operatorToken,
                    // CARD-1797: each boot's fresh check-interpreter directory would otherwise add one
                    // more trust entry to the runner user's real .claude.json.
                    ["Delegation:SpecialistClaudeConfigPath"] = OwnedClaudeConfigPath(_workspacePath),
                    // CARD-2639: WorkspaceDiskAlarm:Runners:desktop is C:\. The fixture's runner reports its own
                    // drive, so the alarm would hold Worktree dispatch and raise alerts on the real C: free space.
                    // The validator takes only a Linux path or a drive root, so the path cannot move into the workspace.
                    ["WorkspaceDiskAlarm:Enabled"] = "false",
                    // CARD-2711: its repository list defaults in code to C:\src\Antiphon on Windows; never maintain the operator's checkout.
                    ["RepositoryGitMaintenance:Enabled"] = "false",
                    // CARD-2816: this fixture does not link the assembly guard, so an empty path writes the operator's file.
                    ["Delegation:OrchestratorInstructions:Path"] = instructions,
                };

                if (_diagnosticsDirectory is not null)
                {
                    // Full detail to this test's own file; only warnings and worse to stdout, so the
                    // assertion that failed is not buried under the run's own log.
                    settings["Serilog:LogPath"] = _diagnosticsDirectory;
                    settings["Serilog:ConsoleMinimumLevel"] = "Warning";
                    // EF logs every command it runs; at Information the file is ~90% SQL and the
                    // one line explaining the failure is impossible to find. Warning keeps command
                    // ERRORS (which are the useful part) and drops the successful chatter.
                    settings["Serilog:MinimumLevel:Override:Microsoft.EntityFrameworkCore.Database.Command"] = "Warning";
                    settings["Serilog:MinimumLevel:Override:Microsoft.AspNetCore.Routing"] = "Warning";
                    settings["Serilog:MinimumLevel:Override:Microsoft.AspNetCore.Http.Result"] = "Warning";
                    // RE-ARMED for tests: appsettings.json turns this down to Warning because it was
                    // 26% of a 40 MB/hour production log (CARD-0043). Here the file is per-test and
                    // tiny, and the session-runner request/response trace is precisely what you read
                    // when a test fails with "did not reach Running status".
                    settings["Serilog:MinimumLevel:Override:System.Net.Http.HttpClient"] = "Information";
                }

                _canary?.Configure(settings);
                _land?.Configure(settings);
                _configureOwnedHost?.Invoke(settings);
                config.AddInMemoryCollection(settings);
            });

            builder.ConfigureServices(services =>
            {
                _land?.ConfigureServices(services);
                _configureOwnedServices?.Invoke(services);
                if (_canary is not null)
                {
                    services.AddSingleton(p => new Antiphon.Server.Application.Services.PtyDeliveryProfile(
                        p.GetRequiredService<IServiceScopeFactory>(),
                        p.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Antiphon.Server.Application.Services.PtyDeliveryProfile>>(),
                        p.GetRequiredService<Microsoft.Extensions.Options.IOptions<Antiphon.Server.Application.Settings.DelegationSettings>>(),
                        p.GetRequiredService<TimeProvider>(), backendOverride: "modern"));
                    services.AddSingleton<Antiphon.Messaging.Client.IAntiphonMessagingProducer, RefusingCanaryMessaging>();
                    services.AddSingleton<Antiphon.Messaging.Client.IAntiphonMessagingConsumer, RefusingCanaryMessaging>();
                }
                services.Configure<HealthCheckServiceOptions>(options =>
                {
                    options.Registrations.Clear();
                });

                var descriptor = services.SingleOrDefault(
                    d => d.ServiceType == typeof(DbContextOptions<AppDbContext>)
                );
                if (descriptor is not null)
                {
                    services.Remove(descriptor);
                }

                services.AddDbContext<AppDbContext>(options =>
                    options.UseNpgsql(_connectionString, npgsql =>
                    {
                        npgsql.MigrationsAssembly(AppDbContext.MigrationsAssembly);
                        npgsql.SetPostgresVersion(16, 0);
                    })
                );

                if (_useMockExecutor)
                {
                    // Remove the real IStageExecutor and replace with MockExecutor
                    var executorDescriptor = services.SingleOrDefault(
                        d => d.ServiceType == typeof(IStageExecutor)
                    );
                    if (executorDescriptor is not null)
                        services.Remove(executorDescriptor);

                    services.AddScoped<IStageExecutor, MockExecutor>();
                }
            });
        }

        /// <summary>Drops every <c>dotnet user-secrets</c> source, so no machine's store configures an E2E host.</summary>
        private static void RemoveUserSecrets(IConfigurationBuilder config)
        {
            for (var i = config.Sources.Count - 1; i >= 0; i--)
            {
                if (config.Sources[i] is Microsoft.Extensions.Configuration.Json.JsonConfigurationSource { Path: UserSecretsFileName })
                    config.Sources.RemoveAt(i);
            }
        }

        protected override IHost CreateHost(IHostBuilder builder)
        {
            // WAF has already added UseTestServer() to the builder.
            // Override it with Kestrel so the app listens on a real TCP port.
            // ConfigureWebHost callbacks run in order; ours runs AFTER WAF's,
            // so UseKestrel() replaces TestServer.
            builder.ConfigureWebHost(wb =>
            {
                wb.UseKestrel();
                // ListenLocalhost(0) refuses dynamic ports; bind 127.0.0.1:0 explicitly.
                wb.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
            });

            using (TestTrace.ChunkSpan("KestrelWebApplicationFactory build"))
                KestrelHost = WithOwnedUserData(_workspacePath, () => builder.Build());
            using (TestTrace.ChunkSpan("KestrelWebApplicationFactory start"))
                KestrelHost.Start();

            // WAF calls GetTestServer() on the returned host.
            // Return a dummy host with TestServer to satisfy that.
            var dummyBuilder = new HostBuilder();
            dummyBuilder.ConfigureWebHost(wb =>
            {
                wb.UseTestServer();
                wb.Configure(app => { });
            });
            var dummyHost = dummyBuilder.Build();
            dummyHost.Start();

            return dummyHost;
        }

        private static readonly object UserDataGate = new();

        /// <summary>
        /// CARD-2818: hold the five paths in the process environment until <c>Build</c> returns.
        /// That return is the host-built signal, still inside startup, after composition has read them.
        /// </summary>
        private static T WithOwnedUserData<T>(string workspace, Func<T> body)
        {
            lock (UserDataGate)
            {
                string[] names =
                [
                    "DataProtection__KeyRingPath",
                    "Store__Root",
                    "TeamHome__Push__KeyPath",
                    "Operator__TokenPath",
                    "Delegation__OrchestratorInstructions__Path",
                ];
                string[] values =
                [
                    Path.Combine(workspace, "data-protection-keys"),
                    Path.Combine(workspace, "store"),
                    Path.Combine(workspace, "web-push-vapid.json"),
                    Path.Combine(workspace, "operator-token"),
                    Path.Combine(workspace, "orchestrator", AntiphonDataPaths.OrchestratorInstructionsFileName),
                ];
                var previous = new string?[names.Length];
                for (var i = 0; i < names.Length; i++)
                    previous[i] = Environment.GetEnvironmentVariable(names[i]);
                try
                {
                    for (var i = 0; i < names.Length; i++)
                        Environment.SetEnvironmentVariable(names[i], values[i]);
                    return body();
                }
                finally
                {
                    for (var i = 0; i < names.Length; i++)
                        Environment.SetEnvironmentVariable(names[i], previous[i]);
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            // Don't dispose KestrelHost here — the outer fixture handles it
            base.Dispose(disposing);
        }
    }
}
