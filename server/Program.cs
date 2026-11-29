using Antiphon.Observability;
using Antiphon.Postgres;
using Serilog.Extensions.Logging;
using System.Text.Json.Serialization;
using Hangfire;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Antiphon.Resilience;
using Antiphon.Server.Infrastructure.Resilience;
using Serilog;
using Antiphon.Messaging.Client;
using Antiphon.Server.Api;
using Antiphon.Server.Api.Endpoints;
using Antiphon.Server.Api.Middleware;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Data.Seeding;
using Antiphon.Server.Infrastructure.Agents;
using Antiphon.Server.Infrastructure.Agents.Pty;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.Server.Infrastructure.Agents.Tui;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Server.Infrastructure.ExternalChanges;
using Antiphon.Server.Infrastructure.FileSystem;
using Antiphon.Server.Infrastructure.GitHub;
using Antiphon.Server.Infrastructure.IssueTrackers;
using Antiphon.Server.Infrastructure.Orchestration;
using Antiphon.Server.Infrastructure.Realtime;
using Antiphon.Server.Infrastructure.Review;
using Antiphon.Server.Infrastructure.Security;
using Antiphon.Server.Infrastructure.Supervision;
using Antiphon.Server.Infrastructure.WorkspaceHooks;
using Antiphon.Server.Infrastructure.WorkflowDefinitions;

const string listReviewChains = "--list-review-chains";
if (args.Contains(listReviewChains, StringComparer.Ordinal))
{
    var previewBuilder = WebApplication.CreateBuilder(args.Where(arg => arg != listReviewChains).ToArray());
    previewBuilder.Services.AddReviewChainOptions(previewBuilder.Configuration);
    using var preview = previewBuilder.Build();
    ReviewChainRegistration.WriteEffectiveReviewChains(preview.Services, Console.Out);
    return;
}

// Startup writes PROCESS-GLOBAL state: Serilog's static Log.Logger. WebApplicationFactory runs
// this entry point once per factory, and the test assembly holds several of them (the shared
// AntiphonWebAppFactory, its per-suite subclasses, and SmokeTests' own bare factory), so two
// invocations can be inside startup at the same time. Each host has an independent configured
// logger; the gate protects the static bootstrap logger assignment and startup sequence.
// It is released before app.Run() blocks and is a no-op for a single real server invocation.
//
// It covers the whole of startup, not just Build(), because the same overlap breaks the seeder:
// DatabaseSeeder is check-then-insert against a database both invocations share, so a second one
// arriving mid-seed inserts a row the first already inserted and Postgres answers 23505 on
// PK_TemplateGroups. Cross-PROCESS seeding is still unguarded - that wants a pg advisory lock
// around migrate+seed, which this gate is not.
Program.StartupGate.Wait();
var startupGateHeld = true;
Serilog.ILogger? ownedLogger = null;
Antiphon.Server.Infrastructure.Logging.HostLoggerLifetime? ownedLoggerLifetime = null;

