using Microsoft.Extensions.DependencyInjection.Extensions;
using Antiphon.Server.Composition;
using Antiphon.Messaging.Client;
using Antiphon.Messaging.Client.Testing;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Files;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.Agents;
using Antiphon.Tests.ApiKeys;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using System.Collections.Concurrent;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// The shared DI harness for queue / bridge / supervision integration tests: a full service graph
/// (queue with delivery verification, supervisor + alerts, agent control/session services, channel
/// catalog + reply dispatcher on the in-memory messaging fake) around one Running ClaudeCode
/// session owned by one agent, with a <see cref="FakeAgentProtocolAdapter"/> registered as its
/// live adapter. Extracted from <c>SessionMessageQueueDeliveryVerificationTests</c> so every suite
/// in this family (delivery verification, launch notes, compaction recovery, batching) builds on
/// one setup instead of five drifting copies.
/// <see cref="HarnessOptions.ClockSpeed"/> opts one class into a <see cref="ScaledTimeProvider"/>
/// (real timers at a fixed multiple). The default remains <see cref="TimeProvider.System"/>.
/// </summary>
internal sealed class BridgeQueueHarness : IAsyncDisposable
{
    // Agent, project and board names are unique inside one database. Harnesses on the same connection
    // take one gate so those checks do not race. A distinct database has its own names and its own gate,
    // so isolated schemas seed side by side.
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> SeedAgentGates = new(StringComparer.Ordinal);

    private static SemaphoreSlim SeedGateFor(string connectionString) =>
        SeedAgentGates.GetOrAdd(connectionString, static _ => new SemaphoreSlim(1, 1));

    public bool PreserveDatabaseOnDispose { get; init; }
    private SessionRuntimeActionHostedService? ActionWorker { get; init; }
    public required ServiceProvider Provider { get; init; }
    public required IServiceScope Scope { get; init; }
    public required string TempRoot { get; init; }
    public required Guid SessionId { get; init; }
    public required Guid AgentId { get; init; }
    public required FakeAgentProtocolAdapter Adapter { get; init; }
    public required MockEventBus EventBus { get; init; }
    public required FakeAntiphonMessagingClient Messaging { get; init; }
    public required AgentSessionRuntime Runtime { get; init; }
    public required SessionMessageQueueService Queue { get; init; }
    public required EmptyRunnerClient Runner { get; init; }
    public required string ConnectionString { get; init; }
    public required TimeProvider Clock { get; init; }
    public DateTime Now => Clock.GetUtcNow().UtcDateTime;
    public required DelegationSettings Delegation { get; init; }

    /// <summary>Disposed after the harness itself. Isolated schemas use this.</summary>
    public IAsyncDisposable? AfterDispose { get; set; }
    public ChannelReplyDispatcher Dispatcher => Provider.GetRequiredService<ChannelReplyDispatcher>();

    public sealed record HarnessOptions
    {
        public bool AlwaysOn { get; init; } = true;
        public bool PreserveDatabaseOnDispose { get; init; }
        public bool StartRuntimeActions { get; init; }
        public bool ValidateScopes { get; init; }
        public TimeProvider? TimeProvider { get; init; }

        /// <summary>Explicit admission for an exact-time clock passed through <see cref="TimeProvider"/>.</summary>
        public QueueTestClock? QueueClockOptIn { get; init; }

        /// <summary>
        /// Opt-in scaled clock (CARD-0735). Registers a <see cref="ScaledTimeProvider"/> at this
        /// multiple of real time. Mutually exclusive with <see cref="TimeProvider"/>. Null keeps
        /// <see cref="TimeProvider.System"/>.
        /// </summary>
        public double? ClockSpeed { get; init; }
        public SupervisionSettings? Supervision { get; init; }
        public ChannelBridgeSettings? Bridge { get; init; }
        public ChannelOutboundSettings? Outbound { get; init; }
        public DelegationSettings? Delegation { get; init; }
        public Action<IServiceCollection>? ConfigureServices { get; init; }

        /// <summary>
        /// Reaches the harness's own <see cref="AppDbContext"/> registration — the only place an EF
        /// interceptor can be attached, since the options are built before
        /// <see cref="ConfigureServices"/> runs. Used to make a write fail below the application's
        /// own guards (CARD-0205 clipped the values that used to fail on their own).
        /// </summary>
        public Action<DbContextOptionsBuilder>? ConfigureDbContext { get; init; }

        /// <summary>
        /// Adjusts the harness's default (test-compressed) delivery-verification settings without
        /// restating them. Ignored when <see cref="Supervision"/> is supplied whole.
        /// </summary>
        public Action<DeliveryVerificationSettings>? ConfigureDeliveryVerification { get; init; }

        /// <summary>CARD-0412: isolated-schema tests must wire every DbContext to the clone.</summary>
        public string? ConnectionString { get; init; }

        /// <summary>Reuse a session the caller already inserted. Requires <see cref="AttachAgentId"/>.</summary>
        public Guid? AttachSessionId { get; init; }

        public Guid? AttachAgentId { get; init; }

        /// <summary>Opt into current Claude observation and guarded writes for this fixture only.</summary>
        public bool ClaudeDialogObservation { get; init; }
    }

    public static AppDbContext CreateContext() => new(TestDbFixture.CreateDbContextOptions());

    public AppDbContext CreateObserverContext() => new(TestDbFixture.CreateDbContextOptions(ConnectionString));

    // The store options every harness context uses. They differ from TestDbFixture's (no interceptors), so EF builds
    // and caches a second model for them, process-wide, on a harness's first context.
    private static void UseStore(DbContextOptionsBuilder o, string connectionString) =>
        o.UseNpgsql(connectionString, npgsql =>
        {
            npgsql.MigrationsAssembly(AppDbContext.MigrationsAssembly);
            npgsql.SetPostgresVersion(16, 0);
        });

    /// <summary>
    /// Builds the model a harness context uses, as a harness registers it (AddDbContext with UseStore and no
    /// ConfigureDbContext), so the first harness does not pay for it (about 1.3 s on the HP laptop on AC). It needs no
    /// database: the connection string is part of neither EF's internal service provider key nor its model cache key,
    /// so TestDbFixture runs this while PostgreSQL starts.
    /// </summary>
    internal static void WarmModel()
    {
        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(o => UseStore(o, "Host=harness-model-warmup"));
        services.AddLogging();
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        _ = scope.ServiceProvider.GetRequiredService<AppDbContext>().Model;
    }

