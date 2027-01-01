using Antiphon.Observability;
using Antiphon.Agents.Pty;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Agent2Agent;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Options;
using Serilog;

// An owned child must not bind or start sessions until its parent has recorded this
// process generation. EOF before admission means the parent died during launch.
string? ownedLaunch = null;
if (args is ["--owned-stdin", ..])
{
    args = args[1..];
    if (!Guid.TryParseExact(Console.ReadLine(), "N", out var launch)) return;
    ownedLaunch = launch.ToString("N");
}

var managedEntryUtc = DateTime.UtcNow;
using var timingLogs = LoggerFactory.Create(logging => logging.AddConsole());
using var liveTiming = new LiveTiming(timingLogs.CreateLogger<LiveTiming>());
using var configurationTiming = liveTiming.BeginStartup(StartupOperation.ConfigLoad);
var builder = WebApplication.CreateBuilder(args);
// GitHub #264: the server's setting overrides for this runner, kept beside the store id; the last configuration source.
builder.Services.AddSingleton(RunnerSettingOverridesSource.AddTo(builder.Configuration));
builder.Services.AddSingleton(liveTiming);
builder.Services.AddTransient<LiveTimingHttpHandler>();
builder.Services.ConfigureHttpClientDefaults(http => http.AddHttpMessageHandler<LiveTimingHttpHandler>());

// Structured logging with a bounded rolling file: one file per day, capped size, and retention by
// TIME with the file count kept only as a disk backstop (CARD-0043 — counting files is not counting
// days). Console stays so the supervisor still captures stdout.
//
// Measured 2026-08-13: this sink writes 5-140 KB/day (7 days on disk = 353 KB total), so the 14-file
// x 50 MB backstop is 700 MB of headroom it will never touch — the count cap only starts evicting
// inside the retained window above 5.8 MB/hour, ~1400x the measured rate. The time limit is 14 days
// rather than the 5-day floor CARD-0043 sets for the server log precisely BECAUSE it is this cheap:
// cutting it to 5 would delete nine days of history to save 200 KB.
builder.Host.UseSerilog((ctx, lc) =>
{
    var logPath = ctx.Configuration["Serilog:LogPath"]
        ?? Path.Combine(Path.GetTempPath(), "antiphon-logs");
    lc
        .ReadFrom.Configuration(ctx.Configuration)
        .Enrich.FromLogContext()
        .WriteTo.Console()
        .WriteTo.File(
            Path.Combine(logPath, "session-runner-.log"),
            rollingInterval: RollingInterval.Day,
            fileSizeLimitBytes: 50 * 1024 * 1024,
            rollOnFileSizeLimit: true,
            retainedFileCountLimit: 14,
            retainedFileTimeLimit: TimeSpan.FromDays(14));
});

// The shared server2 broker is a bare HTTP budget service. Keep this branch ahead of every
// session, phone-home and pty registration and ahead of the adoption sweep below.
if (builder.Configuration.GetValue<bool>("SessionRunner:BuildSlotsOnly"))
{
    builder.Services.AddHealthChecks();
    builder.Services.AddBuildSlotBroker(builder.Configuration);
    configurationTiming.Complete();
    configurationTiming.Dispose();
    var brokerApp = builder.Build();
    liveTiming.AttachLogger(brokerApp.Services.GetRequiredService<ILogger<LiveTiming>>());
    using var brokerTiming = liveTiming.ObserveHostStartup(brokerApp.Lifetime);
    brokerApp.MapHealthChecks("/health");
    brokerApp.MapBuildSlotRoutes();
    brokerApp.Run();
    return;
}

