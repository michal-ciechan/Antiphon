using Antiphon.Server.Composition;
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
using Antiphon.Server.Application.Exceptions;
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

if (args is [IndexChild.Switch, .. var command])
{
    Environment.ExitCode = await IndexChild.RunAsync(command);
    return;
}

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
// This gate serializes startup inside this process. DatabaseSeeder also takes a PostgreSQL
// advisory lock to serialize seeding across processes sharing a database.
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
    builder.Services.AddSingleton(DatabaseRelease.FromBuild(AntiphonVersion.Informational));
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
        // GitHub #84: an unready key ring creates no key, so the framework's startup preload logs a
        // stack trace on every start. DataProtectionKeyRingStartupNotice says the same once, in plain words.
        lc
            .ReadFrom.Configuration(ctx.Configuration)
            .ReadFrom.Services(services)
            .Enrich.FromLogContext()
            .Filter.ByExcluding(DataProtectionKeyRingStatus.PreloadFailureExclusion(services.GetService<DataProtectionKeyRingStatus>()))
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
    // UseSerilog(preserveStaticLogger: false) builds its ILoggerFactory over the STATIC Log.Logger,
    // read whenever an ILogger is created. A later host in the same process (WebApplicationFactory)
    // replaces Log.Logger on startup and clears it on teardown, taking over this host's injected
    // loggers. Bind them to this host's own frozen logger; HostLoggerLifetime owns its disposal.
    builder.Services.AddSingleton<Microsoft.Extensions.Logging.ILoggerFactory>(services =>
        new SerilogLoggerFactory(services.GetRequiredService<Serilog.ILogger>(), dispose: false));

    var postgresConnectionSettings = builder.Configuration.GetSection(PostgresSettings.SectionName)
        .Get<PostgresConnectionSettings>() ?? new PostgresConnectionSettings();
    var rawConnectionString = builder.Configuration.GetConnectionString("DefaultConnection");
    // Persistence, core, runners, HTTP host, application, runtime, git, workspaces, integrations, host, then the
    // review-only switches (GitHub #184). ReviewOnlyStartupCompositionTests composes the same sequence.
    var (applicationPostgres, adminPostgres, hangfirePostgres) =
        builder.AddAntiphonServices(rawConnectionString, postgresConnectionSettings);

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
    PostgresSnapshotWatchdog.LogStartup(app.Services.GetRequiredService<ILogger<PostgresSnapshotWatchdog>>(),
        app.Services.GetService<PostgresSnapshotWatchdog.Settings>());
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
    // GitHub #113: a request carrying X-Antiphon-Api-Key runs as the key's owner, within its scopes and rate limit, and is audited.
    app.UseMiddleware<ByoaKeyMiddleware>();
    app.UseMiddleware<ReviewSignInGateMiddleware>();
    app.UseMiddleware<TaskTokenWriteMiddleware>();
    // GitHub #235: one identity on every route: the signed-in (or proxy-named) person replaces the seeded admin.
    app.UseMiddleware<PersonMiddleware>();
    app.UseMiddleware<DelegationCapabilityAuthorizationMiddleware>();
    app.UseMiddleware<AuditMiddleware>();
    // SignalR includes long-lived streaming transports. Exclude the whole hub route, including
    // negotiate, rather than depending on its current content type to keep it unbuffered.
    app.UseWhen(
        context => !context.Request.Path.StartsWithSegments("/hubs"),
        branch => branch.UseResponseCompression());

    var databaseRelease = app.Services.GetRequiredService<DatabaseRelease>();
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
            LegacyMigrationChain.EnsureBaselineRecorded(dbContext, app.Logger, databaseRelease);
            dbContext.Database.Migrate();
            migrateTiming.Complete();
        }
    }
    // GitHub #264: the database setting overrides, read once the schema is current and before any service reads its options.
    // The settings catalog then records this configuration as the one the process starts with, so it can tell a restart-only
    // key changed since.
    await app.Services.GetRequiredService<Antiphon.Server.Infrastructure.Configuration.DatabaseSettingsReloadService>()
        .ReloadAsync(app.Lifetime.ApplicationStopping);
    app.Services.GetRequiredService<Antiphon.Server.Infrastructure.Configuration.SettingsCatalog>();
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
        await scope.ServiceProvider
            .GetRequiredService<AgentTuiSecretMigrator>()
            .MigrateAsync(app.Lifetime.ApplicationStopping);

        // CARD-0664 D-8: one-time backfill of the orphaned workspace-use Launch backlog, repeated
        // harmlessly on every start. Best-effort: a failed reconcile never blocks startup.
        await WorkspaceReservationStartupReconcile.RunAsync(scope.ServiceProvider, app.Logger, CancellationToken.None);
        // Use the same project, open-task and pending-land inventory as the journal alarms.
        try
        {
            if (scope.ServiceProvider.GetRequiredService<IRepositoryMutationLease>() is RepositoryMutationLease leases)
            {
                var stopping = app.Lifetime.ApplicationStopping;
                var paths = await scope.ServiceProvider.GetRequiredService<IRunnerAlarmStore>().ListRepositoryPathsAsync(stopping);
                await leases.RecoverAtStartupAsync(paths, stopping);
            }
        }
        catch (Exception ex) when (!app.Lifetime.ApplicationStopping.IsCancellationRequested)
        {
            app.Logger.LogWarning("Startup repository child recovery deferred to admission ({Reason})", ex.GetType().Name);
        }
        var agentTuiMetrics = scope.ServiceProvider.GetRequiredService<AgentTuiMetrics>();
        var profileImport = new Antiphon.Server.Application.Dtos.AgentTuiImportResultDto(0, 0);
        if (scope.ServiceProvider.GetRequiredService<IOptions<AgentTuiSettings>>()
            .Value.ImportProfilesOnStartup)
        {
            try
            {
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
            HangfireConfiguration.RegisterRepositoryGitMaintenanceJob(recurringJobManager,
                scope.ServiceProvider.GetRequiredService<IOptions<RepositoryGitMaintenanceSettings>>().Value);
            HangfireConfiguration.RegisterMasterCiSweepJob(recurringJobManager,
                scope.ServiceProvider.GetRequiredService<IOptions<MasterCiSweepSettings>>().Value);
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

        // The next major may rely on the one-time conversions above having finished.
        databaseRelease.TryRecord(dbContext, app.Logger);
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
    // GitHub #330: liveness with no checks (no database connection), for a probe that should restart only a process that cannot answer;
    // /health (with PostgreSQL) stays the readiness check.
    app.MapHealthChecks("/health/live", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions { Predicate = _ => false });
    // GitHub #203: the Prometheus scrape endpoint for the server's meters (Observability:Metrics:Prometheus:Enabled, default on).
    app.MapAntiphonMetrics();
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
    app.MapCardGrillEndpoints();
    app.MapAskEndpoints();
    app.MapTeamHomeEndpoints();
    app.MapChangeEndpoints();
    app.MapFlowEndpoints();
    app.MapScreensEndpoints();
    app.MapAfterMergeEndpoints();
    app.MapGuideEndpoints();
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
    app.MapTaskRetentionEndpoints();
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
    app.MapSettingOverrideEndpoints();
    app.MapStoreEndpoints();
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
    app.MapReviewCredentialEndpoints();
    app.MapReviewTriggerEndpoints();
    app.MapReviewContextMapEndpoints();
    app.MapReviewCostEndpoints();
    app.MapReviewStatsEndpoints();
    app.MapReviewPolicyEndpoints();
    app.MapReviewWorkflowEditorEndpoints();
    app.MapReviewAuthEndpoints();
    app.MapByoaEndpoints();

    // SignalR hub
    app.MapHub<AntiphonHub>("/hubs/antiphon").WithMetadata(new RepositoryReviewEndpoint());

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

    app.UseStaticFiles();

    // Route the SPA separately so its GET/HEAD fallback cannot affect API method selection.
    var spa = new ApplicationBuilder(app.Services);
    spa.UseRouting();
    spa.UseEndpoints(endpoints => endpoints.MapFallbackToFile("index.html"));
    var serveSpa = spa.Build();

    // GitHub #180: an unmatched request under a prefix the server owns (/api, /hubs, ...) is a JSON 404 with code
    // route_not_found; only other paths fall back to the client. A wrong method on a mapped route has routing's 405
    // endpoint, so it never gets here. /metrics is owned only while the Prometheus endpoint is on (#203).
    var serverRoutePrefixes = app.Services.GetRequiredService<ServerRoutePrefixes>();
    app.Use(next => context =>
    {
        if (context.GetEndpoint() is not null)
            return next(context);

        var path = context.Request.Path;
        if (serverRoutePrefixes.Owns(path))
        {
            context.Response.Headers.CacheControl = "no-store";
            throw new RouteNotFoundException(context.Request.Method, path.Value ?? "/");
        }

        return serveSpa(context);
    });

    var reviewAuth = app.Services.GetRequiredService<IOptions<ReviewSettings>>().Value.Auth;
    if (reviewAuth.IsGitHub)
        Log.Information("Review sign-in: GitHub (client {ClientId}); {Permission} access to a reviewed repo, or one of {AllowedCount} allowed login(s)",
            reviewAuth.ClientId, reviewAuth.RequiredRepoPermission, reviewAuth.AllowedLogins.Count);
    else if (reviewAuth.IsOidc)
        Log.Information("Review sign-in: OIDC (issuer {Authority}, client {ClientId}); {Bindings} binding(s), trust login claim {Trust}, {Permission} or {AllowedCount} allowed login(s)",
            reviewAuth.Authority, reviewAuth.ClientId, reviewAuth.OidcBindings.Count, reviewAuth.TrustLoginClaim,
            reviewAuth.RequiredRepoPermission, reviewAuth.AllowedLogins.Count);
    else
        Log.Information("Review sign-in: off; every request acts as the default viewer");
    Log.Information("Antiphon server starting");

    // Startup is done: the static logger is frozen, migrations are applied and the seed rows
    // exist. Release before app.Run(), which blocks until shutdown.
    Program.StartupGate.Release();
    startupGateHeld = false;

    using var hostTiming = liveTiming.ObserveHostStartup(app.Lifetime);
    HostedServiceStartTiming.Arm(app, liveTiming);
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
