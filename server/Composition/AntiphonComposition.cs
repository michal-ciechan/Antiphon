using Microsoft.Extensions.DependencyInjection.Extensions;
using Antiphon.Review.Artifacts.S3;
using Antiphon.Review.Artifacts.Postgres;
using Microsoft.Extensions.Logging;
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
using Antiphon.SessionRunner.Contracts;
using Antiphon.Server.Infrastructure.Resilience;
using Serilog;
using Antiphon.Messaging.Client;
using Antiphon.Server.Api;
using Antiphon.Server.Api.Endpoints;
using Antiphon.Server.Api.Middleware;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Cache;
using Antiphon.Server.Application.Review.Workflows;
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

namespace Antiphon.Server.Composition;

internal static class AntiphonComposition
{
    /// <summary>
    /// Every service registration the server makes, in order, ending with the review-only switches. Program calls this, and
    /// ReviewOnlyStartupCompositionTests composes the same host to list its hosted services (GitHub #184).
    /// </summary>
    public static (PostgresConnection Application, PostgresConnection Admin, HangfirePostgresConnections? Hangfire) AddAntiphonServices(
        this WebApplicationBuilder builder, string? rawConnectionString, PostgresConnectionSettings postgresConnectionSettings)
    {
        // GitHub #264: database overrides of configuration keys, the last configuration source, added before any section is bound.
        builder.AddAntiphonSettingOverrides();
        var (applicationPostgres, adminPostgres) = builder.AddAntiphonPersistence(rawConnectionString, postgresConnectionSettings);
        builder.AddAntiphonCore();
        builder.AddAntiphonRunners();
        builder.AddAntiphonHttpHost(applicationPostgres);
        builder.AddAntiphonApplication();
        builder.AddAntiphonRuntime(applicationPostgres.ConnectionString);
        builder.AddAntiphonGit();
        builder.AddAntiphonWorkspaces();
        builder.AddAntiphonIntegrations(applicationPostgres);
        var hangfirePostgres = builder.AddAntiphonHost(rawConnectionString, postgresConnectionSettings);
        // GitHub #184: ReviewOnly:Enabled / AntiphonMessaging:Enabled remove the runner and broker hosted services.
        builder.ApplyAntiphonReviewOnlyMode();
        return (applicationPostgres, adminPostgres, hangfirePostgres);
    }

    public static (PostgresConnection Application, PostgresConnection Admin) AddAntiphonPersistence(
        this WebApplicationBuilder builder, string? rawConnectionString, PostgresConnectionSettings postgresConnectionSettings)
    {
        // CARD-1886 applies JIT policy to the application pool, which also serves health checks.
        var postgresSection = builder.Configuration.GetSection(PostgresSettings.SectionName);
        var postgres = postgresSection.Get<PostgresSettings>() ?? new PostgresSettings();
        var applicationPostgres = builder.Services.AddPostgresConnection("Server application and health check",
            rawConnectionString, postgresConnectionSettings,
            connection => ApplicationPostgresConnection.ConfigureJit(connection, postgres.DisableJit));
        var adminPostgres = builder.Services.AddPostgresConnection("Server database creation",
            rawConnectionString, postgresConnectionSettings, connection => connection.Database = "postgres");
        builder.Services.AddSingleton<SessionStateCommandMetrics>();
        builder.Services.AddSingleton<DbCommandMetrics>();
        builder.Services.AddSingleton<DbCallSiteMetrics>();
        builder.Services.AddSingleton<AgentTaskGetPollMetrics>();
        builder.Services.AddSingleton(services => new ReviewOutboxCapture(
            services.GetRequiredService<IOptions<ReviewKafkaEventSettings>>().Value.IncludeBodies));
        builder.Services.AddScoped<IReviewOutboxDispatcher, ReviewOutboxDispatcher>();
        var kafkaEvents = builder.Configuration.GetSection(ReviewKafkaEventSettings.SectionName);
        if (kafkaEvents.Get<ReviewKafkaEventSettings>() is { Enabled: true, UsesMessagePack: true })
            builder.Services.AddSingleton<IReviewEventMessagePack, Antiphon.Review.Events.MessagePack.ReviewEventMessagePack>();
        builder.Services.AddOptions<ReviewKafkaEventSettings>()
            .Bind(kafkaEvents)
            .Validate(s => ReviewKafkaEventSettings.IsValidFormat(s.Format) && s.TopicFormats.Values.All(ReviewKafkaEventSettings.IsValidFormat),
                "Review Kafka event formats must be json or msgpack.")
            .Validate(s => !s.Enabled || (!string.IsNullOrWhiteSpace(s.BootstrapServers) && !string.IsNullOrWhiteSpace(s.Topic)),
                "Review Kafka events require BootstrapServers and Topic when enabled.")
            .Validate(s => s.RetentionDays is >= 1 and <= 36500 && s.MaxPublishAttempts >= 1,
                "Review Kafka events require RetentionDays (1–36500) and a positive MaxPublishAttempts.")
            .ValidateOnStart();
        // GitHub #185: the schedule engine's event queue, and the save interceptor that feeds it card, task and review events.
        builder.Services.AddSingleton<ScheduleEventQueue>();
        builder.Services.AddSingleton<IScheduleEventSink>(services => services.GetRequiredService<ScheduleEventQueue>());
        builder.Services.AddSingleton(services => new ScheduleEventCapture(
            services.GetRequiredService<IScheduleEventSink>(), services.GetService<TimeProvider>() ?? TimeProvider.System));
        builder.Services.AddDbContext<AppDbContext>((services, options) =>
        {
            options.AddInterceptors(services.GetRequiredService<ScheduleEventCapture>());
            if (services.GetRequiredService<IOptions<ReviewKafkaEventSettings>>().Value.Enabled)
                options.AddInterceptors(services.GetRequiredService<ReviewOutboxCapture>());
            options.AddInterceptors(services.GetRequiredService<SessionStateCommandMetrics>(),
                services.GetRequiredService<DbCommandMetrics>(),
                services.GetRequiredService<DbCallSiteMetrics>(),
                services.GetRequiredService<DbCallSiteMetrics>().Transactions).UseAntiphonPostgres(
                applicationPostgres,
                npgsqlOptions =>
                {
                    npgsqlOptions.MigrationsAssembly(AppDbContext.MigrationsAssembly);
                    // Transaction isolation to prevent concurrent writes to the same workflow stage (NFR15)
                    npgsqlOptions.SetPostgresVersion(16, 0);
                });
        });

        builder.Services.AddOptions<PostgresConnectionSettings>().Bind(postgresSection)
            .Validate(settings => settings.SeedLockTimeoutSeconds is >= 1 and <= PostgresConnectionSettings.DefaultSeedLockTimeoutSeconds,
                $"Postgres:SeedLockTimeoutSeconds must be between 1 and {PostgresConnectionSettings.DefaultSeedLockTimeoutSeconds} seconds.");

        return (applicationPostgres, adminPostgres);
    }