builder.Services.Configure<SessionRunnerSettings>(builder.Configuration.GetSection("SessionRunner"));
builder.AddDirectWorkspaceSlots();
builder.Services.Configure<PhoneHomeSettings>(builder.Configuration.GetSection("PhoneHome"));
builder.Services.PostConfigure<PhoneHomeSettings>(settings =>
{
    settings.Validate();
    // CARD-0679 R5 repair 2: the launch-generation fence lives on the state volume, so it survives a restart.
    if (settings.Enabled)
        settings.LaunchGenerationsPath = settings.ResolvedLaunchGenerationsPath();
});
builder.Services.AddHttpClient(nameof(PhoneHomeConnectionService));
builder.Services.AddSingleton<PhoneHomeProcessIdentity>();
// Codex CLI-version settings, probe and refresh service, and the quota probe (slice 14: CodexRunnerComposition).
builder.Services.AddCodexRunner<PhoneHomeSettings>(builder.Configuration);
builder.Services.AddSingleton(sp => new RunnerCapacityState(sp.GetRequiredService<IOptions<PhoneHomeSettings>>().Value));
builder.Services.AddSingleton<RunnerRepositoryActivity>();
builder.Services.AddSingleton<IPhoneHomeAdoptionGate, PhoneHomeAdoptionGate>();
builder.Services.AddSingleton(sp => new RunnerEvidenceOwnerProbe(
    sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(PhoneHomeConnectionService)),
    sp.GetRequiredService<IOptions<PhoneHomeSettings>>().Value));
builder.Services.AddSingleton<IPhoneHomeRuntimeSurface>(sp =>
{
    var runtime = sp.GetRequiredService<SessionRunnerRuntime>();
    // CARD-1677 S1: the retention engine exists only on a Linux phone-home runner, over this runner's own
    // worktree root (PhoneHome:AllowedCwd/worktrees). It acts only on a server request; the server job ships
    // in dry-run mode for server2, and every
    // request is rechecked here.
    var phoneHome = sp.GetRequiredService<IOptions<PhoneHomeSettings>>().Value;
    RunnerWorkspaceRetention? retention = null;
    RunnerTempSweep? tempSweep = null;
    if (phoneHome.Enabled && OperatingSystem.IsLinux())
    {
        var workspace = new RunnerWorkspaceService(phoneHome.RepositoryPolicy(), phoneHome.AllowedCwd);
        workspace.WorkspaceUseGate = runtime.WorkspaceUseGate;
        workspace.Activity = sp.GetRequiredService<RunnerRepositoryActivity>();
        retention = new RunnerWorkspaceRetention(workspace, new ProcWorkspaceSlotProcessProbe());
        var owners = sp.GetRequiredService<RunnerEvidenceOwnerProbe>();
        tempSweep = RunnerTempSweep.CreateForRunner(retention.RetiringRoot, "/tmp",
            sp.GetRequiredService<IOptions<SessionRunnerSettings>>().Value, runtime, workspace, owners.IsTerminalAsync,
            phoneHome.WorkspaceSlots.EvidenceRetentionDays);
        tempSweep.CheckExecutionAsync = owners.CheckExecutionAsync;
        tempSweep.Dispositions = new RunnerTempSweepDispositionJournal(
            Path.Combine(Path.GetDirectoryName(phoneHome.StoreIdPath)!, "temp-sweep-dispositions"), owners.ReconcileAsync);
    }
    return new PhoneHomeRuntimeAdapter(runtime, RunnerBuildIdentity.Resolve(), retention, tempSweep);
});
builder.Services.AddSingleton<PhoneHomeCommandDispatcher>(sp =>
{
    var hostStatsOptions = sp.GetRequiredService<IOptions<HostStatsSettings>>().Value;
    return new PhoneHomeCommandDispatcher(
        sp.GetRequiredService<IPhoneHomeRuntimeSurface>(),
        sp.GetRequiredService<IOptions<PhoneHomeSettings>>().Value,
        sp.GetRequiredService<IProviderAuthProbe>(),
        sp.GetRequiredService<ILogger<PhoneHomeCommandDispatcher>>(),
        hostStatsOptions.Enabled ? sp.GetRequiredService<IHostStatsSource>() : null,
        sp.GetRequiredService<IHostApplicationLifetime>(),
        sp.GetRequiredService<TimeProvider>(),
        sp.GetRequiredService<PhoneHomeProcessIdentity>(),
        sp.GetRequiredService<RunnerCapacityState>(),
        hostStatsOptions.Enabled && hostStatsOptions.HistoryEnabled ? sp.GetRequiredService<IHostLoadHistorySource>() : null,
        sp.GetRequiredService<RunnerRepositoryActivity>(),
        ICodexRunnerBackend.QuotaProbe(sp),
        sp.GetRequiredService<RunnerRepoCommands>(),
        sp.GetRequiredService<RunnerSettingOverridesSource>())
    {
        ReleaseAuthority = sp.GetRequiredService<RunnerEvidenceOwnerProbe>(),
    };
});
// GitHub #257: Command schedules' repo commands, off until SessionRunner:ScheduledCommands:Enabled. The tags a command's needs are
// matched against are this runner's own capability features and session backends (plus herdr while it is on, GitHub #256), read when
// a run starts. A direct-mode runner is the server's desktop runner, listed there as "local", so its runs say so (GitHub #256).
builder.Services.AddSingleton(sp => new RunnerRepoCommands(
    sp.GetRequiredService<IOptions<SessionRunnerSettings>>().Value.ScheduledCommands,
    sp.GetRequiredService<IOptions<PhoneHomeSettings>>().Value is { Enabled: true } phoneHomeRunner
        ? phoneHomeRunner.RunnerId : PhoneHomeProtocol.LocalRunnerId,
    () => RunnerRepoCommands.CommandTags(sp.GetRequiredService<PhoneHomeCommandDispatcher>().Capabilities(),
        IHerdrRunnerBackend.AdvertisedEnabled(sp)),
    sp.GetRequiredService<ILogger<RunnerRepoCommands>>(),
    sp.GetRequiredService<TimeProvider>(),
    stopping: sp.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping));