    public static async Task<BridgeQueueHarness> CreateAsync(HarnessOptions? options = null)
    {
        using var span = TestTrace.Span("harness create");
        options ??= new HarnessOptions();
        if (options.ClockSpeed is not null && options.TimeProvider is not null)
            throw new InvalidOperationException(
                "HarnessOptions.ClockSpeed and TimeProvider are mutually exclusive.");
        if (options.QueueClockOptIn is not null && options.TimeProvider is null)
            throw new InvalidOperationException("BridgeQueueHarness QueueClockOptIn requires an explicit TimeProvider.");
        var clock = options.ClockSpeed is double speed
            ? QueueTestClock.Advancing(speed)
            : options.TimeProvider ?? TimeProvider.System;
        var queueClock = QueueTestClock.Admit(nameof(BridgeQueueHarness), clock, options.QueueClockOptIn);
        if (options.AttachSessionId is not null && options.AttachAgentId is null)
            throw new InvalidOperationException("AttachSessionId requires AttachAgentId.");

        var tempRoot = TempRootCleanup.NewRoot();

        IServiceCollection services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(o =>
        {
            UseStore(o, options.ConnectionString ?? TestDbFixture.ConnectionString);
            options.ConfigureDbContext?.Invoke(o);
        });
        var eventBus = new MockEventBus();
        var messaging = new FakeAntiphonMessagingClient();
        services.AddSingleton(eventBus);
        services.AddSingleton<IEventBus>(eventBus);
        services.AddSingleton(messaging);
        services.AddSingleton<IAntiphonMessagingProducer>(messaging);
        services.AddSingleton<IAntiphonMessagingConsumer>(messaging);
        var clockRegistration = ServiceDescriptor.Singleton<TimeProvider>(clock);
        services.Add(clockRegistration);
        var verification = new DeliveryVerificationSettings
        {
            Enabled = true,
            EvidenceTimeoutSeconds = 1, // fast wedge verdicts in tests
            PollIntervalMs = 50,
            PostSubmitAdvanceTimeoutSeconds = 1,
            StrandedAgeSeconds = 0,
            // Same shape as production, compressed: one re-press window inside the deadline
            // so a swallowed Enter recovers and a never-recorded body still fails fast.
            TranscriptConfirmTimeoutSeconds = 3,
            ReEnterIntervalSeconds = 1,
            // Compressed too: long enough for a record that lands just past the deadline,
            // short enough that the genuine-failure suites do not pay for it.
            PostFailureConfirmGraceSeconds = 3,
            // CARD-0164: wall-clock floor for unobservable/null-baseline confirm. Keep the
            // production default — tests that need an "old" row stamp it explicitly.
            UnobservableBaselineConfirmClockToleranceSeconds = 30,
            // Production attempt COUNT (the retry is what CARD-0056 slice 3 is about) with
            // the pause between attempts compressed away.
            BootPromptRetryDelaySeconds = 0,
        };
        options.ConfigureDeliveryVerification?.Invoke(verification);
        services.AddSingleton<IOptions<SupervisionSettings>>(Options.Create(
            options.Supervision ?? new SupervisionSettings { DeliveryVerification = verification }));
        services.AddSingleton(Options.Create(options.Bridge ?? new ChannelBridgeSettings { Enabled = true }));
        services.AddSingleton<IOptions<DelegationSettings>>(Options.Create(
            options.Delegation ?? new DelegationSettings()));
        services.AddSingleton<IOptions<AgentSessionSettings>>(Options.Create(new AgentSessionSettings
        {
            SessionLogPath = Path.Combine(tempRoot, "session-logs"),
        }));
        services.AddSingleton<IOptions<OrchestratorSettings>>(Options.Create(new OrchestratorSettings
        {
            InternalTrackerRepositoryPathPrefix = tempRoot,
        }));
        var runner = new EmptyRunnerClient();
        services.AddSingleton<ISessionRunnerClient>(runner);
        services.AddSingleton<AgentSessionRuntime>();
        services.TryAddScoped<IAgentSessionRuntimeStore, AgentSessionRuntimeStore>();
        services.TryAddScoped<ISessionMessageQueueStore, SessionMessageQueueStore>();
        services.TryAddScoped<IAgentTaskReplyStore, AgentTaskReplyStore>();
        services.AddSingleton(Options.Create(new SessionStateSettings()));
        services.AddSingleton<SessionStateCommandMetrics>();
        services.AddSingleton<ISessionStateLoader, SessionStateLoader>();
        services.AddSingleton<SessionStateStore>();
        services.TryAddScoped<ISessionRuntimeActionStore, SessionRuntimeActionStore>();
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        services.AddSingleton<SessionRuntimeActionCoordinator>();
        services.AddSingleton<ChannelInboundDebouncer>();
        services.AddSingleton<ChannelInboundWakeSignal>();
        services.TryAddScoped<ISessionMessageQueueStore, SessionMessageQueueStore>();
        var queueRegistration = ServiceDescriptor.Singleton<SessionMessageQueueService>(sp =>
            ActivatorUtilities.CreateInstance<SessionMessageQueueService>(sp, queueClock));
        services.Add(queueRegistration);
        services.TryAddScoped<IPolicyRefreshStore, PolicyRefreshStore>();
        services.AddSingleton<PolicyRefreshService>();
        services.AddApiErrorRecoveryPersistence();
        services.AddSingleton<ApiErrorRecoveryService>();
        services.AddSingleton<CapacityRecoveryService>();
        services.AddScoped<Antiphon.Server.Application.Interfaces.ICapacityRecoveryStore, Antiphon.Server.Infrastructure.Data.CapacityRecoveryStore>();
        services.AddScoped<Antiphon.Server.Application.Interfaces.IModelAvailabilityStore, Antiphon.Server.Infrastructure.Data.ModelAvailabilityStore>(); services.AddScoped<ModelAvailability>();
        services.AddScoped<IComplexityChainStore, ComplexityChainStore>();
        services.AddScoped<ComplexityRoutingService>();
        services.AddScoped<ComplexityChainService>();
        // CARD-1729 Phase 9: the dispatcher resolves its store from each scope it opens.
        services.TryAddScoped<IChannelReplyStore, ChannelReplyStore>();
        services.TryAddScoped<IChannelOutboundDiscoveryStore, ChannelOutboundDiscoveryStore>();
        services.TryAddScoped<IChannelBridgeStore, ChannelBridgeStore>();
        services.AddSingleton<ChannelReplyDispatcher>();
        services.AddSingleton<IOptions<ChannelOutboundSettings>>(Options.Create(options.Outbound ?? new ChannelOutboundSettings()));
        services.AddSingleton<IOptions<AntiphonMessagingOptions>>(Options.Create(new AntiphonMessagingOptions()));
        services.AddSingleton<IChannelOutboundFileStore>(new ChannelOutboundFileStore(Path.Combine(tempRoot, "outbound")));
        services.AddSingleton<IChannelReplyAttachmentReader, ChannelReplyAttachmentReader>();
        services.AddScoped<ChannelReplyPreparation>();
        services.AddScoped<IChannelOutboundStore, ChannelOutboundStore>();
        services.AddScoped<ChannelOutboundService>();
        services.AddSingleton<ChannelOutboundWorkCursor>();
        services.AddScoped<ChannelOutboundDeliveryPump>(sp =>
        {
            var db = sp.GetRequiredService<AppDbContext>();
            var tasks = new AgentTaskService(new AgentTaskStore(db),
                new DelegationWorkspaceResolver(NullLogger<DelegationWorkspaceResolver>.Instance),
                Options.Create(new DelegationSettings { AllowedRoots = [tempRoot] }), eventBus,
                new RecordingSessionStopper(), clock, NullLogger<AgentTaskService>.Instance);
            var work = new EfUnitOfWork(db);
            var files = sp.GetRequiredService<IChannelOutboundFileStore>();
            return new ChannelOutboundDeliveryPump(new ChannelOutboundDeliveryStore(db), work,
                new OutboundConversionTaskRunner(new OutboundConversionTaskStore(db), work, tasks),
                files, sp.GetRequiredService<IAntiphonMessagingProducer>(),
                sp.GetRequiredService<IOptions<AntiphonMessagingOptions>>(), clock,
                NullLogger<ChannelOutboundDeliveryPump>.Instance,
                new ChannelOutboundFailureRecorder(new ChannelOutboundFailureStore(db), work, clock),
                new ChannelOutboundMetadataRepair(new ChannelOutboundMetadataStore(db), work,
                    new EfRowLocks(db), new EfSetBasedWriter(db), files, clock),
                sp.GetRequiredService<IOptions<ChannelOutboundSettings>>(),
                sp.GetRequiredService<ChannelReplyPreparation>(),
                cursor: sp.GetRequiredService<ChannelOutboundWorkCursor>());
        });
        services.AddScoped<Antiphon.Server.Application.Interfaces.IChatChannelStore, Antiphon.Server.Infrastructure.Data.ChatChannelStore>(); services.AddScoped<ChatChannelService>();
        // CARD-1729 Phase 9: the supervisor reads and writes through its store on the caller's context.
        services.TryAddScoped<IAgentSupervisorStore, AgentSupervisorStore>();
        services.TryAddScoped<IStandingSpecialistSeatPolicyStore, StandingSpecialistSeatPolicyStore>();
        services.TryAddScoped<IStandingContinuityStore, StandingContinuityStore>();
        services.TryAddScoped<ICapacityRecoveryStore, CapacityRecoveryStore>();
        services.TryAddScoped<IStandingBootAttentionStore, StandingBootAttentionStore>();
        services.TryAddScoped<IBootReplyStore, BootReplyStore>();
        services.TryAddScoped<IHerdrLaneStore, HerdrLaneStore>();
        services.TryAddScoped<IHerdrSupervisionStateStore, HerdrSupervisionStateStore>();
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        services.TryAddScoped<IRowLocks, EfRowLocks>();
        services.AddScoped<AgentSupervisorService>();
        services.TryAddScoped<IAgentIncidentRecorder>(sp => sp.GetRequiredService<AgentSupervisorService>());
        services.TryAddScoped<ITranscriptBindingIncidentStore, TranscriptBindingIncidentStore>();
        services.AddScoped<IAlertStore, AlertStore>();
        services.AddScoped<IUnitOfWork, EfUnitOfWork>();
        // CARD-1729 Phase 9: the spill courier resolves its store from the scope it was given.
        services.TryAddScoped<IRemoteSpillCourierStore, RemoteSpillCourierStore>();
        services.AddScoped<IGrokRulesStore, GrokRulesStore>();
        services.AddScoped<IRowLocks, EfRowLocks>();
        services.AddScoped<ISetBasedWriter, EfSetBasedWriter>();
        services.AddScoped<ICompactionRecoveryStore, CompactionRecoveryStore>();
        // CARD-1729 Phase 9: the idle auto-compact sweep resolves its store from each scope it opens.
        services.TryAddScoped<IContextCompactionStore, ContextCompactionStore>();
        // CARD-1729 Phase 9: the runtime's compaction note reads the instructions population through this store.
        services.TryAddScoped<IOrchestratorInstructionsStore, OrchestratorInstructionsStore>();
        services.AddScoped<ICompactionRecoveryRuntime, CompactionRecoveryRuntime>();
        services.AddScoped<IAlertService, AlertService>();
        services.AddScoped<IAlertRouter, NullAlertRouter>();
        // CARD-1729 Phase 9: AgentControlService reads and writes through its store on the caller's context.
        services.TryAddScoped<IAgentControlStore, AgentControlStore>();
        services.TryAddScoped<IStandingSpecialistSeatPolicyStore, StandingSpecialistSeatPolicyStore>();
        services.TryAddScoped<IStandingSessionOwnershipStore, StandingSessionOwnershipStore>();
        services.TryAddScoped<IStandingContinuityStore, StandingContinuityStore>();
        services.TryAddScoped<ICapacityRecoveryStore, CapacityRecoveryStore>();
        services.TryAddScoped<IHerdrLaneStore, HerdrLaneStore>();
        services.TryAddScoped<IHerdrSupervisionStateStore, HerdrSupervisionStateStore>();
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        services.TryAddScoped<IRowLocks, EfRowLocks>();
        services.TryAddScoped<ISetBasedWriter, EfSetBasedWriter>();
        services.AddScoped<AgentControlService>();
        services.TryAddScoped<IAgentStore, AgentStore>();
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        services.TryAddScoped<IHerdrLaneStore, HerdrLaneStore>();
        services.AddScoped<AgentService>();
        services.TryAddScoped<IAgentSessionStore, AgentSessionStore>();
        services.AddScoped<AgentSessionService>();
        services.AddScoped<RetryScheduler>();
        services.AddScoped<IExternalTrackerSyncStore, ExternalTrackerSyncStore>();
        services.AddScoped<ExternalTrackerSyncService>();
        services.AddSingleton<IApiKeyProtector, FakeApiKeyProtector>();
        services.TryAddScoped<IApiKeyEnvironmentReader, ApiKeyEnvironmentReader>();
        services.AddScoped<TrackerTokenResolver>();
        services.AddSingleton(Options.Create(new TrackerSettings()));
        services.AddScoped<ITrackerCardStatePushStore, TrackerCardStatePushStore>();
        services.AddScoped<TrackerCardStatePushService>();
        services.AddScoped<ICardStatePush>(sp => sp.GetRequiredService<TrackerCardStatePushService>());
        services.AddScoped<CardWorkflowRunFactory>();
        services.AddScoped<IBoardStore, BoardStore>();
        services.AddScoped<IBoardRuntimeStore, BoardRuntimeStore>();
        services.AddScoped<BoardService>();
        // CardService now depends on AgentReviewCheckpointService (files-review checkpoints);
        // register it and its GitWorkspaceService dep alongside, as ReviewLoopTests does.
        services.AddGitWorkspaceService();
        services.AddScoped<AgentReviewCheckpointService>();
        services.TryAddScoped<IAgentReviewCheckpointStore, AgentReviewCheckpointStore>();
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        services.AddScoped<CardService>();
        services.TryAddScoped<ICardStore, CardStore>();
        services.TryAddScoped<ICardContextUsageReader, CardContextUsageReader>();
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        services.TryAddScoped<IRowLocks, EfRowLocks>();
        services.TryAddScoped<IAdvisoryLocks, EfAdvisoryLocks>();
        // OrchestratorService depends on AgentSessionLaunchComposer since 1b1b667 (2026-08-26);
        // this harness's copy of that registration was missed at the time.
        services.AddScoped<AgentSessionLaunchComposer>();
        services.TryAddScoped<IAgentSessionLaunchComposerStore, AgentSessionLaunchComposerStore>();
        services.TryAddScoped<IOrchestratorStore, OrchestratorStore>();
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        services.AddScoped<OrchestratorService>();
        services.AddSingleton<OrchestratorControlState>();
        services.AddSingleton<AgentSessionLaunchQueue>();
        services.TryAddScoped<IAgentSessionLaunchQueueStore, AgentSessionLaunchQueueStore>();
        services.AddSingleton<ILaunchOwnership>(sp => sp.GetRequiredService<AgentSessionLaunchQueue>());
        services.AddSingleton<IOptionsMonitor<AgentRegistrySettings>>(
            new OptionsMonitorStub<AgentRegistrySettings>(new AgentRegistrySettings
            {
                DefaultDefinition = "fake",
                Definitions =
                {
                    ["fake"] = new AgentDefinition
                    {
                        Kind = "Raw",
                        Exe = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                    },
                },
            }));
        services.AddSingleton<AgentRegistry>();
        services.AddSingleton<IAgentProtocolAdapterFactory>(new ThrowingAdapterFactory());
        services.AddSingleton<IWorktreeManager>(new NoWorktreeManager());
        services.AddSingleton<IWorkspaceHookRunner>(
            new Antiphon.Server.Infrastructure.WorkspaceHooks.WorkspaceHookRunner(
                NullLogger<Antiphon.Server.Infrastructure.WorkspaceHooks.WorkspaceHookRunner>.Instance));
        services.AddScoped<WorkspaceHookService>();
        services.AddSingleton<IDirectoryWriter>(
            new Antiphon.Server.Infrastructure.FileSystem.FileSystemDirectoryWriter(
                new System.IO.Abstractions.FileSystem()));
        services.AddLogging();
        options.ConfigureServices?.Invoke(services);
        if (services.LastOrDefault(d => d.ServiceType == typeof(TimeProvider) && !d.IsKeyedService) != clockRegistration)
            throw new InvalidOperationException(
                "BridgeQueueHarness.ConfigureServices cannot replace the unkeyed TimeProvider. Use HarnessOptions.TimeProvider.");
        if (services.LastOrDefault(d => d.ServiceType == typeof(SessionMessageQueueService) && !d.IsKeyedService) != queueRegistration)
            throw new InvalidOperationException(
                "BridgeQueueHarness.ConfigureServices cannot replace the guarded SessionMessageQueueService.");

        Directory.CreateDirectory(tempRoot);
        ServiceProvider provider;
        using (TestTrace.Span("harness di-build"))
            provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = options.ValidateScopes });
        var scope = provider.CreateScope();
        var actionWorker = options.StartRuntimeActions
            ? new SessionRuntimeActionHostedService(provider.GetRequiredService<SessionRuntimeActionCoordinator>()) : null;
        if (actionWorker is not null) await actionWorker.StartAsync(CancellationToken.None);

        if (options.AttachSessionId is Guid attachedSession && options.AttachAgentId is Guid attachedAgent)
        {
            var attachedRuntime = provider.GetRequiredService<AgentSessionRuntime>();
            var attachedAdapter = new FakeAgentProtocolAdapter();
            var attachedStore = options.ConnectionString;
            if (options.ClaudeDialogObservation)
                await attachedAdapter.EnableClaudeDialogObservationAsync(
                    attachedStore ?? TestDbFixture.ConnectionString, attachedSession);
            attachedAdapter.OnSubmitted = async submitted =>
            {
                await InsertEntryAsync(attachedSession, TranscriptKinds.UserPrompt, submitted,
                    timestamp: clock.GetUtcNow().UtcDateTime, connectionString: attachedStore,
                    createdAtUtc: clock.GetUtcNow().UtcDateTime);
                await InsertEntryAsync(attachedSession, TranscriptKinds.TurnEnd, stopReason: "end_turn",
                    connectionString: attachedStore, createdAtUtc: clock.GetUtcNow().UtcDateTime);
            };
            attachedRuntime.Register(attachedSession, attachedAdapter);
            return new BridgeQueueHarness
            {
                ActionWorker = actionWorker,
                PreserveDatabaseOnDispose = options.PreserveDatabaseOnDispose,
                Provider = provider,
                Scope = scope,
                TempRoot = tempRoot,
                SessionId = attachedSession,
                AgentId = attachedAgent,
                Adapter = attachedAdapter,
                EventBus = eventBus,
                Messaging = messaging,
                Runtime = attachedRuntime,
                Queue = provider.GetRequiredService<SessionMessageQueueService>(),
                Runner = runner,
                ConnectionString = attachedStore ?? TestDbFixture.ConnectionString,
                Clock = clock,
                Delegation = options.Delegation ?? new DelegationSettings(),
            };
        }

        // A running ClaudeCode session owned by an agent (PersistentSessionId links them).
        var sessionId = Guid.NewGuid();
        var workspace = Path.Combine(tempRoot, "workspace");
        Directory.CreateDirectory(workspace);

        AgentDetailDto agentDto;
        var seedDatabase = options.ConnectionString ?? TestDbFixture.ConnectionString;
        var seedGate = SeedGateFor(seedDatabase);
        await seedGate.WaitAsync();
        try
        {
            agentDto = await scope.ServiceProvider.GetRequiredService<AgentService>()
                .CreateAsync(new CreateAgentRequest("BridgeQueue", workspace), CancellationToken.None);
        }
        finally { seedGate.Release(); }

        {
            // The retained scope owns this context; CardService uses it after seeding.
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = clock.GetUtcNow().UtcDateTime;
            db.AgentSessions.Add(new AgentSession
            {
                Id = sessionId,
                CardId = null,
                DefinitionName = "fake",
                AgentKind = AgentKind.ClaudeCode,
                Status = SessionStatus.Running,
                Cwd = workspace,
                Cols = 120,
                Rows = 30,
                CreatedAt = now,
                StartedAt = now,
                LastSeenAt = now,
            });
            await db.SaveChangesAsync();
            // The project stays in the database. Under its first name each later harness would ask for "workspace",
            // "workspace (2)" and so on until a name is free, one query each.
            await db.Projects.Where(p => p.LocalRepositoryPath == workspace)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.Name, Path.GetFileName(tempRoot)));
            await db.Agents.Where(a => a.Id == agentDto.Id).ExecuteUpdateAsync(u => u
                .SetProperty(a => a.AlwaysOn, options.AlwaysOn)
                .SetProperty(a => a.PersistentSessionId, sessionId.ToString("D")));
        }

        var runtime = provider.GetRequiredService<AgentSessionRuntime>();
        var adapter = new FakeAgentProtocolAdapter();
        var store = options.ConnectionString;
        if (options.ClaudeDialogObservation)
            await adapter.EnableClaudeDialogObservationAsync(store ?? TestDbFixture.ConnectionString, sessionId);
        // CARD-0055: a delivery is Delivered only once its prompt exists as a UserPrompt transcript
        // row, so the fake has to model the whole round trip, not just the composer. A real Claude
        // that takes a prompt records it and then WORKS; the trailing TurnEnd keeps the fake's
        // post-delivery state where it has always been (idle), so the working-rule suites keep
        // measuring the working rule rather than this addition.
        adapter.OnSubmitted = async submitted =>
        {
            // The UserPrompt row is STAMPED, the way a real row carries its JSONL timestamp. This
            // decides which confirm path a fresh harness takes: every harness session starts with
            // zero transcript rows, so its first delivery is CARD-0164's "unobservable baseline",
            // and that loop treats a null timestamp as no evidence at all. Null here (the CARD-0164
            // default, kept then to leave older tests byte-identical) sent every pre-first-turn
            // delivery to the 3s deadline and the screen-only fallback — harmless until CARD-0180
            // S3 made that fallback record a DeliveryUnverified incident, at which point two
            // "leaves no incident" tests failed deterministically (CARD-0201). A test that is ABOUT
            // the fallback asks for it outright: `OnSubmitted = _ => Task.CompletedTask` (no row)
            // or `SwallowSubmits` (no submit) — never by leaving the timestamp off.
            //
            // The TurnEnd stays unstamped on purpose: the working rule's timestamp override needs
            // BOTH sides stamped to fire, and the other insert helpers here stamp nothing, so a
            // stamped end could outrank a later unstamped MarkWorkingAsync and read a busy session
            // idle. Sequence alone already puts this end above its prompt.
            await InsertEntryAsync(sessionId, TranscriptKinds.UserPrompt, submitted,
                timestamp: clock.GetUtcNow().UtcDateTime, connectionString: store,
                createdAtUtc: clock.GetUtcNow().UtcDateTime);
            await InsertEntryAsync(sessionId, TranscriptKinds.TurnEnd, stopReason: "end_turn",
                connectionString: store, createdAtUtc: clock.GetUtcNow().UtcDateTime);
        };
        runtime.Register(sessionId, adapter);

        return new BridgeQueueHarness
        {
            ActionWorker = actionWorker,
            PreserveDatabaseOnDispose = options.PreserveDatabaseOnDispose,
            Provider = provider,
            Scope = scope,
            TempRoot = tempRoot,
            SessionId = sessionId,
            AgentId = agentDto.Id,
            Adapter = adapter,
            EventBus = eventBus,
            Messaging = messaging,
            Runtime = runtime,
            Queue = provider.GetRequiredService<SessionMessageQueueService>(),
            Runner = runner,
            ConnectionString = store ?? TestDbFixture.ConnectionString,
            Clock = clock,
            Delegation = options.Delegation ?? new DelegationSettings(),
        };
    }

    /// <summary>
    /// Inserts one transcript entry with the next sequence for the harness session. <paramref
    /// name="timestamp"/> is the RECORD's own timestamp (the one the working rule's backfill
    /// override reads) — leave it null unless the test is about ordering; real transcripts are
    /// non-monotonic against sequence, so a test that must not be rescued by the override sets it.
    /// </summary>
    public Task<long> InsertTranscriptEntryAsync(
        string kind,
        string? text = null,
        string? stopReason = null,
        Guid? sessionId = null,
        DateTime? timestamp = null,
        bool? isApiError = null,
        string? apiErrorClass = null,
        int? apiErrorStatus = null,
        string? toolName = null,
        string? toolUseId = null) =>
        InsertEntryAsync(sessionId ?? SessionId, kind, text, stopReason, timestamp,
            isApiError, apiErrorClass, apiErrorStatus, toolName, toolUseId,
            connectionString: ConnectionString, createdAtUtc: Now);

    internal static async Task<long> InsertEntryAsync(
        Guid sessionId, string kind, string? text = null, string? stopReason = null,
        DateTime? timestamp = null, bool? isApiError = null, string? apiErrorClass = null,
        int? apiErrorStatus = null, string? toolName = null, string? toolUseId = null,
        string? connectionString = null, DateTime? createdAtUtc = null)
    {
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(connectionString));
        var seq = ((await db.TranscriptEntries
            .Where(t => t.AgentSessionId == sessionId)
            .MaxAsync(t => (long?)t.Sequence)) ?? 0) + 1;
        db.TranscriptEntries.Add(new TranscriptEntry
        {
            Id = Guid.NewGuid(),
            AgentSessionId = sessionId,
            Sequence = seq,
            Kind = kind,
            Text = text,
            StopReason = stopReason,
            Timestamp = timestamp,
            IsApiError = isApiError,
            ApiErrorClass = apiErrorClass,
            ApiErrorStatus = apiErrorStatus,
            ToolName = toolName,
            ToolUseId = toolUseId,
            CreatedAt = createdAtUtc ?? TimeProvider.System.GetUtcNow().UtcDateTime,
        });
        await db.SaveChangesAsync();
        return seq;
    }

    /// <summary>
    /// PersistTranscriptAsync's batch: consecutive sequences, one CreatedAt, one SaveChanges.
    /// Do not use <see cref="InsertTranscriptEntryAsync"/> here — that saves per row and would
    /// invent a gap the production catch-up path does not have.
    /// </summary>
    public async Task InsertTranscriptEntriesInOneBatchAsync(
        params (string Kind, string? Text, string? StopReason)[] entries)
    {
        if (entries.Length == 0)
            return;

        var sessionId = SessionId;
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(ConnectionString));
        var baseSeq = ((await db.TranscriptEntries
            .Where(t => t.AgentSessionId == sessionId)
            .MaxAsync(t => (long?)t.Sequence)) ?? 0);
        var now = Now;
        for (var i = 0; i < entries.Length; i++)
        {
            var (kind, text, stopReason) = entries[i];
            db.TranscriptEntries.Add(new TranscriptEntry
            {
                Id = Guid.NewGuid(),
                AgentSessionId = sessionId,
                Sequence = baseSeq + i + 1,
                Kind = kind,
                Text = text,
                StopReason = stopReason,
                CreatedAt = now,
            });
        }
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// The measured API-error stub shape (CARD-0072 S1): the error string as ordinary AssistantText
    /// plus a stop_sequence TurnEnd, both stamped IsApiError. Inserted after a UserPrompt this makes
    /// a turn that was killed by the API rather than answered.
    /// </summary>
    public async Task InsertApiErrorStubAsync(
        string errorText = "API Error: 429 You've hit your usage limit. Your limit will reset at 6:10pm (Europe/London).",
        string apiErrorClass = "rate_limit",
        int? apiErrorStatus = 429,
        Guid? sessionId = null)
    {
        await InsertTranscriptEntryAsync(TranscriptKinds.AssistantText, errorText, sessionId: sessionId,
            isApiError: true, apiErrorClass: apiErrorClass, apiErrorStatus: apiErrorStatus);
        await InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, errorText, stopReason: "stop_sequence", sessionId: sessionId,
            isApiError: true, apiErrorClass: apiErrorClass, apiErrorStatus: apiErrorStatus);
    }

    /// <summary>A full turn (UserPrompt, AssistantText, TurnEnd/end_turn), transcript-driven like prod.</summary>
    public async Task InsertTurnAsync(string prompt, string response, Guid? sessionId = null)
    {
        await InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, prompt, sessionId: sessionId);
        await InsertTranscriptEntryAsync(TranscriptKinds.AssistantText, response, sessionId: sessionId);
        await InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn", sessionId: sessionId);
    }

    /// <summary>Awaits activity after the last TurnEnd and makes it visible to the loaded working-state store.</summary>
    public Task MarkWorkingAsync(Guid? sessionId = null)
    {
        var id = sessionId ?? SessionId;
        return StoreAwareTranscript.WriteAsync(Provider, id,
            () => InsertTranscriptEntryAsync(TranscriptKinds.AssistantText, "working on it", sessionId: id));
    }

    /// <summary>Ends the current turn and makes it visible to the loaded working-state store, the twin of <see cref="MarkWorkingAsync"/>.</summary>
    public Task MarkIdleAsync(Guid? sessionId = null, string? stopReason = null)
    {
        var id = sessionId ?? SessionId;
        return StoreAwareTranscript.WriteAsync(Provider, id,
            () => InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: stopReason, sessionId: id));
    }

    /// <summary><see cref="InsertTurnAsync"/> made visible to the loaded working-state store (CARD-1464).</summary>
    public Task InsertStoreVisibleTurnAsync(string prompt, string response) =>
        StoreAwareTranscript.WriteAsync(Provider, SessionId, () => InsertTurnAsync(prompt, response));

    /// <summary>
    /// A Pending message already in the queue. <paramref name="deliveryAttempts"/> and
    /// <paramref name="baselineSequence"/> reproduce a message that has ALREADY been typed once
    /// (CARD-0055): attempts is the retry brake, and the baseline is the transcript floor the
    /// late-confirm re-runs the matcher over before anything re-types it.
    /// </summary>
    /// <param name="createdAtUtc">
    /// When the message was ENQUEUED. Default is five minutes ago; pass it when the test is about a
    /// wall-clock grace measured from enqueue (CARD-0103's pre-first-turn refund window).
    /// </param>
    public async Task<Guid> SeedPendingMessageAsync(
        string body,
        Guid? sessionId = null,
        int deliveryAttempts = 0,
        long? baselineSequence = null,
        DateTime? createdAtUtc = null,
        QueuedMessageOrigin origin = QueuedMessageOrigin.Ui,
        QueuedMessageStatus status = QueuedMessageStatus.Pending,
        DeliveryVerdict? deliveryVerdict = null,
        DateTime? lastDeliveryStartedAt = null,
        string? conversationKey = null,
        DateTime? lastDeliveryGeneration = null,
        bool legacyNullGeneration = false)
    {
        var sid = sessionId ?? SessionId;
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(ConnectionString));
        // FIFO sequence continues from whatever is already queued, so a test can seed several.
        var seq = ((await db.SessionQueuedMessages
            .Where(m => m.AgentSessionId == sid)
            .MaxAsync(m => (long?)m.Sequence)) ?? 0) + 1;
        var id = Guid.NewGuid();
        var created = createdAtUtc ?? Now - TimeSpan.FromMinutes(5);
        var started = lastDeliveryStartedAt
            ?? (deliveryAttempts > 0 ? Now - TimeSpan.FromMinutes(4) : null);
        var generation = legacyNullGeneration ? null : lastDeliveryGeneration
            ?? (deliveryAttempts > 0
                ? SessionGeneration.Normalize(await db.AgentSessions.Where(s => s.Id == sid)
                    .Select(s => s.StartedAt).SingleAsync())
                : (DateTime?)null);
        db.SessionQueuedMessages.Add(new SessionQueuedMessage
        {
            Id = id,
            AgentSessionId = sid,
            Body = body,
            Status = status,
            Sequence = seq,
            CreatedAt = created,
            SentAt = status == QueuedMessageStatus.Sent ? started ?? created : null,
            Origin = origin,
            ConversationKey = conversationKey,
            DeliveryAttempts = deliveryAttempts,
            LastDeliveryStartedAt = started,
            LastDeliveryGeneration = generation,
            LastDeliveryBaselineSequence = baselineSequence,
            DeliveryVerdict = deliveryVerdict,
            DeliveryVerdictAt = deliveryVerdict is null ? null : started ?? created,
        });
        await db.SaveChangesAsync();
        return id;
    }

    /// <summary>
    /// A channel-origin message already DELIVERED to the agent and still owed a reply — the durable
    /// correlation that replaced <c>ChannelReplyDispatcher.Track()</c> (CARD-0067). Use this when the
    /// test is about the reply half and should not also exercise the typing half.
    /// <paramref name="sentAtUtc"/> backdates the correlation so the TTL sweep can be tested on a
    /// real clock (the harness's TimeProvider also drives the queue's delivery delays, so a fake one
    /// would hang them).
    /// </summary>
    public async Task<Guid> SeedChannelCorrelationAsync(
        string body, string conversationKey, DateTime? sentAtUtc = null, Guid? sessionId = null)
    {
        var sid = sessionId ?? SessionId;
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(ConnectionString));
        var seq = ((await db.SessionQueuedMessages
            .Where(m => m.AgentSessionId == sid)
            .MaxAsync(m => (long?)m.Sequence)) ?? 0) + 1;
        var sent = sentAtUtc ?? Now;
        var id = Guid.NewGuid();
        db.SessionQueuedMessages.Add(new SessionQueuedMessage
        {
            Id = id,
            AgentSessionId = sid,
            Body = body,
            Status = QueuedMessageStatus.Sent,
            Sequence = seq,
            Origin = QueuedMessageOrigin.Channel,
            ConversationKey = conversationKey,
            CreatedAt = sent,
            SentAt = sent,
            DeliveryVerdict = DeliveryVerdict.Delivered,
            DeliveryVerdictAt = sent,
            DeliveryAttempts = 1,
            LastDeliveryStartedAt = sent,
            LastDeliveryBaselineSequence = await CurrentTranscriptMaxSequenceAsync(sid),
        });
        await db.SaveChangesAsync();
        return id;
    }

    /// <summary>The transcript sequence a delivery starting now would use as its confirmation floor.</summary>
    public async Task<long> CurrentTranscriptMaxSequenceAsync(Guid? sessionId = null)
    {
        var sid = sessionId ?? SessionId;
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(ConnectionString));
        return (await db.TranscriptEntries
            .Where(t => t.AgentSessionId == sid)
            .MaxAsync(t => (long?)t.Sequence)) ?? 0;
    }

    /// <summary>
    /// Binds a chat channel to the harness agent — the Critical-escalation condition. Returns the
    /// channel's external id, which is the conversation id a <c>ConversationKey</c> must carry for a
    /// reply to resolve its addressing handle from the catalog.
    /// </summary>
    public async Task<string> BindChannelAsync(string? externalId = null)
    {
        externalId ??= $"bridge-queue-{Guid.NewGuid():N}";
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(ConnectionString));
        db.ChatChannels.Add(new ChatChannel
        {
            Id = Guid.NewGuid(),
            Provider = "telegram",
            ExternalId = externalId,
            ReplyHandle = externalId,
            Kind = ChatChannelKind.Direct,
            Title = "Bound channel (test)",
            AgentId = AgentId,
            Enabled = true,
            CreatedAt = Now,
            UpdatedAt = Now,
        });
        await db.SaveChangesAsync();
        return externalId;
    }

    /// <summary>Explicit pump step; fixtures keep capture and publication assertions separate.</summary>
    public async Task<int> TickOutboundAsync()
    {
        await using var scope = Provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ChannelOutboundDeliveryPump>()
            .TickAsync(CancellationToken.None);
    }

    public Task DrainOutboundAsync() => ChannelOutboundTestDriver.DrainAsync(Provider, SessionId);

    public async ValueTask DisposeAsync()
    {
        using var span = TestTrace.Span("harness dispose");
        if (ActionWorker is not null)
        {
            await ActionWorker.StopAsync(CancellationToken.None);
            ActionWorker.Dispose();
        }
        await TempRootCleanup.FinishAsync(TempRoot, PreserveDatabaseOnDispose, async () =>
        {
        if (!PreserveDatabaseOnDispose)
        await using (var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(ConnectionString)))
        {
            var sessionIds = await db.AgentSessions
                .Where(s => s.CardId == null && (s.Cwd.StartsWith(TempRoot) || s.Id == SessionId))
                .Select(s => s.Id)
                .ToListAsync();
            await db.SessionRuntimeActions.Where(a => sessionIds.Contains(a.AgentSessionId)).ExecuteDeleteAsync();
            await db.ModelAvailabilityHolds
                .Where(h => h.SourceSessionId != null
                    && (sessionIds.Contains(h.SourceSessionId.Value) || h.SourceSessionId == SessionId))
                .ExecuteDeleteAsync();
            await db.SubscriptionUsageSamples
                .Where(s => sessionIds.Contains(s.AgentSessionId) || s.AgentSessionId == SessionId)
                .ExecuteDeleteAsync();
            await db.SessionQueuedMessages
                .Where(m => sessionIds.Contains(m.AgentSessionId) || m.AgentSessionId == SessionId)
                .ExecuteDeleteAsync();
            await db.TranscriptEntries
                .Where(t => sessionIds.Contains(t.AgentSessionId) || t.AgentSessionId == SessionId)
                .ExecuteDeleteAsync();
            await db.ChannelInbounds.Where(i => i.AgentId == AgentId).ExecuteDeleteAsync();
            var deliveries = db.ChannelOutboundDeliveries.Where(d => d.InboundAgentId == AgentId);
            await db.AgentTasks.Where(t => t.OutboundDeliveryId != null
                && deliveries.Any(d => d.Id == t.OutboundDeliveryId)).ExecuteDeleteAsync();
            await deliveries.Where(d => d.RootDeliveryId != null).ExecuteDeleteAsync();
            await deliveries.ExecuteDeleteAsync();
            await db.ChatChannels.Where(c => c.AgentId == AgentId).ExecuteDeleteAsync();
            await db.AgentIncidents.Where(i => i.AgentId == AgentId).ExecuteDeleteAsync();
            await db.Alerts.Where(a => a.AgentId == AgentId).ExecuteDeleteAsync();
            await db.AgentSupervisionStates.Where(s => s.AgentId == AgentId).ExecuteDeleteAsync();
            await db.LegacyCheckNotePublications
                .Where(p => db.CheckCompactionRecoveries.Any(r => r.Id == p.RecoveryId && r.PhysicalAgentId == AgentId))
                .ExecuteDeleteAsync();
            await db.CheckCompactionRecoveries.Where(r => r.PhysicalAgentId == AgentId).ExecuteDeleteAsync();
            await db.Agents.Where(a => a.Id == AgentId)
                .ExecuteUpdateAsync(u => u.SetProperty(a => a.PersistentSessionId, (string?)null));
            await db.AgentSessions.Where(s => sessionIds.Contains(s.Id)).ExecuteDeleteAsync();
            await db.Agents.Where(a => a.Id == AgentId).ExecuteDeleteAsync();
        }

        if (Scope is IAsyncDisposable asyncScope)
            await asyncScope.DisposeAsync();
        else
            Scope.Dispose();
        await Provider.DisposeAsync();
        });

        if (AfterDispose is not null)
            await AfterDispose.DisposeAsync();
        (Clock as SkippingTimeProvider)?.ThrowIfMisused();
    }

    /// <summary>CARD-1981. Deletes the harness temp root after cleanup, including when cleanup throws.</summary>
    internal static class TempRootCleanup
    {
        // A harness on a preserved database can have a successor that still uses the folder, so it stays until the
        // test process ends.
        private static readonly ConcurrentDictionary<string, byte> AtExit = new();

        static TempRootCleanup() => AppDomain.CurrentDomain.ProcessExit += static (_, _) =>
        {
            foreach (var root in AtExit.Keys)
                TryDelete(root);
        };

        internal static string NewRoot()
        {
            var root = Path.Combine(Path.GetTempPath(), $"antiphon-bridge-queue-{Guid.NewGuid():N}");
            AtExit[root] = 1;
            return root;
        }

        internal static bool IsRemovedAtExit(string root) => AtExit.ContainsKey(root);

        internal static async Task FinishAsync(string root, bool preserveDatabase, Func<Task> cleanup)
        {
            try
            {
                await cleanup();
            }
            finally
            {
                if (!preserveDatabase)
                    TryDelete(root);
            }
        }

        private static void TryDelete(string root)
        {
            try
            {
                if (!string.IsNullOrEmpty(root) && Directory.Exists(root))
                    Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort. A cleanup exception must still propagate.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    // All sessions in these tests are runtime-registered fakes. Most only need the empty ListAsync
    // answer; SyncTranscriptAsync regressions can seed one runner snapshot without adding a second
    // fake client or bypassing the runtime's production batch path.
    internal sealed class EmptyRunnerClient : ISessionRunnerClient
    {
        private readonly ConcurrentDictionary<Guid, SessionRunnerTranscriptDto> _transcripts = new();

        public void SetTranscript(SessionRunnerTranscriptDto transcript) =>
            _transcripts[transcript.SessionId] = transcript;

        public Exception? ListError { get; set; }
        public int ListCalls { get; private set; }

        public Task<IReadOnlyList<SessionRunnerSessionDto>> ListAsync(CancellationToken ct)
        {
            ListCalls++;
            if (ListError is not null) throw ListError;
            return Task.FromResult<IReadOnlyList<SessionRunnerSessionDto>>([]);
        }

        public Task<SessionRunnerSessionDto> StartAsync(Guid sessionId, AgentLaunchSpec spec, CancellationToken ct)
            => throw new NotSupportedException();

        public SessionRunnerSessionDto? SessionResponse { get; set; }
        public RunnerCapabilitiesDto? Capabilities { get; set; }
        public Task<RunnerCapabilitiesDto?> GetCapabilitiesAsync(CancellationToken ct) => Task.FromResult(Capabilities);
        public Task<SessionRunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct)
            => Task.FromResult(SessionResponse ?? throw new KeyNotFoundException($"Unknown session {sessionId}"));

        public Task<SessionRunnerBufferDto> GetBufferAsync(Guid sessionId, CancellationToken ct)
            => throw new NotSupportedException();

        /// <summary>Set it for a session that has no fake terminal, to answer like a runner that is slow or away.</summary>
        public Func<Guid, CancellationToken, Task<SessionRunnerSnapshotDto>>? SnapshotPull { get; set; }
        public Task<SessionRunnerSnapshotDto> GetSnapshotAsync(Guid sessionId, CancellationToken ct)
            => SnapshotPull is { } pull ? pull(sessionId, ct) : throw new NotSupportedException();

        /// <summary>
        /// Catch-up pulls. A grace or unobservable-deadline loop calls this; a transcript
        /// confirm that returns on the stored row does not. Scaled elapsed time cannot tell
        /// those apart from cold JIT and database work.
        /// </summary>
        public int TranscriptGets { get; private set; }

        // Opt-in scheduling/fault seam. Legacy fake runners retain their unknown snapshots.
        public Func<Guid, CancellationToken, Task<SessionRunnerTranscriptDto>>? TranscriptPull { get; set; }
        public Func<Guid, long, string?, CancellationToken, Task<SessionRunnerTranscriptDto>>? ReceiptTranscriptPull { get; set; }

        public Task<SessionRunnerTranscriptDto> GetReceiptTranscriptAsync(
            Guid sessionId, long since, string? stream, CancellationToken ct) =>
            ReceiptTranscriptPull is { } pull ? pull(sessionId, since, stream, ct) : GetTranscriptAsync(sessionId, ct);

        public Task<SessionRunnerTranscriptDto> GetTranscriptAsync(Guid sessionId, CancellationToken ct)
        {
            TranscriptGets++;
            if (TranscriptPull is { } pull) return pull(sessionId, ct);
            return Task.FromResult(_transcripts.TryGetValue(sessionId, out var transcript)
                ? transcript
                : new SessionRunnerTranscriptDto(sessionId, [], 0));
        }

        public Task SendInputAsync(Guid sessionId, string input, CancellationToken ct)
            => throw new NotSupportedException();

        public Task ClearLiveBufferAsync(Guid sessionId, CancellationToken ct)
            => throw new NotSupportedException();

        public Task ResizeAsync(Guid sessionId, int cols, int rows, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<SessionRunnerSessionDto> KillAsync(Guid sessionId, CancellationToken ct)
            => throw new NotSupportedException();

        public IAsyncEnumerable<SessionRunnerEvent> StreamEventsAsync(CancellationToken ct)
            => throw new NotSupportedException();

        public Task<RunnerKillGenerationResult> KillGenerationAsync(Guid sessionId, DateTime expectedAcceptedStartedAt, CancellationToken ct) =>
            Task.FromResult(new RunnerKillGenerationResult(sessionId, false, KillGenerationOutcomes.Missing, null));

        public Task<IReadOnlyList<RunnerTaskConversation>> GetTaskTranscriptRangesAsync(Guid sessionId, Guid taskId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RunnerTaskConversation>>([]);

        public Task<RunnerTranscriptRangePage?> ReadTaskTranscriptRangeAsync(Guid sessionId, RunnerTranscriptRangeRequest request, CancellationToken ct) =>
            Task.FromResult<RunnerTranscriptRangePage?>(null);

        public Task<HerdrPlacementCheckResult> CheckHerdrPlacementAsync(HerdrPlacementCheckRequest request, CancellationToken ct) =>
            Task.FromResult(new HerdrPlacementCheckResult("create"));
    }

    internal sealed class ThrowingAdapterFactory : IAgentProtocolAdapterFactory
    {
        public IAgentProtocolAdapter Create(AgentKind kind) =>
            throw new NotSupportedException("Bridge/queue harness tests never launch real processes.");
    }

    internal sealed class NoWorktreeManager : IWorktreeManager
    {
        public Task<WorktreeInfo> CreateAsync(string repoPath, string cardId, string baseRef, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<WorktreeInfo>> ListAsync(string repoPath, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<WorktreeInfo>>([]);

        public Task RemoveAsync(string repoPath, string worktreePath, CancellationToken ct) => Task.CompletedTask;

        public Task TouchAsync(string worktreePath, CancellationToken ct) => Task.CompletedTask;

        public Task<int> PruneStaleAsync(CancellationToken ct) => Task.FromResult(0);
    }

    internal sealed class OptionsMonitorStub<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;

        public T Get(string? name) => value;

        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}