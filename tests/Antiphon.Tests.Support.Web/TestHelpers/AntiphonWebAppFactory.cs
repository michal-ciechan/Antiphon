extern alias server;
using ServerProgram = server::Program;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// Shared <see cref="WebApplicationFactory{TEntryPoint}"/> for HTTP-level integration tests.
/// Boots the real application over the in-memory TestServer, backed by the shared PostgreSQL
/// testcontainer from <see cref="TestDbFixture"/> (one container per assembly).
///
/// Inject via <c>[ClassDataSource&lt;AntiphonWebAppFactory&gt;(Shared = SharedType.PerTestSession)]</c>
/// so a single host is built once and reused across every test in the session — booting a
/// factory per test is expensive. Because the host is shared, singletons (notably the
/// <c>DirectoryBrowseService</c> cache) live across tests; call <see cref="ResetAsync"/> from
/// <c>[Before(Test)]</c> to clear all <see cref="IResettableCache"/> instances so no state
/// leaks from one test into the next.
///
/// Subclass and override <see cref="ApplyTestOverrides"/> to swap real dependencies for fakes
/// (see <see cref="MockedFileSystemWebAppFactory"/>). The database is always the real
/// testcontainer because the app runs EF migrations on startup, which the in-memory provider
/// cannot apply.
/// </summary>
public class AntiphonWebAppFactory : WebApplicationFactory<ServerProgram>
{
    /// <summary>The file name the <c>dotnet user-secrets</c> configuration source reads.</summary>
    public const string UserSecretsFileName = "secrets.json";

    /// <summary>
    /// This host's own cloned database. It must NOT be the shared antiphon_test store, because
    /// booting the real app is not a read-only act: Program.cs runs AgentTuiProfileImporter.ImportAsync
    /// at startup, which materialises a profile per configured agent definition and marks one the
    /// INSTALLATION DEFAULT. AgentService.CreateAsync then hands that default to every agent any
    /// other suite creates — its lookup is an unscoped SingleOrDefaultAsync(p => p.IsDefault) —
    /// and a harness that wires no AgentTuiLaunchResolver (AgentSupervisionTests, among others)
    /// then dies on ConflictException "The selected runner profile cannot be resolved by this
    /// installation." Whether that happened depended purely on whether this host had booted yet,
    /// so it moved with scheduling order rather than with any test's own behaviour.
    ///
    /// Lazy and blocking because ConfigureWebHost is synchronous and runs inside
    /// WebApplicationFactory.EnsureServer(); one cloned database per factory instance. CARD-0110 S2
    /// clones the assembly template (~100–300 ms); Program.cs MigrateAsync is then a version check.
    /// Subclasses that already own a store override <see cref="ConnectionString"/> and this is
    /// never created.
    /// </summary>
    private readonly Lazy<IsolatedTestSchema> _schema = new(() =>
        TestDbFixture.CreateIsolatedSchemaAsync().GetAwaiter().GetResult());

    /// <summary>The database this host runs against. Override to supply your own store.</summary>
    protected virtual string ConnectionString => _schema.Value.ConnectionString;

    private readonly string _workspacePath =
        Path.Combine(Path.GetTempPath(), "antiphon-waf", Guid.NewGuid().ToString("N"));

    /// <summary>
    /// CARD-0658: this host's own operator token file, under its scratch directory. Without it
    /// every Program boot here read or created the machine's real token. Tests that need the
    /// credential read it from this path; the value is never printed.
    /// </summary>
    public string OperatorTokenPath => Path.Combine(_workspacePath, "operator-token");

    /// <summary>
    /// CARD-0204: the session-runner this host talks to. It refuses every launch and records the
    /// attempt, so a test can assert that booting the host started nothing anywhere. Replaces the
    /// HTTP client that used to reach the always-on production runner on 17204 — through which
    /// every boot of this factory launched a <c>cmd.exe</c> check interpreter that nothing ever
    /// stopped (187 of them on 2026-08-25). See <see cref="ProductionRunnerGuard"/>.
    /// </summary>
    public RefusingSessionRunnerClient SessionRunner { get; } = new();

    /// <summary>
    /// CARD-0298: factory hosts must not WMI-scan the machine. The Hangfire worker is already
    /// disabled; this replacement makes a census invocation a loud exception if a test re-arms it.
    /// </summary>
    public RefusingZombieProcessCensus ZombieCensus { get; } = new();

    private readonly string _timingId = "host-" + Guid.NewGuid().ToString("N");
    private int _startupDepth;
    private int _shutdownRecorded;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        Directory.CreateDirectory(_workspacePath);
        var paths = ProductionRunnerGuard.For(_workspacePath);
        // CARD-2818: composition reads the key ring before this callback's in-memory collection exists.
        // UseSetting becomes the command-line args CreateBuilder loads. CreateHost also sets the
        // same paths in the process environment for that read, then puts the assembly belt back.
        ProductionRunnerGuard.Bind(paths, (key, value) => builder.UseSetting(key, value));