// CARD-0628 D-7 / CARD-0647 / CARD-0660: the Claude, Grok and Codex probes behind one router.
builder.Services.AddProviderAuthProbes();
builder.Services.AddHostedService<PushCredentialPolicyService>();
builder.Services.AddHostedService<PhoneHomeConnectionService>();
builder.Services.PostConfigure<SessionRunnerSettings>(settings =>
{
    builder.Configuration.GetSection("GrokRules").Bind(settings.GrokRules);
    settings.GrokRules.Validate();
});
// Herdr settings (SessionRunner:Herdr, validated on start), client and pane-disposal service (slice 7:
// HerdrRunnerComposition; Enabled defaults false).
builder.Services.AddHerdrRunner<SessionRunnerRuntime>(builder.Configuration);
builder.Services.AddSingleton(sp => new RunnerStartupDiagnostics(
    sp.GetRequiredService<ILogger<RunnerStartupDiagnostics>>(),
    Environment.GetEnvironmentVariable("ANTIPHON_STARTUP_ATTEMPT"),
    int.TryParse(Environment.GetEnvironmentVariable("ANTIPHON_STARTUP_SUPERVISOR_PID"), out var supervisorPid) ? supervisorPid : null,
    Environment.GetEnvironmentVariable("ANTIPHON_STARTUP_SUPERVISOR_START")));
builder.Services.AddSingleton<SessionRunnerRuntime>();
// CARD-1153 D-3: the direct-HTTP absence evidence key (optional; missing disables only HTTP certification).
builder.Services.AddSingleton(sp => new AbsenceEvidenceKeyProvider(
    sp.GetRequiredService<IOptions<SessionRunnerSettings>>(), sp.GetRequiredService<ILogger<AbsenceEvidenceKeyProvider>>()));