try
{
    // Bootstrap Serilog for startup logging (before host is built)
    ownedLogger = new LoggerConfiguration()
        .WriteTo.Console()
        .CreateBootstrapLogger();
    Log.Logger = ownedLogger;

    using var timingLogs = new SerilogLoggerFactory(ownedLogger, dispose: false);
    using var liveTiming = new LiveTiming(timingLogs.CreateLogger<LiveTiming>());
    using var configurationTiming = liveTiming.BeginStartup(StartupOperation.ConfigLoad);
    var builder = WebApplication.CreateBuilder(args);
    // A factory registration makes DI own disposal; registering an existing
    // instance would leave it with the caller. Resolve only after logger freeze.
    builder.Services.AddSingleton(_ =>
        new Antiphon.Server.Infrastructure.Logging.HostLoggerLifetime((IDisposable)ownedLogger!));
    builder.Services.AddSingleton(liveTiming);
    builder.Services.AddTransient<LiveTimingHttpHandler>();
    builder.Services.ConfigureHttpClientDefaults(http => http.AddHttpMessageHandler<LiveTimingHttpHandler>());

    // Serilog — structured logging with correlation enrichment (NFR19)
    // Serilog reloads this startup's bootstrap logger with the host's sinks and assigns it to
    // Log.Logger. Each host therefore owns its configured logger, while static calls use the
    // same file and alert sinks as injected loggers. Teardown below closes only this startup's
    // logger; an older host must not close a newer host's static logger.
    builder.Host.UseSerilog((ctx, services, lc) =>
    {
        var logPath = ctx.Configuration["Serilog:LogPath"] ?? "logs";
        // Console verbosity is separable from the file's. Test hosts turn this down to Warning so a
        // failing assertion isn't buried under the run's own log, while the file keeps everything.
        var consoleLevel =
            Enum.TryParse<Serilog.Events.LogEventLevel>(
                ctx.Configuration["Serilog:ConsoleMinimumLevel"], ignoreCase: true, out var parsed)
                ? parsed
                : Serilog.Events.LogEventLevel.Verbose;
        var retention =
            Antiphon.Server.Infrastructure.Logging.FileLogRetentionPolicy.FromConfiguration(
                ctx.Configuration);
        // Source levels (including the security-motivated Hosting.Diagnostics turn-down — it logs
        // full query strings) live in Serilog:MinimumLevel:Override in configuration, never here:
        // a debugging session re-arms a source with a config edit, not a rebuild. Pinned by
        // LogRetentionTests.
        lc
            .ReadFrom.Configuration(ctx.Configuration)
            .ReadFrom.Services(services)
            .Enrich.FromLogContext()
            .WriteTo.Console(
                restrictedToMinimumLevel: consoleLevel,
                outputTemplate:
                    "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj} {Properties:j}{NewLine}{Exception}")
            .WriteTo.File(
                Path.Combine(logPath, "antiphon-.log"),
                rollingInterval: RollingInterval.Day,
                // Cap each day's file and roll within the day if exceeded. Retention is by TIME
                // (5 days) — the file COUNT cap is only a disk backstop, because counting files is
                // not counting days: before CARD-0043 turned the noisy sources down, 14 files was
                // between 5 and 45 hours of history, not 14 days. See FileLogRetentionPolicy.
                fileSizeLimitBytes: retention.FileSizeLimitBytes,
                rollOnFileSizeLimit: true,
                retainedFileCountLimit: retention.RetainedFileCountLimit,
                retainedFileTimeLimit: retention.RetainedFileTimeLimit,
                outputTemplate:
                    "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj} {Properties:j}{NewLine}{Exception}"
            )
            // Alert log tap (armed after build via AlertingLogSink.Attach; disabled by default).
            .WriteTo.Sink(Antiphon.Server.Infrastructure.Supervision.AlertingLogSink.Instance);
    }, preserveStaticLogger: false);

    // CARD-1886 applies JIT policy to the application pool, which also serves health checks.
    var postgresSection = builder.Configuration.GetSection(PostgresSettings.SectionName);
    var postgres = postgresSection.Get<PostgresSettings>() ?? new PostgresSettings();
    var postgresConnectionSettings = postgresSection.Get<PostgresConnectionSettings>() ?? new PostgresConnectionSettings();
    var rawConnectionString = builder.Configuration.GetConnectionString("DefaultConnection");
    var applicationPostgres = builder.Services.AddPostgresConnection("Server application and health check",
        rawConnectionString, postgresConnectionSettings,
        connection => ApplicationPostgresConnection.ConfigureJit(connection, postgres.DisableJit));
    var adminPostgres = builder.Services.AddPostgresConnection("Server database creation",
        rawConnectionString, postgresConnectionSettings, connection => connection.Database = "postgres");
    var connectionString = applicationPostgres.ConnectionString;
    builder.Services.AddSingleton<SessionStateCommandMetrics>();
    builder.Services.AddSingleton<DbCommandMetrics>();
    builder.Services.AddSingleton<DbCallSiteMetrics>();
    builder.Services.AddSingleton<AgentTaskGetPollMetrics>();
    builder.Services.AddDbContext<AppDbContext>((services, options) =>
        options.AddInterceptors(services.GetRequiredService<SessionStateCommandMetrics>(),
            services.GetRequiredService<DbCommandMetrics>(),
            services.GetRequiredService<DbCallSiteMetrics>(),
            services.GetRequiredService<DbCallSiteMetrics>().Transactions).UseAntiphonPostgres(
            applicationPostgres,
            npgsqlOptions =>
            {
                npgsqlOptions.MigrationsAssembly("Antiphon.Server");
                // Transaction isolation to prevent concurrent writes to the same workflow stage (NFR15)
                npgsqlOptions.SetPostgresVersion(16, 0);
            }));

    // Typed settings — IOptions<T> pattern (never inject IConfiguration into services)
    builder.Services.Configure<PostgresSettings>(builder.Configuration.GetSection(PostgresSettings.SectionName));
    builder.Services.AddOptions<PostgresConnectionSettings>().Bind(postgresSection)
        .Validate(settings => settings.SeedLockTimeoutSeconds is >= 1 and <= PostgresConnectionSettings.DefaultSeedLockTimeoutSeconds,
            $"Postgres:SeedLockTimeoutSeconds must be between 1 and {PostgresConnectionSettings.DefaultSeedLockTimeoutSeconds} seconds.");
    builder.Services.Configure<GitSettings>(builder.Configuration.GetSection("Git"));
    builder.Services.AddSingleton<IValidateOptions<GitSettings>, GitInspectionSettingsValidator>();
    builder.Services.AddOptions<GitSettings>()
        .Validate(s => s.IndexLockStaleAfterSeconds >= 30, "Git:IndexLockStaleAfterSeconds must be at least 30.")
        .ValidateOnStart();
    builder.Services.Configure<ProjectsSettings>(builder.Configuration.GetSection("Projects"));
    builder.Services.Configure<LlmSettings>(builder.Configuration.GetSection("Llm"));
    builder.Services.Configure<SignalRSettings>(builder.Configuration.GetSection("SignalR"));
    builder.Services.Configure<AuditSettings>(builder.Configuration.GetSection("Audit"));
    builder.Services.Configure<GithubSettings>(builder.Configuration.GetSection("GitHub"));
    // Review engine (docs/features/012-review-engine). DemoSeedEnabled and AllowViewerHeader follow
    // the environment when absent: on in Development only.
    var reviewSection = builder.Configuration.GetSection(ReviewSettings.SectionName);
    builder.Services.AddOptions<ReviewSettings>().Bind(reviewSection).PostConfigure(s =>
    {
        s.DemoSeedEnabled = reviewSection.GetValue<bool?>(nameof(ReviewSettings.DemoSeedEnabled)) ?? builder.Environment.IsDevelopment();
        s.AllowViewerHeader = reviewSection.GetValue<bool?>(nameof(ReviewSettings.AllowViewerHeader)) ?? builder.Environment.IsDevelopment();
        // Sign-in names its client secret by configuration key only; the value never reaches a log.
        if (string.IsNullOrEmpty(s.Auth.ClientSecret) && !string.IsNullOrWhiteSpace(s.Auth.ClientSecretConfigKey))
            s.Auth.ClientSecret = builder.Configuration[s.Auth.ClientSecretConfigKey];
    }).Validate(s => s.Auth.Problem() is null, "Review:Auth is not valid: set Mode None, or GitHub with ClientId and the client secret (getting-started section 7.1).")
        .ValidateOnStart();
    // Sign-in (Review:Auth): a session cookie, read on every request. It only matters with Mode GitHub;
    // with Mode None nothing issues the cookie and ReviewSignInGateMiddleware lets everything through.
    builder.Services.AddAuthentication(ReviewViewer.AuthScheme)
        .AddCookie(ReviewViewer.AuthScheme, o =>
        {
            o.Cookie.Name = "antiphon.review.session";
            o.Cookie.HttpOnly = true;
            o.Cookie.SameSite = SameSiteMode.Lax;
            o.SlidingExpiration = true;
            o.Events.OnRedirectToLogin = c =>
            {
                c.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return Task.CompletedTask;
            };
            o.Events.OnRedirectToAccessDenied = c =>
            {
                c.Response.StatusCode = StatusCodes.Status403Forbidden;
                return Task.CompletedTask;
            };
        });
    builder.Services.AddSingleton<ReviewSignInProtection>();
    builder.Services.AddOptions<Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationOptions>(ReviewViewer.AuthScheme)
        .Configure<IOptions<ReviewSettings>, ReviewSignInProtection>((o, review, protection) =>
        {
            o.DataProtectionProvider = protection.Provider;
            o.ExpireTimeSpan = TimeSpan.FromHours(Math.Max(1, review.Value.Auth.SessionHours));
            o.Cookie.SecurePolicy = review.Value.PublicBaseUrl?.StartsWith("https://", StringComparison.OrdinalIgnoreCase) == true
                ? Microsoft.AspNetCore.Http.CookieSecurePolicy.Always
                : Microsoft.AspNetCore.Http.CookieSecurePolicy.SameAsRequest;
        });
    builder.Services.AddReviewChainOptions(builder.Configuration);
    builder.Services.AddOptions<ReviewCodeHostSettings>()
        .Bind(builder.Configuration.GetSection(ReviewCodeHostSettings.SectionName))
        .PostConfigure(s =>
        {
            s.ApplyDefaults();
            // A host names its token by configuration key only; the value never reaches a log.
            foreach (var host in s.Hosts.Values)
            {
                if (string.IsNullOrEmpty(host.Token) && !string.IsNullOrWhiteSpace(host.TokenConfigKey))
                    host.Token = builder.Configuration[host.TokenConfigKey];
                if (host.App is { } app && string.IsNullOrEmpty(app.PrivateKey))
                    app.PrivateKey = builder.Configuration[string.IsNullOrWhiteSpace(app.PrivateKeyConfigKey) ? ReviewGitHubApp.DefaultPrivateKeyConfigKey : app.PrivateKeyConfigKey];
            }
        });
    builder.Services.Configure<ReviewExecutorSettings>(builder.Configuration.GetSection(ReviewExecutorSettings.SectionName));
    builder.Services.AddOptions<ReviewAgentSettings>()
        .Bind(builder.Configuration.GetSection(ReviewAgentSettings.SectionName))
        .Validate(s => ReviewAgentTransports.IsKnown(s.Transport),
            $"{ReviewAgentSettings.SectionName}:Transport must be '{ReviewAgentTransports.Delegation}' (the default) or '{ReviewAgentTransports.Cli}'.")
        .ValidateOnStart();
    builder.Services.Configure<ReviewPolicySettings>(builder.Configuration.GetSection(ReviewPolicySettings.SectionName));
    builder.Services.Configure<ReviewPollingSettings>(builder.Configuration.GetSection(ReviewPollingSettings.SectionName));
    builder.Services.Configure<ReviewIntakeSettings>(builder.Configuration.GetSection(ReviewIntakeSettings.SectionName));
    builder.Services.Configure<SessionRunnerSettings>(builder.Configuration.GetSection("SessionRunner"));
    builder.Services.AddSingleton<IValidateOptions<StaleWorkingTranscriptSettings>, StaleWorkingTranscriptSettingsValidator>();
    builder.Services.AddOptions<StaleWorkingTranscriptSettings>()
        .Bind(builder.Configuration.GetSection(StaleWorkingTranscriptSettings.SectionName))
        .ValidateOnStart();
    builder.Services.AddOptions<HostStatsSettings>()
        .Bind(builder.Configuration.GetSection(HostStatsSettings.SectionName))
        .Validate(s => s.PollIntervalMs > 0 && s.StaleAfterMs > 0 && s.RequestTimeoutMs > 0 && s.SeriesTimeoutMs > 0,
            "Host stats intervals and timeouts must be positive.")
        .ValidateOnStart();
    builder.Services.AddSingleton(sp => new HostStatsCache(
        sp.GetRequiredService<IOptions<HostStatsSettings>>().Value,
        sp.GetRequiredService<TimeProvider>()));
    builder.Services.AddSingleton(sp => new DesktopLaunchMemoryAdmission(
        sp.GetRequiredService<HostStatsCache>(),
        sp.GetRequiredService<IOptions<HostStatsSettings>>().Value,
        sp.GetRequiredService<TimeProvider>()));
    builder.Services.AddSingleton<IHostStatsAntiphonCounters, HostStatsAntiphonCounters>();
    Antiphon.Server.Infrastructure.HostLoad.HostLoadRegistration.AddHostLoadHistory(builder.Services, builder.Configuration);
    builder.Services.Configure<DiagnosticsSettings>(builder.Configuration.GetSection("Diagnostics"));
    builder.Services.AddOptions<DeliverablesSettings>()
        .Bind(builder.Configuration.GetSection(DeliverablesSettings.SectionName))
        .Validate(s => s.MaxTotalSourceBytes > 0 && s.MaxTotalSourceBytes <= 64L * 1024 * 1024,
            "Deliverables:MaxTotalSourceBytes must be between 1 byte and 64 MiB.")
        .ValidateOnStart();
    builder.Services.AddSingleton<IValidateOptions<AgentSessionSettings>, AgentSessionSettingsValidator>();
    builder.Services.AddOptions<AgentSessionSettings>()
        .Bind(builder.Configuration.GetSection("AgentSessions"))
        .ValidateOnStart();
    builder.Services.AddSingleton<IValidateOptions<OrchestratorSettings>, OrchestratorSettingsValidator>();
    builder.Services.AddOptions<OrchestratorSettings>()
        .Bind(builder.Configuration.GetSection("Orchestrator"))
        .ValidateOnStart();
    builder.Services.AddSingleton<IValidateOptions<TrackerSettings>, TrackerSettingsValidator>();
    builder.Services.AddOptions<TrackerSettings>()
        .Bind(builder.Configuration.GetSection(TrackerSettings.SectionName))
        .ValidateOnStart();
    // CARD-0824 S1c S-2: the Delegation binding and both validators (grammar and configuration shape).
    builder.Services.AddDelegationSettings(builder.Configuration);
    // CARD-0544 D-7: Interim readiness gate. Ships Enabled=false; only S6 may turn it on.
    builder.Services.AddOptions<InterimVerificationSettings>()
        .Bind(builder.Configuration.GetSection(InterimVerificationSettings.SectionName));
    builder.Services.AddSingleton<IInterimVerificationReadinessReader,
        Antiphon.Server.Infrastructure.Files.InterimVerificationReadinessReader>();

    // The pty backend switch (CARD-0037), read from the SAME config key the session runner uses and
    // exported into this process's environment — the server spawns in-proc ptys of its own
    // (ClaudeAdapter/CodexAdapter/RawPtyAdapter), and PtyDeliveryProfile sizes every typed body
    // against whatever this resolves to. An env var already set wins, so one machine can be flipped
    // without editing config. Setting it here does NOT make the runner's ptys modern — that is the
    // runner's own config, and PtyDeliveryProfile verifies the two agree before using the raised
    // ceilings.
    {
        var configuredBackend = builder.Configuration[Antiphon.Agents.Pty.PtyBackendPolicy.ConfigKey];
        if (!string.IsNullOrWhiteSpace(configuredBackend)
            && string.IsNullOrEmpty(
                Environment.GetEnvironmentVariable(Antiphon.Agents.Pty.PtyBackendPolicy.EnvVar)))
        {
            Environment.SetEnvironmentVariable(
                Antiphon.Agents.Pty.PtyBackendPolicy.EnvVar, configuredBackend);
        }
    }
    builder.Services.Configure<WatchdogSettings>(builder.Configuration.GetSection("Watchdog"));
    builder.Services.Configure<SessionReconciliationSettings>(builder.Configuration.GetSection("SessionReconciliation"));
    builder.Services.AddSingleton<IValidateOptions<HangfireSettings>, HangfireSettingsValidator>();
    builder.Services.AddOptions<HangfireSettings>()
        .Bind(builder.Configuration.GetSection("Hangfire"))
        .ValidateOnStart();
    builder.Services.AddSingleton<IValidateOptions<ZombieCensusSettings>, ZombieCensusSettingsValidator>();
    builder.Services.AddOptions<ZombieCensusSettings>()
        .Bind(builder.Configuration.GetSection("ZombieCensus"))
        .ValidateOnStart();
    builder.Services.AddSingleton<IValidateOptions<AlarmSettings>, AlarmSettingsValidator>();
    builder.Services.AddOptions<AlarmSettings>()
        .Bind(builder.Configuration.GetSection("Alarms"))
        .ValidateOnStart();
    // CARD-1677 S3: the WorkspaceDiskLow attention row. Report only.
    builder.Services.AddSingleton<IValidateOptions<WorkspaceDiskAlarmSettings>, WorkspaceDiskAlarmSettingsValidator>();
    builder.Services.AddOptions<WorkspaceDiskAlarmSettings>()
        .Bind(builder.Configuration.GetSection(WorkspaceDiskAlarmSettings.SectionName))
        .ValidateOnStart();
    // CARD-1079: idle-seat attention thresholds. Detection only.
    builder.Services.AddSingleton<IValidateOptions<AttentionSettings>, AttentionSettingsValidator>();
    builder.Services.AddOptions<AttentionSettings>()
        .Bind(builder.Configuration.GetSection(AttentionSettings.SectionName))
        .ValidateOnStart();
    // CARD-1677 S1: runner worktree retention ships on for server2 (appsettings: Enabled=true, Execute=true,
    // Runners=["server2"]; operator decision 2026-11-03). Kill switch Enabled=false; dry run Execute=false.
    builder.Services.AddSingleton<IValidateOptions<RunnerWorktreeRetentionSettings>, RunnerWorktreeRetentionSettingsValidator>();
    builder.Services.AddOptions<RunnerWorktreeRetentionSettings>()
        .Bind(builder.Configuration.GetSection(RunnerWorktreeRetentionSettings.SectionName))
        .ValidateOnStart();
    // CARD-0824 S4a: automatic desktop worktree release ships on (operator Q-3, 2026-11-03). Kill switch
    // WorktreeLegacyRelease:Enabled=false; dry run Execute=false. Scalars only: a shape validator refuses arrays.
    builder.Services.AddWorktreeLegacyReleaseSettings(builder.Configuration);
    builder.Services.AddSingleton<IValidateOptions<WorktreeResidueSettings>, WorktreeResidueSettingsValidator>();
    builder.Services.AddOptions<WorktreeResidueSettings>()
        .Bind(builder.Configuration.GetSection("WorktreeResidue"))
        .ValidateOnStart();
    builder.Services.AddOptions<WorkspaceAdmissionSettings>()
        .Bind(builder.Configuration.GetSection(WorkspaceAdmissionSettings.SectionName))
        .Validate(s => s.LockTimeoutMilliseconds is >= WorkspaceAdmissionSettings.MinimumLockTimeoutMilliseconds
            and <= WorkspaceAdmissionSettings.MaximumLockTimeoutMilliseconds,
            "WorkspaceAdmission:LockTimeoutMilliseconds must be between 100 and 10000.")
        .ValidateOnStart();
    // CARD-0665: the ignored-content allowlist every guarded worktree removal consults.
    builder.Services.AddSingleton<IValidateOptions<WorktreeCleanupSettings>, WorktreeCleanupSettingsValidator>();
    builder.Services.AddOptions<WorktreeCleanupSettings>()
        .Bind(builder.Configuration.GetSection("WorktreeCleanup"))
        .ValidateOnStart();
    // CARD-0040: cards move themselves from the delegated work bound to them.
    builder.Services.Configure<CardWorkTransitionSettings>(builder.Configuration.GetSection("CardTransitions"));
    builder.Services.AddSingleton<IValidateOptions<ScheduleSettings>, ScheduleSettingsValidator>();
    builder.Services.AddOptions<ScheduleSettings>()
        .Bind(builder.Configuration.GetSection(ScheduleSettings.SectionName))
        .ValidateOnStart();
    // CARD-0004: card → docs/cards/<slug>/ files. AutoCommit defaults false — do not flip it;
    // a human dryRun then a manual sync must land before anyone turns committing on.
    builder.Services.Configure<CardFileSyncSettings>(builder.Configuration.GetSection(CardFileSyncSettings.SectionName));
    builder.Services.Configure<ParkedMessageSweepSettings>(builder.Configuration.GetSection("ParkedMessages"));
    if (builder.Configuration["Supervision:FreshAfterResumeFailures"] is not null)
        Log.Warning("Supervision:FreshAfterResumeFailures is deprecated and ignored; only explicit Fresh replaces a conversation.");
    builder.Services.AddSingleton<IValidateOptions<SupervisionSettings>, SupervisionSettingsValidator>();
    builder.Services.AddOptions<SupervisionSettings>()
        .Bind(builder.Configuration.GetSection("Supervision"))
        .ValidateOnStart();
    builder.Services.Configure<SubscriptionUsageMonitoringSettings>(
        builder.Configuration.GetSection("SubscriptionUsageMonitoring"));
    builder.Services.AddSingleton<IValidateOptions<SubscriptionQuotaGateSettings>, SubscriptionQuotaGateSettingsValidator>();
    builder.Services.AddOptions<SubscriptionQuotaGateSettings>()
        .Bind(builder.Configuration.GetSection("SubscriptionQuotaGate"))
        .ValidateOnStart();
    builder.Services.AddSingleton<IValidateOptions<ExpectationWatchdogSettings>, ExpectationWatchdogSettingsValidator>();
    builder.Services.AddOptions<ExpectationWatchdogSettings>()
        .Bind(builder.Configuration.GetSection(ExpectationWatchdogSettings.SectionName))
        .ValidateOnStart();
    builder.Services.AddSingleton(sp => sp.GetRequiredService<IOptions<ExpectationWatchdogSettings>>().Value.Timing);
    builder.Services.Configure<TranscriptBindingSettings>(builder.Configuration.GetSection("TranscriptBinding"));
    builder.Services.Configure<ContextWindowSettings>(builder.Configuration.GetSection("ContextWindow"));
    builder.Services.Configure<CardsSettings>(builder.Configuration.GetSection("Cards"));
    builder.Services.AddSingleton<IValidateOptions<ContextCompactionSettings>, ContextCompactionSettingsValidator>();
    builder.Services.AddOptions<ContextCompactionSettings>()
        .Bind(builder.Configuration.GetSection("ContextCompaction"))
        .ValidateOnStart();
    builder.Services.Configure<AlertsSettings>(builder.Configuration.GetSection("Alerts"));
    builder.Services.AddSingleton<IValidateOptions<DigestSettings>, DigestSettingsValidator>();
    builder.Services.AddOptions<DigestSettings>()
        .Bind(builder.Configuration.GetSection("Digest"))
        .ValidateOnStart();
    builder.Services.Configure<RetentionSettings>(builder.Configuration.GetSection("Retention"));
    builder.Services.AddSingleton<IValidateOptions<AgentTuiSettings>, AgentTuiSettingsValidator>();
    builder.Services.AddOptions<AgentTuiSettings>()
        .Bind(builder.Configuration.GetSection("AgentTui"))
        .ValidateOnStart();

    var agentTuiSettings = builder.Configuration.GetSection("AgentTui").Get<AgentTuiSettings>()
        ?? new AgentTuiSettings();
    var agentTuiPlatform = OperatingSystem.IsWindows()
        ? AgentTuiPlatform.Windows
        : OperatingSystem.IsLinux()
            ? AgentTuiPlatform.Linux
            : OperatingSystem.IsMacOS()
                ? AgentTuiPlatform.MacOS
                : AgentTuiPlatform.Other;
    var agentTuiPathEnvironment = new AgentTuiPathEnvironment(
        agentTuiPlatform,
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Environment.GetEnvironmentVariable("XDG_DATA_HOME"),
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
    string? agentTuiKeyRingPath = null;
    try
    {
        agentTuiKeyRingPath = agentTuiSettings.ResolveKeyRingPath(agentTuiPathEnvironment);
    }
    catch (Exception exception) when (exception is InvalidOperationException
                                      or PlatformNotSupportedException)
    {
        // Managed-secret operations fail closed through the readiness guard. Wrapper-managed
        // profiles do not use the protector and remain available without a supported key path.
    }
    AgentTuiDataProtectionSetup.Configure(
        builder.Services,
        agentTuiSettings,
        agentTuiPlatform,
        agentTuiKeyRingPath,
        builder.Environment.ContentRootPath);

    // Agent registry (E02) — typed config + fail-fast validator + adapter factory
    builder.Services.AddSingleton<IValidateOptions<AgentRegistrySettings>, AgentRegistrySettingsValidator>();
    builder.Services.AddOptions<AgentRegistrySettings>()
        .Bind(builder.Configuration.GetSection("Agents"))
        .ValidateOnStart();
    builder.Services.AddSingleton<AgentRegistry>();
    builder.Services.AddSingleton<IAgentProtocolAdapterFactory, AgentProtocolAdapterFactory>();
    builder.Services.AddSingleton<IValidateOptions<OperatorSettings>, OperatorSettingsValidator>();
    builder.Services.AddOptions<OperatorSettings>()
        .Bind(builder.Configuration.GetSection("Operator"))
        .ValidateOnStart();
    builder.Services.AddSingleton<IValidateOptions<PhoneHomeRunnerSettings>, PhoneHomeRunnerSettingsValidator>();
    builder.Services.AddOptions<PhoneHomeRunnerSettings>()
        .Bind(builder.Configuration.GetSection("PhoneHomeRunner"))
        // CARD-0676 F-1: Operator:TokenPath, with PhoneHomeRunner:OperatorTokenPath as its alias.
        .Configure(o => o.OperatorTokenPath = OperatorTokenFile.ConfiguredPath(builder.Configuration))
        .ValidateOnStart();
    builder.Services.AddSingleton<PhoneHomeLaunchPolicy>();
    // CARD-0658: one-time dashboard login links and the dashboard sessions they create.
    builder.Services.AddSingleton<OperatorDashboardSessions>();
    // CARD-0604 D-15/G-21: the remote mirror seam and the spill courier. Both singletons: the
    // courier holds a one-shot body per live session, and the workspace service is stateless.
    builder.Services.AddSingleton<RemoteSpillCourier>();
    // CARD-0824 S1c: the role allow-list for slot leases, read from the options monitor at each decision.
    builder.Services.AddSingleton<WorkspaceSlotRoleGate>();
    builder.Services.AddSingleton<RefOnlyDesktopGate>();
    builder.Services.AddScoped<TaskWorkspaceContextResolver>();
    builder.Services.AddScoped<RefOnlyDesktopProvisioner>();
    builder.Services.AddScoped<RemoteWorkspaceService>();
    // CARD-0657 D-1: the pre-attribution sync the completion evaluator prepares through.
    builder.Services.AddScoped<IRemoteSettlementSync>(sp => sp.GetRequiredService<RemoteWorkspaceService>());
    builder.Services.AddHttpClient<SessionRunnerHttpClient>((sp, client) =>
    {
        var runnerSettings = sp.GetRequiredService<IOptions<SessionRunnerSettings>>().Value;
        client.Timeout = TimeSpan.FromSeconds(Math.Max(1, runnerSettings.RequestTimeoutSeconds));
    });
    builder.Services.AddSingleton<RunnerAlarmState>();
    builder.Services.AddSingleton<AlarmWakeQueue>();
    builder.Services.AddSingleton<OrchestratorInstructionsService>();
    builder.Services.AddSingleton<IOrchestratorInstructionsSignals>(sp =>
        sp.GetRequiredService<OrchestratorInstructionsService>());
    builder.Services.AddSingleton<IRunnerEligibilityObserver, CompositeRunnerEligibilityObserver>();
    builder.Services.AddHostedService<OrchestratorInstructionsHostedService>();
    builder.Services.AddSingleton<IRepositoryFenceObserver>(sp => sp.GetRequiredService<AlarmWakeQueue>());
    builder.Services.AddSingleton<IRunnerAlarmExclusion, RunnerStateAlarmExclusion>();
    builder.Services.AddSingleton<PhoneHomeRunnerDirectory>(sp => new PhoneHomeRunnerDirectory(
        sp.GetRequiredService<SessionRunnerHttpClient>(),
        sp.GetRequiredService<IOptions<PhoneHomeRunnerSettings>>(),
        sp.GetRequiredService<IServiceScopeFactory>(),
        sp.GetRequiredService<TimeProvider>(),
        sp.GetRequiredService<RemoteSpillCourier>(),
        sp.GetRequiredService<ILogger<PhoneHomeRunnerDirectory>>(),
        sp.GetService<IRunnerEligibilityObserver>()));
    builder.Services.AddHostedService(sp => sp.GetRequiredService<PhoneHomeRunnerDirectory>());
    builder.Services.AddSingleton<ISessionRunnerDirectory>(sp => sp.GetRequiredService<PhoneHomeRunnerDirectory>());
    builder.Services.AddSingleton<IRunnerEligibilitySnapshotSource>(sp => sp.GetRequiredService<PhoneHomeRunnerDirectory>());
    builder.Services.AddSingleton<ISessionRunnerClient, RoutingSessionRunnerClient>();
    // The /events SSE stream must never hit HttpClient.Timeout (a long-lived response is not a
    // slow request) — liveness is handled by runner keepalives + the client-side idle watchdog.
    builder.Services.AddHttpClient(SessionRunnerHttpClient.EventStreamClientName, client =>
    {
        client.Timeout = Timeout.InfiniteTimeSpan;
    });

    // JSON serialization — serialize enums as strings for API responses.
    // Integer tokens are rejected: a numeric modelLevel used to bind as the enum ordinal
    // (0 → Frontier, 99 → an undefined value that round-tripped as a number).
    builder.Services.ConfigureHttpJsonOptions(options =>
    {
        options.SerializerOptions.Converters.Add(
            new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false));
    });

    // Health checks (NFR21)
    var healthChecks = builder.Services.AddHealthChecks();
    if (!string.IsNullOrEmpty(applicationPostgres.ConnectionString))
    {
        healthChecks.AddNpgSql(applicationPostgres.ConnectionString, name: "postgresql");
    }

    // ICurrentUser — scoped, resolved by CurrentUserMiddleware per request
    builder.Services.AddScoped<ICurrentUser>(sp =>
    {
        var httpContextAccessor = sp.GetRequiredService<IHttpContextAccessor>();
        var currentUser = httpContextAccessor.HttpContext?.Items["CurrentUser"] as ICurrentUser;
        return currentUser ?? throw new InvalidOperationException(
            "ICurrentUser not available. Ensure CurrentUserMiddleware is registered in the pipeline.");
    });
    builder.Services.AddHttpContextAccessor();

    // Application services
    builder.Services.AddScoped<WorkflowTemplateService>();
    builder.Services.AddScoped<WorkspaceHookService>();
    builder.Services.AddScoped<AgentSessionService>();
    builder.Services.AddScoped<AgentSessionLaunchComposer>();
    // Cancel/escalate on a delegated task must actually stop the delegate, not just relabel the row.
    builder.Services.AddScoped<IDelegateSessionStopper>(sp => sp.GetRequiredService<AgentSessionService>());
    builder.Services.AddScoped<RunAttemptStallDetector>();
    builder.Services.AddScoped<OrchestratorService>();
    builder.Services.AddScoped<ExternalTrackerSyncService>();
    // Delegated agent tasks (feature 007). The reply service is a SINGLETON because the runtime's
    // transcript observer (itself a singleton) calls it on every turn-end; it opens its own scope.
    builder.Services.AddSingleton<DelegationWorkspaceResolver>();
    // CARD-0063: each repo's antiphon.areas.json. A SINGLETON so its per-path, mtime-keyed cache
    // survives between the dispatcher's 5 s scopes; it can never fail a dispatch (a missing or
    // malformed map degrades to "no names known").
    builder.Services.AddSingleton<AreaMapLoader>();
    builder.Services.AddScoped<DelegationWorktreeService>();
    builder.Services.AddScoped<AgentTaskWorktreeBaseResolver>();
    builder.Services.AddScoped<CardSiblingInspectionService>();
    builder.Services.AddSingleton<CardSiblingInspectionQueue>();
    builder.Services.AddHostedService<CardSiblingInspectionHostedService>();
    builder.Services.AddScoped<DispatchBaseWarningIntentService>();
    builder.Services.AddScoped<DelegationOpenGate>();
    builder.Services.AddScoped<WorktreeHealthService>();
    builder.Services.AddScoped<InterimVerificationPolicy>();
    builder.Services.AddScoped<RunnerDefaultSettingsService>();
    builder.Services.AddScoped<DispatchConcurrencySettingsService>();
    builder.Services.AddScoped<AgentTaskService>();
    builder.Services.Configure<TerminalRunnerSeatReleaseOptions>(
        builder.Configuration.GetSection(TerminalRunnerSeatReleaseOptions.SectionName));
    builder.Services.AddSingleton<TerminalRunnerSeatReleasePolicy>();
    builder.Services.AddSingleton<TerminalRunnerSeatDiscoveryState>();
    builder.Services.AddScoped<TerminalRunnerSeatReleaseService>();
    builder.Services.Configure<BlockedTaskParkingOptions>(
        builder.Configuration.GetSection(BlockedTaskParkingOptions.SectionName));
    builder.Services.AddScoped<BlockedTaskParkingService>();
    builder.Services.AddScoped<LocalTaskParkPublisher>();
    builder.Services.AddScoped<TaskParkPublicationService>();
    builder.Services.AddScoped<BlockedTaskSyncRecoveryService>();
    builder.Services.AddScoped<SettlementSyncRecoveryService>();
    builder.Services.AddScoped<AgentTaskInputService>();
    builder.Services.AddScoped<AgentTaskDecisionQuestionService>();
    builder.Services.AddScoped<SourceLandingAdmission>();
    // CARD-0604 D-19 (Cut B): where a Mutation's verification snapshot physically lives. The
    // directory resolves by the TASK's runner id, so a server2-bound Mutation never has its
    // custody, restoration or removal answered by the desktop filesystem (G-33, G-38).
    builder.Services.AddScoped<IVerificationWorkspace, Antiphon.Server.Infrastructure.Git.LocalVerificationWorkspace>();
    builder.Services.AddScoped<IVerificationWorkspaceDirectory,
        Antiphon.Server.Infrastructure.Agents.SessionRunner.VerificationWorkspaceDirectory>();
    builder.Services.AddScoped<VerificationExecutionService>();
    builder.Services.AddScoped<VerificationCleanupService>();
    builder.Services.AddScoped<AgentTaskPipelineStatusService>();
    builder.Services.AddScoped<HostBudgetService>();
    builder.Services.AddScoped<KeepSixShortfall>();
    builder.Services.AddScoped<CallerWakeService>();
    builder.Services.AddScoped<KeepSixService>();
    builder.Services.AddScoped<OrchestratorInstructionsSnapshotBuilder>();
    builder.Services.AddSingleton<AgentTaskLandQueue>();
    builder.Services.AddSingleton<ILandingGit, LandingGit>();
    builder.Services.AddSingleton<RepositoryChildJournalInspector>();
    builder.Services.AddScoped<IRunnerAlarmNotifier, QueueRunnerAlarmNotifier>();
    builder.Services.AddScoped<RunnerAlarmCoordinator>();
    builder.Services.AddSingleton<ILandWorkspace, LandWorkspace>();
    // CARD-0666: a caller start SHA only origin has is fetched at create, never in the dispatch claim.
    builder.Services.AddSingleton<StartRefAvailability>();
    builder.Services.AddSingleton<ITaskProgressGit, TaskProgressGit>();
    builder.Services.AddScoped<TaskCompletionProgressService>();
    builder.Services.AddSingleton<IWorktreeRemovalEvidence, WorktreeRemovalEvidence>();
    builder.Services.AddOptions<WorktreeLockSettings>().Bind(builder.Configuration.GetSection("WorktreeLockDiagnostics"));
    builder.Services.AddSingleton<IValidateOptions<WorktreeLockSettings>, WorktreeLockSettingsValidator>();
    builder.Services.AddSingleton<WorktreeNativeIO>();
    builder.Services.AddSingleton<WorktreeDiagnosticIO>();
    builder.Services.AddSingleton<IWorktreeLockDiagnostics, WindowsWorktreeLockDiagnostics>();
    builder.Services.AddSingleton<IWorktreeDeleteAccessProbe, WindowsWorktreeDeleteAccessProbe>();
    builder.Services.AddSingleton<IWorktreeCleanupJournal, WorktreeCleanupJournal>();
    builder.Services.AddSingleton<WorktreeGuardedCleanup>();
    // CARD-0665 S2: every guarded removal classifies ignored content. CARD-1446 S4a: evidence is copied,
    // byte-verified, under WorktreeCleanup:RetainedEvidenceRoot before the tree is removed.
    builder.Services.AddSingleton<WorktreeIgnoredContentClassifier>();
    builder.Services.AddSingleton<IWorktreeEvidenceRetention, FileSystemEvidenceRetention>();
    builder.Services.AddSingleton<WorktreeIgnoredContentGate>();
    builder.Services.AddSingleton<GuardedWorktreeRemoval>();
    builder.Services.AddSingleton<IRepositoryMutationLease>(sp => new RepositoryMutationLease(
        sp.GetRequiredService<ILandingGit>(),
        sp.GetService<IRepositoryFenceObserver>(),
        sp.GetRequiredService<RepositoryLeaseWaiters>()));
    // CARD-0672 D-2: the dispatch-first turnstile shared by the dispatcher and the land service.
    builder.Services.AddSingleton<RepositoryLeaseWaiters>();
    builder.Services.AddScoped<AgentTaskLandingState>();
    builder.Services.AddScoped<AgentTaskLandService>();
    builder.Services.AddScoped<AgentTaskLandNotificationService>();
    // CARD-0747: operator sweep that settles aged terminal notes (dry run unless apply).
    builder.Services.AddScoped<LandNoteExpirySweepService>();
    // CARD-1121: process-local negative receipt-scan proofs; a restart starts empty.
    builder.Services.AddSingleton<LandReceiptScanCache>();
    builder.Services.AddScoped<AgentTaskLandMonitorService>();
    builder.Services.AddSingleton<LandDeliveryBoundary>();
    builder.Services.AddScoped<AgentTaskLandingProtocol>();
    // CARD-0589 S4: the land verifier holds a host build slot from the local session runner.
    builder.Services.Configure<LandingSettings>(builder.Configuration.GetSection("Landing"));
    builder.Services.AddSingleton<IBuildSlotGate, SessionRunnerBuildSlotGate>();
    builder.Services.AddSingleton<ILandExecutionLease, LandExecutionLease>();
    builder.Services.AddSingleton<LandVerificationArtifacts>();
    builder.Services.AddSingleton<ILandingVerifier, LandingVerifier>();
    // CARD-1470/1467: the verifier's live memory-floor wait, read by the land status.
    builder.Services.AddSingleton<LandVerificationWaits>();
    builder.Services.AddScoped<StageOutcomeService>();
    // CARD-0140 S3: AgentTuiLaunchResolver is already AddScoped below; the dispatcher's optional
    // constructor parameter picks it up so a pinned standing agent launches from its own profile.
    builder.Services.AddScoped<AgentTaskDispatcher>();
    builder.Services.AddSingleton<AgentTaskReplyService>();
    builder.Services.AddScoped<ReviewEvidenceBindingService>();
    builder.Services.AddScoped<ReviewEvidenceRecoveryService>();
    builder.Services.AddOptions<CheckpointReceiptSettings>()
        .Bind(builder.Configuration.GetSection("CheckpointReceipts"));
    builder.Services.AddScoped<ICheckpointReceiptValidator, Antiphon.Server.Infrastructure.Verification.CheckpointReceiptValidator>();
    builder.Services.AddScoped<ReviewEvidenceCorrectionService>();
    builder.Services.AddScoped<PipelineHandoffActionService>();
    // Scheduled check-ins on a running delegate (CARD-0047). The probe is read-only by
    // construction — see its constructor; the queue is the hand-off that keeps the dispatcher's
    // 5 s tick from ever waiting on a check.
    builder.Services.AddScoped<DelegateCheckProbe>();
    builder.Services.AddSingleton<AgentTaskCheckQueue>();
    builder.Services.AddScoped<AgentTaskCheckService>();
    builder.Services.AddSingleton<ScheduleFireQueue>();
    builder.Services.AddScoped<ScheduleService>();
    // The standing specialist that interprets a check's bundle (CARD-0047 slice 4). Provisioning is
    // idempotent and self-healing, so it is safe to call at startup and again from any check.
    builder.Services.AddScoped<CheckInterpreterProvisioner>();
    // The standing specialist that titles untitled tasks and labels unlabelled cards (CARD-0352).
    // Same substrate as the check interpreter. Job 1 (auto-title) and job 2 (auto-label) drain
    // DiagnoseQueue; the sweep enqueues card requests onto it.
    builder.Services.AddScoped<DiagnoseProvisioner>();
    builder.Services.AddSingleton<DiagnoseQueue>();
    // The standing specialist that distils a finished delegate report (CARD-0330). Same
    // substrate as the check interpreter. S3 wires the queue and hosted service.
    builder.Services.AddScoped<OutputDistillerProvisioner>();
    builder.Services.AddSingleton<OutputDistillationQueue>();
    builder.Services.AddSingleton<CompletionNoteFlushQueue>();
    builder.Services.AddSingleton<SpecialistFailureQueue>();
    builder.Services.AddScoped<OutputDistillationService>();
    builder.Services.AddScoped<DiagnoseService>();
    builder.Services.AddScoped<CardDiagnosisSweep>();
    // The "what is stuck" projection (CARD-0035). Read-only — every verb it names is an endpoint
    // that already exists, and it is scoped because it is one query burst per request.
    builder.Services.AddScoped<AttentionService>();
    builder.Services.AddSingleton<AttentionSummaryCache>();
    // The home-rail projection over cards and unbound delegations (CARD-0002). Read-only —
    // bound tasks nest as a card's worker line; stuckness stays AttentionService.
    builder.Services.AddScoped<HomeTaskService>();
    builder.Services.AddSingleton<IResettableCache>(sp => sp.GetRequiredService<AttentionSummaryCache>());
    builder.Services.AddScoped<DiagnosticsBundleService>();
    // The read-only projection over the plan files in the repo (mobile-thread spec §D1). A
    // singleton because its 30s catalog cache is the whole point — a phone polling a thread must
    // not stat two dozen files per tap.
    builder.Services.AddSingleton<PlanCatalogService>();
    builder.Services.AddSingleton<IResettableCache>(sp => sp.GetRequiredService<PlanCatalogService>());
    builder.Services.AddScoped<RetryScheduler>();
    builder.Services.AddSingleton<OrchestratorControlState>();
    builder.Services.AddSingleton<AgentSessionLaunchQueue>();
    builder.Services.AddSingleton<ILaunchOwnership>(sp => sp.GetRequiredService<AgentSessionLaunchQueue>());
    builder.Services.AddSingleton<ILaunchDrain>(sp => sp.GetRequiredService<AgentSessionLaunchQueue>());
    builder.Services.AddSingleton<OperatorShutdownCoordinator>();
    builder.Services.AddScoped<LlmProviderService>();
    builder.Services.AddScoped<ProjectService>();
    builder.Services.AddScoped<PipelineDefinitionService>();
    builder.Services.AddScoped<PipelineResolution>();
    builder.Services.AddSingleton<OrchestratorWorkspaceFactGatherer>();
    builder.Services.AddSingleton<IOrchestratorWorkspaceProbe>(sp => sp.GetRequiredService<OrchestratorWorkspaceFactGatherer>());
    builder.Services.AddScoped<OrchestratorWorkspaceWarningService>();
    builder.Services.AddScoped<ProjectSetupService>();
    builder.Services.AddScoped<BoardService>();
    builder.Services.AddScoped<CardTaskSettlement>();
    builder.Services.AddScoped<CardService>();
    builder.Services.AddScoped<IScheduledCardActions>(sp => sp.GetRequiredService<CardService>());
    builder.Services.AddSingleton<CardTaskFileSyncGate>();
    builder.Services.AddSingleton<CardFileBoardLookup>();
    builder.Services.AddSingleton<CardFilePreCommitSweep>();
    builder.Services.AddScoped<CardTaskFileService>();
    builder.Services.AddScoped<Antiphon.Server.Application.Interfaces.ICardFileRepository, Antiphon.Server.Infrastructure.Git.CardFileRepository>();
    builder.Services.AddScoped<CardCommentService>();
    // One card's work gathered from the four places it is recorded, correlated by the identifier
    // everything already cites. Read-only; scoped because it is one query burst per request.
    builder.Services.AddScoped<CardThreadService>();
    builder.Services.AddScoped<CardWorkflowRunFactory>();
    builder.Services.AddScoped<AgentService>();
    builder.Services.AddScoped<IAgentPinnedInstructionReconciler, NoOpAgentPinnedInstructionReconciler>();
    builder.Services.AddScoped<AgentPinnedInstructionService>();
    builder.Services.AddScoped<AgentControlService>();
    builder.Services.AddSingleton<CheckCompactionContinuationGate>();
    builder.Services.AddScoped<CheckCompactionBoundary>();
    builder.Services.AddScoped<ICompactionContinuationResume>(sp => sp.GetRequiredService<AgentControlService>());
    builder.Services.AddScoped<CheckCompactionContinuationService>();
    builder.Services.AddScoped<LegacyCheckNotePublicationService>();
    // The CLAUDE.md floor every agent's working directory carries (CARD-0059). Singleton: it holds no
    // state, touches no database and its only dependency is a logger. Idempotent and never-clobbering,
    // so calling it on every create and every launch costs a comparison when nothing has changed.
    builder.Services.AddSingleton<AgentWorkspaceProvisioner>();
    builder.Services.AddScoped<AgentDraftService>();
    builder.Services.AddScoped<CardReviewService>();
    builder.Services.AddSingleton<MentionScanner>();
    builder.Services.AddScoped<AgentChannelService>();
    builder.Services.AddSingleton<AgentMentionRouter>();
    builder.Services.AddSingleton<WatchdogMatcher>();
    builder.Services.AddSingleton<WatchdogCooldownStore>();
    builder.Services.AddScoped<WatchdogService>();
    builder.Services.AddScoped<SessionReconciliationService>();
    builder.Services.AddScoped<CardWorkTransitionService>();
    builder.Services.AddScoped<ParkedMessageSweepService>();
    ZombieCensusRegistration.AddProcessCensus(builder.Services);
    builder.Services.AddSingleton<ZombieCensusState>();
    builder.Services.AddScoped<ZombieCensusService>();
    builder.Services.AddScoped<ZombieCensusJob>();
    builder.Services.AddScoped<WorktreeResidueSweepService>();
    builder.Services.AddScoped<AbandonedLandingReconciler>();
    builder.Services.AddScoped<WorktreeResidueJob>();
    builder.Services.AddSingleton<RunnerWorktreeRetentionTicks>();
    // CARD-1804 (A-2): host stop waits for a running one-shot execute tick.
    builder.Services.AddHostedService(provider => provider.GetRequiredService<RunnerWorktreeRetentionTicks>());
    builder.Services.AddScoped<RunnerWorktreeRetentionService>();
    builder.Services.AddScoped<RunnerWorktreeRetentionJob>();
    builder.Services.AddScoped<IRunnerBranchRefs, PhoneHomeRunnerBranchRefs>();
    builder.Services.AddScoped<PublishedBranchDeletionService>();
    builder.Services.AddScoped<PublishedBranchDeletionJob>();
    builder.Services.AddScoped<DesktopLegacyReleasePolicyService>();
    builder.Services.AddScoped<DesktopLegacyReleasePolicyJob>();
    builder.Services.AddScoped<RunnerSlotReconcileJob>();
    builder.Services.AddScoped<RunnerRetireJob>();
    builder.Services.AddScoped<IWorkspaceReservationJournal, WorkspaceReservationJournal>();
    builder.Services.AddScoped<IRetirementCommandJournal, RetirementCommandJournal>();
    builder.Services.AddScoped<WorkspaceUseAdmission>();
    builder.Services.AddScoped<TaskWorktreeRetirementService>();
    builder.Services.AddScoped<AgentSupervisorService>();
    builder.Services.AddScoped<HerdrSupervisionStateService>();
    builder.Services.AddScoped<IAgentIncidentRecorder>(sp => sp.GetRequiredService<AgentSupervisorService>());
    builder.Services.AddScoped<AppHostWatchdogStateAttentionService>();
    builder.Services.AddScoped<ChannelIngressIncidentService>();
    // CARD-1654: the task-prune scan cursor outlives one sweep scope.
    builder.Services.AddSingleton<DataRetentionTaskCursor>();
    builder.Services.AddScoped<DataRetentionService>();
    builder.Services.AddScoped<SessionHealthService>();
    builder.Services.AddScoped<RemoteControlRecoveryService>();
    builder.Services.AddScoped<RemoteControlModalWatchService>();
    builder.Services.AddScoped<Antiphon.Server.Application.Interfaces.ISessionHealthActions,
        Antiphon.Server.Infrastructure.Supervision.SessionHealthActions>();
    builder.Services.AddSingleton<Antiphon.Server.Application.Interfaces.IRcBridgeProbe,
        Antiphon.Server.Infrastructure.Supervision.WindowsRcBridgeProbe>();
    builder.Services.AddSingleton<SessionHealthStateStore>();
    builder.Services.AddScoped<Antiphon.Server.Application.Interfaces.IAlertService, AlertService>();
    builder.Services.AddScoped<Antiphon.Server.Application.Interfaces.IAlertRouter, ChannelAlertRouter>();
    builder.Services.AddScoped<AlertDigestFlusher>();
    builder.Services.AddSingleton<AlertThrottle>();
    builder.Services.AddSingleton<RunnerReachabilityState>();
    // Singleton because SessionReconciliationService is scoped — a per-sweep flap counter would
    // reset every 15s and bound nothing (CARD-0056).
    builder.Services.AddSingleton<SessionReAdoptionState>();
    builder.Services.AddSingleton<SessionGenerationCompatState>();
    builder.Services.AddSingleton<HerdrPendingAlertState>();
    // CARD-0102 / coverage plan P0-3: the pty-host census the reconciliation sweep reports on.
    // Singletons for the same reason SessionReAdoptionState is one - the dedup window is per
    // server uptime, and the probe holds no state at all.
    builder.Services.AddSingleton<IPtyHostCensusProbe, PtyHostCensusProbe>();
    builder.Services.AddSingleton<PtyHostCensusAlertState>();
    // Same reason, for the dead-session sweep's grace clock: AgentTaskDispatcher is scoped, so a
    // per-tick map would restart the window every 5s and never fire (CARD-0021).
    builder.Services.AddSingleton<DeadSessionFirstSeenState>();
    // CARD-0633 D-3: which sweeps are still running on an abandoned owned scope. Its presence is
    // also what arms owned-scope sweeps (and abandonment) at all; see RunSweepAsync.
    builder.Services.AddSingleton<SweepInFlightState>();
    // CARD-0633 D-4: runner-bound remote preparation runs here, off the serial dispatch tick.
    builder.Services.AddSingleton<RemoteWorkspacePreparer>();
    // CARD-0824 S1: the workspace slot release reconciler (inert unless Delegation:WorkspaceSlotsEnabled).
    builder.Services.AddScoped<WorkspaceSlotReleaseService>();
    builder.Services.AddHostedService<WorkspaceSlotReleaseHostedService>();
    // CARD-0299 S2: skip FailDeadSessionTasksAsync while a boot-wedge relaunch is in flight.
    builder.Services.AddSingleton<BootWedgeRelaunchState>();
    // CARD-0248: the deferred-report sweep's re-hand watermark. Same reason as the dead-session
    // clock — AgentTaskDispatcher is scoped, so an instance map would never suppress a tick.
    builder.Services.AddSingleton<DeferredReportSweepMarks>();
    builder.Services.AddSingleton<WorkflowDefinitionVersionGate>();
    builder.Services.AddScoped<WorkflowDefinitionLoader>();
    builder.Services.AddScoped<WorkflowEngine>();
    builder.Services.AddScoped<CascadeService>();
    // Agent execution — AgentExecutor is the real IStageExecutor; MockExecutor is available for testing.
    // To use MockExecutor instead, change the registration below.
    builder.Services.AddSingleton<ToolRegistry>();
    builder.Services.AddSingleton<LlmClientFactory>();
    builder.Services.AddScoped<IAgentDraftGenerator, AgentDraftGenerator>();
    builder.Services.AddScoped<IStageExecutor, AgentExecutor>();
    builder.Services.AddScoped<IGitService, GitService>();
    builder.Services.AddSingleton(TimeProvider.System);
    builder.Services.Configure<DbRateSettings>(builder.Configuration.GetSection(DbRateSettings.SectionName));
    builder.Services.AddSingleton(sp => new DbRateWindow(sp.GetRequiredService<IOptions<DbRateSettings>>().Value.RetentionOrDefault));
    builder.Services.AddHostedService<DbRateSampler>();
    var logicalDatabase = "default";
    if (!string.IsNullOrWhiteSpace(connectionString))
    {
        try
        {
            logicalDatabase = new NpgsqlConnectionStringBuilder(connectionString).Database ?? "default";
        }
        catch (ArgumentException)
        {
            logicalDatabase = "default";
        }
    }

    builder.Services.AddAntiphonResilience(builder.Configuration);
    builder.Services.AddSingleton(new DatabaseResilienceName(logicalDatabase));
    builder.Services.AddSingleton(sp => new DatabaseResilienceExecutor(
        sp.GetRequiredService<IServiceScopeFactory>(),
        sp.GetRequiredService<DatabaseAttemptExecutor>(),
        sp.GetRequiredService<IOptionsMonitor<ResilienceSettings>>(),
        sp.GetRequiredService<TimeProvider>(),
        sp.GetRequiredService<DatabaseResilienceName>(),
        sp.GetService<IDatabaseReadFault>(),
        sp.GetService<IDatabaseReadObserver>()));
    // Working-directory autocomplete (directory browsing + atomic dir creation).
    builder.Services.AddSingleton<System.IO.Abstractions.IFileSystem>(new System.IO.Abstractions.FileSystem());
    builder.Services.AddSingleton<IDirectoryLister, FileSystemDirectoryLister>();
    builder.Services.AddSingleton<IDriveProvider, DriveProvider>();
    builder.Services.AddSingleton<IDirectoryWriter, FileSystemDirectoryWriter>();
    builder.Services.AddSingleton<DirectoryBrowseService>();
    // Expose the browse cache for test reset (shared WebApplicationFactory keeps it alive across tests).
    builder.Services.AddSingleton<IResettableCache>(sp => sp.GetRequiredService<DirectoryBrowseService>());
    // Slash-command / skill autocomplete catalog (built-ins + ~/.claude + project .claude).
    builder.Services.AddSingleton<IClaudeConfigDirProvider, ClaudeConfigDirProvider>();
    builder.Services.AddSingleton<SlashCommandCatalogService>();
    builder.Services.AddSingleton<IResettableCache>(sp => sp.GetRequiredService<SlashCommandCatalogService>());
    builder.Services.AddSingleton<IWorktreeManager, WorktreeManager>();
    builder.Services.AddSingleton<IWorkspaceHookRunner, WorkspaceHookRunner>();
    builder.Services.AddScoped<IWorkflowFileStore, WorkflowFileStore>();
    builder.Services.AddSingleton<IFileSystemWatcher, WorkflowFileSystemWatcher>();
    builder.Services.Configure<SessionStateSettings>(builder.Configuration.GetSection("SessionState"));
    builder.Services.AddSingleton<ISessionStateLoader, SessionStateLoader>();
    builder.Services.AddSingleton<SessionStateStore>();
    // Startup barrier before any state-dependent hosted consumer.
    builder.Services.AddHostedService<Antiphon.Server.Infrastructure.Supervision.SessionStateWarmupService>();
    builder.Services.AddSingleton<AgentSessionRuntime>();
    builder.Services.AddSingleton<ProviderDialogObservationService>();
    builder.Services.AddSingleton<TaskProviderWaitReader>();
    builder.Services.AddSingleton<ProviderWaitWarningWriter>();
    builder.Services.AddSingleton<SessionRuntimeActionCoordinator>();
    builder.Services.AddSingleton<StaleWorkingTranscriptRecovery>();
    builder.Services.AddHostedService<Antiphon.Server.Infrastructure.Supervision.StaleWorkingTranscriptHostedService>();
    // Which delivery ceilings are in force, from the pseudoconsole actually serving the ptys
    // (CARD-0037). Must be registered before anything that types into a terminal.
    builder.Services.AddSingleton<PtyDeliveryProfile>();
    // CARD-0161: per-session ceilings (herdr vs pty). Composes PtyDeliveryProfile.
    builder.Services.AddSingleton<SessionDeliveryProfile>();
    builder.Services.AddSingleton<SessionMessageQueueService>();
    builder.Services.AddSingleton<IExpectationPromptSender, SessionQueueExpectationPromptSender>();
    builder.Services.AddSingleton<IExpectationCatchUp, ExpectationTranscriptCatchUp>();
    builder.Services.AddScoped<ExpectationObservationAdapter>();
    builder.Services.AddScoped<ExpectationLedger>();
    builder.Services.AddScoped<ExpectationWatchdogService>(sp => new ExpectationWatchdogService(
        sp.GetRequiredService<AppDbContext>(), sp.GetRequiredService<ExpectationLedger>(),
        sp.GetRequiredService<TimeProvider>(),
        sp.GetRequiredService<IOptions<DelegationSettings>>().Value,
        sp.GetRequiredService<IExpectationCatchUp>(),
        sp.GetRequiredService<IOptions<SupervisionSettings>>().Value,
        sp.GetRequiredService<ExpectationTimingSettings>(),
        sp.GetRequiredService<SessionDeliveryProfile>(),
        sp.GetRequiredService<IOptions<RetentionSettings>>().Value));
    builder.Services.AddScoped<ExpectationNudgeDeliveryService>();
    builder.Services.AddScoped<ExpectationResponseService>();
    builder.Services.AddScoped<ExpectationOperatorDeliveryService>();
    builder.Services.AddScoped<ExpectationWatchdogStatusService>();
    builder.Services.AddTransient<ExpectationWatchdogJob>();
    builder.Services.AddTransient<Antiphon.Server.Infrastructure.Agents.KeepSixReminderJob>();
    // CARD-0082 S3: idle auto-compact sweep. Singleton because the in-memory per-session attempt
    // stamp has to survive the supervisor hosted service's per-tick scope.
    builder.Services.AddSingleton<ContextCompactionService>();
    // CARD-0334 S2: idle-boundary relaunch when standing instructions drifted. Singleton for
    // the same reason as compaction — the in-memory per-agent cooldown stamp has to survive
    // the supervisor hosted service's per-tick scope.
    builder.Services.AddSingleton<PolicyRefreshService>();
    builder.Services.AddSingleton<SubscriptionUsageMonitorService>();
    builder.Services.AddScoped<SubscriptionUsageReader>();
    builder.Services.AddScoped<SubscriptionQuotaGate>();
    builder.Services.AddScoped<ModelAvailability>();
    builder.Services.AddScoped<IModelAvailability>(sp => sp.GetRequiredService<ModelAvailability>());
    // CARD-0305: per-card/stage routing pins. Scoped like the availability reader it hands off to.
    builder.Services.AddScoped<RoutingPinService>();
    // CARD-0097: GET /api/role-policy reads RolePolicy beside the stage pins.
    builder.Services.AddScoped<RolePolicyReadService>();
    builder.Services.AddScoped<StandingSpecialistRoutingService>();
    builder.Services.AddScoped<StandingSpecialistSeatService>();
    builder.Services.AddScoped<StandingSpecialistHealthService>();
builder.Services.AddScoped<ISpecialistExecutionEvidenceReader, SpecialistExecutionEvidenceReader>();
builder.Services.AddScoped<SpecialistRequestService>();
builder.Services.AddHostedService<Antiphon.Server.Infrastructure.Supervision.SpecialistRequestHostedService>();
    // CARD-0090: complexity chains. Scoped like the pin/availability readers the walker consumes.
    builder.Services.AddScoped<ComplexityRoutingService>();
    builder.Services.AddScoped<ComplexityChainService>();
    // CARD-0072 S5a: durable API-error retry. Singleton for the same reason as compaction —
    // the supervisor hosted service is a singleton and this is the action it calls.
    builder.Services.AddSingleton<ApiErrorRecoveryService>();
    builder.Services.AddSingleton<CapacityRecoveryService>();
    // CARD-0162: herdr status corroboration (Warning-only; never kills/retypes).
    builder.Services.AddSingleton<HerdrStatusCorroborationService>();
    // CARD-0247 S3: orchestrator investigation detection (Warning-only; never kills/retypes).
    builder.Services.AddSingleton<OrchestratorInvestigationSweepService>();
    // CARD-0292 S4: swallowed-input watchdog (detection only; never kills/types/Escs).
    builder.Services.AddSingleton<QueuedInputWatchdogService>();
    // CARD-0312 S3: the boot-reply watch's sweep (rung 5 of the delivery evidence ladder). Sends
    // nothing — it resolves a watch a launch already armed. Never a periodic probe.
    builder.Services.AddSingleton<BootReplyWatchdogService>();
    // Compaction recovery (incident + workspace re-read note); dispatched lazily from the runtime
    // on CompactBoundary transcript entries.
    builder.Services.AddSingleton<CompactionRecoveryService>();
    builder.Services.AddOptions<Antiphon.SessionRunner.Contracts.GrokRulesSettings>()
        .Bind(builder.Configuration.GetSection("GrokRules"))
        .Validate(s => s.MaxFileBytes > 0 && s.InitializationTimeoutSeconds > 0 && s.RefreshTimeoutSeconds > 0,
            "GrokRules settings must be positive.").ValidateOnStart();
    builder.Services.AddSingleton<GrokRulesRefreshService>();
    builder.Services.AddHostedService<GrokRulesRecoveryHostedService>();
    builder.Services.AddSingleton<TranscriptBindingIncidentService>();
    // Same-sender inbound debounce for the channel bridge (host-constructed service — an
    // unregistered dependency here fails at startup, not at first message).
    builder.Services.AddSingleton<ChannelInboundDebouncer>();
    builder.Services.AddSingleton<ChannelInboundWakeSignal>();

    // Channel bridge: external chats (Telegram via the messaging gateway; more providers later) mapped
    // to agents. The Kafka client + reply dispatcher are always registered (construction is lazy and
    // connection-free); the consuming hosted service only runs when ChannelBridge:Enabled is true.
    builder.Services.AddSingleton<IValidateOptions<ChannelBridgeSettings>, ChannelBridgeSettingsValidator>();
    builder.Services.AddOptions<ChannelBridgeSettings>()
        .Bind(builder.Configuration.GetSection(ChannelBridgeSettings.SectionName))
        .ValidateOnStart();
    builder.Services.AddSingleton<IValidateOptions<ChannelOutboundSettings>, ChannelOutboundSettingsValidator>();
    builder.Services.AddOptions<ChannelOutboundSettings>()
        .Bind(builder.Configuration.GetSection(ChannelOutboundSettings.SectionName))
        .ValidateOnStart();
    builder.Services.AddAntiphonMessaging(builder.Configuration);
    builder.Services.AddScoped<ChatChannelService>();
    builder.Services.AddScoped<ChannelOutboundService>();
    if (builder.Configuration.GetValue<bool>("ChannelOutbound:UnifiedRecoveryEnabled"))
    {
        builder.Services.AddSingleton<IChannelReplyAttachmentReader, Antiphon.Server.Infrastructure.Files.ChannelReplyAttachmentReader>();
        builder.Services.AddScoped<ChannelReplyPreparation>();
        builder.Services.AddSingleton<ChannelOutboundDiscoveryService>();
    }
    builder.Services.AddScoped<OutboundConversionTaskRunner>();
    builder.Services.AddScoped<ChannelOutboundDeliveryPump>();
    builder.Services.AddSingleton<ChannelOutboundWorkCursor>();
    builder.Services.AddScoped<ChannelOutboundFailureRecorder>();
    builder.Services.AddHostedService<ChannelOutboundHostedService>();
    builder.Services.AddSingleton<IChannelOutboundFileStore, Antiphon.Server.Infrastructure.Files.ChannelOutboundFileStore>();
    builder.Services.AddSingleton<ChannelReplyDispatcher>();
    builder.Services.AddSingleton<GitProcessGate>(sp =>
        new GitProcessGate(Math.Max(1, sp.GetRequiredService<IOptions<GitSettings>>().Value.MaxConcurrentProcesses)));
    builder.Services.AddSingleton<GitWorkspaceService>();
    builder.Services.AddSingleton<GatedCommitService>();
    builder.Services.AddSingleton<IAgentReportStore, Antiphon.Server.Infrastructure.Files.AgentReportStore>();
    builder.Services.AddSingleton<DeliverableBundleService>();
    builder.Services.AddMemoryCache();
    builder.Services.AddSingleton<ProjectReadinessCache>();
    builder.Services.AddSingleton<IResettableCache>(sp => sp.GetRequiredService<ProjectReadinessCache>());
    // CARD-0085: positive-evidence gate before a zero-transcript Failed. Singleton — no DB of
    // its own; the dispatcher (scoped) calls it with the task + session it already loaded.
    builder.Services.AddOptions<DelegateBindRefusalRecoverySettings>();
    builder.Services.AddSingleton<DelegateBindRefusalRecovery>();
    // Workspace switcher lookups (repo root / branch / worktree list), TTL-cached.
    builder.Services.AddSingleton<WorkspaceInfoService>();
    builder.Services.AddSingleton<IResettableCache>(sp => sp.GetRequiredService<WorkspaceInfoService>());
    builder.Services.AddScoped<AgentFilesService>();
    builder.Services.AddScoped<IWorkspaceProgressProbe>(sp => sp.GetRequiredService<AgentFilesService>());
    builder.Services.AddScoped<AgentReviewCheckpointService>();
    builder.Services.AddScoped<ReviewThreadService>();
    builder.Services.AddSingleton<ReviewReplyDispatcher>();
    if (builder.Configuration.GetValue<bool>($"{ChannelBridgeSettings.SectionName}:Enabled"))
    {
        builder.Services.AddHostedService<ChannelBridgeService>();
        builder.Services.AddHostedService<Antiphon.Server.Infrastructure.Messaging.InboundUnconsumedEventConsumer>();
    }
    builder.Services.AddScoped<AuditService>();
    builder.Services.AddScoped<IAuditService>(sp => sp.GetRequiredService<AuditService>());
    builder.Services.AddSingleton<AgentTuiRunnerCatalog>();
    builder.Services.AddSingleton<AgentTuiMetrics>();
    builder.Services.AddSingleton<AgentTuiSecretIdempotencyCache>();
    builder.Services.AddSingleton<RunnerProcessReaper>();
    builder.Services.AddHostedService(provider => provider.GetRequiredService<RunnerProcessReaper>());
    builder.Services.AddSingleton<IRunnerProcessProbe, RunnerProcessProbe>();
    builder.Services.AddSingleton<AgentTuiOperationCoordinator>();
    builder.Services.AddScoped<AgentTuiProfileService>();
    builder.Services.AddScoped<AgentTuiProfileImporter>();
    builder.Services.AddScoped<AgentTuiSecretMigrator>();
    builder.Services.AddScoped<AgentTuiLaunchResolver>();
    // CARD-0106: API key store CRUD. The protector itself is registered by
    // AgentTuiDataProtectionSetup.Configure, alongside the key ring both stores share.
    builder.Services.AddScoped<ApiKeyService>();
    builder.Services.AddScoped<DelegationCapabilityService>();
    // CARD-0106 S2: launch-time placeholder resolution. Scoped, because it reads the key store.
    builder.Services.AddScoped<ApiKeyEnvResolver>();
    // CARD-0166 S2: tracker token_key -> ApiKeys resolution (project then global), env-var fallback.
    builder.Services.AddScoped<TrackerTokenResolver>();
    // CARD-0347: per-card close/reopen state push, shared with the bidirectional run.
    builder.Services.AddScoped<TrackerCardStatePushService>();
    // CARD-0166 S4+: bidirectional sync (never on the orchestrator tick — trigger endpoints in S7).
    builder.Services.AddScoped<TrackerBidirectionalSyncService>();
    // CARD-0171: opt-in change summary to the board's tracker.notify_channel, after a sync commits.
    builder.Services.AddScoped<TrackerSyncNotifier>();
    builder.Services.AddScoped<AwayDigestProjection>();
    builder.Services.AddScoped<AwayDigestNotifier>();
    builder.Services.AddScoped<BlockedTaskNotifier>();
    builder.Services.AddScoped<BlockedSeatEscalationNotifier>();
    builder.Services.AddScoped<DecisionCardNotifier>();
    builder.Services.AddScoped<IncidentPageNotifier>();
    builder.Services.AddScoped<HerdrPaneDisposalService>();
    builder.Services.AddOptions<HerdrLabelFollowSettings>().Bind(builder.Configuration.GetSection("HerdrLabelFollow"))
        .Validate(s => s.SweepPeriodSeconds > 0, "SweepPeriodSeconds must be positive").ValidateOnStart();
    builder.Services.AddScoped<HerdrLabelFollowService>();
    builder.Services.AddHostedService<HerdrLabelFollowHostedService>();
    builder.Services.AddScoped<IHerdrPaneDisposalOwnership, HerdrPaneDisposalOwnership>();
    builder.Services.AddScoped<CostTrackingService>();
    builder.Services.AddScoped<FeatureStatusService>();

    // GitHub integration (FR59-FR64) — feature-flagged per project
    builder.Services.AddHttpClient<IGitHubService, GitHubService>();
    // Review engine: runs, findings, gates, workflow graph and decision chains.
    builder.Services.AddSingleton<ReviewWorkflowService>();
    builder.Services.AddScoped(sp =>
    {
        var http = sp.GetRequiredService<IHttpContextAccessor>().HttpContext;
        return ReviewViewer.Resolve(
            sp.GetRequiredService<IOptions<ReviewSettings>>().Value,
            http?.Request.Headers[ReviewViewer.HeaderName].ToString(),
            sp.GetRequiredService<ICurrentUser>().UserName,
            http?.User);
    });
    // Sign-in with GitHub (Review:Auth): the OAuth web flow, and each person's access to the reviewed repos.
    builder.Services.AddHttpClient<IGitHubSignIn, GitHubSignInClient>();
    builder.Services.AddScoped<IReviewRepoAccess, GitHubReviewRepoAccess>();
    builder.Services.AddScoped<ReviewSignInService>();
    builder.Services.AddScoped<ReviewService>();
    builder.Services.AddScoped<ReviewDemoSeeder>();
    builder.Services.AddScoped<DecisionChain>();
    builder.Services.AddHttpClient<JevSystemOneClient>();
    builder.Services.AddTransient<IDecisionModel>(sp => sp.GetRequiredService<JevSystemOneClient>());
    builder.Services.AddSingleton<IDecisionModel, StandingSeatDecisionModel>();
    // Completion providers (design 7.2): OpenAI-compatible chat (LiteLLM), the Anthropic Messages API and a
    // delegate seat. The chain's own budget times each call, so the HTTP clients never time out first.
    builder.Services.AddHttpClient<OpenAiChatCompletionModel>(c => c.Timeout = System.Threading.Timeout.InfiniteTimeSpan);
    builder.Services.AddTransient<ICompletionModel>(sp => sp.GetRequiredService<OpenAiChatCompletionModel>());
    builder.Services.AddHttpClient<AnthropicMessagesCompletionModel>(c => c.Timeout = System.Threading.Timeout.InfiniteTimeSpan);
    builder.Services.AddTransient<ICompletionModel>(sp => sp.GetRequiredService<AnthropicMessagesCompletionModel>());
    builder.Services.AddScoped<ICompletionModel, DelegationCompletionModel>();
    // One-shot claude -p on the local Claude Code sign-in (dialect claude-cli, no key; Review:Agents:Cli:Command).
    builder.Services.AddSingleton<IClaudeCli, ClaudeCliProcess>();
    builder.Services.AddSingleton<ICompletionModel, ClaudeCliCompletionModel>();
    builder.Services.AddSingleton<IDecisionModel, ClaudeCliDecisionModel>();
    builder.Services.AddScoped<CompletionChain>();
    // Reviewers (design 4.7, Review:Agents): read-only Review delegate tasks in a worktree at the head, or with
    // Review:Agents:Transport = cli, one-shot claude -p on this server in a detached worktree (no session runner).
    builder.Services.AddScoped<IReviewTaskGateway, AgentTaskReviewGateway>();
    builder.Services.AddSingleton<IReviewGitCredentials, GitHubReviewGitCredentials>();
    builder.Services.AddSingleton<IReviewCheckout, GitReviewCheckout>();
    builder.Services.AddSingleton<CliReviewAgentRunner>();
    builder.Services.AddScoped<DelegationReviewAgentRunner>();
    // Not a factory returning the singleton: a scope disposes what its factory returns, which cancelled
    // every running claude -p reviewer at the end of each executor pass (SelectedReviewAgentRunner).
    builder.Services.AddScoped<IReviewAgentRunner, SelectedReviewAgentRunner>();
    // Review engine code hosts (design 8): GitHub over REST with a PAT, and local git.
    builder.Services.AddSingleton<CodeHostResponseCache>();
    builder.Services.AddSingleton<IResettableCache>(sp => sp.GetRequiredService<CodeHostResponseCache>());
    builder.Services.AddSingleton<GitHubAppTokens>();
    builder.Services.AddHttpClient<GitHubCodeHost>();
    builder.Services.AddTransient<ICodeHost>(sp => sp.GetRequiredService<GitHubCodeHost>());
    builder.Services.AddSingleton<ICodeHost, LocalGitCodeHost>();
    builder.Services.AddScoped<CodeHostRouter>();
    builder.Services.AddScoped<ReviewIntake>();
    // The "New review" text box (POST /api/review-runs/resolve, Review:Intake): patterns first, then a cheap model.
    builder.Services.AddSingleton<IReviewIntakeGit, ReviewIntakeGit>();
    builder.Services.AddScoped<ReviewIntakeResolver>();
    builder.Services.AddScoped<ReviewIntakeResolutionService>();
    builder.Services.AddScoped<Antiphon.Server.Application.Review.Checks.ReviewCheckCatalogue>();
    builder.Services.AddScoped<ReviewFindingSync>();
    builder.Services.AddSingleton<ReviewExecutorSignal>();
    builder.Services.AddHostedService<ReviewWorkflowExecutor>();
    // Code host polling (design 8.5, Review:Polling): one singleton serves the timer and POST /api/review-polling/poll.
    builder.Services.AddSingleton<ReviewPollingState>();
    builder.Services.AddSingleton<ReviewPoller>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<ReviewPoller>());
    builder.Services.AddHttpClient<GitHubIssuesTracker>();
    builder.Services.AddHttpClient<LinearTracker>();
    builder.Services.AddHttpClient<JiraTracker>();
    builder.Services.AddScoped<IIssueTracker>(sp => sp.GetRequiredService<GitHubIssuesTracker>());
    builder.Services.AddScoped<IIssueTracker>(sp => sp.GetRequiredService<LinearTracker>());
    builder.Services.AddScoped<IIssueTracker>(sp => sp.GetRequiredService<JiraTracker>());
    builder.Services.AddSingleton<GitHubRepoCache>();
    builder.Services.AddHostedService<GitHubRepoCacheWarmupService>();
    // Background services for GitHub PR monitoring and external change detection
    builder.Services.AddHostedService<GitHubMonitorService>();
    builder.Services.AddHostedService<ChangeDetectionService>();
    builder.Services.AddHostedService<WorktreeHealthHostedService>();
    builder.Services.AddHostedService<RunAttemptStallHostedService>();
    builder.Services.AddHostedService<WatchdogHostedService>();
    builder.Services.AddHostedService<SessionReconciliationHostedService>();
    builder.Services.AddHostedService<
        Antiphon.Server.Infrastructure.Orchestration.CardWorkTransitionHostedService>();
    builder.Services.AddHostedService<
        Antiphon.Server.Infrastructure.Orchestration.CardTaskFileSyncHostedService>();
    builder.Services.AddHostedService<ParkedMessageSweepHostedService>();
    builder.Services.AddHostedService<Antiphon.Server.Infrastructure.Supervision.AgentSupervisorHostedService>();
    builder.Services.AddHostedService<Antiphon.Server.Infrastructure.Supervision.AppHostWatchdogStateHostedService>();
    builder.Services.AddHostedService<Antiphon.Server.Infrastructure.Supervision.SubscriptionUsageMonitorHostedService>();
    builder.Services.AddHostedService<Antiphon.Server.Infrastructure.Supervision.SessionHealthHostedService>();
    builder.Services.AddHostedService<Antiphon.Server.Infrastructure.Supervision.AlertDigestFlushHostedService>();
    builder.Services.AddHostedService<Antiphon.Server.Infrastructure.Supervision.AwayDigestHostedService>();
    builder.Services.AddHostedService<Antiphon.Server.Infrastructure.Supervision.DataRetentionHostedService>();
    builder.Services.AddHostedService<OrchestratorTickHostedService>();
    builder.Services.AddHostedService<DispatchConcurrencyStartup>();
    builder.Services.AddHostedService<AgentTaskDispatcherHostedService>();
    builder.Services.AddHostedService<Antiphon.Server.Infrastructure.Orchestration.AgentTaskLandHostedService>();
    builder.Services.AddHostedService<Antiphon.Server.Infrastructure.Orchestration.AgentTaskLandSweepHostedService>();
    builder.Services.AddHostedService<Antiphon.Server.Infrastructure.Orchestration.AgentTaskLandNotificationHostedService>();
    builder.Services.AddHostedService<Antiphon.Server.Infrastructure.Orchestration.AgentTaskLandMonitorHostedService>();
    builder.Services.AddHostedService<AgentTaskCheckHostedService>();
    builder.Services.AddHostedService<DiagnoseHostedService>();
    builder.Services.AddHostedService<DiagnoseSweepHostedService>();
    builder.Services.AddHostedService<OutputDistillationHostedService>();
    builder.Services.AddHostedService<CompletionNoteWorkHostedService>();
    builder.Services.AddHostedService<ScheduleSweepHostedService>();
    builder.Services.AddHostedService<ScheduleFireHostedService>();
    // One-shot: re-prices tasks costed before CARD-0023, so the per-root ceiling stops reading
    // ~10x-inflated history. No-ops once every row carries the current pricing version.
    builder.Services.AddHostedService<DelegationCostBackfillService>();
    // CARD-0448 F2: prose-based landing stage backfill is retired.
    builder.Services.AddHostedService<WorkflowFileWatcherHostedService>();
    builder.Services.AddHostedService<SessionRuntimeActionHostedService>();
    builder.Services.AddHostedService<SessionRunnerEventPump>();
    builder.Services.AddScoped<IRunnerStateStore, DbRunnerStateStore>();
    builder.Services.AddScoped<RunnerStateService>();
    // CARD-0727 D-6: the drain row is mirrored before recovery, so a restart does not un-drain.
    builder.Services.AddHostedService<RunnerStateLoader>();
    builder.Services.AddHostedService<PhoneHomeRecoveryPump>();
    builder.Services.AddHostedService<RunnerAlarmHostedService>();
    builder.Services.AddHostedService<HostStatsPollService>();
    // CARD-1079: occupancy samples. Detection only; the sampler never stops or releases a session.
    builder.Services.AddSingleton<SeatOccupancyState>();
    builder.Services.AddScoped<SeatOccupancySampler>();
    builder.Services.AddHostedService<SeatOccupancyHostedService>();

    // CARD-0298: Hangfire storage is always registered (dashboard + job serialization). The worker
    // is the dangerous bit — it must not WMI-scan or call the runner from a test Program boot.
    var hangfireSettings = builder.Configuration.GetSection("Hangfire").Get<HangfireSettings>()
        ?? new HangfireSettings();
    var hangfirePostgres = HangfireConfiguration.RegisterPostgresConnections(
        builder.Services, hangfireSettings, rawConnectionString, postgresConnectionSettings);
    builder.Services.AddHangfire(config =>
        HangfireConfiguration.ConfigureStorage(
            config,
            hangfireSettings,
            hangfirePostgres?.Storage));
    if (hangfireSettings.ServerEnabled)
    {
        builder.Services.AddHangfireServer(options => { options.WorkerCount = 1; options.Queues = ["default"]; });
    }
    HangfireConfiguration.AddExpectationWorker(builder.Services, hangfireSettings,
        builder.Configuration.GetSection(ExpectationWatchdogSettings.SectionName)
            .Get<ExpectationWatchdogSettings>() ?? new ExpectationWatchdogSettings());

    // HttpClient for provider connectivity testing
    builder.Services.AddHttpClient();

    // SignalR — real-time communication (NFR4: sub-1s push)
    builder.Services.AddSignalR();
    builder.Services.AddSingleton<IEventBus, EventBus>();

    // API payloads can be large over the phone connection, but streaming paths must never be
    // buffered. Keep the MIME allowlist deliberately narrow; static assets are served by Vite/Caddy.
    builder.Services.AddResponseCompression(options =>
    {
        options.EnableForHttps = true;
        options.Providers.Add<BrotliCompressionProvider>();
        options.Providers.Add<GzipCompressionProvider>();
        options.MimeTypes = ["application/json", "application/problem+json"];
    });

    // OpenTelemetry tracing (NFR20)
    builder.Services.AddOpenTelemetry()
        .ConfigureResource(resource => resource.AddService("Antiphon"))
        .WithTracing(tracing => tracing
            .AddAspNetCoreInstrumentation()
            .AddHttpClientInstrumentation()
            // Existing request tracing is unchanged; live phase export is explicitly enabled.
            .AddSource(builder.Configuration.GetValue<bool>("Observability:ExportEnabled") ? LiveTiming.SourceName : "Antiphon.Live.Disabled")
            .AddConsoleExporter())
        .WithMetrics(metrics => metrics.AddAntiphonResilienceMetrics());

    configurationTiming.Complete();
    configurationTiming.Dispose();
    WebApplication app;
    using (var buildTiming = liveTiming.BeginStartup(StartupOperation.HostBuild))
    {
        app = builder.Build();
        buildTiming.Complete();
    }
    liveTiming.AttachLogger(app.Services.GetRequiredService<ILogger<LiveTiming>>());
    // Freeze() replaces the bootstrap wrapper with its configured inner logger. Capture that
    // exact instance so this host can close it without touching a later host's static logger.
    ownedLogger = Log.Logger;
    ownedLoggerLifetime = app.Services.GetRequiredService<Antiphon.Server.Infrastructure.Logging.HostLoggerLifetime>();
    var loggedPostgresTimeoutFallback = PostgresConnection.LogConfiguredSources(
        app.Services.GetServices<PostgresConnection>(), app.Logger);

    if (builder.Configuration["Deliverables:BrowserPath"] is not null
        || builder.Configuration["Deliverables:RenderTimeoutSeconds"] is not null
        || builder.Configuration["Deliverables:MaxDocuments"] is not null)
        app.Logger.LogWarning("Legacy Deliverables renderer settings are ignored; settlement now bundles sources only.");

    // Arm the alert log tap (no-op unless Alerts:LogTap:Enabled).
    {
        var logTap = app.Services
            .GetRequiredService<Microsoft.Extensions.Options.IOptions<AlertsSettings>>().Value.LogTap;
        Antiphon.Server.Infrastructure.Supervision.AlertingLogSink.Instance.Attach(
            app.Services, logTap.Enabled, logTap.MinLevel);
    }

    // Fail-fast on agent DI graph (E02): resolves AgentRegistry + IAgentProtocolAdapterFactory
    // and runs ValidateOnStart for AgentRegistrySettings. Throws here rather than at first use.
    _ = app.Services.GetRequiredService<AgentRegistry>();
    _ = app.Services.GetRequiredService<IAgentProtocolAdapterFactory>();

    // Settle the delivery ceilings BEFORE anything can type into a terminal (CARD-0037). Resolved
    // lazily this would leave a window where the first deliveries used this process's own guess at
    // the backend while the runner's contradicting answer was still in flight — and that guess
    // being wrong is a 43 KB body typed into a pty that clips at 1 KB. Best-effort: an unreachable
    // runner is not evidence, so the local decision stands and the profile re-probes on its own.
    await app.Services.GetRequiredService<PtyDeliveryProfile>().RefreshAsync(CancellationToken.None);

    // Middleware pipeline order: CorrelationId → CurrentUser → ExceptionHandler → routing → endpoints
    app.UseMiddleware<CorrelationIdMiddleware>();
    app.UseMiddleware<CurrentUserMiddleware>();
    app.UseMiddleware<ExceptionMiddleware>();
    // Sign-in (Review:Auth): read the session cookie, then require it on /api and /hubs when Mode is GitHub.
    app.UseAuthentication();
    app.UseMiddleware<ReviewSignInGateMiddleware>();
    app.UseMiddleware<AuditMiddleware>();
    // SignalR includes long-lived streaming transports. Exclude the whole hub route, including
    // negotiate, rather than depending on its current content type to keep it unbuffered.
    app.UseWhen(
        context => !context.Request.Path.StartsWithSegments("/hubs"),
        branch => branch.UseResponseCompression());

    using var setupTiming = liveTiming.BeginStartup(StartupOperation.Setup);
    var startupPostgresSettings = app.Services.GetRequiredService<IOptions<PostgresConnectionSettings>>().Value;
    // CARD-1743: the lease outlives this scope and is released when the process stops.
    HangfireWorkerLease? hangfireWorkerLease = null;
    using (var migrationScope = app.Services.CreateScope())
    {
        var dbContext = migrationScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var database = dbContext.Database;
        var effectiveConnectionString = database.GetConnectionString();
        using (var databaseCreateTiming = liveTiming.BeginStartup(StartupOperation.DatabaseCreate))
        {
            if (!string.IsNullOrWhiteSpace(effectiveConnectionString))
            {
                try
                {
                    var effectiveConnection = (NpgsqlConnection)database.GetDbConnection();
                    var targetDb = effectiveConnection.Database;
                    // The default administrative source preserves the application's raw JIT setting.
                    // An overridden context needs an administrative connection on its own server.
                    var usesDefaultSource = string.Equals(
                        effectiveConnectionString, applicationPostgres.ConnectionString, StringComparison.Ordinal);
                    var creationSource = usesDefaultSource ? adminPostgres
                        : PostgresConnection.Create("Server database creation", effectiveConnectionString,
                            startupPostgresSettings, connection => connection.Database = "postgres");
                    await using var adminConn = usesDefaultSource ? creationSource.CreateConnection()
                        : await effectiveConnection.CloneWithAsync(creationSource.ConnectionString!);
                    using (var connectTiming = liveTiming.BeginStartup(StartupOperation.DatabaseConnect))
                    {
                        await adminConn.OpenAsync();
                        connectTiming.Complete();
                    }
                    using var databaseCallTiming = liveTiming.BeginExternal(ExternalOperation.Database);
                    await using var checkCmd = new NpgsqlCommand(
                        "SELECT 1 FROM pg_database WHERE datname = @name", adminConn);
                    checkCmd.Parameters.AddWithValue("name", targetDb);
                    if (await checkCmd.ExecuteScalarAsync() is null)
                    {
                        Log.Information("Creating database {Database}", targetDb);
                        using var identifiers = new NpgsqlCommandBuilder();
                        await using var createCmd = new NpgsqlCommand($"CREATE DATABASE {identifiers.QuoteIdentifier(targetDb)}", adminConn);
                        await createCmd.ExecuteNonQueryAsync();
                    }
                    databaseCallTiming.Complete();
                    databaseCreateTiming.Complete();
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "Could not auto-create database (may already exist or user lacks CREATEDB permission) — continuing");
                }
            }
        }

        var startupJit = migrationScope.ServiceProvider.GetRequiredService<IOptions<PostgresSettings>>().Value.DisableJit;
        await PostgresConnection.ConfigureMigrationsAsync(database, "Server startup migrations", startupPostgresSettings,
            app.Logger, connection => ApplicationPostgresConnection.ConfigureJit(connection, startupJit));
        using (var migrateTiming = liveTiming.BeginStartup(StartupOperation.Migrate))
        {
            dbContext.Database.Migrate();
            migrateTiming.Complete();
        }
    }
    using (var scope = app.Services.CreateScope())
    {
        var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var llmSettings = scope.ServiceProvider.GetRequiredService<IOptions<LlmSettings>>().Value;
        using (var seedTiming = liveTiming.BeginStartup(StartupOperation.Seed))
        {
            var database = dbContext.Database;
            var commandTimeout = database.GetCommandTimeout() ?? ((NpgsqlConnection)database.GetDbConnection()).CommandTimeout;
            if (commandTimeout == 0)
            {
                commandTimeout = PostgresConnection.FallbackCommandTimeoutSeconds;
                database.SetCommandTimeout(commandTimeout);
                if (!loggedPostgresTimeoutFallback)
                    PostgresConnection.LogCommandTimeoutFallback(app.Logger);
            }
            var lockBudget = TimeSpan.FromSeconds(Math.Min(startupPostgresSettings.SeedLockTimeoutSeconds, commandTimeout));
            await DatabaseSeeder.SeedAsync(dbContext, llmSettings, lockBudget, app.Lifetime.ApplicationStopping);
            seedTiming.Complete();
        }
        // CARD-0664 D-8: one-time backfill of the orphaned workspace-use Launch backlog, repeated
        // harmlessly on every start. Best-effort: a failed reconcile never blocks startup.
        await WorkspaceReservationStartupReconcile.RunAsync(scope.ServiceProvider, app.Logger, CancellationToken.None);
        var agentTuiMetrics = scope.ServiceProvider.GetRequiredService<AgentTuiMetrics>();
        var profileImport = new Antiphon.Server.Application.Dtos.AgentTuiImportResultDto(0, 0);
        if (scope.ServiceProvider.GetRequiredService<IOptions<AgentTuiSettings>>()
            .Value.ImportProfilesOnStartup)
        {
            try
            {
                await scope.ServiceProvider
                    .GetRequiredService<AgentTuiSecretMigrator>()
                    .MigrateAsync(CancellationToken.None);
                profileImport = await scope.ServiceProvider
                    .GetRequiredService<AgentTuiProfileImporter>()
                    .ImportAsync(CancellationToken.None);
                agentTuiMetrics.RecordImport(profileImport);
            }
            catch
            {
                agentTuiMetrics.RecordImportFailure();
                throw;
            }
        }
        if (profileImport.ProfilesCreated > 0 || profileImport.AgentsAssigned > 0)
        {
            Log.Information(
                "Imported {ProfileCount} agent TUI profile(s) and assigned {AgentCount} legacy agent(s)",
                profileImport.ProfilesCreated,
                profileImport.AgentsAssigned);
        }
        // Every standing agent must have a default board (Add-Work and card routing rely on it); pool
        // delegates are boardless by design (CARD-0210). Repair standing agents that lost their link.
        var backfilled = await scope.ServiceProvider.GetRequiredService<AgentService>()
            .EnsureAgentBoardsAsync(CancellationToken.None);
        if (backfilled > 0)
            Log.Information("Backfilled default boards for {Count} agent(s)", backfilled);

        var hangfire = scope.ServiceProvider.GetRequiredService<IOptions<HangfireSettings>>().Value;
        var census = scope.ServiceProvider.GetRequiredService<IOptions<ZombieCensusSettings>>().Value;
        var residue = scope.ServiceProvider.GetRequiredService<IOptions<WorktreeResidueSettings>>().Value;
        if (hangfire.UsesPostgreSql && hangfirePostgres is not null)
            HangfireConfiguration.PreparePostgreSqlStorage(hangfire, hangfirePostgres.SchemaInstaller);
        if (hangfire.UsesPostgreSql && hangfire.ServerEnabled && hangfirePostgres?.WorkerLease is { } workerLeasePostgres)
            hangfireWorkerLease = HangfireConfiguration.AcquireSingleWorkerLease(workerLeasePostgres);
        if (hangfire.ServerEnabled)
        {
            var recurringJobManager = scope.ServiceProvider.GetRequiredService<IRecurringJobManager>();
            HangfireConfiguration.RegisterCensusJob(recurringJobManager, census);
            HangfireConfiguration.RegisterWorktreeResidueJob(recurringJobManager, residue);
            var retention = scope.ServiceProvider.GetRequiredService<IOptions<RunnerWorktreeRetentionSettings>>().Value;
            if (retention.Enabled)
                HangfireConfiguration.AddOrUpdateRunnerWorktreeRetentionJob(recurringJobManager, retention);
            else
                recurringJobManager.RemoveIfExists(retention.RecurringJobId);
            // CARD-0824 S2: the origin branch deletion sweep exists only while its flag is on (default off).
            var landing = scope.ServiceProvider.GetRequiredService<IOptions<LandingSettings>>().Value;
            if (landing.DeleteSourceBranchAfterPublication)
                HangfireConfiguration.AddOrUpdatePublishedBranchDeletionJob(recurringJobManager, landing);
            else
                recurringJobManager.RemoveIfExists(landing.SourceBranchDeletionJobId);
            var legacy = DesktopLegacyReleasePolicyService.ReadSettings(
                scope.ServiceProvider.GetRequiredService<IOptionsMonitor<WorktreeLegacyReleaseSettings>>());
            if (legacy.Enabled && legacy.Settings is not null)
                HangfireConfiguration.AddOrUpdateDesktopLegacyReleaseJob(recurringJobManager, legacy.Settings);
            else
                recurringJobManager.RemoveIfExists(legacy.Settings?.RecurringJobId ?? new WorktreeLegacyReleaseSettings().RecurringJobId);
            HangfireConfiguration.RegisterExpectationWatchdogJob(
                recurringJobManager,
                hangfire,
                scope.ServiceProvider.GetRequiredService<IOptions<ExpectationWatchdogSettings>>().Value);
            // CARD-0653: finish pending slot-release intents at startup and on a schedule.
            var phoneHome = scope.ServiceProvider.GetRequiredService<IOptions<PhoneHomeRunnerSettings>>().Value;
            HangfireConfiguration.RegisterRunnerSlotReconcileJob(recurringJobManager, phoneHome);
            HangfireConfiguration.RegisterRunnerRetireJob(recurringJobManager, phoneHome);

            // CARD-1320: one minute reminder. No startup trigger; the per-agent toggle is the switch.
            HangfireConfiguration.AddOrUpdateKeepSixJob(recurringJobManager);
        }

        // CARD-0653: create the operator token now so the runner-slots command can read it before
        // the first force-release. Never logs the value.
        try
        {
            var runnerSettings = scope.ServiceProvider.GetRequiredService<IOptions<PhoneHomeRunnerSettings>>().Value;
            OperatorTokenFile.ReadOrCreate(OperatorTokenFile.ResolvePath(runnerSettings.OperatorTokenPath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Log.Warning(ex, "Operator token file could not be created; force-release will retry on first use");
        }
    }

    if (hangfireWorkerLease is { } heldLease)
    {
        heldLease.StartSupervision(app.Lifetime);
        HangfireConfiguration.ReleaseWorkerLeaseWhenHostStops(app.Lifetime, heldLease);
    }

    setupTiming.Complete();
    setupTiming.Dispose();
    app.UseWebSockets();

    // Health check endpoint (replaces simple /api/health from Story 1.1)
    app.MapHealthChecks("/health");
    // CARD-0179 R3: git SHA identity. Kept off /health because SmokeTests pins that body as
    // the literal "Healthy".
    app.MapVersionEndpoints();

    // API endpoints
    app.MapSettingsEndpoints();
    app.MapProjectEndpoints();
    app.MapPipelineDefinitionEndpoints();
    app.MapApiKeyEndpoints();
    app.MapDelegationCapabilityEndpoints();
    app.MapBoardEndpoints();
    app.MapTrackerSyncEndpoints();
    app.MapCardFileSyncEndpoints();
    app.MapCardEndpoints();
    app.MapDiagnosisEndpoints();
    app.MapDistillationEndpoints();
    app.MapAgentEndpoints();
    app.MapAgentPinnedInstructionEndpoints();
    app.MapHerdrPaneDisposalEndpoints();
    app.MapAgentTuiEndpoints();
    app.MapChannelEndpoints();
    app.MapWorkflowEndpoints();
    app.MapGateEndpoints();
    app.MapCascadeEndpoints();
    app.MapArtifactEndpoints();
    app.MapAuditEndpoints();
    app.MapGitHubEndpoints();
    app.MapSessionEndpoints();
    app.MapSessionRunnerEndpoints();
    app.MapHostStatsEndpoints();
    app.MapHostLoadEndpoints();
    app.MapHostEndpoints();
    app.MapOperatorEndpoints();
    app.MapOrchestratorEndpoints();
    app.MapAgentTaskEndpoints();
    app.MapReviewEvidenceCorrectionEndpoints();
    app.MapPipelineHandoffActionEndpoints();
    app.MapModelAvailabilityEndpoints();
    app.MapSubscriptionUsageEndpoints();
    app.MapRoutingPinEndpoints();
    app.MapRolePolicyEndpoints();
    app.MapRunnerDefaultEndpoints();
    app.MapDispatchConcurrencyEndpoints();
    app.MapOrchestratorInstructionsEndpoints();
    app.MapKeepSixEndpoints();
    app.MapStandingSpecialistRoutingEndpoints();
    app.MapStageOutcomeEndpoints();
    app.MapComplexityChainEndpoints();
    app.MapScheduleEndpoints();
    app.MapAttentionEndpoints();
    app.MapExpectationWatchdogEndpoints();
    app.MapHomeEndpoints();
    app.MapDigestEndpoints();
    app.MapDiagnosticsEndpoints();
    app.MapPlanEndpoints();
    app.MapFileSystemEndpoints();
    app.MapReviewEndpoints();
    app.MapReviewRunEndpoints();
    app.MapReviewAuthEndpoints();

    // SignalR hub
    app.MapHub<AntiphonHub>("/hubs/antiphon");

    // CARD-0658: the dashboard needs the operator credential (header token, or the session cookie
    // scripts/antiphon hangfire-dashboard bootstraps). The client address is not consulted: every
    // request Kestrel receives is loopback (Aspire's DCP proxy, Vite, Caddy), so the former
    // LocalRequestsOnlyAuthorizationFilter admitted everything. Filters are AND-ed; this is the only one.
    app.MapHangfireDashboard("/hangfire", new DashboardOptions
    {
        Authorization =
        [
            new OperatorDashboardAuthorizationFilter(
                app.Services.GetRequiredService<OperatorDashboardSessions>(),
                app.Services.GetRequiredService<IOptions<PhoneHomeRunnerSettings>>()),
        ]
    });

    // SPA fallback for production (serves React build from wwwroot)
    app.UseStaticFiles();
    app.MapFallbackToFile("index.html");

    var reviewAuth = app.Services.GetRequiredService<IOptions<ReviewSettings>>().Value.Auth;
    if (reviewAuth.IsGitHub)
        Log.Information("Review sign-in: GitHub (client {ClientId}); {Permission} access to a reviewed repo, or one of {AllowedCount} allowed login(s)",
            reviewAuth.ClientId, reviewAuth.RequiredRepoPermission, reviewAuth.AllowedLogins.Count);
    else
        Log.Information("Review sign-in: off; every request acts as the default viewer");
    Log.Information("Antiphon server starting");

    // Startup is done: the static logger is frozen, migrations are applied and the seed rows
    // exist. Release before app.Run(), which blocks until shutdown.
    Program.StartupGate.Release();
    startupGateHeld = false;

    using var hostTiming = liveTiming.ObserveHostStartup(app.Lifetime);
    app.Run();
}
catch (Exception ex) when (ex is not HostAbortedException)
{
    // RETHROW. A swallowed startup exception exits 0, which lies to every supervisor that watches
    // this process, and under WebApplicationFactory it is worse than silent: the entry point
    // returns without ever starting the host, the factory caches the unstarted TestServer, and
    // every later test on that shared factory fails with "The server has not been started or no
    // web application was configured" - naming nothing, forever. HostAbortedException is excluded
    // so `dotnet ef` design-time host resolution still unwinds cleanly.
    Log.Fatal(ex, "Antiphon server terminated unexpectedly");
    throw;
}
finally
{
    if (!startupGateHeld)
        Program.StartupGate.Wait();
    try
    {
        // A failed Build can install the configured logger before the assignment above. While
        // this startup still holds the gate, any current static logger is its own.
        if (startupGateHeld && ownedLogger is not null)
            ownedLogger = Log.Logger;
        if (ownedLoggerLifetime is not null)
        {
            ownedLoggerLifetime.Dispose();
            if (ReferenceEquals(Log.Logger, ownedLogger))
                Log.Logger = Serilog.Core.Logger.None;
        }
        else if (ownedLogger is not null)
        {
            if (ReferenceEquals(Log.Logger, ownedLogger))
                Log.CloseAndFlush();
            else
                (ownedLogger as IDisposable)?.Dispose();
        }
    }
    finally
    {
        Program.StartupGate.Release();
    }
}

// Exposed as public so test projects can use WebApplicationFactory<Program> with public
// subclasses (e.g. the shared AntiphonWebAppFactory). The top-level program otherwise emits
// an internal Program class.
public partial class Program
{
    /// <summary>
    /// Serialises the process-global part of startup (see the comment at the top of this file).
    /// Held from the bootstrap-logger assignment until <c>builder.Build()</c> returns, never across
    /// <c>app.Run()</c>. Uncontended - and therefore free - for a real server, which invokes this
    /// entry point once.
    /// </summary>
    internal static readonly SemaphoreSlim StartupGate = new(1, 1);
}