    public static void AddAntiphonCore(this WebApplicationBuilder builder)
    {
        // Typed settings — IOptions<T> pattern (never inject IConfiguration into services)
        builder.Services.Configure<PostgresSettings>(builder.Configuration.GetSection(PostgresSettings.SectionName));
        builder.Services.AddGitSettings(builder.Configuration, OperatingSystem.IsWindows());
        builder.Services.Configure<ProjectsSettings>(builder.Configuration.GetSection(ProjectsSettings.SectionName));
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
            // Sign-in names its client secret by configuration key only; the value never reaches a log. CARD-2188 S3 (D-4):
            // OIDC mode reads only its own key, so the GitHub secret is never sent to an OIDC token endpoint.
            s.Auth.ResolveClientSecret(key => builder.Configuration[key]);
        }).Validate(s => ReviewAuthStartup.Problem(s.Auth) is null, "Review:Auth is not valid: set Mode None; GitHub with ClientId and the client secret; or Oidc with an https Authority, ClientId, the client secret (Review:Secrets:OidcClientSecret), KeyRingPath, complete OidcBindings and AllowedLogins or RequiredRepoPermission none (getting-started section 7.1).")
            // CARD-2196: an unknown HeaderViewerRequiredRepoPermission ranks 0 and would admit everyone; refuse to start instead.
            .Validate(s => s.Problem() is null, "Review:HeaderViewerRequiredRepoPermission is not read, triage, write, maintain or admin; leave it unset to skip the check (getting-started section 7.1).")
            .ValidateOnStart();
        // GitHub #119: an unknown Review:Sources mode, or a broken RepoReviewerInstructions entry, refuses to start.
        builder.Services.AddSingleton<IValidateOptions<ReviewSettings>, ReviewSourceSettingsValidator>();
        // GitHub #116: a negative Review:RunsList:FailedActiveDays refuses to start.
        builder.Services.AddSingleton<IValidateOptions<ReviewSettings>, ReviewRunsListSettingsValidator>();
        builder.Services.AddSingleton<IValidateOptions<ReviewSettings>, ReviewDependencyGraphSettingsValidator>();
        // GitHub #152: a negative Review:Providers:<id>:Prices rate refuses to start.
        builder.Services.AddSingleton<IValidateOptions<ReviewSettings>, ReviewProviderPriceSettingsValidator>();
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
            })
            // GitHub #113: X-Antiphon-Api-Key. Not a default scheme: ByoaKeyMiddleware runs it only when the header is present.
            .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, Antiphon.Server.Api.Byoa.ByoaKeyAuthenticationHandler>(
                Antiphon.Server.Application.Core.ByoaAuth.Scheme, null);
        // GitHub #113: BYOA keys, their rate limit and the gateway mode (docs/features/014-byoa/reference.md).
        builder.Services.AddOptions<ByoaSettings>()
            .Bind(builder.Configuration.GetSection(ByoaSettings.SectionName))
            .Validate(s => s.Problems().Count == 0, "Byoa settings are not valid; see docs/features/014-byoa/reference.md (Settings).")
            .ValidateOnStart();
        builder.Services.AddScoped<IByoaKeyStore, ByoaKeyStore>();
        builder.Services.AddScoped<ByoaKeyService>();
        // GitHub #208: the drawer's opt-in short-lived credential behind a gateway (token command, RFC 8693 exchange).
        builder.Services.AddSingleton<Antiphon.Server.Application.Interfaces.IByoaTokenCommandRunner, ByoaTokenCommandRunner>();
        builder.Services.AddHttpClient(ByoaGatewayCredentialService.ExchangeClientName, c => c.Timeout = TimeSpan.FromSeconds(30));
        builder.Services.AddScoped<ByoaGatewayCredentialService>();
        builder.Services.AddSingleton<ByoaKeyRateLimiter>();
        builder.Services.AddSingleton<IResettableCache>(sp => sp.GetRequiredService<ByoaKeyRateLimiter>());
        builder.Services.AddSingleton<ReviewSignInProtection>();
        builder.Services.AddOptions<Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationOptions>(ReviewViewer.AuthScheme)
            .Configure<IOptions<ReviewSettings>, ReviewSignInProtection>((o, review, protection) =>
            {
                o.DataProtectionProvider = protection.Provider;
                o.Events.OnValidatePrincipal = context =>
                {
                    // CARD-2188 S3 (D-7): a ticket must match the mode; a GitHub ticket is refused in OIDC mode and back.
                    if (!ReviewSessionValidation.Accepts(review.Value.Auth, context.Principal))
                        context.RejectPrincipal();
                    return Task.CompletedTask;
                };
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
        // GitHub #94: eval concurrency and the optional per-eval spend ceiling. Unset keys stay at one-at-a-time and no ceiling.
        builder.Services.AddOptions<ReviewEvalBudgetSettings>()
            .Bind(builder.Configuration.GetSection(ReviewEvalBudgetSettings.SectionName))
            .Validate(o => (o.ReplyIntentCloses ?? []).All(outcome => ReviewReplyIntents.ParseOutcome(outcome) is not null),
                $"{ReviewEvalBudgetSettings.SectionName}:ReplyIntentCloses must name reply outcomes: {string.Join(", ", ReviewReplyIntents.Outcomes.Select(o => o.Value))}.")
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<ReviewEvalBudgetSettings>, ReviewEvalBudgetSettingsValidator>();
        builder.Services.AddOptions<ReviewActivationEvalSettings>()
            .Bind(builder.Configuration.GetSection(ReviewActivationEvalSettings.SectionName))
            .Validate(options => options.Problems().Count == 0, "Review:ActivationEval:Suite must be an eval suite folder name.")
            .Validate<IOptions<ReviewSettings>>((options, review) => !options.Enabled || !review.Value.Sources.Any(source => source.Name is
                ReviewActivationEvalSettings.PolicySource or ReviewActivationEvalSettings.ChecksSource or ReviewActivationEvalSettings.OverlaySource),
                "Review:Sources cannot use an activation audit source name while Review:ActivationEval is enabled.")
            .ValidateOnStart();
        builder.Services.AddOptions<ReviewAgentSettings>()
            .Bind(builder.Configuration.GetSection(ReviewAgentSettings.SectionName))
            .Validate(s => ReviewAgentTransports.IsKnown(s.Transport),
                $"{ReviewAgentSettings.SectionName}:Transport must be '{ReviewAgentTransports.Delegation}' (the default), '{ReviewAgentTransports.Cli}' "
                + $"or '{ReviewAgentTransports.Api}'.")
            .ValidateOnStart();
        // GitHub #120: an unknown CLI profile, or one that cannot keep a reviewer read-only, stops startup with its key.
        builder.Services.AddSingleton<IValidateOptions<ReviewAgentSettings>, ReviewAgentCliProfileValidator>();
        // GitHub #143: per-folder and per-category reviewer models; a row naming no model, two, an unknown tier or an unsafe profile stops startup.
        builder.Services.AddOptions<ReviewReviewerSettings>()
            .Bind(builder.Configuration.GetSection(ReviewReviewerSettings.SectionName))
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<ReviewReviewerSettings>, ReviewReviewerSettingsValidator>();
        // GitHub #118: an unknown Review:ModelCache:Mode stops startup with its key.
        builder.Services.AddOptions<ReviewModelCacheSettings>()
            .Bind(builder.Configuration.GetSection(ReviewModelCacheSettings.SectionName))
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<ReviewModelCacheSettings>, ReviewModelCacheSettingsValidator>();
        // GitHub #129: reviewer trace propagation (off by default); a bad OtlpEndpoint stops startup with its key.
        builder.Services.AddOptions<ReviewTracePropagationSettings>()
            .Bind(builder.Configuration.GetSection(ReviewTracePropagationSettings.SectionName))
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<ReviewTracePropagationSettings>, ReviewTracePropagationSettingsValidator>();
        // GitHub #125: the OTLP trace exporter (off by default). Its headers are read through a config key only and never logged;
        // a bad endpoint, protocol, headers value or limit stops startup with its key, never its value.
        builder.Services.AddOptions<ReviewTraceOtlpSettings>()
            .Bind(builder.Configuration.GetSection(ReviewTraceOtlpSettings.SectionName))
            .PostConfigure(s =>
            {
                if (!string.IsNullOrWhiteSpace(s.HeadersConfigKey))
                    s.ResolvedHeaders = builder.Configuration[s.HeadersConfigKey.Trim()];
            })
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<ReviewTraceOtlpSettings>, ReviewTraceOtlpSettingsValidator>();
        // GitHub #124: the Trace tab's external viewer link (none by default); a bad ViewerUrl template stops startup with its key.
        builder.Services.AddOptions<ReviewTraceViewerSettings>()
            .Bind(builder.Configuration.GetSection(ReviewTraceViewerSettings.SectionName))
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<ReviewTraceViewerSettings>, ReviewTraceViewerSettingsValidator>();
        // GitHub #117: a bad rationale template, facts path pattern, change-ticket pattern or RequireFacts entry stops startup with its key.
        builder.Services.AddOptions<ReviewPolicySettings>()
            .Bind(builder.Configuration.GetSection(ReviewPolicySettings.SectionName))
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<ReviewPolicySettings>, ReviewPolicySettingsValidator>();
        // GitHub #200: Post rows that compare different PlacementScore values are logged as a warning at startup.
        builder.Services.AddHostedService<ReviewPolicyStartupWarnings>();
        // GitHub #292: shared reviewer sessions whose Claude Code config directory cannot be written are logged at startup.
        builder.Services.AddHostedService<ReviewReviewerStartupWarnings>();
        builder.Services.AddOptions<ReviewContextSelectionSettings>()
            .Bind(builder.Configuration.GetSection(ReviewContextSelectionSettings.SectionName))
            .Validate(s => Enum.IsDefined(s.Verify.Mode)
                && Enum.IsDefined(s.Verify.Pool)
                && Enum.IsDefined(s.Packs.Mode)
                && s.Packs.BudgetTokens is >= 32 and <= 16_000
                && s.Verify.BudgetTokens is > 0 and <= int.MaxValue / 4
                && s.Splitters.MaxUnitTokens is > 0 and <= int.MaxValue / 4
                && s.Verify.Scorers.All(scorer => Enum.IsDefined(scorer.Kind)
                    && (scorer.Kind == ReviewContextScorerKind.Heuristic ||
                        (Enum.IsDefined(scorer.Question) && Enum.IsDefined(scorer.ScoreReading)
                            && !string.IsNullOrWhiteSpace(scorer.Chain) && !string.IsNullOrWhiteSpace(scorer.Instructions)
                            && scorer.MaxStateTokens is >= 64 and <= 30_000 && scorer.MaxQuestionChars is > 0 and <= 150_000
                            && (scorer.Question != ReviewContextQuestionKind.Score || scorer.LevelDescriptions is null ||
                                (scorer.LevelDescriptions.Length == 5 && scorer.LevelDescriptions.All(level => !string.IsNullOrWhiteSpace(level))))))),
                "Review context selection requires known modes, valid scorers and positive token budgets.")
            .ValidateOnStart();
        // GitHub #172: the context-plan node (off by default); a bad mode or budget stops startup with its key.
        builder.Services.AddOptions<ReviewContextPlanSettings>()
            .Bind(builder.Configuration.GetSection(ReviewContextPlanSettings.SectionName))
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<ReviewContextPlanSettings>, ReviewContextPlanSettingsValidator>();
        // GitHub #274: the per-repository context-miss map (half-life, minimum pull requests, aliases); a bad value stops startup with its key.
        builder.Services.AddOptions<ReviewContextMapSettings>()
            .Bind(builder.Configuration.GetSection(ReviewContextMapSettings.SectionName))
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<ReviewContextMapSettings>, ReviewContextMapSettingsValidator>();
        // GitHub #344: when an ignored pull request comes back to its person (forever, push or gate); a bad value stops startup.
        builder.Services.AddOptions<ReviewQueueSettings>()
            .Bind(builder.Configuration.GetSection(ReviewQueueSettings.SectionName))
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<ReviewQueueSettings>, ReviewQueueSettingsValidator>();
        // GitHub #358: when the per-check report flags a check; a negative threshold or a share outside 0..1 stops startup.
        builder.Services.AddOptions<ReviewStatsCheckSettings>()
            .Bind(builder.Configuration.GetSection(ReviewStatsCheckSettings.SectionName))
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<ReviewStatsCheckSettings>, ReviewStatsCheckSettingsValidator>();
        // GitHub #346: author resolution for pull requests a service account opened; a blank entry or a bad pattern stops startup.
        builder.Services.AddOptions<ReviewAuthorSettings>()
            .Bind(builder.Configuration.GetSection(ReviewAuthorSettings.SectionName))
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<ReviewAuthorSettings>, ReviewAuthorSettingsValidator>();
        // GitHub #324: how the review engine spends code-host calls (read scope, budget, persisted answers, the daily reconcile).
        builder.Services.AddOptions<ReviewCodeHostCallSettings>()
            .Bind(builder.Configuration.GetSection(ReviewCodeHostCallSettings.SectionName))
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<ReviewCodeHostCallSettings>, ReviewCodeHostCallSettingsValidator>();
        // GitHub #138: file classes for the decision diff window (and #137's size exclusions); a bad class name or glob stops startup.
        builder.Services.AddOptions<ReviewFileSettings>()
            .Bind(builder.Configuration.GetSection(ReviewFileSettings.SectionName))
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<ReviewFileSettings>, ReviewFileSettingsValidator>();
        // CARD-2494: the classifier is rebuilt when Review:Files changes (a live section, SettingOverridesComposition).
        ReviewFileClassifierSource.Register(builder.Services);
        builder.Services.AddSingleton<IReviewUnitSplitter, ReviewCSharpUnitSplitter>();
        builder.Services.AddSingleton<IReviewUnitSplitter, ReviewTextUnitSplitter>();
        if (builder.Configuration.GetValue<bool>($"{ReviewContextSelectionSettings.SectionName}:Splitters:{nameof(ReviewSplitterSettings.TreeSitterEnabled)}"))
            builder.Services.AddSingleton<IReviewUnitSplitter, Antiphon.Review.Splitters.TreeSitter.TreeSitterReviewUnitSplitter>();
        builder.Services.Configure<ReviewPollingSettings>(builder.Configuration.GetSection(ReviewPollingSettings.SectionName));
        builder.Services.Configure<ReviewMentionReplySettings>(builder.Configuration.GetSection(ReviewMentionReplySettings.SectionName));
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
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<DesktopRunnerHostPollClient>()));
        builder.Services.AddScoped<IHostStatsCountersStore, HostStatsCountersStore>();
        builder.Services.AddScoped<IHostLoadCapacityStore, HostLoadCapacityStore>();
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
        // CARD-0824 S1c S-2: the Delegation binding retains its grammar and configuration shape checks.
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
        builder.Services.Configure<WatchdogSettings>(builder.Configuration.GetSection(WatchdogSettings.SectionName));
        builder.Services.Configure<SessionReconciliationSettings>(builder.Configuration.GetSection("SessionReconciliation"));
        builder.Services.AddSingleton<IValidateOptions<HangfireSettings>, HangfireSettingsValidator>();
        builder.Services.AddOptions<HangfireSettings>()
            .Bind(builder.Configuration.GetSection("Hangfire"))
            .ValidateOnStart();
        builder.Services.AddZombieCensusSettings(builder.Configuration, OperatingSystem.IsWindows());
        builder.Services.AddSingleton<IValidateOptions<AlarmSettings>, AlarmSettingsValidator>();
        builder.Services.AddOptions<AlarmSettings>()
            .Bind(builder.Configuration.GetSection("Alarms"))
            .ValidateOnStart();
        // WorkspaceDiskLow, channel alerts and runner-local dispatch admission share samples.
        builder.Services.AddSingleton<WorkspaceDiskPressure>();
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
        builder.Services.AddOptions<RepositoryGitMaintenanceSettings>()
            .Bind(builder.Configuration.GetSection(RepositoryGitMaintenanceSettings.SectionName))
            .Validate(s => !s.Validate().Any(), "RepositoryGitMaintenance settings are invalid.")
            .ValidateOnStart();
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
            .Bind(builder.Configuration.GetSection(SupervisionSettings.SectionName))
            .ValidateOnStart();
        // GitHub #188: this process's start, so an attempt that ended while the server was down is not a Herdr failure.
        builder.Services.AddSingleton(sp => new Antiphon.Server.Application.Core.ServerBootClock(
            System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime(),
            TimeSpan.FromMinutes(sp.GetRequiredService<IOptions<SupervisionSettings>>().Value.ServerOutageCatchUpMinutes)));
        builder.Services.AddScoped<AlwaysOnSeatRecoveryService>();
        builder.Services.AddScoped<IAlwaysOnSeatRecoveryStore, AlwaysOnSeatRecoveryStore>();
        builder.Services.AddOptions<SubscriptionUsageMonitoringSettings>()
            .Bind(builder.Configuration.GetSection("SubscriptionUsageMonitoring"))
            .Validate(settings => settings.HasValidCodexEnrollments(),
                "Standing Codex quota requires a non-empty, bounded catalog of distinct, runner-bound enrollments.")
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<SubscriptionQuotaGateSettings>, SubscriptionQuotaGateSettingsValidator>();
        builder.Services.AddOptions<SubscriptionQuotaGateSettings>()
            .Bind(builder.Configuration.GetSection("SubscriptionQuotaGate"))
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<ExpectationWatchdogSettings>, ExpectationWatchdogSettingsValidator>();
        builder.Services.AddOptions<ExpectationWatchdogSettings>()
            .Bind(builder.Configuration.GetSection(ExpectationWatchdogSettings.SectionName))
            .ValidateOnStart();
        // CARD-2495 (Review 841e5401 A-1): per scope from the live options, as the job and the status service read it; every consumer is scoped.
        builder.Services.AddScoped(sp => sp.GetRequiredService<IOptions<ExpectationWatchdogSettings>>().Value.Timing);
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
        builder.Services.AddSingleton<IValidateOptions<RetentionSettings>, RetentionSettingsValidator>();
        builder.Services.AddOptions<RetentionSettings>()
            .Bind(builder.Configuration.GetSection(RetentionSettings.SectionName))
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<AgentTuiSettings>, AgentTuiSettingsValidator>();
        builder.Services.AddOptions<AgentTuiSettings>()
            .Bind(builder.Configuration.GetSection("AgentTui"))
            .ValidateOnStart();

        // The app-wide key ring reads DataProtection:*, with the deprecated AgentTui:KeyRingPath and
        // AgentTui:KeyProtection:* merged in by the binder (one place; conflicts refuse the ring).
        var dataProtection = DataProtectionSettingsBinder.Resolve(builder.Configuration);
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
        string? keyRingPath = null;
        try
        {
            keyRingPath = dataProtection.Settings.ResolveKeyRingPath(agentTuiPathEnvironment);
        }
        catch (Exception exception) when (exception is InvalidOperationException
                                          or PlatformNotSupportedException)
        {
            // Managed-secret operations fail closed through the readiness guard. Wrapper-managed
            // profiles do not use the protector and remain available without a supported key path.
        }
        DataProtectionKeyRingSetup.Configure(
            builder.Services,
            dataProtection,
            agentTuiPlatform,
            keyRingPath,
            builder.Environment.ContentRootPath);

        // GitHub #323: the on-disk store for cached remote data and tracked state (Store:*), first used for CODEOWNERS. Its root is
        // read once, at first use; the rest of Store:* is read on each use, so a database override applies at once.
        builder.Services.AddOptions<StoreSettings>()
            .Bind(builder.Configuration.GetSection(StoreSettings.SectionName))
            .Validate(s => s.Problems().Count == 0, "Store settings are not valid; see docs/features/012-review-engine/api.md (GitHub #323).")
            .ValidateOnStart();
        builder.Services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptionsMonitor<StoreSettings>>();
            // The host's final configuration: a test host adds its own sources (its scratch key ring) after this composition runs.
            var keyRingPath = DataProtectionSettingsBinder.Resolve(sp.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>())
                .Settings.KeyRingPath;
            return new Antiphon.Server.Infrastructure.Store.LocalStore(
                AntiphonDataPaths.ResolveStoreRoot(agentTuiPathEnvironment, settings.CurrentValue.Root, keyRingPath),
                settings, sp.GetService<TimeProvider>() ?? TimeProvider.System,
                sp.GetRequiredService<ILogger<Antiphon.Server.Infrastructure.Store.LocalStore>>());
        });
        builder.Services.AddSingleton<ILocalStore>(sp => sp.GetRequiredService<Antiphon.Server.Infrastructure.Store.LocalStore>());
        builder.Services.AddHostedService<Antiphon.Server.Infrastructure.Store.LocalStoreSweeper>();
    }

    public static void AddAntiphonRunners(this WebApplicationBuilder builder)
    {
        // Agent registry (E02) — typed config + fail-fast validator + adapter factory
        builder.Services.AddSingleton<IValidateOptions<AgentRegistrySettings>, AgentRegistrySettingsValidator>();
        builder.Services.AddOptions<AgentRegistrySettings>()
            .Bind(builder.Configuration.GetSection("Agents"))
            .ValidateOnStart();
        builder.Services.AddSingleton<AgentRegistry>();
        // Codex boundary (docs/agent-kinds.md): one integration per kind with kind-specific behaviour.
        // Slice 13b: the statics' default registries are filled here too (already done by the module
        // initializer in AgentKindDefaultsRegistration; idempotent).
        CodexAgentKindRegistration.RegisterDefaults();
        builder.Services.AddSingleton<IAgentKindIntegration, CodexRunnerAgentKindIntegration>();
        builder.Services.AddSingleton<IAgentKindIntegrations, AgentKindIntegrations>();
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
        builder.Services.AddScoped<IRemoteSpillCourierStore, RemoteSpillCourierStore>();
        builder.Services.AddSingleton<RemoteSpillCourier>();
        // CARD-0824 S1c: the role allow-list for slot leases, read from the options monitor at each decision.
        builder.Services.AddSingleton<WorkspaceSlotRoleGate>();
        builder.Services.AddSingleton<RefOnlyDesktopGate>();
        builder.Services.AddScoped<IBootReplyStore, BootReplyStore>();
        builder.Services.AddScoped<ISessionStateDeletionStore, SessionStateDeletionStore>();
        builder.Services.AddScoped<ITaskWorkspaceContextStore, TaskWorkspaceContextStore>();
        builder.Services.AddScoped<TaskWorkspaceContextResolver>();
        builder.Services.AddScoped<ITaskWorkspaceContextReader>(sp => sp.GetRequiredService<TaskWorkspaceContextResolver>());
        builder.Services.AddScoped<ICardWorktreeCleanupStore, CardWorktreeCleanupStore>();
        builder.Services.AddScoped<ICardWorktreeExecutorStore, CardWorktreeExecutorStore>();
        builder.Services.AddScoped<IHostLoadIngestStore, HostLoadIngestStore>();
        builder.Services.AddScoped<CardWorktreeCleanupService>();
        builder.Services.AddScoped<IRefOnlyPreparationStore, RefOnlyPreparationStore>();
        builder.Services.AddScoped<RefOnlyDesktopProvisioner>();
        builder.Services.AddScoped<IRemoteWorkspaceStore, RemoteWorkspaceStore>();
        builder.Services.AddScoped<RemoteWorkspaceService>();
        // CARD-0657 D-1: the pre-attribution sync the completion evaluator prepares through.
        builder.Services.AddScoped<IRemoteSettlementSync>(sp => sp.GetRequiredService<RemoteWorkspaceService>());
        builder.Services.AddHttpClient<SessionRunnerHttpClient>(nameof(SessionRunnerHttpClient), (sp, client) =>
        {
            var runnerSettings = sp.GetRequiredService<IOptions<SessionRunnerSettings>>().Value;
            client.Timeout = TimeSpan.FromSeconds(Math.Max(1, runnerSettings.RequestTimeoutSeconds));
        });
        builder.Services.AddSingleton<DesktopRunnerHostPollClient>();
        builder.Services.AddHttpClient(SessionRunnerHttpClient.WorkspaceSlotClientName,
                client => client.Timeout = DirectWorkspaceSlotWire.MutationTimeout)
            .RedactLoggedHeaders(_ => true)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false });
        builder.Services.AddTransient<IDirectWorkspaceSlotClient>(sp => sp.GetRequiredService<SessionRunnerHttpClient>());
        builder.Services.AddSingleton<RunnerAlarmState>();
        builder.Services.AddSingleton<AlarmWakeQueue>();
        builder.Services.AddScoped<IOrchestratorInstructionsStore, OrchestratorInstructionsStore>();
        builder.Services.AddSingleton<OrchestratorInstructionsService>();
        builder.Services.AddSingleton<IOrchestratorInstructionsSignals>(sp =>
            sp.GetRequiredService<OrchestratorInstructionsService>());
        builder.Services.AddSingleton<IRunnerEligibilityObserver, CompositeRunnerEligibilityObserver>();
        builder.Services.AddHostedService<OrchestratorInstructionsHostedService>();
        builder.Services.AddSingleton<IRepositoryFenceObserver>(sp => sp.GetRequiredService<AlarmWakeQueue>());
        builder.Services.AddSingleton<IRunnerAlarmExclusion, RunnerStateAlarmExclusion>();
        // GitHub #184: a review-only host has no session runner, so the desktop row is never probed.
        var desktopRunnerOff = ReviewOnlyComposition.IsReviewOnly(builder.Configuration);
        // GitHub #252: and request paths (Attention, Needs me) do not ask it for its sessions.
        builder.Services.AddSingleton(new ServerHostMode(desktopRunnerOff));
        builder.Services.AddSingleton<PhoneHomeRunnerDirectory>(sp => new PhoneHomeRunnerDirectory(
            sp.GetRequiredService<SessionRunnerHttpClient>(),
            sp.GetRequiredService<IOptions<PhoneHomeRunnerSettings>>(),
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<RemoteSpillCourier>(),
            sp.GetRequiredService<ILogger<PhoneHomeRunnerDirectory>>(),
            sp.GetService<IRunnerEligibilityObserver>(),
            sp.GetRequiredService<DesktopRunnerHostPollClient>(),
            sp.GetRequiredService<IAgentKindIntegrations>(),
            desktopRunnerOff: desktopRunnerOff,
            hostStats: sp.GetRequiredService<HostStatsCache>()));
        builder.Services.AddHostedService(sp => sp.GetRequiredService<PhoneHomeRunnerDirectory>());
        builder.Services.AddSingleton<ISessionRunnerDirectory>(sp => sp.GetRequiredService<PhoneHomeRunnerDirectory>());
        builder.Services.AddSingleton<IPhoneHomeRunnerDirectory>(sp => sp.GetRequiredService<PhoneHomeRunnerDirectory>());
        builder.Services.AddSingleton<IPhoneHomeRecoveryDirectory>(sp => sp.GetRequiredService<PhoneHomeRunnerDirectory>());
        builder.Services.AddSingleton<IRunnerEligibilitySnapshotSource>(sp => sp.GetRequiredService<PhoneHomeRunnerDirectory>());
        builder.Services.AddSingleton<ISessionRunnerClient, RoutingSessionRunnerClient>();
        // The /events SSE stream must never hit HttpClient.Timeout (a long-lived response is not a
        // slow request) — liveness is handled by runner keepalives + the client-side idle watchdog.
        builder.Services.AddHttpClient(SessionRunnerHttpClient.EventStreamClientName, client =>
        {
            client.Timeout = Timeout.InfiniteTimeSpan;
        });
    }

    public static void AddAntiphonHttpHost(this WebApplicationBuilder builder, PostgresConnection applicationPostgres)
    {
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
            // GitHub #235: read on each access, so PersonMiddleware's later swap to the real person is seen everywhere.
            return currentUser is null
                ? throw new InvalidOperationException("ICurrentUser not available. Ensure CurrentUserMiddleware is registered in the pipeline.")
                : new Antiphon.Server.Api.Middleware.RequestCurrentUser(httpContextAccessor, currentUser);
        });
        builder.Services.AddHttpContextAccessor();
    }

    public static void AddAntiphonApplication(this WebApplicationBuilder builder)
    {
        // Application services
        builder.Services.AddScoped<IWorkflowTemplateStore, WorkflowTemplateStore>();
        builder.Services.AddScoped<WorkflowTemplateService>();
        builder.Services.AddScoped<WorkspaceHookService>();
        builder.Services.AddScoped<IAgentSessionStore, AgentSessionStore>();
        builder.Services.AddScoped<AgentSessionService>();
        // GitHub #147: a session's stored transcript as an OTLP/JSONL trace.
        builder.Services.AddScoped<ISessionTranscriptTraceStore, SessionTranscriptTraceStore>();
        builder.Services.AddScoped<ISessionRunnerCatalogueStore, SessionRunnerCatalogueStore>();
        builder.Services.AddScoped<ISessionOwnerLookupStore, SessionOwnerLookupStore>();
        builder.Services.AddScoped<SessionTranscriptTraceService>();
        builder.Services.AddScoped<AgentSessionLaunchComposer>();
        builder.Services.AddScoped<IAgentSessionLaunchComposerStore, AgentSessionLaunchComposerStore>();
        // Cancel/escalate on a delegated task must actually stop the delegate, not just relabel the row.
        builder.Services.AddScoped<IDelegateSessionStopper>(sp => sp.GetRequiredService<AgentSessionService>());
        builder.Services.AddScoped<IRunAttemptStallStore, RunAttemptStallStore>();
        builder.Services.AddScoped<RunAttemptStallDetector>();
        builder.Services.TryAddScoped<IOrchestratorStore, OrchestratorStore>();
        builder.Services.AddScoped<OrchestratorService>();
        builder.Services.AddScoped<IExternalTrackerSyncStore, ExternalTrackerSyncStore>();
        builder.Services.AddScoped<IGitHubReviewPickupStore, GitHubReviewPickupStore>();
        builder.Services.AddScoped<GitHubReviewWorker>();
        builder.Services.AddScoped<ExternalTrackerSyncService>();
        // Delegated agent tasks (feature 007). The reply service is a SINGLETON because the runtime's
        // transcript observer (itself a singleton) calls it on every turn-end; it opens its own scope.
        builder.Services.AddSingleton<DelegationWorkspaceResolver>();
        // CARD-0063: each repo's antiphon.areas.json. A SINGLETON so its per-path, mtime-keyed cache
        // survives between the dispatcher's 5 s scopes; it can never fail a dispatch (a missing or
        // malformed map degrades to "no names known").
        builder.Services.AddSingleton<AreaMapLoader>();
        builder.Services.AddScoped<IDelegationWorktreeStore, DelegationWorktreeStore>();
        builder.Services.AddScoped<DelegationWorktreeService>();
        builder.Services.AddScoped<IAgentTaskWorktreeBaseResolverStore, AgentTaskWorktreeBaseResolverStore>();
        builder.Services.AddScoped<AgentTaskWorktreeBaseResolver>();
        builder.Services.AddScoped<ICardSiblingInventoryStore, CardSiblingInventoryStore>();
        builder.Services.AddScoped<ICardSiblingInspectionStore, CardSiblingInspectionStore>();
        builder.Services.AddScoped<CardSiblingInspectionService>();
        builder.Services.AddScoped<ICardSiblingInspectionQueueStore, CardSiblingInspectionQueueStore>();
        builder.Services.AddSingleton<CardSiblingInspectionQueue>();
        builder.Services.AddHostedService<CardSiblingInspectionHostedService>();
        builder.Services.AddScoped<IDispatchBaseWarningIntentStore, DispatchBaseWarningIntentStore>();
        builder.Services.AddScoped<DispatchBaseWarningIntentService>();
        builder.Services.TryAddScoped<IDelegationOpenGateStore, DelegationOpenGateStore>();
        builder.Services.AddScoped<DelegationOpenGate>();
        builder.Services.AddScoped<IWorktreeHealthStore, WorktreeHealthStore>();
        builder.Services.AddScoped<WorktreeHealthService>();
        builder.Services.AddScoped<IInterimVerificationStore, InterimVerificationStore>();
        builder.Services.AddScoped<InterimVerificationPolicy>();
        builder.Services.AddScoped<IRunnerDefaultSettingsStore, RunnerDefaultSettingsStore>();
        builder.Services.AddScoped<RunnerDefaultSettingsService>();
        builder.Services.AddScoped<IDispatchConcurrencySettingsStore, DispatchConcurrencySettingsStore>();
        builder.Services.AddScoped<DispatchConcurrencySettingsService>();
        builder.Services.AddScoped<ITerminalTaskResidueStore, TerminalTaskResidueStore>();
        builder.Services.AddScoped<IStandingSessionOwnershipStore, StandingSessionOwnershipStore>();
        builder.Services.AddScoped<IStandingSpecialistSeatPolicyStore, StandingSpecialistSeatPolicyStore>();
        builder.Services.AddScoped<IStandingContinuityStore, StandingContinuityStore>();
        builder.Services.AddScoped<IStandingBootAttentionStore, StandingBootAttentionStore>();
        builder.Services.AddScoped<ITaskSupervisionNoticeWriterStore, TaskSupervisionNoticeWriterStore>();
        builder.Services.AddScoped<ITaskSupervisionNoticeStore, TaskSupervisionNoticeStore>();
        builder.Services.AddScoped<ILateFailedReportStore, LateFailedReportStore>();
        builder.Services.AddScoped<ITaskDeadlineStore, TaskDeadlineStore>();
        builder.Services.AddScoped<ICeilingHoldFactsStore, CeilingHoldFactsStore>();
        builder.Services.AddScoped<ITaskProgressStore, TaskProgressStore>();
        builder.Services.AddScoped<ITaskReportTurnStore, TaskReportTurnStore>();
        builder.Services.AddScoped<IDispatchModelAliasStore, DispatchModelAliasStore>();
        builder.Services.AddScoped<ICommitRecoveryObligationsStore, CommitRecoveryObligationsStore>();
        builder.Services.AddScoped<IAgentTaskStore, AgentTaskStore>();
        builder.Services.AddScoped<IRegisteredProjectRootStore, RegisteredProjectRootStore>();
        builder.Services.AddScoped<AgentTaskService>();
        builder.Services.Configure<TerminalRunnerSeatReleaseOptions>(
            builder.Configuration.GetSection(TerminalRunnerSeatReleaseOptions.SectionName));
        builder.Services.AddSingleton<TerminalRunnerSeatReleasePolicy>();
        builder.Services.AddSingleton<TerminalRunnerSeatDiscoveryState>();
        builder.Services.AddScoped<ITerminalRunnerSeatReleaseStore, TerminalRunnerSeatReleaseStore>();
        builder.Services.AddScoped<TerminalRunnerSeatReleaseService>();
        builder.Services.Configure<BlockedTaskParkingOptions>(
            builder.Configuration.GetSection(BlockedTaskParkingOptions.SectionName));
        builder.Services.AddScoped<IBlockedTaskParkingStore, BlockedTaskParkingStore>();
        builder.Services.AddScoped<ICurrentTaskWorkspaceReader>(sp => sp.GetRequiredService<TaskWorkspaceContextResolver>());
        builder.Services.AddScoped<BlockedTaskParkingService>();
        builder.Services.AddScoped<LocalTaskParkPublisher>();
        builder.Services.AddScoped<ITaskParkPublicationStore, TaskParkPublicationPersistence>();
        builder.Services.AddScoped<TaskParkPublicationService>();
        builder.Services.AddScoped<IBlockedTaskSyncRecoveryStore, BlockedTaskSyncRecoveryStore>();
        builder.Services.AddScoped<BlockedTaskSyncRecoveryService>();
        builder.Services.AddScoped<ISettlementSyncRecoveryStore, SettlementSyncRecoveryStore>();
        builder.Services.AddScoped<ISettlementSyncPublicationReader, SettlementSyncPublicationReader>();
        builder.Services.AddScoped<ICardWorktreeMirrorCleanupStore, CardWorktreeMirrorCleanupStore>();
        builder.Services.AddScoped<SettlementSyncRecoveryService>();
        builder.Services.AddScoped<IAgentTaskInputStore, AgentTaskInputStore>();
        builder.Services.AddScoped<IAgentBundleAttachmentStore, AgentBundleAttachmentStore>();
        builder.Services.AddScoped<IAgentTaskCardBinderStore, AgentTaskCardBinderStore>();
        builder.Services.AddScoped<AgentTaskInputService>();
        builder.Services.AddScoped<IAgentTaskDecisionQuestionStore, AgentTaskDecisionQuestionStore>();
        builder.Services.AddScoped<AgentTaskDecisionQuestionService>();
        builder.Services.AddScoped<ISourceLandingAdmissionStore, SourceLandingAdmissionStore>();
        builder.Services.AddScoped<SourceLandingAdmission>();
        // CARD-0604 D-19 (Cut B): where a Mutation's verification snapshot physically lives. The
        // directory resolves by the TASK's runner id, so a server2-bound Mutation never has its
        // custody, restoration or removal answered by the desktop filesystem (G-33, G-38).
        builder.Services.AddScoped<IVerificationWorkspace, Antiphon.Server.Infrastructure.Git.LocalVerificationWorkspace>();
        builder.Services.AddScoped<IVerificationWorkspaceDirectory,
            Antiphon.Server.Infrastructure.Agents.SessionRunner.VerificationWorkspaceDirectory>();
        builder.Services.AddScoped<VerificationExecutionService>();
        builder.Services.AddScoped<IVerificationExecutionStore, VerificationExecutionStore>();
        builder.Services.AddScoped<IVerificationCleanupStore, VerificationCleanupStore>();
        builder.Services.AddScoped<IRunnerSlotStore, RunnerSlotStore>();
        builder.Services.AddScoped<IVerificationCustodyReleaseRecorder, VerificationCustodyReleaseRecorder>();
        builder.Services.AddScoped<VerificationCleanupService>();
        builder.Services.AddScoped<IAgentTaskPipelineStatusStore, AgentTaskPipelineStatusStore>();
        builder.Services.AddScoped<AgentTaskPipelineStatusService>();
        // CARD-1729 Phase 9, round (d): the transaction and locking ports over the scoped context.
        builder.Services.AddScoped<IUnitOfWork, EfUnitOfWork>();
        builder.Services.AddScoped<ITranscriptPromptSpanStore, TranscriptPromptSpanStore>();
        builder.Services.AddScoped<IHostCleanupStore, HostCleanupStore>();
        builder.Services.AddScoped<HostCleanupService>();
        builder.Services.AddScoped<IHostCleanupAttentionStore, HostCleanupAttentionStore>();
        builder.Services.AddScoped<IRowLocks, EfRowLocks>();
        builder.Services.AddScoped<IAdvisoryLocks, EfAdvisoryLocks>();
        builder.Services.AddScoped<ISetBasedWriter, EfSetBasedWriter>();
        builder.Services.AddScoped<IHostBudgetStore, HostBudgetStore>();
        builder.Services.AddScoped<HostBudgetService>();
        builder.Services.AddScoped<IKeepSixShortfallStore, KeepSixShortfallStore>();
        builder.Services.AddScoped<KeepSixShortfall>();
        builder.Services.AddScoped<ICallerWakeStore, CallerWakeStore>();
        builder.Services.AddScoped<CallerWakeService>();
        builder.Services.AddScoped<IKeepSixStore, KeepSixStore>();
        builder.Services.AddScoped<KeepSixService>();
        builder.Services.AddScoped<IOrchestratorInstructionsSnapshotStore, OrchestratorInstructionsSnapshotStore>();
        builder.Services.AddScoped<OrchestratorInstructionsSnapshotBuilder>();
        builder.Services.AddSingleton<AgentTaskLandQueue>();
        builder.Services.AddSingleton<ILandingGit, LandingGit>();
        builder.Services.AddSingleton<RepositoryChildJournalInspector>();
        builder.Services.AddScoped<IRunnerAlarmNotifier, QueueRunnerAlarmNotifier>();
        builder.Services.AddScoped<IRunnerAlarmStore, RunnerAlarmStore>();
        builder.Services.AddScoped<RunnerAlarmCoordinator>();
        builder.Services.AddSingleton<ILandWorkspace, LandWorkspace>();
        // CARD-0666: a caller start SHA only origin has is fetched at create, never in the dispatch claim.
        builder.Services.AddSingleton<StartRefAvailability>();
        builder.Services.AddSingleton<ITaskProgressGit, TaskProgressGit>();
        builder.Services.AddScoped<TaskCompletionProgressService>();
        builder.Services.AddScoped<IWorktreeRemovalEvidenceStore, WorktreeRemovalEvidenceStore>();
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
        builder.Services.AddSingleton<IRepositoryMutationLease, RepositoryMutationLease>();
        // CARD-0672 D-2: the dispatch-first turnstile shared by the dispatcher and the land service.
        builder.Services.AddSingleton<RepositoryLeaseWaiters>();
        builder.Services.AddScoped<AgentTaskLandingState>();
        builder.Services.AddScoped<IAgentTaskLandStore, AgentTaskLandStore>();
        builder.Services.AddScoped<AgentTaskLandService>();
        builder.Services.AddScoped<ILandNotificationStore, LandNotificationStore>();
        builder.Services.AddScoped<AgentTaskLandNotificationService>();
        // CARD-0747: operator sweep that settles aged terminal notes (dry run unless apply).
        builder.Services.AddScoped<ILandNoteExpirySweepStore, LandNoteExpirySweepStore>();
        builder.Services.AddScoped<IAgedQueueRowExpiryRunner, AgedQueueRowExpiryRunner>();
        builder.Services.AddScoped<IAgedQueueRowExpiryStore, AgedQueueRowExpiryStore>();
        builder.Services.AddScoped<LandNoteExpirySweepService>();
        // CARD-1121: process-local negative receipt-scan proofs; a restart starts empty.
        builder.Services.AddSingleton<LandReceiptScanCache>();
        builder.Services.AddScoped<IAgentTaskLandMonitorStore, AgentTaskLandMonitorStore>();
        builder.Services.AddScoped<AgentTaskLandMonitorService>();
        builder.Services.AddSingleton<LandDeliveryBoundary>();
        builder.Services.AddScoped<AgentTaskLandingProtocol>();
        builder.Services.AddScoped<IAgentTaskLandingProtocolStore, AgentTaskLandingProtocolStore>();
        builder.Services.AddScoped<ILandingProtocolAdmissionReader, LandingProtocolAdmissionReader>();
        // CARD-0589 S4: the land verifier holds a host build slot from the local session runner.
        builder.Services.Configure<LandingSettings>(builder.Configuration.GetSection(LandingSettings.SectionName));
        builder.Services.AddSingleton<IBuildSlotGate, SessionRunnerBuildSlotGate>();
        builder.Services.AddSingleton<ILandExecutionLease, LandExecutionLease>();
        builder.Services.AddSingleton<LandVerificationArtifacts>();
        builder.Services.AddSingleton<ILandingVerifier, LandingVerifier>();
        // CARD-1470/1467: the verifier's live memory-floor wait, read by the land status.
        builder.Services.AddSingleton<LandVerificationWaits>();
        builder.Services.AddScoped<IStageOutcomeStore, StageOutcomeStore>();
        builder.Services.AddScoped<ILandCompletionFactsStore, LandCompletionFactsStore>();
        builder.Services.AddScoped<ILandRecoveryWitnessStore, LandRecoveryWitnessStore>();
        builder.Services.AddScoped<IMergeHelperOutcomeStore, MergeHelperOutcomeStore>();
        builder.Services.AddScoped<StageOutcomeService>();
        // CARD-0140 S3: AgentTuiLaunchResolver is already AddScoped below; the dispatcher's optional
        // constructor parameter picks it up so a pinned standing agent launches from its own profile.
        builder.Services.AddScoped<IAgentTaskDispatcherStore, AgentTaskDispatcherStore>();
        builder.Services.AddScoped<IAgentTaskDispatcherPartialsStore, AgentTaskDispatcherPartialsStore>();
        builder.Services.AddScoped<AgentTaskDispatcher>();
        builder.Services.AddScoped<IPoolDelegateReleaseStore, PoolDelegateReleaseStore>();
        builder.Services.AddScoped<IAgentTaskCeilingDecisionStore, AgentTaskCeilingDecisionStore>();
        builder.Services.AddScoped<IAgentTaskReplyStore, AgentTaskReplyStore>();
        builder.Services.AddSingleton<AgentTaskReplyService>();
        builder.Services.AddScoped<IAgentTaskSnapshotReader, AgentTaskSnapshotReader>();
        builder.Services.AddScoped<ReviewEvidenceBindingService>();
        builder.Services.AddScoped<IReviewEvidenceRecoveryStore, ReviewEvidenceRecoveryStore>();
        builder.Services.AddScoped<ReviewEvidenceRecoveryService>();
        builder.Services.AddOptions<CheckpointReceiptSettings>()
            .Bind(builder.Configuration.GetSection("CheckpointReceipts"));
        builder.Services.AddScoped<ICheckpointReceiptValidator, Antiphon.Server.Infrastructure.Verification.CheckpointReceiptValidator>();
        builder.Services.AddScoped<IReviewEvidenceCorrectionStore, ReviewEvidenceCorrectionStore>();
        builder.Services.AddScoped<ReviewEvidenceCorrectionService>();
        builder.Services.AddScoped<IPipelineHandoffActionStore, PipelineHandoffActionStore>();
        builder.Services.AddScoped<ISpecialistTaskStore, SpecialistTaskStore>();
        builder.Services.AddScoped<PipelineHandoffActionService>();
        // Scheduled check-ins on a running delegate (CARD-0047). The probe is read-only by
        // construction — see its constructor; the queue is the hand-off that keeps the dispatcher's
        // 5 s tick from ever waiting on a check.
        builder.Services.AddScoped<IDelegateCheckProbeStore, DelegateCheckProbeStore>();
        builder.Services.AddScoped<DelegateCheckProbe>();
        builder.Services.AddSingleton<AgentTaskCheckQueue>();
        builder.Services.AddScoped<IAgentTaskCheckStore, AgentTaskCheckStore>();
        builder.Services.AddScoped<AgentTaskCheckService>();
        builder.Services.AddSingleton<ScheduleFireQueue>();
        builder.Services.AddScoped<IScheduledDelegatesStore, ScheduledDelegatesStore>();
        builder.Services.AddScoped<IScheduledDelegates, ScheduledDelegates>();
        builder.Services.AddScoped<IScheduledReviewRunStore, ScheduledReviewRunStore>();
        builder.Services.AddScoped<Antiphon.Server.Application.Review.IScheduledReviewRuns, Antiphon.Server.Application.Review.ScheduledReviewRuns>();
        builder.Services.AddScoped<IScheduleStore, ScheduleStore>();
        // GitHub #257: Command schedules read the repo's commands at the default branch head and run them on the server or a runner.
        builder.Services.AddScoped<IRepoCommandCatalog, CodeHostRepoCommandCatalog>();
        builder.Services.AddSingleton<IRepoCommandHosts, RepoCommandHosts>();
        builder.Services.AddSingleton<ScheduleCommandQueue>();
        builder.Services.AddScoped<ScheduleService>();
        // The standing specialist that interprets a check's bundle (CARD-0047 slice 4). Provisioning is
        // idempotent and self-healing, so it is safe to call at startup and again from any check.
        // CARD-1729 Phase 9: the three specialist provisioners reach their rows through this port.
        builder.Services.AddScoped<IStandingSpecialistStore, StandingSpecialistStore>();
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
        builder.Services.AddScoped<IOutputDistillationStore, OutputDistillationStore>();
        builder.Services.AddScoped(sp => new SpecialistTaskRunner(
            sp.GetRequiredService<ISpecialistTaskStore>(), sp.GetRequiredService<IUnitOfWork>(),
            sp.GetRequiredService<ISetBasedWriter>(), sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<OutputDistillationService>>(), sp.GetService<IAlertService>(),
            sp.GetService<IModelAvailability>()));
        builder.Services.AddScoped<OutputDistillationService>();
        builder.Services.AddScoped<IDiagnoseStore, DiagnoseStore>();
        builder.Services.AddScoped<DiagnoseService>();
        builder.Services.AddScoped<ICardDiagnosisSweepStore, CardDiagnosisSweepStore>();
        builder.Services.AddScoped<CardDiagnosisSweep>();
        // The "what is stuck" projection (CARD-0035). Read-only — every verb it names is an endpoint
        // that already exists, and it is scoped because it is one query burst per request.
        builder.Services.AddScoped<IFailedTaskSessionOwnershipStore, FailedTaskSessionOwnershipStore>();
        builder.Services.AddScoped<IAttentionStore, AttentionStore>();
        builder.Services.AddScoped<AttentionService>();
        builder.Services.AddSingleton<AttentionSummaryCache>();
        // The home-rail projection over cards and unbound delegations (CARD-0002). Read-only —
        // bound tasks nest as a card's worker line; stuckness stays AttentionService.
        builder.Services.AddScoped<IHomeTaskStore, HomeTaskStore>();
        builder.Services.AddScoped<HomeTaskService>();
        builder.Services.AddSingleton<IResettableCache>(sp => sp.GetRequiredService<AttentionSummaryCache>());
        builder.Services.AddScoped<IDiagnosticsBundleStore, DiagnosticsBundleStore>();
        builder.Services.AddScoped<DiagnosticsBundleService>();
        // The read-only projection over the plan files in the repo (mobile-thread spec §D1). A
        // singleton because its 30s catalog cache is the whole point — a phone polling a thread must
        // not stat two dozen files per tap.
        builder.Services.AddSingleton<PlanCatalogService>();
        builder.Services.AddSingleton<IResettableCache>(sp => sp.GetRequiredService<PlanCatalogService>());
        builder.Services.AddScoped<IRetrySchedulerStore, RetrySchedulerStore>();
        builder.Services.AddScoped<RetryScheduler>();
        builder.Services.AddSingleton<OrchestratorControlState>();
        builder.Services.AddSingleton<AgentSessionLaunchQueue>();
        builder.Services.AddSingleton<DispatchBriefRecoveryAdmission>();
        builder.Services.AddScoped<IAgentSessionLaunchQueueStore, AgentSessionLaunchQueueStore>();
        builder.Services.AddSingleton<ILaunchOwnership>(sp => sp.GetRequiredService<AgentSessionLaunchQueue>());
        builder.Services.AddSingleton<ILaunchDrain>(sp => sp.GetRequiredService<AgentSessionLaunchQueue>());
        builder.Services.AddScoped<IOperatorShutdownStore, OperatorShutdownStore>();
        builder.Services.AddSingleton<OperatorShutdownCoordinator>();
        builder.Services.AddScoped<ILlmProviderStore, LlmProviderStore>();
        builder.Services.AddScoped<LlmProviderService>();
        builder.Services.AddScoped<IProjectStore, ProjectStore>();
        builder.Services.AddScoped<IAgentTaskLandRequestStore, AgentTaskLandRequestStore>();
        builder.Services.AddScoped<IAgentTaskLandSourceStore, AgentTaskLandSourceStore>();
        builder.Services.AddScoped<IReviewPollingStore, ReviewPollingStore>();
        builder.Services.AddScoped<IReviewTriggerStore, ReviewTriggerStore>();
        builder.Services.AddScoped<IReviewTriggerCoverageStore, ReviewTriggerCoverageStore>();
        builder.Services.AddScoped<IProjectRuntimeStore, ProjectRuntimeStore>();
        builder.Services.AddScoped<IProjectCascadeStore, ProjectCascadeStore>();
        builder.Services.AddScoped<IProviderEndpointSettingsStore, ProviderEndpointSettingsStore>();
        builder.Services.AddScoped<ProjectService>();
        builder.Services.AddScoped<IPipelineDefinitionStore, PipelineDefinitionStore>();
        builder.Services.AddScoped<PipelineDefinitionService>();
        builder.Services.AddScoped<IPipelineResolutionStore, PipelineResolutionStore>();
        builder.Services.AddScoped<PipelineResolution>();
        builder.Services.AddSingleton<OrchestratorWorkspaceFactGatherer>();
        builder.Services.AddSingleton<IOrchestratorWorkspaceProbe>(sp => sp.GetRequiredService<OrchestratorWorkspaceFactGatherer>());
        builder.Services.AddScoped<IOrchestratorWorkspaceWarningStore, OrchestratorWorkspaceWarningStore>();
        builder.Services.AddScoped<OrchestratorWorkspaceWarningService>();
        builder.Services.AddScoped<IProjectSetupStore, ProjectSetupStore>();
        builder.Services.AddScoped<IGrokRulesStore, GrokRulesStore>();
        builder.Services.AddScoped<ProjectSetupService>();
        builder.Services.AddScoped<IBoardStore, BoardStore>();
        builder.Services.AddScoped<IEntityArchiveStore, EntityArchiveStore>();
        builder.Services.AddScoped<IBoardRuntimeStore, BoardRuntimeStore>();
        builder.Services.AddScoped<BoardService>();
        builder.Services.AddScoped<ICardTaskSettlementStore, CardTaskSettlementStore>();
        builder.Services.AddScoped<CardTaskSettlement>();
        builder.Services.AddScoped<CardService>();
        builder.Services.AddScoped<ICardStore, CardStore>();
        builder.Services.AddScoped<ICardLifecycleTransitionsStore, CardLifecycleTransitionsStore>();
        builder.Services.AddScoped<IBootPromptDeliveryHistoryStore, BootPromptDeliveryHistoryStore>();
        builder.Services.AddScoped<ISessionContextUsageStore, SessionContextUsageStore>();
        builder.Services.AddScoped<ICardContextUsageReader, CardContextUsageReader>();
        builder.Services.AddScoped<IScheduledCardActions>(sp => sp.GetRequiredService<CardService>());
        builder.Services.AddSingleton<CardTaskFileSyncGate>();
        builder.Services.AddSingleton<CardFileBoardLookup>();
        builder.Services.AddSingleton<ICardFileBoardLookup>(sp => sp.GetRequiredService<CardFileBoardLookup>());
        builder.Services.AddSingleton<CardFilePreCommitSweep>(sp =>
        {
            var scopes = sp.GetRequiredService<IServiceScopeFactory>();
            return new CardFilePreCommitSweep(async (repository, ct) =>
            {
                await using var scope = scopes.CreateAsyncScope();
                var files = scope.ServiceProvider.GetRequiredService<CardTaskFileService>();
                await files.SweepRepositoryAsync(repository, ct);
            });
        });
        builder.Services.AddScoped<ICardTaskFileStore, CardTaskFileStore>();
        builder.Services.AddScoped<CardTaskFileService>();
        // CARD-2928: the project list's remembered card-file warnings; the background check works one project out in its own scope,
        // and every CardFileBoardLookup invalidation (each BoardChanged, each project, board and card-visibility write) drops them.
        builder.Services.AddSingleton(sp =>
        {
            var scopes = sp.GetRequiredService<IServiceScopeFactory>();
            return new ProjectCardFileWarningCache(
                sp.GetRequiredService<IOptions<ProjectsSettings>>(),
                sp.GetService<TimeProvider>(),
                async (projectId, ct) =>
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var files = scope.ServiceProvider.GetRequiredService<CardTaskFileService>();
                    return await files.ProjectWarningsAsync(projectId, false, ct);
                },
                sp.GetService<ILogger<ProjectCardFileWarningCache>>(),
                sp.GetRequiredService<CardFileBoardLookup>());
        });
        builder.Services.AddSingleton<IResettableCache>(sp => sp.GetRequiredService<ProjectCardFileWarningCache>());
        builder.Services.AddScoped<Antiphon.Server.Application.Interfaces.ICardFileRepository, Antiphon.Server.Infrastructure.Git.CardFileRepository>();
        builder.Services.AddScoped<ICardCommentStore, CardCommentStore>();
        builder.Services.AddScoped<CardCommentService>();
        // GitHub #182: grill-with-ui questionnaires on cards, the agent UI surface, card proposals and the inbox.
        builder.Services.Configure<CardGrillSettings>(builder.Configuration.GetSection(CardGrillSettings.Section));
        builder.Services.AddScoped<ICardGrillStore, CardGrillStore>();
        builder.Services.AddScoped<IInboxStore, InboxStore>();
        builder.Services.AddScoped<ICardAgentNotifier, CardAgentSessionNotifier>();
        builder.Services.AddScoped<CardGrillService>();
        builder.Services.AddScoped<CardAgentPageService>();
        builder.Services.AddScoped<CardGrillUpstreamService>();
        builder.Services.AddScoped<IReviewWatchedSourceProvider, CardGrillUpstreamSource>();
        // GitHub #235: the team home: people, GitHub team sync with manual overrides, Needs me and Web Push.
        builder.Services.Configure<TeamHomeSettings>(builder.Configuration.GetSection(TeamHomeSettings.Section));
        builder.Services.AddScoped<ITeamHomeStore, TeamHomeStore>();
        builder.Services.AddSingleton<PersonDirectory>();
        builder.Services.AddScoped<NeedsMeService>();
        builder.Services.AddScoped<PersonProfileService>();
        builder.Services.AddScoped<AvatarAssigner>();
        builder.Services.Configure<PeopleAvatarSettings>(builder.Configuration.GetSection(PeopleAvatarSettings.SectionName));
        builder.Services.AddSingleton<Antiphon.Server.Infrastructure.Orchestration.TeamSyncHostedService>();
        builder.Services.AddSingleton<ITeamSyncTrigger>(sp => sp.GetRequiredService<Antiphon.Server.Infrastructure.Orchestration.TeamSyncHostedService>());
        builder.Services.AddHostedService(sp => sp.GetRequiredService<Antiphon.Server.Infrastructure.Orchestration.TeamSyncHostedService>());
        builder.Services.AddSingleton<Antiphon.Server.Infrastructure.Notifications.WebPushKeys>();
        builder.Services.AddHttpClient<Antiphon.Server.Infrastructure.Notifications.WebPushSender>(client => client.Timeout = TimeSpan.FromSeconds(15));
        builder.Services.AddSingleton<Antiphon.Server.Infrastructure.Notifications.NeedsMePushHostedService>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<Antiphon.Server.Infrastructure.Notifications.NeedsMePushHostedService>());
        // GitHub #236: changes in flight: PR-to-agent links, My changes, Send agent to fix and its repo rule.
        builder.Services.AddScoped<IChangeStore, ChangeStore>();
        builder.Services.AddScoped<ChangeService>();
        builder.Services.AddHostedService<Antiphon.Server.Infrastructure.Orchestration.ChangeAutoFixHostedService>();
        // GitHub #237: named flows: the layered flow files, classification, strips, architecture reviews and plan iteration.
        builder.Services.AddScoped<IFlowStore, FlowStore>();
        builder.Services.AddScoped<Antiphon.Server.Application.Flows.FlowCatalog>();
        builder.Services.AddScoped<Antiphon.Server.Application.Flows.FlowClassifier>();
        builder.Services.AddScoped<Antiphon.Server.Application.Flows.FlowService>();
        builder.Services.AddScoped<IReviewFlowCommands>(sp => sp.GetRequiredService<Antiphon.Server.Application.Flows.FlowService>());
        builder.Services.AddScoped<PlanIterationService>();
        builder.Services.AddHostedService<Antiphon.Server.Infrastructure.Orchestration.FlowHostedService>();
        // GitHub #238: screens: Storybook previews, before/after screenshots and their diff, the visual check and region comments.
        builder.Services.AddScoped<IScreensStore, ScreensStore>();
        builder.Services.AddSingleton<Antiphon.Server.Application.Screens.IScreensRunner, Antiphon.Server.Application.Screens.ProcessScreensRunner>();
        builder.Services.AddScoped<Antiphon.Server.Application.Screens.ScreensService>();
        builder.Services.AddHostedService<Antiphon.Server.Infrastructure.Orchestration.ScreensHostedService>();
        // GitHub #239: after merge (environments, deployments, promotions, test runs, health watches, rollbacks).
        builder.Services.AddScoped<IAfterMergeStore, AfterMergeStore>();
        builder.Services.AddSingleton<Antiphon.Server.Application.AfterMerge.IDeployRunner, Antiphon.Server.Application.AfterMerge.ProcessDeployRunner>();
        builder.Services.AddHttpClient(Antiphon.Server.Application.AfterMerge.HttpHealthProbe.ClientName);
        builder.Services.AddSingleton<Antiphon.Server.Application.AfterMerge.IHealthProbe, Antiphon.Server.Application.AfterMerge.HttpHealthProbe>();
        builder.Services.AddSingleton<Antiphon.Server.Application.AfterMerge.AfterMergeSignal>();
        builder.Services.AddScoped<Antiphon.Server.Application.AfterMerge.AfterMergeService>();
        builder.Services.AddScoped<GuidesService>();
        builder.Services.AddSingleton<ConfigCheckService>();
        builder.Services.AddScoped<GuideSetupService>();
        builder.Services.AddHostedService<Antiphon.Server.Infrastructure.Orchestration.AfterMergeHostedService>();
        // GitHub #183: asks (actionable updates): the store, the one producer port, the subject agents and the sweep.
        builder.Services.Configure<AskSettings>(builder.Configuration.GetSection(AskSettings.Section));
        builder.Services.AddScoped<IAskStore, AskStore>();
        builder.Services.AddScoped<AskService>();
        builder.Services.AddScoped<IAskService>(services => services.GetRequiredService<AskService>());
        builder.Services.AddScoped<IAskAgent, AskSubjectAgent>();
        // GitHub #183 phase 2: asks over chat (identity links, the router, inbound actions from trusted gateways).
        builder.Services.AddScoped<IAskChatStore, AskChatStore>();
        builder.Services.AddScoped<AskChatService>();
        builder.Services.AddHostedService<Antiphon.Server.Infrastructure.Orchestration.AskSweepHostedService>();
        // One card's work gathered from the four places it is recorded, correlated by the identifier
        // everything already cites. Read-only; scoped because it is one query burst per request.
        builder.Services.AddScoped<ICardThreadStore, CardThreadStore>();
        builder.Services.AddScoped<CardThreadService>();
        builder.Services.AddScoped<CardWorkflowRunFactory>();
        builder.Services.AddScoped<IAgentStore, AgentStore>();
        builder.Services.AddScoped<AgentService>();
        builder.Services.AddScoped<IAgentPinnedInstructionReconciler, NoOpAgentPinnedInstructionReconciler>();
        builder.Services.AddScoped<IAgentPinnedInstructionStore, AgentPinnedInstructionStore>();
        builder.Services.AddScoped<IAgentPinSnapshotLoaderStore, AgentPinSnapshotLoaderStore>();
        builder.Services.AddScoped<AgentPinnedInstructionService>();
        builder.Services.AddScoped<IAgentControlStore, AgentControlStore>();
        builder.Services.AddScoped<EarlierSessionGuard>();
        builder.Services.AddScoped<AgentControlService>();
        builder.Services.AddSingleton<CheckCompactionContinuationGate>();
        builder.Services.AddScoped<CheckCompactionBoundary>();
        builder.Services.AddScoped<ICompactionContinuationResume>(sp => sp.GetRequiredService<AgentControlService>());
        builder.Services.AddScoped<ICheckCompactionContinuationStore, CheckCompactionContinuationStore>();
        builder.Services.AddScoped<CheckCompactionContinuationService>();
        builder.Services.AddScoped<ILegacyCheckNotePublicationStore, LegacyCheckNotePublicationStore>();
        builder.Services.AddScoped<LegacyCheckNotePublicationService>();
        // The CLAUDE.md floor every agent's working directory carries (CARD-0059). Singleton: it holds no
        // state, touches no database and its only dependency is a logger. Idempotent and never-clobbering,
        // so calling it on every create and every launch costs a comparison when nothing has changed.
        builder.Services.AddSingleton<AgentWorkspaceProvisioner>();
        builder.Services.AddScoped<AgentDraftService>();
        builder.Services.AddScoped<ICardReviewStore, CardReviewStore>();
        builder.Services.AddScoped<CardReviewService>();
        builder.Services.AddSingleton<MentionScanner>();
        builder.Services.AddScoped<IAgentChannelStore, AgentChannelStore>();
        builder.Services.AddScoped<AgentChannelService>();
        builder.Services.AddSingleton<AgentMentionRouter>();
        builder.Services.AddSingleton<WatchdogMatcher>();
        builder.Services.AddSingleton<WatchdogCooldownStore>();
        builder.Services.AddScoped<IWatchdogStore, WatchdogStore>();
        builder.Services.AddScoped<WatchdogService>();
        builder.Services.AddScoped<ISessionReconciliationStore, SessionReconciliationStore>();
        builder.Services.AddScoped<SessionReconciliationService>();
        builder.Services.AddScoped<ICardWorkTransitionStore, CardWorkTransitionStore>();
        builder.Services.AddScoped<CardWorkTransitionService>();
        builder.Services.AddScoped<IParkedMessageSweepStore, ParkedMessageSweepStore>();
        builder.Services.AddScoped<ParkedMessageSweepService>();
        ZombieCensusRegistration.AddProcessCensus(builder.Services);
        builder.Services.AddSingleton<ZombieCensusState>();
        builder.Services.AddScoped<ZombieCensusService>();
        builder.Services.AddScoped<ZombieCensusJob>();
        // CARD-2711: nightly git maintenance of the known main repositories.
        builder.Services.AddSingleton<RepositoryGitMaintenanceState>();
        builder.Services.AddSingleton<IGitMaintenanceProcess, GitMaintenanceProcess>();
        builder.Services.AddScoped<IRepositoryGitMaintenanceStore, RepositoryGitMaintenanceStore>();
        builder.Services.AddScoped<RepositoryGitMaintenanceService>();
        builder.Services.AddScoped<RepositoryGitMaintenanceJob>();
        // CARD-0271: the master CI sweep. An empty MasterCiSweep:Repository leaves it off.
        builder.Services.AddOptions<MasterCiSweepSettings>().Bind(builder.Configuration.GetSection(MasterCiSweepSettings.SectionName));
        builder.Services.AddSingleton<IMasterCiRunReader>(sp =>
        {
            var ci = sp.GetRequiredService<IOptions<MasterCiSweepSettings>>().Value;
            return new GhMasterCiRunReader(ci.GhExecutable, ci.Repository, ci.WorkflowId, ci.TokenPath,
                sp.GetRequiredService<ILogger<GhMasterCiRunReader>>());
        });
        builder.Services.AddSingleton<MasterCiSweep>();
        builder.Services.AddScoped<MasterCiSweepJob>();
        builder.Services.AddScoped<IWorktreeResidueSweepStore, WorktreeResidueSweepStore>();
        builder.Services.AddScoped<UnclaimedWorktreeCreationCleanup>();
        builder.Services.AddScoped<WorktreeResidueSweepService>();
        builder.Services.AddScoped<IAbandonedLandingStore, AbandonedLandingStore>();
        builder.Services.AddScoped<AbandonedLandingReconciler>();
        builder.Services.AddScoped<WorktreeResidueJob>();
        builder.Services.AddSingleton<RunnerWorktreeRetentionTicks>();
        // CARD-1804 (A-2): host stop waits for a running one-shot execute tick.
        builder.Services.AddHostedService(provider => provider.GetRequiredService<RunnerWorktreeRetentionTicks>());
        builder.Services.AddScoped<IRunnerWorktreeRetentionStore, RunnerWorktreeRetentionStore>();
        builder.Services.AddScoped<RunnerWorktreeRetentionService>();
        builder.Services.AddScoped<RunnerWorktreeRetentionJob>();
        builder.Services.AddScoped<IRunnerBranchRefs, PhoneHomeRunnerBranchRefs>();
        builder.Services.AddScoped<IPublishedBranchDeletionDependentsStore, PublishedBranchDeletionDependentsStore>();
        builder.Services.AddScoped<IPublishedBranchDeletionStore, PublishedBranchDeletionStore>();
        builder.Services.AddScoped<PublishedBranchDeletionService>();
        builder.Services.AddScoped<PublishedBranchDeletionJob>();
        builder.Services.AddScoped<IDesktopLegacyReleaseStore, DesktopLegacyReleaseStore>();
        builder.Services.AddScoped<WorktreeBuildOutputPrune>();
        builder.Services.AddScoped<DesktopLegacyReleasePolicyService>();
        builder.Services.AddScoped<DesktopLegacyReleasePolicyJob>();
        builder.Services.AddScoped<RunnerSlotReconcileJob>();
        builder.Services.AddScoped<IRunnerRetireStore, RunnerRetireStore>();
        builder.Services.AddSingleton<RunnerResetPreviewStore>();
        builder.Services.AddScoped<RunnerRetireJob>();
        builder.Services.AddScoped<IWorkspaceReservationJournal, WorkspaceReservationJournal>();
        builder.Services.AddScoped<IRetirementCommandJournal, RetirementCommandJournal>();
        builder.Services.AddScoped<IWorkspaceUseAdmissionStore, WorkspaceUseAdmissionStore>();
        builder.Services.AddScoped<WorkspaceUseAdmission>();
        builder.Services.AddScoped<ITaskWorktreeRetirementStore, TaskWorktreeRetirementStore>();
        builder.Services.AddScoped<TaskWorktreeRetirementService>();
        builder.Services.AddScoped<IAgentSupervisorStore, AgentSupervisorStore>();
        builder.Services.AddScoped<AgentSupervisorService>();
        builder.Services.AddScoped<IHerdrSupervisionStateStore, HerdrSupervisionStateStore>();
        builder.Services.AddScoped<HerdrSupervisionStateService>();
        // The Herdr boundary (docs/herdr-sessions.md): scoped so the supervision hold shares the caller's context.
        builder.Services.AddScoped<IHerdrLaunchContextStore, HerdrLaunchContextStore>();
        builder.Services.AddScoped<IHerdrLaneStore, HerdrLaneStore>();
        builder.Services.AddScoped<IHerdrLane, HerdrLane>();
        builder.Services.AddScoped<IAgentIncidentRecorder>(sp => sp.GetRequiredService<AgentSupervisorService>());
        builder.Services.AddScoped<IAppHostWatchdogStateAttentionStore, AppHostWatchdogStateAttentionStore>();
        builder.Services.AddScoped<AppHostWatchdogStateAttentionService>();
        builder.Services.AddScoped<IChannelIngressIncidentStore, ChannelIngressIncidentStore>();
        builder.Services.AddScoped<ChannelIngressIncidentService>();
        builder.Services.AddScoped<IDataRetentionStore, DataRetentionStore>();
        builder.Services.AddScoped<DataRetentionService>();
        builder.Services.AddScoped<ISessionHealthStore, SessionHealthStore>();
        builder.Services.AddScoped<SessionHealthService>();
        builder.Services.AddScoped<IRemoteControlRecoveryStore, RemoteControlRecoveryStore>();
        builder.Services.AddScoped<RemoteControlRecoveryService>();
        builder.Services.AddScoped<IRemoteControlModalWatchStore, RemoteControlModalWatchStore>();
        builder.Services.AddScoped<RemoteControlModalWatchService>();
        builder.Services.AddScoped<Antiphon.Server.Application.Interfaces.ISessionHealthActions,
            Antiphon.Server.Infrastructure.Supervision.SessionHealthActions>();
        builder.Services.AddSingleton<Antiphon.Server.Application.Interfaces.IRcBridgeProbe,
            Antiphon.Server.Infrastructure.Supervision.WindowsRcBridgeProbe>();
        builder.Services.AddSingleton<SessionHealthStateStore>();
        builder.Services.AddScoped<IAlertStore, AlertStore>();
        builder.Services.AddScoped<IAlertStore, AlertStore>();
        builder.Services.AddScoped<AlertService>();
        builder.Services.AddScoped<IAlertService>(sp => sp.GetRequiredService<AlertService>());
        builder.Services.AddScoped<IWorkspaceDiskAlertStore, WorkspaceDiskAlertStore>();
        builder.Services.AddScoped<Antiphon.Server.Application.Interfaces.IAlertRouter, ChannelAlertRouter>();
        builder.Services.AddScoped<IChannelAlertStore, ChannelAlertStore>();
        builder.Services.AddScoped<AlertDigestFlusher>();
        builder.Services.AddSingleton<AlertThrottle>();
        builder.Services.AddSingleton<RunnerReachabilityState>();
        // Singleton because SessionReconciliationService is scoped — a per-sweep flap counter would
        // reset every 15s and bound nothing (CARD-0056).
        builder.Services.AddSingleton<SessionReAdoptionState>();
        builder.Services.AddSingleton<SessionGenerationCompatState>();
        // Reached only through the scoped IHerdrLane, which holds this singleton clock.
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
        builder.Services.AddSingleton<QueuedAdmissionAlertCursor>();
        // CARD-0633 D-4: runner-bound remote preparation runs here, off the serial dispatch tick.
        builder.Services.AddSingleton<RemoteWorkspacePreparer>();
        builder.Services.AddScoped<IRemoteWorkspaceReadinessStore, RemoteWorkspaceReadinessStore>();
        builder.Services.AddScoped<RemoteWorkspaceReadiness>();
        builder.Services.AddScoped<IRemoteWorkspacePreparationStore, RemoteWorkspacePreparationPersistence>();
        // CARD-0824 S1: the workspace slot release reconciler (inert unless Delegation:WorkspaceSlotsEnabled).
        builder.Services.AddScoped<IWorkspaceSlotReleaseStore, WorkspaceSlotReleaseStore>();
        builder.Services.AddScoped<WorkspaceSlotReleaseService>();
        builder.Services.AddHostedService<WorkspaceSlotReleaseHostedService>();
        // CARD-0299 S2: skip FailDeadSessionTasksAsync while a boot-wedge relaunch is in flight.
        builder.Services.AddSingleton<BootWedgeRelaunchState>();
        // CARD-0248: the deferred-report sweep's re-hand watermark. Same reason as the dead-session
        // clock — AgentTaskDispatcher is scoped, so an instance map would never suppress a tick.
        builder.Services.AddSingleton<DeferredReportSweepMarks>();
        builder.Services.AddSingleton<WorkflowDefinitionVersionGate>();
        builder.Services.AddScoped<IBoardWorkflowStore, BoardWorkflowStore>();
        builder.Services.AddScoped<WorkflowDefinitionLoader>();
        builder.Services.AddScoped<IWorkflowEngineStore, WorkflowEngineStore>();
        builder.Services.AddScoped<WorkflowEngine>();
        builder.Services.AddScoped<ICascadeStore, CascadeStore>();
        builder.Services.AddScoped<CascadeService>();
    }

    public static void AddAntiphonRuntime(this WebApplicationBuilder builder, string? connectionString)
    {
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
        builder.Services.AddScoped<ISlashCommandCatalogStore, SlashCommandCatalogStore>();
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
        builder.Services.AddScoped<IAgentSessionRuntimeStore, AgentSessionRuntimeStore>();
        builder.Services.AddSingleton<ProviderDialogObservationService>();
        builder.Services.AddScoped<ITaskProviderWaitStore, TaskProviderWaitStore>();
        builder.Services.AddSingleton<TaskProviderWaitReader>();
        builder.Services.AddScoped<IProviderWaitWarningStore, ProviderWaitWarningStore>();
        builder.Services.AddSingleton<ProviderWaitWarningWriter>();
        builder.Services.AddScoped<ISessionRuntimeActionStore, SessionRuntimeActionStore>();
        builder.Services.AddSingleton<SessionRuntimeActionCoordinator>();
        builder.Services.AddScoped<IStaleWorkingTranscriptStore, StaleWorkingTranscriptStore>();
        builder.Services.AddSingleton<StaleWorkingTranscriptRecovery>();
        builder.Services.AddHostedService<Antiphon.Server.Infrastructure.Supervision.StaleWorkingTranscriptHostedService>();
        // Which delivery ceilings are in force, from the pseudoconsole actually serving the ptys
        // (CARD-0037). Must be registered before anything that types into a terminal.
        builder.Services.AddSingleton<PtyDeliveryProfile>();
        // CARD-0161: per-session ceilings (herdr vs pty). Composes PtyDeliveryProfile.
        builder.Services.AddScoped<ISessionDeliveryProfileStore, SessionDeliveryProfileStore>();
        builder.Services.AddSingleton<SessionDeliveryProfile>();
        builder.Services.AddScoped<ISessionMessageQueueStore, SessionMessageQueueStore>();
        builder.Services.AddSingleton<SessionMessageQueueService>();
        builder.Services.AddSingleton<IExpectationPromptSender, SessionQueueExpectationPromptSender>();
        builder.Services.AddSingleton<IExpectationCatchUp, ExpectationTranscriptCatchUp>();
        builder.Services.AddScoped<ExpectationObservationAdapter>();
        builder.Services.AddScoped<IExpectationLedgerStore, ExpectationLedgerStore>();
        builder.Services.AddScoped<ExpectationLedger>();
        builder.Services.AddScoped<IExpectationWatchdogStore, ExpectationWatchdogStore>();
        builder.Services.AddScoped<ExpectationWatchdogService>(sp => ExpectationWatchdogFactory.Create(
            sp.GetRequiredService<AppDbContext>(), sp.GetRequiredService<IExpectationWatchdogStore>(),
            sp.GetRequiredService<IUnitOfWork>(), sp.GetRequiredService<ISetBasedWriter>(),
            sp.GetRequiredService<ExpectationLedger>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<IOptions<DelegationSettings>>().Value,
            sp.GetRequiredService<IExpectationCatchUp>(),
            sp.GetRequiredService<IOptions<SupervisionSettings>>().Value,
            sp.GetRequiredService<ExpectationTimingSettings>(),
            sp.GetRequiredService<SessionDeliveryProfile>(),
            sp.GetRequiredService<IOptions<RetentionSettings>>().Value,
            sp.GetRequiredService<IOptions<LandingSettings>>().Value));
        builder.Services.AddScoped<IExpectationNudgeDeliveryStore, ExpectationNudgeDeliveryStore>();
        builder.Services.AddScoped<ExpectationNudgeDeliveryService>();
        builder.Services.AddScoped<IExpectationResponseStore, ExpectationResponseStore>();
        builder.Services.AddScoped<ExpectationResponseService>();
        builder.Services.AddScoped<IExpectationOperatorDeliveryStore, ExpectationOperatorDeliveryStore>();
        builder.Services.AddScoped<ExpectationOperatorDeliveryService>();
        builder.Services.AddScoped<IExpectationSnapshotStore, ExpectationSnapshotStore>();
        builder.Services.AddScoped<IExpectationWatchdogStatusStore, ExpectationWatchdogStatusStore>();
        builder.Services.AddScoped<ExpectationWatchdogStatusService>();
        builder.Services.AddTransient<ExpectationWatchdogJob>();
        builder.Services.AddTransient<Antiphon.Server.Infrastructure.Agents.KeepSixReminderJob>();
        // CARD-0082 S3: idle auto-compact sweep. Singleton because the in-memory per-session attempt
        // stamp has to survive the supervisor hosted service's per-tick scope.
        builder.Services.AddScoped<IContextCompactionStore, ContextCompactionStore>();
        builder.Services.AddScoped<ISessionCompactionFactsStore, SessionCompactionFactsStore>();
        builder.Services.AddSingleton<ContextCompactionService>();
        // CARD-0334 S2: idle-boundary relaunch when standing instructions drifted. Singleton for
        // the same reason as compaction — the in-memory per-agent cooldown stamp has to survive
        // the supervisor hosted service's per-tick scope.
        builder.Services.AddScoped<IPolicyRefreshStore, PolicyRefreshStore>();
        builder.Services.AddSingleton<PolicyRefreshService>();
        builder.Services.AddScoped<ISubscriptionUsageMonitorStore, SubscriptionUsageMonitorStore>();
        builder.Services.AddSingleton<SubscriptionUsageMonitorService>();
        builder.Services.AddScoped<ISubscriptionQuotaObservationStore, SubscriptionQuotaObservationStore>();
        builder.Services.AddScoped<ICodexQuotaRunnerProbe, PhoneHomeCodexQuotaRunnerProbe>();
        builder.Services.AddScoped<ISubscriptionUsageSampleReader, SubscriptionUsageSampleReader>();
        builder.Services.AddScoped<SubscriptionUsageReader>();
        builder.Services.AddScoped<SubscriptionQuotaGate>();
        builder.Services.AddScoped<IModelAvailabilityStore, ModelAvailabilityStore>();
        builder.Services.AddScoped<ModelAvailability>();
        builder.Services.AddScoped<IModelAvailability>(sp => sp.GetRequiredService<ModelAvailability>());
        // CARD-0305: per-card/stage routing pins. Scoped like the availability reader it hands off to.
        builder.Services.AddScoped<IRoutingPinStore, RoutingPinStore>();
        builder.Services.AddScoped<RoutingPinService>();
        // CARD-0097: GET /api/role-policy reads RolePolicy beside the stage pins.
        builder.Services.AddScoped<RolePolicyReadService>();
        builder.Services.AddScoped<StandingSpecialistRoutingService>();
        builder.Services.AddScoped<IStandingSpecialistRoutingStore, StandingSpecialistRoutingStore>();
        builder.Services.AddScoped<CardCompletionAcceptanceService>();
        builder.Services.AddScoped<ICardCompletionAcceptanceStore, CardCompletionAcceptanceStore>();
        builder.Services.AddScoped<ILandApprovalStore, LandApprovalStore>();
        builder.Services.AddScoped<ICardCompletionReviewEvidence, CardCompletionReviewEvidence>();
        builder.Services.AddScoped<IPublishedCardCompletionStore, PublishedCardCompletionStore>();
        builder.Services.AddScoped<IStandingSpecialistSeatStore, StandingSpecialistSeatStore>();
        builder.Services.AddScoped<IStandingSpecialistSeatRuntime, StandingSpecialistSeatRuntime>();
        builder.Services.AddScoped<StandingSpecialistSeatService>();
        builder.Services.AddScoped<IStandingSpecialistHealthStore, StandingSpecialistHealthStore>();
        builder.Services.AddScoped<StandingSpecialistHealthService>();
    builder.Services.AddScoped<ISpecialistExecutionEvidenceReader, SpecialistExecutionEvidenceReader>();
    builder.Services.AddScoped<SpecialistRequestService>();
    builder.Services.AddScoped<ISpecialistRequestStore, SpecialistRequestPersistence>();
    builder.Services.AddHostedService<Antiphon.Server.Infrastructure.Supervision.SpecialistRequestHostedService>();
        // CARD-0090: complexity chains. Scoped like the pin/availability readers the walker consumes.
        builder.Services.AddScoped<IComplexityChainStore, ComplexityChainStore>();
        builder.Services.AddScoped<ComplexityRoutingService>();
        builder.Services.AddScoped<ComplexityChainService>();
        // CARD-0072 S5a: durable API-error retry. Singleton for the same reason as compaction —
        // the supervisor hosted service is a singleton and this is the action it calls.
        builder.Services.AddApiErrorRecoveryPersistence();
        builder.Services.AddSingleton<ApiErrorRecoveryService>();
        builder.Services.AddSingleton<CapacityRecoveryService>();
        builder.Services.AddScoped<ICapacityRecoveryStore, CapacityRecoveryStore>();
        // CARD-0162: herdr status corroboration (Warning-only; never kills/retypes).
        builder.Services.AddScoped<IHerdrStatusCorroborationStore, HerdrStatusCorroborationStore>();
        builder.Services.AddSingleton<HerdrStatusCorroborationService>();
        // The lane (Antiphon.Server.Herdr) reaches the same singleton through its Core port.
        builder.Services.AddSingleton<IHerdrStatusCorroboration>(sp => sp.GetRequiredService<HerdrStatusCorroborationService>());
        // CARD-0247 S3: orchestrator investigation detection (Warning-only; never kills/retypes).
        builder.Services.AddScoped<IOrchestratorInvestigationSweepStore, OrchestratorInvestigationSweepStore>();
        builder.Services.AddSingleton<OrchestratorInvestigationSweepService>();
        // CARD-0292 S4: swallowed-input watchdog (detection only; never kills/types/Escs).
        builder.Services.AddScoped<IQueuedInputWatchdogStore, QueuedInputWatchdogStore>();
        builder.Services.AddSingleton<QueuedInputWatchdogService>();
        // CARD-0312 S3: the boot-reply watch's sweep (rung 5 of the delivery evidence ladder). Sends
        // nothing — it resolves a watch a launch already armed. Never a periodic probe.
        builder.Services.AddSingleton<BootReplyWatchdogService>();
        builder.Services.AddScoped<IBootReplyWatchdogStore, BootReplyWatchdogStore>();
        // Compaction recovery (incident + workspace re-read note); dispatched lazily from the runtime
        // on CompactBoundary transcript entries.
        builder.Services.AddScoped<ICompactionRecoveryStore, CompactionRecoveryStore>();
        builder.Services.AddScoped<ICompactionRecoveryRuntime, CompactionRecoveryRuntime>();
        builder.Services.AddSingleton<CompactionRecoveryService>();
        builder.Services.AddOptions<Antiphon.SessionRunner.Contracts.GrokRulesSettings>()
            .Bind(builder.Configuration.GetSection("GrokRules"))
            .Validate(s => s.MaxFileBytes > 0 && s.InitializationTimeoutSeconds > 0 && s.RefreshTimeoutSeconds > 0,
                "GrokRules settings must be positive.").ValidateOnStart();
        builder.Services.AddSingleton<GrokRulesRefreshService>();
        builder.Services.AddHostedService<GrokRulesRecoveryHostedService>();
        builder.Services.AddScoped<ITranscriptBindingIncidentStore, TranscriptBindingIncidentStore>();
        builder.Services.AddSingleton<TranscriptBindingIncidentService>();
        // Same-sender inbound debounce for the channel bridge (host-constructed service — an
        // unregistered dependency here fails at startup, not at first message).
        builder.Services.AddSingleton<ChannelInboundDebouncer>();
        builder.Services.AddSingleton<ChannelInboundWakeSignal>();

        // Channel bridge: external chats (Telegram via the messaging gateway; more providers later) mapped
        // to agents. The Kafka client + reply dispatcher are always registered (construction is lazy and
        // connection-free); the consuming hosted service only runs when ChannelBridge:Enabled is true.
        // GitHub #184: AntiphonMessaging:Enabled false (the review-only default) builds no Kafka client, and
        // ReviewOnlyComposition removes the outbound and bridge hosted services.
        builder.Services.AddSingleton<IValidateOptions<ChannelBridgeSettings>, ChannelBridgeSettingsValidator>();
        builder.Services.AddOptions<ChannelBridgeSettings>()
            .Bind(builder.Configuration.GetSection(ChannelBridgeSettings.SectionName))
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<ChannelOutboundSettings>, ChannelOutboundSettingsValidator>();
        builder.Services.AddOptions<ChannelOutboundSettings>()
            .Bind(builder.Configuration.GetSection(ChannelOutboundSettings.SectionName))
            .ValidateOnStart();
        builder.Services.AddAntiphonMessaging(builder.Configuration);
        builder.Services.AddScoped<IChatChannelStore, ChatChannelStore>();
        builder.Services.AddScoped<ChatChannelService>();
        builder.Services.AddScoped<IChannelOutboundStore, ChannelOutboundStore>();
        builder.Services.AddScoped<ChannelOutboundService>();
        if (builder.Configuration.GetValue<bool>("ChannelOutbound:UnifiedRecoveryEnabled"))
        {
            builder.Services.AddSingleton<IChannelReplyAttachmentReader, Antiphon.Server.Infrastructure.Files.ChannelReplyAttachmentReader>();
            builder.Services.AddScoped<ChannelReplyPreparation>();
            builder.Services.AddSingleton<ChannelOutboundDiscoveryService>();
        }
        builder.Services.AddScoped<IOutboundConversionTaskStore, OutboundConversionTaskStore>();
        builder.Services.AddScoped<OutboundConversionTaskRunner>();
        builder.Services.AddScoped<IChannelOutboundMetadataStore, ChannelOutboundMetadataStore>();
        builder.Services.AddScoped<ChannelOutboundMetadataRepair>();
        builder.Services.AddScoped<IChannelOutboundDeliveryStore, ChannelOutboundDeliveryStore>();
        builder.Services.AddScoped<ChannelOutboundDeliveryPump>();
        builder.Services.AddSingleton<ChannelOutboundWorkCursor>();
        builder.Services.AddScoped<IChannelOutboundFailureStore, ChannelOutboundFailureStore>();
        builder.Services.AddScoped<IChannelOutboundTerminalTranscriptStore, ChannelOutboundTerminalTranscriptStore>();
        builder.Services.AddScoped<ChannelOutboundFailureRecorder>();
        builder.Services.AddHostedService<ChannelOutboundHostedService>();
        builder.Services.AddSingleton<IChannelOutboundFileStore, Antiphon.Server.Infrastructure.Files.ChannelOutboundFileStore>();
        builder.Services.AddScoped<IChannelReplyStore, ChannelReplyStore>();
        builder.Services.AddScoped<IChannelOutboundDiscoveryStore, ChannelOutboundDiscoveryStore>();
        builder.Services.AddScoped<IChannelBridgeStore, ChannelBridgeStore>();
        builder.Services.AddSingleton<ChannelReplyDispatcher>();
    }

    public static void AddAntiphonGit(this WebApplicationBuilder builder)
    {
        builder.Services.AddSingleton<GitProcessGate>(sp =>
            new GitProcessGate(Math.Max(1, sp.GetRequiredService<IOptions<GitSettings>>().Value.MaxConcurrentProcesses)));
        builder.Services.AddSingleton<GitWorkspaceService>();
        builder.Services.AddSingleton<IGitWorkspace>(sp => sp.GetRequiredService<GitWorkspaceService>());
        builder.Services.AddSingleton<GatedCommitService>();
        builder.Services.AddSingleton<IAgentReportStore, Antiphon.Server.Infrastructure.Files.AgentReportStore>();
        builder.Services.AddScoped<IDeliverableBundleStore, DeliverableBundleStore>();
        builder.Services.AddSingleton<DeliverableBundleService>();
    }

    public static void AddAntiphonWorkspaces(this WebApplicationBuilder builder)
    {
        builder.Services.AddMemoryCache();
        builder.Services.AddSingleton<ProjectReadinessCache>();
        builder.Services.AddSingleton<IResettableCache>(sp => sp.GetRequiredService<ProjectReadinessCache>());
        // CARD-0085: positive-evidence gate before a zero-transcript Failed. Singleton — no DB of
        // its own; the dispatcher (scoped) calls it with the task + session it already loaded.
        builder.Services.AddOptions<DelegateBindRefusalRecoverySettings>();
        builder.Services.AddSingleton<DelegateBindRefusalRecovery>();
        builder.Services.AddScoped<IDelegateBindRefusalRecoveryStore, DelegateBindRefusalRecoveryStore>();
        // Workspace switcher lookups (repo root / branch / worktree list), TTL-cached.
        builder.Services.AddSingleton<WorkspaceInfoService>();
        builder.Services.AddSingleton<IResettableCache>(sp => sp.GetRequiredService<WorkspaceInfoService>());
        builder.Services.AddScoped<AgentFilesService>();
        builder.Services.AddScoped<IAgentFilesStore, AgentFilesStore>();
        builder.Services.AddScoped<IWorkspaceProgressProbe>(sp => sp.GetRequiredService<AgentFilesService>());
        builder.Services.AddScoped<AgentReviewCheckpointService>();
        builder.Services.AddScoped<IAgentReviewCheckpointStore, AgentReviewCheckpointStore>();
        builder.Services.AddScoped<IReviewThreadStore, ReviewThreadStore>();
        builder.Services.AddScoped<ReviewThreadService>();
        builder.Services.AddScoped<IReviewReplyStore, ReviewReplyStore>();
        builder.Services.AddSingleton<ReviewReplyDispatcher>();
        var bridgeEnabled = builder.Configuration.GetValue<bool>($"{ChannelBridgeSettings.SectionName}:Enabled");
        if (bridgeEnabled)
        {
            builder.Services.AddHostedService<ChannelBridgeService>();
            builder.Services.AddHostedService<Antiphon.Server.Infrastructure.Messaging.InboundUnconsumedEventConsumer>();
        }

        // GitHub #225: with no channel bridge running (off, or review-only mode, which removes it), ask traffic on channels.inbound is
        // read by its own small consumer, on its own consumer group so the bridge's offsets are never committed.
        if (AskInboundHostedService.ShouldHost(builder.Configuration, bridgeEnabled && !ReviewOnlyComposition.IsReviewOnly(builder.Configuration)))
        {
            builder.Services.AddKeyedSingleton<IAntiphonMessagingConsumer>(AskInboundHostedService.ConsumerKey, (sp, _) =>
            {
                var messaging = sp.GetRequiredService<IOptions<AntiphonMessagingOptions>>().Value;
                if (!messaging.Enabled)
                    return sp.GetRequiredService<IAntiphonMessagingConsumer>();
                var own = new AntiphonMessagingOptions
                {
                    Enabled = true, BootstrapServers = messaging.BootstrapServers, InboundTopic = messaging.InboundTopic,
                    OutboundTopic = messaging.OutboundTopic, InboundUnconsumedTopic = messaging.InboundUnconsumedTopic,
                    ConsumerGroup = messaging.ConsumerGroup + AskInboundHostedService.ConsumerGroupSuffix, MaxMessageBytes = messaging.MaxMessageBytes,
                };
                return new KafkaAntiphonMessagingConsumer(Options.Create(own), sp.GetRequiredService<ILogger<KafkaAntiphonMessagingConsumer>>());
            });
            builder.Services.AddHostedService<AskInboundHostedService>();
        }
        builder.Services.AddScoped<IAuditStore, AuditStore>();
        builder.Services.AddScoped<AuditService>();
        builder.Services.AddScoped<IAuditService>(sp => sp.GetRequiredService<AuditService>());
        builder.Services.AddSingleton<AgentTuiRunnerCatalog>();
        builder.Services.AddSingleton<AgentTuiMetrics>();
        builder.Services.AddScoped<IAgentTuiMetricsStore, AgentTuiMetricsStore>();
        builder.Services.AddSingleton<AgentTuiSecretIdempotencyCache>();
        builder.Services.AddSingleton<RunnerProcessReaper>();
        builder.Services.AddHostedService(provider => provider.GetRequiredService<RunnerProcessReaper>());
        builder.Services.AddSingleton<IRunnerProcessProbe, RunnerProcessProbe>();
        builder.Services.AddSingleton<AgentTuiOperationCoordinator>();
        builder.Services.AddScoped<IAgentTuiProfileStore, AgentTuiProfileStore>();
        builder.Services.AddScoped<AgentTuiProfileService>();
        builder.Services.AddScoped<IAgentTuiProfileImportStore, AgentTuiProfileImportStore>();
        builder.Services.AddScoped<AgentTuiProfileImporter>();
        builder.Services.AddScoped<IAgentTuiSecretMigrationStore, AgentTuiSecretMigrationStore>();
        builder.Services.AddScoped<AgentTuiSecretMigrator>();
        builder.Services.AddScoped<IAgentTuiProfileReader, AgentTuiProfileReader>();
        builder.Services.AddScoped<AgentTuiLaunchResolver>();
        // CARD-0106: API key store CRUD. The protector itself is registered by
        // DataProtectionKeyRingSetup.Configure, alongside the key ring both stores share.
        builder.Services.AddScoped<IApiKeyStore, ApiKeyStore>();
        builder.Services.AddScoped<ApiKeyService>();
        builder.Services.AddScoped<IDelegationCapabilityStore, DelegationCapabilityStore>();
        builder.Services.AddScoped<DelegationCapabilityService>();
        // CARD-0106 S2: launch-time placeholder resolution. Scoped, because it reads the key store.
        builder.Services.AddScoped<IApiKeyEnvironmentReader, ApiKeyEnvironmentReader>();
        builder.Services.AddScoped<ApiKeyEnvResolver>();
        // CARD-0166 S2: tracker token_key -> ApiKeys resolution (project then global), env-var fallback.
        builder.Services.AddScoped<TrackerTokenResolver>();
        // CARD-0347: per-card close/reopen state push, shared with the bidirectional run.
        builder.Services.AddScoped<ITrackerCardStatePushStore, TrackerCardStatePushStore>();
        builder.Services.AddScoped<TrackerCardStatePushService>();
        builder.Services.AddScoped<ICardStatePush>(sp => sp.GetRequiredService<TrackerCardStatePushService>());
        // CARD-0166 S4+: bidirectional sync (never on the orchestrator tick — trigger endpoints in S7).
        builder.Services.AddScoped<ITrackerBidirectionalSyncStore, TrackerBidirectionalSyncStore>();
        builder.Services.AddScoped<TrackerBidirectionalSyncService>();
        // CARD-0171: opt-in change summary to the board's tracker.notify_channel, after a sync commits.
        builder.Services.AddScoped<TrackerSyncNotifier>();
        builder.Services.AddScoped<IAwayDigestProjectionStore, AwayDigestProjectionStore>();
        builder.Services.AddScoped<AwayDigestProjection>();
        builder.Services.AddScoped<IAwayDigestNotifierStore, AwayDigestNotifierStore>();
        builder.Services.AddScoped<AwayDigestNotifier>();
        builder.Services.AddScoped<IBlockedTaskNotifierStore, BlockedTaskNotifierStore>();
        builder.Services.AddScoped<BlockedTaskNotifier>();
        builder.Services.AddScoped<BlockedSeatEscalationNotifier>();
        builder.Services.AddScoped<IDecisionCardNotifierStore, DecisionCardNotifierStore>();
        builder.Services.AddScoped<DecisionCardNotifier>();
        builder.Services.AddScoped<IIncidentPageStore, IncidentPageStore>();
        builder.Services.AddScoped<IncidentPageNotifier>();
        builder.Services.AddScoped<HerdrPaneDisposalService>();
        builder.Services.AddOptions<HerdrLabelFollowSettings>().Bind(builder.Configuration.GetSection("HerdrLabelFollow"))
            .Validate(s => s.SweepPeriodSeconds > 0, "SweepPeriodSeconds must be positive").ValidateOnStart();
        builder.Services.AddScoped<IHerdrLabelFollowStore, HerdrLabelFollowStore>();
        builder.Services.AddScoped<HerdrLabelFollowService>();
        builder.Services.AddHostedService<HerdrLabelFollowHostedService>();
        builder.Services.AddScoped<IHerdrPaneDisposalOwnership, HerdrPaneDisposalOwnership>();
        builder.Services.AddScoped<ICostTrackingStore, CostTrackingStore>();
        builder.Services.AddScoped<CostTrackingService>();
        builder.Services.AddScoped<IFeatureStatusStore, FeatureStatusStore>();
        builder.Services.AddScoped<FeatureStatusService>();
    }

    /// <summary>
    /// The scoped review viewer before team sync: a background scope's system viewer, else the request's BYOA key, code-host
    /// sign-in, trusted-proxy header (CARD-2225 S2: the middleware's one mapping of it) or default viewer.
    /// </summary>
    internal static ReviewViewer RequestViewer(IServiceProvider sp)
    {
        if (sp.GetRequiredService<ReviewSystemViewer>().Viewer is { } system)
            return system;
        var http = sp.GetRequiredService<IHttpContextAccessor>().HttpContext;
        var reviewSettings = sp.GetRequiredService<IOptions<ReviewSettings>>().Value;
        // GitHub #96: the proxy's header names are configurable.
        string? Header(string? name) => string.IsNullOrWhiteSpace(name) ? null : http?.Request.Headers[name.Trim()].ToString();
        return ReviewViewer.Resolve(
            reviewSettings,
            Header(string.IsNullOrWhiteSpace(reviewSettings.ViewerHeaderName) ? ReviewViewer.HeaderName : reviewSettings.ViewerHeaderName),
            sp.GetRequiredService<ICurrentUser>().UserName,
            http?.User,
            sp.GetRequiredService<ReviewIdentityMapper>(),
            Header(reviewSettings.ViewerDisplayNameHeader),
            Header(reviewSettings.ViewerEmailHeader),
            http?.Items[ReviewProxyIdentity.ItemKey] as ReviewProxyIdentity);
    }

    public static void AddAntiphonIntegrations(this WebApplicationBuilder builder, PostgresConnection applicationPostgres)
    {
        // GitHub integration (FR59-FR64) — feature-flagged per project
        builder.Services.AddHttpClient<IGitHubService, GitHubService>();
        // Review engine: runs, findings, gates, workflow graph and decision chains.
        builder.Services.AddSingleton<ReviewWorkflowService>();
        builder.Services.AddScoped<ReviewWorkflowPolicyService>();
        builder.Services.AddScoped<IReviewWorkflowEditorStore, ReviewWorkflowEditorStore>();
        builder.Services.AddScoped<ReviewWorkflowEditorService>();
        builder.Services.AddScoped<IReviewStore, ReviewStore>();
        builder.Services.AddScoped<IReviewServiceStore, ReviewServiceStore>();
        builder.Services.AddScoped<IReviewWalkStore, ReviewWalkStore>();
        builder.Services.AddScoped<IReviewWorkflowExecutorStore, ReviewWorkflowExecutorStore>();
        builder.Services.AddScoped<ReviewReadScope>();
        builder.Services.AddScoped<IReviewContextReadStore, ReviewContextReadStore>();
        builder.Services.AddScoped<ReviewContextLookupQuery>();
        builder.Services.AddScoped<ReviewContextMapQuery>();
        // GitHub #276: review rounds and cost per author, team and repository.
        builder.Services.AddScoped<IReviewCostReportStore, ReviewCostReportStore>();
        builder.Services.AddScoped<ReviewCostReportQuery>();
        builder.Services.AddHttpClient(ReviewIdentityMapper.ResolverClient);
        builder.Services.AddSingleton<IReviewExtensionRegistry, HttpReviewExtensionRegistry>();
        // CARD-2424: command nodes (Review:CommandNodesEnabled, CommandIsolation, CommandTimeoutSeconds); off by default.
        builder.Services.Configure<ReviewCommandSettings>(builder.Configuration.GetSection("Review"));
        if (builder.Configuration.GetValue<bool>("Review:McpExtensionsEnabled"))
        {
            builder.Services.Configure<Antiphon.Review.Extensions.Mcp.McpReviewExtensionSettings>(
                builder.Configuration.GetSection("Review"));
            builder.Services.AddSingleton<IReviewExtensionBackend, Antiphon.Review.Extensions.Mcp.McpReviewExtensionBackend>();
        }
        if (builder.Configuration.GetValue<bool>("Review:ScriptExtensionsEnabled"))
        {
            builder.Services.Configure<Antiphon.Review.Extensions.Scripts.ScriptReviewExtensionSettings>(
                builder.Configuration.GetSection("Review"));
            // CARD-2424 (D-11): one launcher instance serves extensions and command nodes; without this flag no command starts.
            builder.Services.AddSingleton<Antiphon.Review.Extensions.Scripts.ScriptReviewExtensionBackend>();
            builder.Services.AddSingleton<IReviewExtensionBackend>(services =>
                services.GetRequiredService<Antiphon.Review.Extensions.Scripts.ScriptReviewExtensionBackend>());
            builder.Services.AddSingleton<IReviewCommandProcess>(services =>
                services.GetRequiredService<Antiphon.Review.Extensions.Scripts.ScriptReviewExtensionBackend>());
        }
        // CARD-2424: always registered; it refuses (script-extensions-disabled) when no IReviewCommandProcess is registered.
        builder.Services.AddSingleton<IReviewCommandRunner>(services => new ReviewCommandRunner(
            services.GetRequiredService<IReviewCheckout>(), services.GetRequiredService<IOptionsMonitor<ReviewCommandSettings>>(),
            services.GetRequiredService<IOptions<ReviewAgentSettings>>(), services.GetService<IReviewCommandProcess>()));
        builder.Services.AddHttpClient(HttpReviewExtensionRegistry.ClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                UseProxy = false,
            })
            .RemoveAllLoggers();
        builder.Services.AddSingleton<ReviewViewerIdentityCatalog>();
        builder.Services.AddSingleton<IReviewViewerIdentityCatalog>(sp => sp.GetRequiredService<ReviewViewerIdentityCatalog>());
        builder.Services.AddHostedService(sp => sp.GetRequiredService<ReviewViewerIdentityCatalog>());
        builder.Services.AddScoped<IReviewViewerIdentityStore, ReviewViewerIdentityStore>();
        builder.Services.AddScoped<ReviewViewerIdentityService>();
        builder.Services.AddSingleton<ReviewIdentityMapper>();
        // GitHub #117: approval facts. Sources answer in registration order after the path and change-ticket facts; a GitHub #103
        // extension or a catalog resolver adds its own IReviewFactsSource after the built-in static one.
        builder.Services.AddSingleton<IReviewFactsSource, ReviewStaticFactsSource>();
        builder.Services.AddSingleton<ReviewFactsResolver>();
        builder.Services.AddScoped<ReviewExecutionSummaryReadService>();
        builder.Services.AddScoped<ReviewExecutionArtifactReadService>();
        builder.Services.AddScoped<ReviewRunDownloadService>();
        // GitHub #217: PR explainer decks (stored decks, on-demand generation, the single-file download).
        builder.Services.AddScoped<IReviewDeckStore, ReviewDeckStore>();
        builder.Services.AddScoped<Antiphon.Server.Application.Review.Deck.ReviewDeckService>();
        // GitHub #218: each review viewer's own preferences (deck generation).
        builder.Services.AddScoped<IReviewUserPreferenceStore, ReviewUserPreferenceStore>();
        builder.Services.AddScoped<Antiphon.Server.Application.Review.Deck.ReviewPreferenceService>();
        // GitHub #280: the review list query (q=) and the named queue filter chips.
        builder.Services.AddScoped<ReviewRunQueryService>();
        builder.Services.AddScoped<ReviewQueueFilterService>();
        builder.Services.AddScoped<ReviewQueueSectionService>();
        // GitHub #136: why an execution hit or missed the model-call cache.
        builder.Services.AddScoped<IReviewModelCacheReadStore, ReviewModelCacheReadStore>();
        builder.Services.AddScoped<ReviewModelCacheReadService>();
        // GitHub #134: a bad Review:Artifacts:Prune:Interval, MaxTotalBytes or LowSpaceFreeBytes stops startup with its key.
        builder.Services.AddOptions<ReviewArtifactSettings>()
            .Bind(builder.Configuration.GetSection(ReviewArtifactSettings.Section))
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<ReviewArtifactSettings>, ReviewArtifactSettingsValidator>();
        var artifactStore = builder.Configuration[$"{ReviewArtifactSettings.Section}:Store"]?.Trim();
        switch (artifactStore?.ToUpperInvariant())
        {
            case null or "FILE":
                builder.Services.AddSingleton<IReviewArtifactStore, FileReviewArtifactStore>();
                break;
            case "S3":
                // CARD-2494: the bucket and client are built once; the size and retention limits follow the live settings.
                builder.Services.AddSingleton<IReviewArtifactStore>(services =>
                {
                    var artifacts = services.GetRequiredService<IOptions<ReviewArtifactSettings>>();
                    return S3ReviewArtifactStore.Create(artifacts.Value, services.GetRequiredService<TimeProvider>(),
                        services.GetRequiredService<ILogger<S3ReviewArtifactStore>>(), () => artifacts.Value);
                });
                break;
            case "POSTGRES":
                builder.Services.AddSingleton<IReviewArtifactStore>(services =>
                {
                    var artifacts = services.GetRequiredService<IOptions<ReviewArtifactSettings>>();
                    return new PostgresReviewArtifactStore(applicationPostgres.CreateConnection, artifacts.Value,
                        services.GetRequiredService<TimeProvider>(), services.GetRequiredService<ILogger<PostgresReviewArtifactStore>>(),
                        () => artifacts.Value);
                });
                break;
            default:
                throw new InvalidOperationException("Review:Artifacts:Store must be File, S3, or Postgres.");
        }
        if (builder.Configuration.GetValue<bool>($"{ReviewArtifactSettings.Section}:SweepEnabled"))
            builder.Services.AddHostedService<ReviewArtifactSweeper>();
            builder.Services.AddScoped<IReviewTaskTranscriptWorkStore, ReviewTaskTranscriptWorkStore>();
            builder.Services.AddHostedService<ReviewTaskTranscriptService>();
        // GitHub #134: the run-aware pruner (finished runs only) and the status/prune routes it serves. It decides at start
        // whether to run (Review:Artifacts:Prune:Enabled, on by default when Review:Artifacts:Path is set).
        builder.Services.AddSingleton<ReviewArtifactPruner>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<ReviewArtifactPruner>());
        builder.Services.AddScoped<ReviewTraceExportService>();
        // GitHub #147: one execution's retained attempts and transcripts as a trace.
        builder.Services.AddScoped<ReviewExecutionTraceService>();
        // GitHub #205: a background pass's scope (ReviewSystemViewer.CreateScope) acts as its system actor, never the HTTP user.
        builder.Services.AddScoped<ReviewSystemViewer>();
        builder.Services.AddScoped(sp =>
        {
            var resolved = RequestViewer(sp);
            if (sp.GetRequiredService<ReviewSystemViewer>().Viewer is not null)
                return resolved;
            var http = sp.GetRequiredService<IHttpContextAccessor>().HttpContext;
            // GitHub #235: teams also come from the GitHub org sync (effective memberships; manual overrides win). The
            // directory caches them, so this blocks only on a cold cache, and a database failure yields no synced teams.
            if (http is null || PersonDirectory.IsAdmin(resolved.Login))
                return resolved;
            var synced = sp.GetRequiredService<PersonDirectory>().TeamsOfAsync(resolved.Login, CancellationToken.None).GetAwaiter().GetResult();
            return synced.Count == 0 ? resolved
                : resolved with { Teams = resolved.Teams.Concat(synced).Distinct(StringComparer.OrdinalIgnoreCase).ToList() };
        });
        // Sign-in with GitHub (Review:Auth): the OAuth web flow, and each person's access to the reviewed repos.
        builder.Services.AddHttpClient<IGitHubSignIn, GitHubSignInClient>();
        builder.Services.AddScoped<IReviewRepoAccess, GitHubReviewRepoAccess>();
        // CARD-2188 S3 (D-10): generic OIDC sign-in. Lazy singletons that only an OIDC branch of ReviewAuthEndpoints resolves,
        // so None and GitHub never construct them. The public client dials only answers OidcEgressPolicy allows.
        builder.Services.AddSingleton<IOidcAddressResolver, DnsOidcAddressResolver>();
        builder.Services.AddSingleton<IOidcSignIn>(sp =>
        {
            var review = sp.GetRequiredService<IOptions<ReviewSettings>>().Value;
            return new OidcSignInClient(review.Auth, review.Auth.ClientSecret, review.PublicBaseUrl,
                sp.GetRequiredService<ReviewIdentityMapper>());
        });
        builder.Services.AddSingleton<IOidcAttemptProtector>(sp =>
            new OidcAttemptProtector(sp.GetRequiredService<ReviewSignInProtection>().Provider, sp.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton<IOidcAttemptConsumption>(sp =>
        {
            var keyRing = sp.GetRequiredService<IOptions<ReviewSettings>>().Value.Auth.KeyRingPath;
            if (string.IsNullOrWhiteSpace(keyRing))
                throw new InvalidOperationException("Review:Auth:KeyRingPath is required for OIDC sign-in.");
            return new OidcConsumedAttemptStore(Path.Combine(keyRing.Trim(), "oidc-attempts"));
        });
        builder.Services.AddScoped<IReviewSignInStore, ReviewSignInStore>();
        builder.Services.AddScoped<ReviewSignInService>();
        builder.Services.AddScoped<ReviewService>();
        builder.Services.AddScoped<IReviewWorkflowOverlayStore, ReviewWorkflowOverlayStore>();
        // CARD-2164: the route gate. ReviewService builds its own from the same process lock (no admission is passed).
        builder.Services.AddScoped(sp => new ReviewWorkflowOverlayReMerge(
            new DbWorkflowOverlayLedger(sp.GetRequiredService<IReviewWorkflowOverlayStore>(), sp.GetRequiredService<IUnitOfWork>(),
                sp.GetRequiredService<ReviewWorkflowService>()),
            sp.GetService<IReviewLayerMergeAgent>(),
            sp.GetRequiredService<IOptions<ReviewSettings>>().Value.Layers,
            sp.GetRequiredService<ReviewViewer>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ReviewWorkflowService>(),
            sp.GetRequiredService<IOptions<ReviewSettings>>(),
            activation: sp.GetRequiredService<ReviewActivationEvalGate>()));
        builder.Services.AddScoped<ReviewEvalService>();
        // GitHub #387: eval cases that test the reply classifier, run without a review run.
        builder.Services.AddScoped<IReviewReplyIntentEvalStore, ReviewReplyIntentEvalStore>();
        builder.Services.AddScoped<ReviewReplyIntentEvalRunner>();
        builder.Services.AddSingleton<ReviewReplyIntentEvalSignal>();
        builder.Services.AddSingleton<ReviewActivationEvalGate>();
        builder.Services.AddScoped<ReviewActivationEvalContext>();
        builder.Services.AddScoped<IReviewActivationEvalStore, ReviewActivationEvalStore>();
        builder.Services.AddScoped<IReviewEvalScoreStore, ReviewEvalScoreStore>();
        // GitHub #165: named eval variants, eval case runs by their labels, and imported runs. A host without a database resolves no store.
        builder.Services.AddScoped<IReviewEvalStore>(sp =>
            sp.GetService<AppDbContext>() is { } evalDb ? new ReviewEvalStore(evalDb) : null!);
        // GitHub #157: each workflow step's credential profile (spend cap, stored keys, gateway metadata).
        builder.Services.AddScoped<ReviewCredentialResolver>();
        // GitHub #158: the live key reader (key files, configuration as it currently stands, fingerprints) shared by every step.
        builder.Services.AddSingleton<ReviewCredentialKeys>();
        // GitHub #159: user-managed LLM credentials, envelope-encrypted (the Data Protection wrapper is registered with the key
        // ring in DataProtectionKeyRingSetup; the mounted-file master key here). A host without a database resolves no store.
        builder.Services.AddSingleton<IReviewCredentialKeyWrapper, FileReviewCredentialKeyWrapper>();
        builder.Services.AddSingleton<ReviewStoredCredentialVault>();
        builder.Services.AddSingleton<ReviewCredentialTestLimiter>();
        builder.Services.AddScoped<IReviewStoredCredentialStore>(sp =>
            sp.GetService<AppDbContext>() is { } credentialDb ? new ReviewStoredCredentialStore(credentialDb) : null!);
        builder.Services.AddScoped<ReviewStoredCredentialService>();
        // GitHub #160: review policy layers (org, team, graph) in the database, the resolver every new run stamps its effective
        // policy with, and the layers API. A host without a database resolves no store and stamps the instance and file layers only.
        builder.Services.AddScoped<IReviewPolicyStore>(sp =>
            sp.GetService<AppDbContext>() is { } policyDb ? new ReviewPolicyStore(policyDb) : null!);
        builder.Services.AddScoped<ReviewPolicyResolver>();
        builder.Services.AddScoped<ReviewPolicyService>();
        // GitHub #178: the effective configuration view and preview of every kind.
        builder.Services.AddScoped<ReviewEffectiveConfigService>();
        builder.Services.AddScoped<IReviewEffectiveConfigStore, ReviewEffectiveConfigStore>();
        // GitHub #202: a check's detail page and hover card (its definition, source, recent runs, rates and a run's context).
        builder.Services.AddScoped<ReviewCheckDetailService>();
        builder.Services.AddScoped<IReviewCheckStore, ReviewCheckStore>();
        // GitHub #181: the final prompts of a run and a preview, and prompt change requests turned into pull requests by the change agent.
        builder.Services.AddScoped<ReviewFinalPromptService>();
        builder.Services.AddScoped<IReviewFinalPromptStore, ReviewFinalPromptStore>();
        builder.Services.AddScoped<ReviewPromptChangeService>();
        builder.Services.AddScoped<IReviewPromptChangeStore, ReviewPromptChangeStore>();
        builder.Services.AddScoped<IReviewPromptChangeAgent, Antiphon.Server.Application.Review.Layers.CompletionReviewPromptChangeAgent>();
        // GitHub #191: the learn workflow: learn signals to check and prompt change proposals on the narrowest layer, one pull request per
        // layer; scheduled every Review:Learn:IntervalMinutes (GitHub #204: 60 by default; a missing prerequisite skips it, logged once).
        builder.Services.AddScoped<IReviewLearnStore, ReviewLearnStore>();
        builder.Services.AddScoped<Antiphon.Server.Application.Review.Learn.ReviewLearnService>();
        builder.Services.AddScoped<IReviewLearnAgent, Antiphon.Server.Application.Review.Learn.CompletionReviewLearnAgent>();
        builder.Services.AddHostedService<Antiphon.Server.Application.Review.Learn.ReviewLearnScheduler>();
        // GitHub #284: the review chasers (a team digest of clean PRs waiting for an approval or a merge, a personal digest of the PRs each
        // author must act on), on once Review:Policy:Chasers (or a layer's chasers) is set; a pass every minute.
        builder.Services.AddScoped<IReviewChaserStore, ReviewChaserStore>();
        // GitHub #344: the review queue's per-person ignores (Review:Queue:IgnoreUntil says when an ignored PR comes back).
        builder.Services.AddScoped<IReviewIgnoreStore, ReviewIgnoreStore>();
        builder.Services.AddScoped<IReviewVisitStore, ReviewVisitStore>();
        builder.Services.AddScoped<Antiphon.Server.Application.Review.Chasers.ReviewChaserService>();
        builder.Services.AddHostedService<Antiphon.Server.Application.Review.Chasers.ReviewChaserScheduler>();
        // GitHub #298: the review stats (team and personal pages) and their scheduled daily and weekly digests, on once
        // Review:Policy:StatsDigests (or a layer's statsDigests) is set; a pass every five minutes.
        builder.Services.AddScoped<IReviewStatsStore, ReviewStatsStore>();
        // GitHub #388: the replies the reply bar and its judge read.
        builder.Services.AddScoped<IReviewReplyReadingStore, ReviewStatsStore>();
        // GitHub #358: the per-check cost and value report's reads.
        builder.Services.AddScoped<IReviewCheckValueStore, ReviewCheckValueStore>();
        builder.Services.AddScoped<Antiphon.Server.Application.Review.Stats.ReviewStatsService>();
        builder.Services.AddScoped<Antiphon.Server.Application.Review.Stats.ReviewStatsQuery>();
        builder.Services.AddHostedService<Antiphon.Server.Application.Review.Stats.ReviewStatsDigestScheduler>();
        // GitHub #303: automatic-review cap notices (review.cap.reached / warning / reset) and their chat targets; a pass every minute.
        builder.Services.AddScoped<IReviewCapNoticeStore, ReviewCapNoticeStore>();
        builder.Services.AddScoped<Antiphon.Server.Application.Review.Caps.ReviewCapService>();
        builder.Services.AddHostedService<Antiphon.Server.Application.Review.Caps.ReviewCapScheduler>();
        // GitHub #192: the A/B eval gate on learn proposals (Review:Learn:Eval, on by default since GitHub #204) and the learn cases it replays.
        builder.Services.AddScoped<IReviewLearnCaseReadStore, ReviewLearnCaseReadStore>();
        builder.Services.AddScoped<Antiphon.Server.Application.Review.Learn.ReviewLearnCaseStore>();
        builder.Services.AddScoped<IReviewLearnEvalStore, ReviewLearnEvalStore>();
        builder.Services.AddScoped<Antiphon.Server.Application.Review.Learn.ReviewLearnEvalService>();
        // The rule changes page: the learn proposals with the disputes behind them, a person's actions, and pull requests merged on the code host.
        builder.Services.AddScoped<IReviewRuleChangeStore, ReviewRuleChangeStore>();
        builder.Services.AddScoped<Antiphon.Server.Application.Review.Learn.ReviewRuleChangeService>();
        // GitHub #204: the learn signal backfill of replies recorded before #190 (POST /api/review-learn/backfill).
        builder.Services.AddScoped<IReviewLearnBackfillStore, ReviewLearnBackfillStore>();
        builder.Services.AddScoped<Antiphon.Server.Application.Review.Learn.ReviewLearnBackfillService>();
        // GitHub #174: layered configuration bundles (Review:Layers): the resolver each new run stamps its bundles with, the facet
        // selection (GitHub #175: a facet applies when the PR's production files match its selectors; with no facet configured
        // there is nothing to select) and the agent that re-merges a layer when its upstream moves.
        builder.Services.AddScoped<Antiphon.Server.Application.Review.Layers.ReviewLayerResolver>();
        // GitHub #302: the org and team bundles' policy for the keys read per viewer or team (queue chips and sections, chasers), cached.
        builder.Services.AddSingleton<Antiphon.Server.Application.Review.Layers.IReviewBundlePolicies,
            Antiphon.Server.Application.Review.Layers.ReviewBundlePolicies>();
        builder.Services.AddSingleton<IReviewFacetSelector, Antiphon.Server.Application.Review.Layers.ReviewFacetSelector>();
        builder.Services.AddScoped<IReviewLayerMergeAgent, Antiphon.Server.Application.Review.Layers.CompletionReviewLayerMergeAgent>();
        // GitHub #68: Antiphon's review of a layer re-merge pull request with the merge check set.
        builder.Services.AddScoped<IReviewLayerMergeReviewer, Antiphon.Server.Application.Review.Layers.ReviewLayerMergeReviewer>();
        // GitHub #165 follow-up: a layer at a ref against the current pin on the golden set (the re-merge pull request's eval evidence).
        builder.Services.AddScoped<IReviewLayerEvidenceEvals, Antiphon.Server.Application.Review.Layers.ReviewLayerEvidenceEvals>();
        // CARD-1729 Phase 9: the pin decisions. A host whose test composition drops the database resolves no store,
        // and the source watcher then reads no decisions, as it did before the port.
        builder.Services.AddScoped<IReviewSourcePinStore>(sp =>
            sp.GetService<AppDbContext>() is { } pinDb
                ? new ReviewActivationPinStore(new ReviewSourcePinStore(pinDb), sp.GetRequiredService<ReviewActivationEvalContext>()) : null!);
        builder.Services.AddScoped<ReviewSourcePinService>();
        builder.Services.AddScoped<IReviewLayerEvidenceStore>(sp =>
            sp.GetService<AppDbContext>() is { } db ? new ReviewLayerEvidenceStore(db) : null!);
        builder.Services.AddScoped<IReviewDemoSeedStore, ReviewDemoSeedStore>();
        builder.Services.AddScoped<ReviewDemoSeeder>();
        builder.Services.AddScoped<DecisionChain>();
        builder.Services.AddHttpClient<JevSystemOneClient>();
        builder.Services.AddTransient<IDecisionModel>(sp => sp.GetRequiredService<JevSystemOneClient>());
        builder.Services.AddSingleton<IDecisionModel, StandingSeatDecisionModel>();
        builder.Services.AddHttpClient<ChatDecisionModel>(c => c.Timeout = System.Threading.Timeout.InfiniteTimeSpan);
        builder.Services.AddTransient<IDecisionModel>(sp => sp.GetRequiredService<ChatDecisionModel>());
        // Completion providers (design 7.2): OpenAI-compatible chat (LiteLLM), the Anthropic Messages API and a
        // delegate seat. The chain's own budget times each call, so the HTTP clients never time out first.
        builder.Services.AddHttpClient<OpenAiChatCompletionModel>(c => c.Timeout = System.Threading.Timeout.InfiniteTimeSpan);
        builder.Services.AddTransient<ICompletionModel>(sp => sp.GetRequiredService<OpenAiChatCompletionModel>());
        builder.Services.AddHttpClient<AnthropicMessagesCompletionModel>(c => c.Timeout = System.Threading.Timeout.InfiniteTimeSpan);
        builder.Services.AddTransient<ICompletionModel>(sp => sp.GetRequiredService<AnthropicMessagesCompletionModel>());
        builder.Services.AddScoped<ICompletionModel, DelegationCompletionModel>();
        // One-shot claude -p on the local Claude Code sign-in (dialect claude-cli, no key; Review:Agents:Cli:Command).
        builder.Services.AddSingleton<IClaudeCli, ClaudeCliProcess>();
        // GitHub #152 follow-up: the claude-cli dialects are priced from the Review:Providers price table, as the reviewers are.
        builder.Services.AddSingleton<IReviewCallPricer, ReviewCallPricer>();
        builder.Services.AddSingleton<ICompletionModel, ClaudeCliCompletionModel>();
        builder.Services.AddSingleton<IDecisionModel, ClaudeCliDecisionModel>();
        builder.Services.AddScoped<CompletionChain>();
        // GitHub #118: the content-addressed model-call cache behind the chains' models and the reviewer runner. A host
        // whose test composition drops the database resolves no store, and the cache then passes every call through.
        builder.Services.AddSingleton<IClaudeCliVersionProbe>(sp =>
            sp.GetRequiredService<IClaudeCli>() as IClaudeCliVersionProbe ?? NoClaudeCliVersionProbe.Instance);
        builder.Services.AddSingleton<ReviewModelCachePruneGate>();
        builder.Services.AddScoped<IReviewModelCacheStore>(sp =>
            sp.GetService<AppDbContext>() is { } cacheDb ? new EfReviewModelCacheStore(cacheDb) : null!);
        builder.Services.AddScoped<ReviewModelCache>();
        // Reviewers (design 4.7, Review:Agents): read-only Review delegate tasks in a worktree at the head, or with
        // Review:Agents:Transport = cli, one-shot claude -p on this server in a detached worktree (no session runner).
        builder.Services.AddSingleton<IReviewTaskGateway, AgentTaskReviewGateway>();
        builder.Services.AddScoped<IReviewTaskGatewayStore, ReviewTaskGatewayStore>();
        builder.Services.AddSingleton<IReviewGitCredentials, GitHubReviewGitCredentials>();
        builder.Services.AddSingleton<IScratchFolders, ScratchFolders>();
        builder.Services.AddSingleton<IReviewCheckout, GitReviewCheckout>();
        // GitHub #330: reviewer answers saved as soon as they are in, so a restart before the walk takes one does not run it again.
        builder.Services.AddSingleton<IReviewAgentAnswerStore, ReviewAgentAnswerStore>();
        builder.Services.AddSingleton<CliReviewAgentRunner>();
        // GitHub #173: the api transport: direct model API calls (anthropic-messages, openai-chat) with an optional tool loop.
        builder.Services.AddHttpClient(ReviewApiHttpModel.ClientName, c => c.Timeout = System.Threading.Timeout.InfiniteTimeSpan);
        builder.Services.AddSingleton<IReviewApiModel, ReviewApiHttpModel>();
        builder.Services.AddSingleton<ApiReviewAgentRunner>();
        builder.Services.AddScoped<IDelegationReviewAgentRunnerStore, DelegationReviewAgentRunnerStore>();
        builder.Services.AddScoped<DelegationReviewAgentRunner>();
        // Not a factory returning the singleton: a scope disposes what its factory returns, which cancelled
        // every running claude -p reviewer at the end of each executor pass (SelectedReviewAgentRunner).
        builder.Services.AddScoped<IReviewAgentRunner, SelectedReviewAgentRunner>();
        // Review engine code hosts (design 8): GitHub over REST with a PAT, and local git.
        builder.Services.AddSingleton<CodeHostResponseCache>();
        builder.Services.AddSingleton<IResettableCache>(sp => sp.GetRequiredService<CodeHostResponseCache>());
        builder.Services.AddSingleton<GitHubAppTokens>();
        builder.Services.AddHttpClient<GitHubCodeHost>();
        // CARD-2418 (D-7, D-10): image revision labels, from allowlisted https registries only (Review:Oci). Redirects are not followed
        // by the handler: the reader follows one on the registry host and fails any other.
        builder.Services.AddOptions<ReviewOciSettings>().Bind(builder.Configuration.GetSection(ReviewOciSettings.SectionName));
        builder.Services.AddHttpClient<IImageRevisionReader, OciImageRevisionReader>()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        builder.Services.AddTransient<ICodeHost>(sp => sp.GetRequiredService<GitHubCodeHost>());
        builder.Services.AddSingleton<ICodeHost, LocalGitCodeHost>();
        builder.Services.AddScoped<CodeHostRouter>();
        builder.Services.AddSingleton<ReviewConfigEvents>();
        builder.Services.AddScoped<ReviewIntake>();
        // GitHub #346: resolves the person behind a service account's pull request at intake and on each later read.
        builder.Services.AddScoped<ReviewAuthorResolver>();
        // The "New review" text box (POST /api/review-runs/resolve, Review:Intake): patterns first, then a cheap model.
        builder.Services.AddSingleton<IReviewIntakeGit, ReviewIntakeGit>();
        builder.Services.AddScoped<ReviewIntakeResolver>();
        builder.Services.AddScoped<IReviewIntakeResolutionStore, ReviewIntakeResolutionStore>();
        builder.Services.AddScoped<ReviewIntakeResolutionService>();
        builder.Services.AddScoped<Antiphon.Server.Application.Review.Checks.ReviewCheckCatalogue>();
        builder.Services.AddScoped<IReviewFindingSyncStore, ReviewFindingSyncStore>();
        builder.Services.AddScoped(sp => new ReviewPublications(sp.GetRequiredService<IReviewPollingStore>(),
            sp.GetRequiredService<IReviewFindingSyncStore>(), sp.GetRequiredService<IUnitOfWork>(),
            sp.GetRequiredService<CodeHostRouter>(), sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<ReviewPublications>>()));
        builder.Services.AddScoped<ReviewFindingSync>();
        builder.Services.AddSingleton<ReviewExecutorSignal>();
        builder.Services.AddHostedService<ReviewWorkflowExecutor>();
        builder.Services.AddHostedService<ReviewReplyIntentEvalWorker>();
        // Code host polling (design 8.5, Review:Polling): one singleton serves the timer and POST /api/review-polling/poll.
        builder.Services.AddSingleton<ReviewPollingState>();
        builder.Services.Configure<ReviewTriggerSettings>(builder.Configuration.GetSection(ReviewTriggerSettings.SectionName));
        builder.Services.AddSingleton<ReviewTriggerHealth>();
        // GitHub #322: the Kafka consumer hands each affected PR's refresh to these workers.
        builder.Services.AddSingleton<ReviewRefreshQueue>();
        builder.Services.AddSingleton<ReviewTriggerCoverage>();
        builder.Services.AddSingleton<ReviewTriggerLedger>();
        builder.Services.AddHostedService<ReviewTriggerCoverageWorker>();
        builder.Services.Configure<Antiphon.Server.Application.Core.ReviewTriggerRuleSettings>(
            builder.Configuration.GetSection("Review:Triggers:Defaults"));
        builder.Services.AddSingleton<ReviewTriggerSnapshot>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<ReviewTriggerSnapshot>());
        builder.Services.AddSingleton<ReviewPoller>();
        builder.Services.AddSingleton<IReviewTriggerActions, ReviewTriggerActions>();
        builder.Services.AddSingleton<ReviewTriggerDispatcher>();
        builder.Services.AddHostedService<ReviewKafkaTriggerConsumer>();
        // GitHub #321: tells the operator when review triggers fall behind, and when they catch up.
        builder.Services.AddHostedService<ReviewTriggerAlertWorker>();
        builder.Services.AddHostedService<ReviewKafkaEventPublisher>();
        builder.Services.AddHostedService<ReviewCodeHostWriteReconciler>();
        // GitHub #125: review run spans to an OTLP receiver, read from committed review state. No redirects (the headers may hold
        // a credential) and no client loggers (they would log the endpoint).
        builder.Services.AddScoped<IReviewTraceExportFeed, ReviewTraceExportFeed>();
        builder.Services.AddHttpClient(ReviewTraceOtlpExporter.ClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
            .RemoveAllLoggers();
        builder.Services.AddHostedService<ReviewTraceOtlpExporter>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<ReviewPoller>());
        // GitHub #324: tracked pull requests' state (namespace pr-state), and the daily reconcile of event-enrolled ones.
        builder.Services.AddSingleton<ReviewPrStates>();
        builder.Services.AddHostedService<ReviewPrReconciler>();
        // CARD-2535: runs waiting on checks are read again on their own cadence, whether or not polling is on.
        builder.Services.AddHostedService<ReviewChecksRefresher>();
        // GitHub #297: a pause with an auto-resume time ends by itself within a minute of it.
        builder.Services.AddHostedService<ReviewPauseExpiryWorker>();
        builder.Services.AddSingleton<ReviewSourceWatcher>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<ReviewSourceWatcher>());
        builder.Services.AddHttpClient<GitHubIssuesTracker>();
        builder.Services.AddHttpClient<LinearTracker>();
        builder.Services.AddHttpClient<JiraTracker>();
        builder.Services.AddScoped<IIssueTracker>(sp => sp.GetRequiredService<GitHubIssuesTracker>());
        builder.Services.AddScoped<IIssueTracker>(sp => sp.GetRequiredService<LinearTracker>());
        builder.Services.AddScoped<IIssueTracker>(sp => sp.GetRequiredService<JiraTracker>());
        builder.Services.AddSingleton<GitHubRepoCache>();
        builder.Services.AddHostedService<GitHubRepoCacheWarmupService>();
    }

    public static HangfirePostgresConnections? AddAntiphonHost(
        this WebApplicationBuilder builder, string? rawConnectionString, PostgresConnectionSettings postgresConnectionSettings)
    {
        // Background services for GitHub PR monitoring and external change detection
        builder.Services.AddScoped<IGitHubMonitorStore, GitHubMonitorStore>();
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
        if (builder.Configuration[PostgresSnapshotWatchdog.BackupDirectoryKey] is { } backupDirectory &&
            !string.IsNullOrWhiteSpace(backupDirectory))
        {
            builder.Services.AddSingleton(new PostgresSnapshotWatchdog.Settings(backupDirectory)
            {
                AlertAfterLondonTime = builder.Configuration.GetValue<TimeOnly?>(PostgresSnapshotWatchdog.AlertAfterLondonTimeKey)
                    ?? PostgresSnapshotWatchdog.DefaultAlertAfterLondonTime,
            });
            builder.Services.AddHostedService<PostgresSnapshotWatchdog>();
        }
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
        builder.Services.AddHostedService<ScheduleCommandHostedService>();
        // One-shot: re-prices tasks costed before CARD-0023, so the per-root ceiling stops reading
        // ~10x-inflated history. No-ops once every row carries the current pricing version.
        // CARD-1729 Phase 9: the backfill resolves its rows and the transcript rollup through these ports.
        builder.Services.AddScoped<IDelegationCostBackfillStore, DelegationCostBackfillStore>();
        builder.Services.AddScoped<ITranscriptUsageReader, TranscriptUsageReader>();
        builder.Services.AddHostedService<DelegationCostBackfillService>();
        // CARD-0448 F2: prose-based landing stage backfill is retired.
        builder.Services.AddHostedService<WorkflowFileWatcherHostedService>();
        builder.Services.AddHostedService<SessionRuntimeActionHostedService>();
        builder.Services.AddHostedService<SessionRunnerEventPump>();
        builder.Services.AddScoped<IRunnerStateStore, DbRunnerStateStore>();
        builder.Services.AddScoped<RunnerStateService>();
        // CARD-0727 D-6: the drain row is mirrored before recovery, so a restart does not un-drain.
        // A host whose test composition drops the database resolves no reader, and the loader starts empty.
        builder.Services.AddScoped<IRunnerStateReader>(sp =>
            sp.GetService<AppDbContext>() is { } runnerStateDb ? new RunnerStateReader(runnerStateDb) : null!);
        builder.Services.AddHostedService<RunnerStateLoader>();
        builder.Services.AddHostedService<PhoneHomeRecoveryPump>();
        builder.Services.AddHostedService<RunnerAlarmHostedService>();
        builder.Services.AddHostedService<HostStatsPollService>();
        // CARD-1079: occupancy samples. Detection only; the sampler never stops or releases a session.
        builder.Services.AddSingleton<SeatOccupancyState>();
        builder.Services.AddScoped<ISeatOccupancyStore, SeatOccupancyStore>();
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

        // OpenTelemetry tracing and metrics (NFR20); the Prometheus scrape endpoint and the opt-in console span exporter (GitHub #203).
        builder.AddAntiphonOpenTelemetry();

        return hangfirePostgres;
    }
}