builder.Services.AddHealthChecks();
// Prune PTY-audit dumps on startup and periodically, keeping them within the configured age + count caps
// (regardless of whether auditing is enabled). A runaway audit dump here once filled a disk with ~894 GB.
// Also prunes pty-host shadow-copy dirs and stale host logs.
builder.Services.AddHostedService<AuditCleanupService>();
// Liveness backstop: a session once sat "Running" on a dead PID for a week because the exit was
// never observed — the sweep catches vanished processes and emits the missed SessionExited.
builder.Services.AddSingleton<IProcessLivenessProbe, SystemProcessLivenessProbe>();
builder.Services.AddHostedService<SessionLivenessSweepService>();
// CPU spin watchdog: an idle-at-the-prompt claude.exe can busy-loop a full core forever (stuck
// render/SSE retry; live incident 2026-08-08). When the transcript says the turn ended but the
// process stays hot for the whole sustained window, the session is killed with reason
// CpuSpinKilled, which the server maps to a clean, resumable stop.
builder.Services.AddSingleton(TimeProvider.System);
// CARD-1817: the runner's own gc. The tick waits five minutes and then an hourly check; it no-ops
// unless phone-home and RepositoryMaintenance are both enabled. The route is the in-process view.
builder.Services.AddSingleton(sp =>
{
    var phoneHome = sp.GetRequiredService<IOptions<PhoneHomeSettings>>().Value;
    return new RunnerRepositoryMaintenance(
        phoneHome.RepositoryPolicy().RepositoriesRoot,
        sp.GetRequiredService<RunnerRepositoryActivity>(),
        sp.GetRequiredService<TimeProvider>(),
        sp.GetRequiredService<ILogger<RunnerRepositoryMaintenance>>(),
        phoneHome.RepositoryMaintenance,
        phoneHome.ResolvedRepositoryMaintenanceStatePath());
});
builder.Services.AddHostedService<RunnerRepositoryMaintenanceService>();
builder.Services.AddSingleton<IProcessCpuProbe, SystemProcessCpuProbe>();
builder.Services.AddHostedService<SessionCpuWatchdogService>();
// CARD-0589 D-3: the host build/test driver budget (/build-slots). Registered after the liveness probe and
// TimeProvider above, so the broker reaps with the same probe the session sweep uses.
builder.Services.AddBuildSlotBroker(builder.Configuration);
// CARD-0718: host samples stay on this process. The server pulls /host-stats; nothing is written per sample.
builder.Services.AddHostStats(builder.Configuration);
// CARD-0162 / CARD-0163: the herdr event pump and status labels — always registered; inert unless
// SessionRunner:Herdr:Enabled (HerdrRunnerComposition).
builder.Services.AddHerdrRunnerHostedServices();

// Resolve environment-over-config once. The runtime carries this same raw request to every host
// and reports its instance decision through both capability producers and custody.
var effectivePtyRequest = PtyBackendConfiguration.EffectiveRequest(
    builder.Configuration[PtyBackendPolicy.ConfigKey], Environment.GetEnvironmentVariable(PtyBackendPolicy.EnvVar));
builder.Services.PostConfigure<SessionRunnerSettings>(settings => settings.PtyBackend = effectivePtyRequest);
// Optional Agent2Agent endpoint over headless Grok, Codex and Claude turns (docs/session-runner-a2a.md); inert unless
// SessionRunner:A2A:Enabled.
builder.Services.AddRunnerA2A(builder.Configuration).AddGrokA2A(builder.Configuration).AddClaudeA2A(builder.Configuration);

configurationTiming.Complete();
configurationTiming.Dispose();
WebApplication app;
using (var buildTiming = liveTiming.BeginStartup(StartupOperation.HostBuild))
{
    app = builder.Build();
    buildTiming.Complete();
}
liveTiming.AttachLogger(app.Services.GetRequiredService<ILogger<LiveTiming>>());
var startup = app.Services.GetRequiredService<RunnerStartupDiagnostics>();
startup.Record("managed-entry", observedUtc: managedEntryUtc);
app.Lifetime.ApplicationStarted.Register(() => startup.Record("application-started"));
// The assembly stamp and process start cannot change during this process lifetime. Capture them
// once; unlike the pty-backend flag there is no useful per-request re-resolution.
var runnerBuild = RunnerBuildIdentity.Resolve();

if (ownedLaunch is not null)
{
    // Scope the parent's cleanup requests to this launch, even if the port is later
    // reused. Ordinary clients still use the usual unprefixed runner routes.
    app.UsePathBase("/" + ownedLaunch);
    app.UseRouting();
    app.Use((context, next) =>
    {
        context.Response.Headers["X-Antiphon-Runner-Pid"] = Environment.ProcessId.ToString();
        return next(context);
    });
}

// CARD-0101 404 / custody 409 / CARD-1153 closed-identity 409 mapping, shared with isolated contract hosts.
app.UseRunnerExceptionMapping();

