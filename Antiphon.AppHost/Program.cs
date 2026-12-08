using Antiphon.Observability;
using Antiphon.AppHost;
using Microsoft.Extensions.Hosting;
using Antiphon.AppHost.Supervisor;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using var timingLogs = LoggerFactory.Create(logging => logging.AddConsole());
using var liveTiming = new LiveTiming(timingLogs.CreateLogger<LiveTiming>());
using var configurationTiming = liveTiming.BeginStartup(StartupOperation.ConfigLoad);
var builder = DistributedApplication.CreateBuilder(args);
builder.Services.AddSingleton(liveTiming);

// Repo root: AppHost is at <repo>/Antiphon.AppHost/, binary at bin/Debug/net9.0/
var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));

// ── Supervisor infrastructure ─────────────────────────────────────────────────
builder.AddDaemonSupervisor();

// ── PostgreSQL (always-on, EXTERNAL container — not managed by Aspire) ─────────
// Postgres runs as a standalone docker-compose container (docker-compose.dev.yml,
// restart: unless-stopped) so it auto-starts on login and stays up whether or not
// the AppHost is running. We only reference its connection string here; the value
// comes from appsettings.json (Host=localhost;Port=17280;...). This sidesteps the
// Aspire-managed-postgres flakiness (stale DefaultConnection containers, HNS hangs).
var postgres = builder.AddConnectionString("DefaultConnection");

// ── Session runner (daemon — survives AppHost exit, keeps live PTY sessions alive)
// Launch the BUILT exe directly (not 'dotnet run'): 'dotnet run' wraps the app in a
// kill-on-close Job Object that captures the runner's detached pty-hosts and kills them on
// restart, defeating session survival. BuildProjectDir makes the supervisor rebuild before
// each launch so soft restarts still pick up new code. See the 2026-07-19 pty-host-split spec.
var sessionRunnerDir = Path.Combine(repoRoot, "src", "Antiphon.SessionRunner");
builder.AddDaemonProcess("session-runner", new DaemonProcessConfig(
    Executable:       Path.Combine(sessionRunnerDir, "bin", "Debug", "net9.0", "Antiphon.SessionRunner.exe"),
    Args:             ["--urls", "http://localhost:17204"],
    WorkingDirectory: sessionRunnerDir,
    Port:             17204,
    HealthPath:       "/health",
    BuildProjectDir:  sessionRunnerDir));

// ── FAKE messaging gateway (dev/test only — records would-be deliveries, injects inbound) ──
// Real Slack/Telegram gateways are provisioned separately per machine, never owned by AppHost.
// A local sidecar can make this broker live; synthetic tests need a broker with no real gateway.
// Built-exe pattern for the same reason as the session-runner (no `dotnet run` kill-on-close job).
var fakeGatewayDir = Path.Combine(repoRoot, "src", "Antiphon.Messaging.FakeGateway");
builder.AddDaemonProcess("fake-gateway", new DaemonProcessConfig(
    Executable:       Path.Combine(fakeGatewayDir, "bin", "Debug", "net9.0", "Antiphon.Messaging.FakeGateway.exe"),
    Args:             ["--urls", "http://localhost:17208"],
    WorkingDirectory: fakeGatewayDir,
    Port:             17208,
    HealthPath:       "/health",
    BuildProjectDir:  fakeGatewayDir));

// ── Messaging broker (CARD-0185) ──────────────────────────────────────────────────────────
// Default: whatever server/appsettings.json says — localhost:19092, the docker-compose.dev.yml
// Redpanda that the fake gateway (:17208) also uses. Live gateways are provisioned per machine.
// An intentional broker override belongs in AppHost user-secrets (aspire-antiphon-apphost)
// or the gitignored Antiphon.AppHost/appsettings.Development.json, never a source hostname.
// The nonblank trimmed override is forwarded only as the server's
// AntiphonMessaging__BootstrapServers; fake-gateway configuration is unchanged.
// They are separated only when their effective brokers differ. Local does not imply fake-only;
// removing an override does not establish test isolation. See docs/slack-bot-ops.md.
var liveBroker = builder.Configuration["AntiphonMessaging:BootstrapServers"];