        builder.ConfigureAppConfiguration((_, config) =>
        {
            // rc run acca11ba: the factory boots Program in Development, whose host defaults add the
            // server assembly's dotnet user-secrets store (antiphon-server). That store is the
            // operator's machine state - scripts/review-github-setup.ps1 writes the GitHub App and
            // Review:Agents:Runner=local there - so a desktop run read it and server2 did not.
            RemoveUserSecrets(config);
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = ConnectionString,
                ["Git:WorkspacePath"] = _workspacePath,
                ["Git:WorktreeBasePath"] = Path.Combine(_workspacePath, "worktrees"),
                ["DataProtection:KeyRingPath"] = paths.KeyRing,
                // GitHub #323: the on-disk store keeps what it caches across restarts; a host's own, so no run reads another's.
                ["Store:Root"] = paths.Store,
                // CARD-2818: an empty path is %LOCALAPPDATA%/Antiphon/web-push-vapid.json, and a new key ring overwrites it.
                ["TeamHome:Push:KeyPath"] = paths.PushKey,
                // This host shares the assembly's schema with every service-level test. The
                // startup import's BackfillAgentsAsync stamps TuiProfileId onto EVERY agent row
                // with none, including rows a test that builds its own harness (no launch
                // resolver) is about to launch - which then fails with
                // "The selected runner profile cannot be resolved by this installation."
                // A factory on its own schema (AgentTuiApiWebAppFactory) turns it back on.
                ["AgentTui:ImportProfilesOnStartup"] = "false",
                ["GitHub:Enabled"] = "false",
                ["Agents:DefaultDefinition"] = "test-raw",
                ["Agents:Definitions:test-raw:Kind"] = "Raw",
                ["Agents:Definitions:test-raw:Exe"] = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                // CARD-0204: this host must not be able to reach the production session-runner,
                // and must not want to. The ProductionRunnerGuard env vars already say both for
                // every Program boot in the assembly; these are the same facts stated where the
                // factory's own definition lives, so removing the guard cannot silently re-arm
                // the leak. The event pump is off because the runner it would stream from does
                // not exist; the check interpreter is off because starting it is the launch that
                // leaked; its directory is under this host's own scratch so a test that turns it
                // back on still cannot land in C:\logs\antiphon\check-interpreter.
                ["SessionRunner:BaseUrl"] = ProductionRunnerGuard.DeadRunnerBaseUrl,
                ["SessionRunner:Enabled"] = "false",
                ["Delegation:CheckInterpreterEnabled"] = "false",
                ["Delegation:CheckInterpreterWorkingDirectory"] = Path.Combine(_workspacePath, "check-interpreter"),
                ["Delegation:DiagnoseEnabled"] = "false",
                ["Delegation:DiagnoseWorkingDirectory"] = Path.Combine(_workspacePath, "diagnose"),
                ["Delegation:OutputDistillerEnabled"] = "false",
                ["Delegation:OutputDistillerWorkingDirectory"] = Path.Combine(_workspacePath, "output-distiller"),
                ["Hangfire:ServerEnabled"] = "false",
                // CARD-2711: its repository list defaults in code to C:\src\Antiphon on Windows; never maintain the operator's checkout.
                ["RepositoryGitMaintenance:Enabled"] = "false",
                // CARD-2816: this host's own file. The assembly guard's temp path is one file per process.
                ["Delegation:OrchestratorInstructions:Path"] = paths.Instructions,
                // GitHub #183: hosts share one database, so no host sweeps asks (opening asks for other tests' gates, handing their
                // prompts to its own agents) unless its factory turns asks on.
                ["Asks:Enabled"] = "false",
                // GitHub #362: scripted PRs have no CODEOWNERS, so the unresolved-team finding (on by default) would add a finding to
                // every review; a test that wants the ownership findings turns them on for its repository.
                ["Review:Policy:Ownership:UnresolvedTeam:Severity"] = "off",
                ["Review:Policy:Ownership:UnresolvedAuthor:Severity"] = "off",
                [OperatorTokenFile.PathKey] = paths.OperatorToken,
            });
        });

        builder.ConfigureServices(services =>
        {
            // Health checks may probe external resources; not needed for API tests.
            services.Configure<HealthCheckServiceOptions>(o => o.Registrations.Clear());

            // CARD-0204: structural, not just configured — no code path in this host can start a
            // process on any runner, whatever the configuration says.
            services.RemoveAll<ISessionRunnerClient>();
            services.AddSingleton<ISessionRunnerClient>(SessionRunner);

            services.RemoveAll<IZombieProcessCensus>();
            services.AddSingleton<IZombieProcessCensus>(ZombieCensus);

            // GitHub #225: no test host reads channels.inbound from a broker (a test drives AskInboundHostedService over a fake).
            for (var i = services.Count - 1; i >= 0; i--)
                if (services[i].ServiceType == typeof(IHostedService)
                    && Antiphon.Server.Composition.ReviewOnlyComposition.ImplementationTypeOf(services[i]) == typeof(Antiphon.Server.Application.Services.AskInboundHostedService))
                    services.RemoveAt(i);

            // Point EF at the shared testcontainer regardless of how the app wired it.
            var descriptor = services.SingleOrDefault(
                d => d.ServiceType == typeof(DbContextOptions<AppDbContext>));
            if (descriptor is not null)
                services.Remove(descriptor);

            services.AddDbContext<AppDbContext>(options =>
                options.UseNpgsql(ConnectionString, npgsql =>
                {
                    npgsql.MigrationsAssembly(AppDbContext.MigrationsAssembly);
                    npgsql.SetPostgresVersion(16, 0);
                }));

            ApplyTestOverrides(services);
        });
    }

    /// <summary>Drops every <c>dotnet user-secrets</c> source, so no machine's store configures a test host.</summary>
    private static void RemoveUserSecrets(IConfigurationBuilder config)
    {
        for (var i = config.Sources.Count - 1; i >= 0; i--)
        {
            if (config.Sources[i] is JsonConfigurationSource { Path: UserSecretsFileName })
                config.Sources.RemoveAt(i);
        }
    }

    /// <summary>Override to replace real dependencies with fakes. Runs after the base service config.</summary>
    protected virtual void ApplyTestOverrides(IServiceCollection services) { }

    /// <summary>
    /// Clears every in-memory cache (<see cref="IResettableCache"/>) so the shared host does not
    /// leak state between tests. Override to also reset subclass fakes (call <c>base.ResetAsync()</c>).
    /// Call from <c>[Before(Test)]</c>.
    /// </summary>
    public virtual Task ResetAsync()
    {
        using var scope = Services.CreateScope();
        foreach (var cache in scope.ServiceProvider.GetServices<IResettableCache>())
            cache.Clear();
        return Task.CompletedTask;
    }

    // Services, Server and client creation all lazily start the host. Racing the first access can leave multiple
    // hosts using one clone, only the last of which the factory stops before dropping it. The same lock protects
    // the base class's plain list of clients. Requests run outside the lock.
    private readonly Lock _factoryLock = new();

    public override IServiceProvider Services
    {
        get { lock (_factoryLock) return base.Services; }
    }

    public new TestServer Server
    {
        get { lock (_factoryLock) return base.Server; }
    }

    public new HttpClient CreateClient()
    {
        lock (_factoryLock) return base.CreateClient();
    }

    public new HttpClient CreateClient(WebApplicationFactoryClientOptions options)
    {
        lock (_factoryLock) return base.CreateClient(options);
    }

    public new HttpClient CreateDefaultClient(params DelegatingHandler[] handlers)
    {
        lock (_factoryLock) return base.CreateDefaultClient(handlers);
    }

    public new HttpClient CreateDefaultClient(Uri baseAddress, params DelegatingHandler[] handlers)
    {
        lock (_factoryLock) return base.CreateDefaultClient(baseAddress, handlers);
    }

    protected override IHost CreateHost(IHostBuilder builder) =>
        MeasureStartup(() => ProductionRunnerGuard.WithHostDataPaths(
            ProductionRunnerGuard.For(_workspacePath), () => base.CreateHost(builder)));

    protected override TestServer CreateServer(IWebHostBuilder builder) =>
        MeasureStartup(() => base.CreateServer(builder));

    private T MeasureStartup<T>(Func<T> start)
    {
        var outer = Interlocked.Increment(ref _startupDepth) == 1;
        IDisposable? scope = outer
            ? TestTiming.BeginFixturePhase(_timingId, TestPhaseKind.HostStartup, "start")
            : null;
        try
        {
            return start();
        }
        finally
        {
            scope?.Dispose();
            Interlocked.Decrement(ref _startupDepth);
        }
    }

    public override async ValueTask DisposeAsync()
    {
        var scope = BeginShutdown();
        try
        {
            await base.DisposeAsync();
            if (_schema.IsValueCreated)
                await _schema.Value.DisposeAsync();
        }
        finally
        {
            scope?.Dispose();
        }
    }

    protected override void Dispose(bool disposing)
    {
        var scope = disposing ? BeginShutdown() : null;
        try
        {
            base.Dispose(disposing);
        }
        finally
        {
            scope?.Dispose();
        }
        if (disposing && Directory.Exists(_workspacePath))
        {
            using var span = TestTrace.ChunkSpan("AntiphonWebAppFactory delete workspace");
            try { Directory.Delete(_workspacePath, recursive: true); }
            catch (IOException) { /* best effort */ }
            catch (UnauthorizedAccessException) { /* best effort */ }
        }
    }

    private IDisposable? BeginShutdown() =>
        Interlocked.Exchange(ref _shutdownRecorded, 1) == 0
            ? TestTiming.BeginFixturePhase(_timingId, TestPhaseKind.HostShutdown, "stop")
            : null;
}