// CARD-0186 S3: /input, /kill, /resize, /snapshot map HerdrBackendUnavailableException to 503
// with problem-type herdr_unreachable. Waiting on _clientReady would hold the queue's
// per-session lock for the HTTP timeout; pending WriteAsync throws immediately instead.
ValueTask<object?> HerdrUnreachableFilter(EndpointFilterInvocationContext context, EndpointFilterDelegate next) =>
    SessionReadLaunchRoutes.HerdrUnreachable(context, next);

// Say which pseudoconsole every session on this runner will get, once, at startup. A "modern"
// request that fell back to the inbox conhost looks identical from everywhere else, and it silently
// re-arms the 1 KB clipping the ceilings exist for.
// Readiness gating: adopt pty-hosts that survived the previous runner BEFORE the HTTP API starts
// listening. The server's reconciler treats "runner doesn't know this session" as fatal, so the
// runner must never answer /sessions with a half-adopted list — during the sweep the port is
// simply down, which the reconciler already treats as "skip this cycle".
{
    SessionRunnerRuntime runtime;
    using (var resolution = startup.Begin("runtime-resolution"))
    {
        runtime = app.Services.GetRequiredService<SessionRunnerRuntime>();
        resolution.Complete();
    }
    PtyBackendConfiguration.LogDecision(app.Logger, runtime.BackendDecision);
    var probe = app.Services.GetRequiredService<IProcessLivenessProbe>();
    using var adoptionTiming = liveTiming.BeginStartup(StartupOperation.Adoption);
    var adopted = await runtime.AdoptOrphanedHostsAsync(probe, CancellationToken.None);
    if (adopted > 0)
        app.Logger.LogInformation("Adopted {Count} surviving pty-host session(s) from a previous runner", adopted);
    await app.PrepareCodexCliAdvertisementAsync();
    adoptionTiming.Complete();
}

app.MapGet("/diagnostics/startup", () => liveTiming.ReadStartup());
app.MapHealthChecks("/health");
app.MapGet("/repository-maintenance", (RunnerRepositoryMaintenance maintenance) => Results.Json(maintenance.Last));
app.MapCodexCliVersionRoutes();
app.MapRunnerA2A();

// Which pseudoconsole every session here gets, on request. The server's delivery ceilings are
// coupled to this answer (CARD-0037), and it is the one thing it cannot infer from its own
// environment: runner and server are separate processes with separate config, so a server that
// assumed they matched would size bodies for a pty that cannot carry them. Resolved live rather
// than captured at startup so a runner restarted with a different flag reports the truth.
app.MapRunnerCapabilitiesRoute(runnerBuild);
app.MapTerminalSeatReleaseRoutes();
app.MapDirectWorkspaceSlots();
// GitHub #256: Command schedules on a direct-mode runner (loopback, transport secret; phone-home runners use the socket).
app.MapDirectRepoCommands();

app.MapGet("/sessions", (SessionRunnerRuntime runtime) => Results.Ok(runtime.List()));
// CARD-0589: build/test driver leases for scripts/run-checkpoint.ps1, scripts/build-slot.ps1 and the land verifier.
app.MapBuildSlotRoutes();
app.MapHostStatsRoutes();
app.MapHerdrPaneDisposalRoutes();

app.MapSessionGetRoute();
// CARD-1153: authenticated prepare/certify; neither resolves through GetSession.
app.MapAbsenceEvidenceRoutes();

app.MapGet("/sessions/{id:guid}/executions/{executionId:guid}/custody", async (
    Guid id, Guid executionId, DateTime acceptedStartedAt, SessionRunnerRuntime runtime, CancellationToken ct) =>
    Results.Ok(await runtime.ReadCustodyAsync(runtime.ResolveCustodyBinding(id, executionId, acceptedStartedAt), false, ct)));

app.MapPost("/sessions/{id:guid}/executions/{executionId:guid}/seal", async (
    Guid id, Guid executionId, VerificationExecutionBinding binding, SessionRunnerRuntime runtime, CancellationToken ct) =>
{
    if (binding.ExecutionId != executionId || binding.Generation.SessionId != id)
        throw new VerificationCustodyException("verification_custody_identity_mismatch");
    return Results.Ok(await runtime.ReadCustodyAsync(binding, true, ct));
});