// ── .NET API server ───────────────────────────────────────────────────────────
var server = builder
    .AddProject<Projects.Antiphon_Server>("server", options => options.ExcludeLaunchProfile = true)
    .WithReference(postgres)
    .WithEnvironment("SessionRunner__BaseUrl", "http://localhost:17204")
    // Pin Development: with ASPNETCORE_ENVIRONMENT unset, ASP.NET Core defaults to Production and
    // would load appsettings.Production.json.
    .WithEnvironment("ASPNETCORE_ENVIRONMENT", "Development")
    .WithEnvironment("ChannelBridge__Enabled", "true")
    // Explicit modern policy (also the Windows default since CARD-1022 release A). The runner
    // composes SessionRunner:PtyBackend with its environment and passes that request to each host;
    // this is the server's half — its in-proc pty adapters and, through PtyDeliveryProfile,
    // the delivery ceilings every typed body is sized against. The two are resolved independently
    // and PtyDeliveryProfile verifies they agree before it uses the raised ceilings, so a machine
    // where the redistributable is missing falls back to the inbox conhost with the old ceilings
    // rather than typing 43 KB into a pty that clips at 1 KB.
    .WithEnvironment("ANTIPHON_PTY_BACKEND", "modern")
    .WithHttpEndpoint(port: 17202, env: "ASPNETCORE_HTTP_PORTS");

if (!string.IsNullOrWhiteSpace(liveBroker))
    server.WithEnvironment("AntiphonMessaging__BootstrapServers", liveBroker.Trim());

// ── React / Vite client ───────────────────────────────────────────────────────
// "serve" runs client/scripts/serve.mjs (CARD-0216), a self-supervising shim that reads
// logs/client.mode (default "built") and runs either a built bundle behind `vite preview` or a
// plain `vite` dev server on this same port, swapping between them without an AppHost restart
// when `scripts/antiphon client-mode` changes the mode file. See AGENTS.md, "Running Locally".
// Windows npm lifecycle scripts run through cmd.exe, which discards an inherited PATH
// over 8191 characters. The serve shim already launches Vite through process.execPath.
var client = OperatingSystem.IsWindows()
    ? builder.AddExecutable("client", ClientNodeExecutable.Resolve(Environment.GetEnvironmentVariable("PATH")), "../client", "scripts/serve.mjs")
    : builder.AddNpmApp("client", "../client", "serve");
client
    .WithReference(server)
    .WaitFor(server)
    .WithEnvironment("BROWSER", "none")
    .WithHttpEndpoint(port: 17203, env: "VITE_PORT");

// ── Storybook (component workshop — same client project, "storybook" npm script on :17209) ──
// Started so its Caddy vhost (storybook.antiphon.<machine>.codeperf.net) has something to proxy.
// isProxied:false because the script pins -p 17209; Aspire just tracks that direct endpoint.
builder.AddNpmApp("storybook", "../client", "storybook")
    .WithEnvironment("BROWSER", "none")
    .WithHttpEndpoint(port: 17209, isProxied: false);

configurationTiming.Complete();
configurationTiming.Dispose();
DistributedApplication app;
using (var buildTiming = liveTiming.BeginStartup(StartupOperation.HostBuild))
{
    app = builder.Build();
    buildTiming.Complete();
}
liveTiming.AttachLogger(app.Services.GetRequiredService<ILogger<LiveTiming>>());
var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Antiphon.AppHost");

// Report which mode client/scripts/serve.mjs will find on its first poll. This is a startup log
// line only - the shim re-reads the file itself every ~1s and is the actual source of truth, so
// this can go stale the instant someone runs `scripts/antiphon client-mode` without restarting.
var clientModeFile = Path.Combine(repoRoot, "logs", "client.mode");
var clientMode = File.Exists(clientModeFile) ? File.ReadAllText(clientModeFile).Trim() : "";
logger.LogInformation(
    "Client (port 17203) starting in {Mode} mode ({Source})",
    string.IsNullOrWhiteSpace(clientMode) ? "built" : clientMode,
    string.IsNullOrWhiteSpace(clientMode) ? "default - no logs/client.mode yet" : "logs/client.mode");
if (OperatingSystem.IsWindows())
    logger.LogInformation("Client starts with native Node (inherited PATH length {PathLength})",
        Environment.GetEnvironmentVariable("PATH")?.Length ?? 0);

if (!string.IsNullOrWhiteSpace(liveBroker))
{
    logger.LogInformation(
        "Messaging broker for server: {Broker} ({Source}); fake-gateway configuration is unchanged",
        liveBroker.Trim(),
        "AppHost configuration (per-machine opt-in)");
}
else
{
    logger.LogInformation(
        "Messaging broker for server: {Broker} ({Source})",
        "localhost:19092",
        "default (server/appsettings.json)");
}

using var hostTiming = liveTiming.ObserveHostStartup(app.Services.GetRequiredService<IHostApplicationLifetime>());
app.Run();