app.MapPost("/sessions/{id:guid}/executions/{executionId:guid}/recover-dead-host", async (
    Guid id, Guid executionId, VerificationExecutionBinding binding, SessionRunnerRuntime runtime, CancellationToken ct) =>
{
    if (binding.ExecutionId != executionId || binding.Generation.SessionId != id)
        throw new VerificationCustodyException("verification_custody_identity_mismatch");
    return Results.Ok(await runtime.RecoverDeadCustodyAsync(binding, ct));
});

app.MapSessionLaunchRoute();
app.MapPlatformConstrainedLaunchRoute();

app.MapHerdrRunnerRoutes();

app.MapSessionObservationRoutes();

app.MapSessionTranscriptRoute();

app.MapPost("/sessions/{id:guid}/input", async (
    Guid id,
    RunnerInputRequest request,
    SessionRunnerRuntime runtime,
    CancellationToken cancellationToken) =>
{
    await runtime.SendTaskInputAsync(id, request, cancellationToken);
    return Results.NoContent();
}).AddEndpointFilter(HerdrUnreachableFilter);

app.MapPost("/sessions/{id:guid}/clear-live-buffer", async (
    Guid id,
    SessionRunnerRuntime runtime,
    CancellationToken cancellationToken) =>
{
    await runtime.ClearLiveBufferAsync(id, cancellationToken);
    return Results.NoContent();
});

app.MapPost("/sessions/{id:guid}/resize", async (
    Guid id,
    RunnerResizeRequest request,
    SessionRunnerRuntime runtime,
    CancellationToken cancellationToken) =>
{
    await runtime.ResizeAsync(id, request.Cols, request.Rows, cancellationToken);
    return Results.NoContent();
}).AddEndpointFilter(HerdrUnreachableFilter);

app.MapPost("/sessions/kill-all", async (
    SessionRunnerRuntime runtime,
    CancellationToken cancellationToken) =>
{
    var killed = await runtime.KillAllAsync(TimeSpan.FromSeconds(5), cancellationToken);
    return Results.Ok(killed);
});

app.MapPost("/sessions/{id:guid}/kill", async (
    Guid id,
    SessionRunnerRuntime runtime,
    CancellationToken cancellationToken) =>
{
    var session = await runtime.KillAsync(id, TimeSpan.FromSeconds(5), cancellationToken);
    return Results.Ok(session);
}).AddEndpointFilter(HerdrUnreachableFilter);

app.MapPost("/sessions/{id:guid}/kill-generation", async (
    Guid id,
    RunnerKillGenerationRequest request,
    SessionRunnerRuntime runtime,
    CancellationToken cancellationToken) =>
{
    var result = await runtime.KillGenerationAsync(
        id, request.ExpectedAcceptedStartedAt, TimeSpan.FromSeconds(5), cancellationToken,
        detachLegacyAttachment: request.DetachLegacyAttachment);
    return Results.Ok(result);
});

app.MapGet("/sessions/{id:guid}/compaction-observation", async (
    Guid id,
    SessionRunnerRuntime runtime,
    CancellationToken cancellationToken) =>
{
    var observed = await runtime.ObserveCompactionAsync(id, cancellationToken);
    return Results.Ok(observed);
});

app.MapPost("/sessions/{id:guid}/stop-compaction-continuation", async (
    Guid id,
    CompactionContinuationStopRequest request,
    SessionRunnerRuntime runtime,
    CancellationToken cancellationToken) =>
{
    var result = await runtime.StopCompactionContinuationAsync(id, request, TimeSpan.FromSeconds(5), cancellationToken);
    return Results.Ok(result);
});

app.MapPost("/sessions/{id:guid}/conditional-input", async (
    Guid id,
    RunnerConditionalInputRequest request,
    SessionRunnerRuntime runtime,
    CancellationToken cancellationToken) =>
{
    var result = await runtime.SendConditionalInputAsync(id, request, cancellationToken);
    return Results.Ok(result);
}).AddEndpointFilter(HerdrUnreachableFilter);

app.MapGet("/events", async (HttpContext context, SessionRunnerRuntime runtime, IConfiguration config) =>
{
    context.Response.Headers.CacheControl = "no-cache";
    context.Response.Headers.Connection = "keep-alive";
    context.Response.ContentType = "text/event-stream";

    var ct = context.RequestAborted;

    // Flush headers immediately: without this a client that connects during a quiet spell can't
    // tell "connected, nothing happening" from "not responding" and its timeout kills the stream
    // before the first event. Periodic SSE comments then keep watchdogs and proxies from reaping
    // an idle-but-healthy connection (clients must ignore lines starting with ':').
    await context.Response.WriteAsync(": connected\n\n", ct);
    await context.Response.Body.FlushAsync(ct);
    var keepAlive = TimeSpan.FromSeconds(
        Math.Clamp(config.GetValue("Events:KeepAliveSeconds", 15), 1, 3600));

    var reader = runtime.Subscribe(ct);
    while (!ct.IsCancellationRequested)
    {
        var waitForEvent = reader.WaitToReadAsync(ct).AsTask();
        var winner = await Task.WhenAny(waitForEvent, Task.Delay(keepAlive, ct));
        if (winner != waitForEvent)
        {
            await context.Response.WriteAsync(": keepalive\n\n", ct);
            await context.Response.Body.FlushAsync(ct);
            continue;
        }

        if (!await waitForEvent)
            break; // channel completed — runtime shutting down

        while (reader.TryRead(out var evt))
        {
            await context.Response.WriteAsync($"event: {evt.EventName}\n", ct);
            await context.Response.WriteAsync($"data: {evt.Json}\n\n", ct);
        }
        await context.Response.Body.FlushAsync(ct);
    }
});

using var hostTiming = liveTiming.ObserveHostStartup(app.Lifetime);
app.Run();

// Callable production mappings: isolated wire tests do not boot adoption/watchdog services.
internal static class TerminalSeatReleaseRoutes
{
    internal static void MapRunnerCapabilitiesRoute(this IEndpointRouteBuilder app, RunnerBuildDto runnerBuild)
    {
        app.MapGet("/capabilities", (IOptions<HostStatsSettings> hostStats, SessionRunnerRuntime runtime,
            HttpContext context) =>
        {
            // CARD-0160: advertise from the actual dispatch surface. pty-host is always available;
            // herdr is advertised only when SessionRunner:Herdr:Enabled is true — an Enabled=false
            // runner must not claim herdr or the server's capability gate would green-light a launch
            // that the Herdr client then refuses.
            var herdrEnabled = IHerdrRunnerBackend.AdvertisedEnabled(context.RequestServices);
            IReadOnlyList<string> sessionBackends = herdrEnabled
                ? [SessionBackends.PtyHost, SessionBackends.Herdr]
                : [SessionBackends.PtyHost];
            IReadOnlyList<string> features = herdrEnabled
                ? [RunnerCapabilityFeatures.HerdrAttach, RunnerCapabilityFeatures.HerdrNamedTabPlacement, HerdrPaneDisposalCodes.Capability, HerdrPaneDisposalCodes.BestEffortCapability, GrokRulesTransport.Capability, RunnerCapabilityFeatures.SessionGenerationV1, RunnerCapabilityFeatures.ConditionalMaintenanceInputV1, RunnerCapabilityFeatures.CompactionContinuationStopV1, RunnerCapabilityFeatures.PtyConditionalReadV1, RunnerCapabilityFeatures.TranscriptSinceV1]
                : [GrokRulesTransport.Capability, RunnerCapabilityFeatures.SessionGenerationV1, RunnerCapabilityFeatures.ConditionalMaintenanceInputV1, RunnerCapabilityFeatures.CompactionContinuationStopV1, RunnerCapabilityFeatures.PtyConditionalReadV1, RunnerCapabilityFeatures.TranscriptSinceV1];
            if (runtime.VerificationCustodyBackend is not null)
                features = [.. features, RunnerCapabilityFeatures.VerificationCustodyV1];
            if (runtime.VerificationCustodyBackend == VerificationCustodyBackends.LinuxCgroup)
                features = [.. features, RunnerCapabilityFeatures.VerificationDeadHostRecoveryV1];
            features = [.. features, RunnerCapabilityFeatures.ScreenOnlySnapshotV1, RunnerCapabilityFeatures.TerminalSeatReleaseV1,
                RunnerCapabilityFeatures.TerminalSeatDeliveryEvidenceV1];
            if (runtime.SupportsWorkspacePark)
                features = [.. features, RunnerCapabilityFeatures.WorkspaceParkV1,
                    RunnerCapabilityFeatures.WorkspaceRepositoryIdentityV1];
            if (runtime.SupportsWorkspaceSourceModes)
                features = [.. features, RunnerCapabilityFeatures.WorkspaceParkSourceModesV1];
            features = HostStatsRoutes.CapabilityFeatures(features, hostStats.Value);
            // CARD-1153 D-3: only when the evidence service is ready AND this transport can authenticate.
            // Resolved optionally: isolated hosts that map this route without the key provider simply omit it.
            if (runtime.AbsenceEvidenceReady
                && context.RequestServices.GetService<AbsenceEvidenceKeyProvider>()?.Key is not null)
                features = [.. features, RunnerAbsenceEvidence.Feature];
            return Results.Ok(DirectRepoCommandRoutes.WithDirectRepoCommands(context, DirectWorkspaceSlotRoutes.WithDirectWorkspaceSlots(
                context, runtime.DescribeCapabilities(runnerBuild, sessionBackends, features))));
        });
    }

    internal static void MapTerminalSeatReleaseRoutes(this IEndpointRouteBuilder app)
    {
        app.MapPost("/sessions/{id:guid}/workspace-repository-identity", async (
            Guid id, WorkspaceRepositoryIdentityRequest request, IPhoneHomeRuntimeSurface runtime, CancellationToken ct) =>
        {
            if (request.Version != 1 || !WorkspaceRepositoryIdentityRequest.Supported(runtime.Capabilities()))
                return Results.Ok(new WorkspaceRepositoryIdentityResult(WorkspaceRepositoryIdentityOutcome.Held, "identity_unsupported"));
            if (id != request.SessionId)
                return Results.Ok(new WorkspaceRepositoryIdentityResult(WorkspaceRepositoryIdentityOutcome.Held, "identity_generation_changed"));
            return Results.Ok(await runtime.ReadWorkspaceRepositoryIdentityAsync(request, ct));
        });
        app.MapPost("/sessions/{id:guid}/workspace-park", async (
            Guid id, WorkspaceParkCommand request, IPhoneHomeRuntimeSurface runtime, CancellationToken ct) =>
        {
            if (request.Version != 1 || !WorkspaceParkCommand.Supported(runtime.Capabilities()))
                return Results.Ok(new WorkspaceParkResult(WorkspaceParkOutcome.Held, "park_unsupported"));
            if (id != request.SessionId)
                return Results.Ok(new WorkspaceParkResult(WorkspaceParkOutcome.Held, "park_generation_changed"));
            return Results.Ok(await runtime.ParkWorkspaceAsync(request, ct));
        });
        app.MapPost("/sessions/{id:guid}/terminal-seat-observation", async (
            Guid id, TerminalSeatObservationRequest request, IPhoneHomeRuntimeSurface runtime, CancellationToken ct) =>
        {
            try { return Results.Ok(await runtime.ObserveTerminalSeatAsync(id, request, ct)); }
            catch (PhoneHomeAdmissionException ex)
            {
                return Results.Problem(title: ex.Code, type: ex.Code, statusCode: ex.StatusCode);
            }
        });
        app.MapPost("/sessions/{id:guid}/release-terminal-seat", async (
            Guid id, TerminalSeatReleaseRequest request, IPhoneHomeRuntimeSurface runtime, CancellationToken ct) =>
        {
            if (request.Observation is null)
                return Results.Problem(title: "Terminal seat observation is required.", statusCode: 400);
            if (!request.Supported(runtime.Capabilities()))
                return Results.Ok(new TerminalSeatReleaseResult(id, request.ActionId,
                    TerminalSeatReleaseOutcome.Unsupported, null));
            return Results.Ok(await runtime.ReleaseTerminalSeatAsync(id, request, ct));
        });
    }
}
