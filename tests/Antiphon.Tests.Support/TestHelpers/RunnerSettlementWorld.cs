using Antiphon.Server.Composition;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Microsoft.Extensions.DependencyInjection.Extensions;
using LeaseBusySignal = Antiphon.Tests.Application.RunnerSyncKit.LeaseBusySignal;
using SyncWorld = Antiphon.Tests.Application.RunnerSyncKit.SyncWorld;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// CARD-0657 S2. A runner-bound Worktree task settled through the REAL reply service. The Git
/// topology is <see cref="SyncWorld"/>'s (bare origin, desktop worktree at B, a separate runner
/// clone that alone commits and pushes); the task row, the delegate session and the caller live
/// in an isolated schema, and the turn is the owning prompt, the assistant report and a TurnEnd.
/// </summary>
internal sealed class RunnerSettlementWorld : IAsyncDisposable
{
    public SyncWorld Git { get; }
    public IsolatedTestSchema Schema { get; private set; } = null!;
    public ServiceProvider Services { get; private set; } = null!;
    public Guid SessionId { get; private init; } = Guid.NewGuid();
    public Guid CallerSessionId { get; private init; } = Guid.NewGuid();
    public AgentTask Task { get; private set; } = null!;
    private Guid? _attachedTaskId;
    private bool _borrowed;
    public Guid TaskId => _attachedTaskId ?? Git.TaskId;

    /// <summary>The settlement sync's budget clock when created with a controlled clock; else null.</summary>
    public FakeTimeProvider? SyncClock { get; }

    /// <summary>CARD-1082 D-5. Clock for the settlement sync-debt sweep, independent of the lease budget.</summary>
    public FakeTimeProvider DebtClock { get; } = new(new DateTimeOffset(2026, 10, 6, 12, 0, 0, TimeSpan.Zero));

    /// <summary>Every time the settlement sync finds the repository lease busy and waits for it.</summary>
    public LeaseBusySignal LeaseBusy { get; } = new();

    private readonly bool _fenced;
    private readonly bool _mirrorPublish;
    private readonly bool _syncDebt;
    public Action<IServiceCollection>? ConfigureServices { get; set; }
    public List<IInterceptor> Interceptors { get; } = [];
    public bool UseRealSyncClock { get; set; }

    private RunnerSettlementWorld(SyncWorld git, bool fenced, bool controlledSyncClock, bool mirrorPublish, bool syncDebt)
    {
        Git = git;
        _fenced = fenced;
        _mirrorPublish = mirrorPublish;
        _syncDebt = syncDebt;
        SyncClock = controlledSyncClock ? new FakeTimeProvider() : null;
    }

    /// <param name="fenced">Give settlement sync the real workspace reservation journal (the
    /// production fence), so a competing retirement claim can be raced against it.</param>
    /// <param name="profiled">Commission the task under verification profile v1 (Final), so its
    /// settlement owes the caller the CARD-0544 D-9 durable completion obligation.</param>
    /// <param name="controlledSyncClock">Measure the settlement sync's budget on <see cref="SyncClock"/>,
    /// so a lease-busy wait ends only when the test advances it.</param>
    /// <param name="syncDebt">CARD-1082 D-1. Production default is on. A caller passes false to keep
    /// the pre-debt Blocked settlement reachable.</param>
    public static async Task<RunnerSettlementWorld> CreateAsync(
        AgentTaskRole role = AgentTaskRole.Code, bool pushBranch = true, bool fenced = false, bool profiled = false,
        bool controlledSyncClock = false, bool mirrorPublish = false, bool syncDebt = true,
        IReadOnlyDictionary<string, string>? initialFiles = null)
    {
        var world = new RunnerSettlementWorld(await SyncWorld.CreateAsync(pushBranch, initialFiles: initialFiles), fenced, controlledSyncClock,
            mirrorPublish, syncDebt);
        world.Schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        world.BuildServices();

        await using var db = world.CreateContext();
        var now = DateTime.UtcNow;
        foreach (var (id, name) in new[] { (world.CallerSessionId, "caller"), (world.SessionId, "delegate") })
        {
            db.AgentSessions.Add(new AgentSession
            {
                Id = id,
                DefinitionName = name,
                AgentKind = AgentKind.ClaudeCode,
                Status = SessionStatus.Running,
                Cwd = world.Git.Desktop,
                Cols = 120, Rows = 30,
                CreatedAt = now.AddHours(-1),
                StartedAt = now.AddHours(-1),
                LastSeenAt = now,
            });
        }

        var shape = world.Git.Task;
        db.AgentTasks.Add(new AgentTask
        {
            Id = shape.Id,
            RootTaskId = shape.Id,
            Title = "runner " + role,
            Goal = "runner work",
            Kind = AgentTaskKind.Worker,
            Role = role,
            AgentKind = AgentKind.ClaudeCode,
            ModelLevel = AgentModelLevel.Medium,
            Workspace = WorkspaceMode.Worktree,
            WorkingDirectory = shape.WorkingDirectory,
            RepoPath = shape.RepoPath,
            WorktreePath = shape.WorktreePath,
            WorktreeBranch = shape.WorktreeBranch,
            WorktreeBaseSha = shape.WorktreeBaseSha,
            RemoteWorktreePath = shape.RemoteWorktreePath,
            RunnerId = shape.RunnerId,
            ProgressBaselineJson = shape.ProgressBaselineJson,
            VerificationProfileVersion = profiled ? 1 : null,
            VerificationRound = profiled ? VerificationRound.Final : null,
            ParentSessionId = world.CallerSessionId,
            ReplyTo = AgentTaskReplyTo.Session,
            Status = AgentTaskStatus.Working,
            AgentSessionId = world.SessionId,
            CreatedAt = now.AddMinutes(-30),
            DispatchedAt = now.AddMinutes(-20),
        });
        await db.SaveChangesAsync();
        await world.ReloadAsync();
        return world;
    }

    /// <summary>Continue the actual producer row through settlement; the dispatch fixture retains ownership.</summary>
    public static async Task<RunnerSettlementWorld> AttachProducedAsync(RefOnlyDispatchFixture fixture, AgentTask produced)
    {
        var world = new RunnerSettlementWorld(fixture.Git, false, false, false, true)
        {
            Schema = fixture.Rig.Schema, SessionId = produced.AgentSessionId!.Value,
            _attachedTaskId = produced.Id, _borrowed = true,
        };
        world.BuildServices();
        await using var db = world.CreateContext();
        var now = DateTime.UtcNow;
        db.AgentSessions.Add(new AgentSession { Id = world.CallerSessionId, DefinitionName = "caller",
            AgentKind = AgentKind.ClaudeCode, Status = SessionStatus.Running, Cwd = fixture.Git.Desktop,
            Cols = 120, Rows = 30, CreatedAt = now, StartedAt = now, LastSeenAt = now });
        var task = await db.AgentTasks.SingleAsync(t => t.Id == produced.Id);
        task.Status = AgentTaskStatus.Working; task.ParentSessionId = world.CallerSessionId;
        task.ReplyTo = AgentTaskReplyTo.Session;
        var session = await db.AgentSessions.SingleAsync(t => t.Id == world.SessionId);
        session.Status = SessionStatus.Running;
        await db.SaveChangesAsync(); await world.ReloadAsync();
        return world;
    }

    internal RunnerSettlementWorld AttachPreparedCopy(SyncWorld git, IsolatedTestSchema schema)
    {
        var copy = new RunnerSettlementWorld(git, _fenced, SyncClock is not null, _mirrorPublish, _syncDebt)
        {
            Schema = schema,
            SessionId = SessionId,
            CallerSessionId = CallerSessionId,
        };
        if (SyncClock is { } clock)
            copy.SyncClock!.SetUtcNow(clock.GetUtcNow());
        copy.BuildServices();
        return copy;
    }

    private void BuildServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IEventBus, MockEventBus>();
        services.AddSingleton(Options.Create(new SupervisionSettings()));
        services.AddSingleton(Options.Create(new ChannelBridgeSettings()));
        services.AddSingleton(Options.Create(new DelegationSettings
        {
            MaxConcurrentTasks = 512,
            AllowedRoots = [Git.Desktop],
            OutputDistillerEnabled = false,
            RunnerSyncDebtOnSettlement = _syncDebt,
        }));
        services.AddSingleton(Options.Create(new RefOnlyDesktopSettings()));
        services.AddSingleton(Options.Create(new AgentSessionSettings()));
        services.AddApiErrorRecoveryPersistence();
        services.AddSingleton<ApiErrorRecoveryService>();
        services.AddOptions<AgentRegistrySettings>().Configure(s =>
        {
            s.DefaultDefinition = "claude";
            s.Definitions["claude"] = new AgentDefinition { Kind = "ClaudeCode", Exe = "claude" };
        });
        services.AddSingleton<AgentRegistry>();
        services.AddSingleton<AgentSessionLaunchQueue>();
        services.TryAddScoped<IAgentSessionLaunchQueueStore, AgentSessionLaunchQueueStore>();
        services.AddSingleton<AgentSessionRuntime>();
        services.TryAddScoped<IAgentSessionRuntimeStore, AgentSessionRuntimeStore>();
        services.TryAddScoped<ISessionMessageQueueStore, SessionMessageQueueStore>();
        services.AddSingleton<SessionMessageQueueService>();
        services.AddSingleton<CompletionNoteFlushQueue>();
        services.AddLandNotificationPorts().AddScoped<AgentTaskLandNotificationService>();
        services.AddSingleton<RecordingSessionStopper>();
        services.AddSingleton<IDelegateSessionStopper>(sp => sp.GetRequiredService<RecordingSessionStopper>());
        services.AddSingleton<DelegationWorkspaceResolver>();
        services.AddSingleton<IRepositoryMutationLease>(Git.Leases);
        services.AddSingleton<ILandingGit>(Git.Git);
        services.AddSingleton<ITaskProgressGit>(Git.Git);
        services.AddDelegationWorktreeGraph(new GitSettings
        {
            WorktreeBasePath = Git.Root,
            WorktreeAddTimeoutSeconds = 180,
        });
        services.AddDbContext<AppDbContext>(o => o.UseNpgsql(Schema.ConnectionString).AddInterceptors(Interceptors));
        services.AddScoped<Antiphon.Server.Application.Interfaces.IAgentTaskSnapshotReader, Antiphon.Server.Infrastructure.Data.AgentTaskSnapshotReader>();
        services.AddScoped<ReviewEvidenceBindingService>();
        services.TryAddScoped<IAgentTaskStore, AgentTaskStore>();
        services.AddScoped<AgentTaskService>();
        services.AddScoped<IRoutingPinStore, RoutingPinStore>();
        services.AddScoped<RoutingPinService>();
        services.AddScoped<ISettlementSyncRecoveryStore, SettlementSyncRecoveryStore>();
        services.AddScoped(sp => new SettlementSyncRecoveryService(
            sp.GetRequiredService<ISettlementSyncRecoveryStore>(), new EfUnitOfWork(sp.GetRequiredService<AppDbContext>()),
            new EfRowLocks(sp.GetRequiredService<AppDbContext>()), sp.GetRequiredService<TaskWorkspaceContextResolver>(),
            sp.GetRequiredService<RemoteWorkspaceService>(),
            sp.GetRequiredService<IEventBus>(),
            DebtClock,
            sp.GetRequiredService<ILogger<SettlementSyncRecoveryService>>(),
            sp.GetRequiredService<IOptions<DelegationSettings>>(),
            new SettlementSyncPublicationReader(sp.GetRequiredService<ILandingGit>(),
                sp.GetRequiredService<ILogger<SettlementSyncPublicationReader>>())));
        services.AddPhase9DispatcherStore();
        services.AddScoped<AgentTaskDispatcher>();
        services.AddScoped<AgentReviewCheckpointService>();
        services.TryAddScoped<IAgentReviewCheckpointStore, AgentReviewCheckpointStore>();
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        services.AddScoped<AgentFilesService>();
        services.TryAddScoped<IAgentFilesStore, AgentFilesStore>();
        services.AddScoped<IWorkspaceProgressProbe>(sp => sp.GetRequiredService<AgentFilesService>());
        if (_fenced)
        {
            services.AddScoped<IWorkspaceReservationJournal>(sp => new WorkspaceReservationJournal(
                sp.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System));
            services.AddScoped(sp => Git.Service(
                UseRealSyncClock ? null : SyncClock, sp.GetRequiredService<IWorkspaceReservationJournal>(), LeaseBusy.Observe,
                _mirrorPublish ? new Antiphon.Tests.Application.RunnerSyncKit.LocalMirrorPublisher(Git) : null,
                sp.GetRequiredService<TaskWorkspaceContextResolver>()));
        }
        else
            services.AddScoped(sp => Git.Service(UseRealSyncClock ? null : SyncClock, leaseBusy: LeaseBusy.Observe,
                publisher: _mirrorPublish
                    ? new Antiphon.Tests.Application.RunnerSyncKit.LocalMirrorPublisher(Git) : null,
                workspaceContexts: sp.GetRequiredService<TaskWorkspaceContextResolver>()));
        services.AddScoped<IRemoteSettlementSync>(sp => sp.GetRequiredService<RemoteWorkspaceService>());
        services.AddScoped(sp => new TaskCompletionProgressService(
            sp.GetRequiredService<ITaskProgressGit>(),
            sp.GetRequiredService<IWorkspaceProgressProbe>(),
            TimeProvider.System,
            sp.GetRequiredService<IRemoteSettlementSync>(),
            sp.GetRequiredService<TaskWorkspaceContextResolver>()));
        services.AddSingleton<CapacityRecoveryService>();
        services.AddScoped<Antiphon.Server.Application.Interfaces.ICapacityRecoveryStore, Antiphon.Server.Infrastructure.Data.CapacityRecoveryStore>();
        services.AddScoped<Antiphon.Server.Application.Interfaces.IModelAvailabilityStore, Antiphon.Server.Infrastructure.Data.ModelAvailabilityStore>(); services.AddScoped<ModelAvailability>();
        services.TryAddScoped<IAgentTaskReplyStore, AgentTaskReplyStore>();
        services.AddSingleton<AgentTaskReplyService>();
        services.AddSingleton<AgentTaskLandQueue>();
        services.TryAddScoped<IAgentTaskLandStore, AgentTaskLandStore>();
        services.TryAddScoped<IRowLocks, EfRowLocks>();
        services.TryAddScoped<ISetBasedWriter, EfSetBasedWriter>();
        services.AddScoped<AgentTaskLandService>();
        // CARD-0085 bind-refusal recovery as the dispatcher's watchdog runs it. The desktop's Claude
        // projects root is an empty directory: a runner session's transcript is never on this box.
        // Its GitWorkspaceService is AddDelegationWorktreeGraph's (census RuleD: no one-liner here).
        services.AddSingleton(Options.Create(new DelegateBindRefusalRecoverySettings
        {
            ClaudeProjectsRoot = Path.Combine(Git.Root, "desktop-claude-projects"),
        }));
        services.AddSingleton<DelegateBindRefusalRecovery>();
        ConfigureServices?.Invoke(services);
        Services = services.BuildServiceProvider();
    }

    public async Task RestartServicesAsync()
    {
        await Services.DisposeAsync();
        BuildServices();
    }

    /// <summary>
    /// What <c>git worktree remove</c> does to the world's freshly created, clean worktree, without a git process: the
    /// worktree directory and its admin directory (named by the <c>.git</c> file's gitdir line) are deleted.
    /// </summary>
    private static void RemoveCleanWorktree(string worktree)
    {
        var link = File.ReadAllText(Path.Combine(worktree, ".git")).Trim();
        link.StartsWith("gitdir: ", StringComparison.Ordinal).ShouldBeTrue("linked worktree .git file: " + link);
        var admin = Path.GetFullPath(link["gitdir: ".Length..], worktree);
        File.Exists(Path.Combine(admin, "gitdir")).ShouldBeTrue("worktree admin directory: " + admin);
        // git worktree remove refuses a locked or dirty worktree; so does this.
        File.Exists(Path.Combine(admin, "locked")).ShouldBeFalse("worktree is locked: " + worktree);
        using (var repo = new LibGit2Sharp.Repository(worktree))
            repo.RetrieveStatus(new LibGit2Sharp.StatusOptions { IncludeUntracked = true, RecurseUntrackedDirs = true })
                .IsDirty.ShouldBeFalse("worktree has changes: " + worktree);
        SyncWorld.DeleteTree(worktree);
        SyncWorld.DeleteTree(admin);
    }

    /// <summary>Seed an already recorded mode; this never exercises new-task admission.</summary>
    public async Task RecordRefOnlyAsync()
    {
        await Git.EnsureRunnerAsync();
        RemoveCleanWorktree(Git.Worktree);
        await using var db = CreateContext();
        var task = await db.AgentTasks.SingleAsync(t => t.Id == TaskId);
        var baseline = TaskProgressJson.TryReadBaseline(task.ProgressBaselineJson)!;
        var binding = new TaskRefWorkspaceBinding
        {
            Id = Guid.NewGuid(), TaskId = task.Id, RepositoryPath = task.RepoPath!,
            CommonDirectory = baseline.Primary.CanonicalCommonDirectory,
            IdentityPath = Path.Combine(Git.Root, ".ref-only", task.Id.ToString("N")),
            Branch = task.WorktreeBranch!, FullRef = baseline.Primary.FullRef,
            SelectedBaseSha = task.WorktreeBaseSha!, SelectedBaseRef = "refs/heads/master",
            SelectedBaseSource = WorktreeBaseSource.Explicit,
            PreparationState = TaskRefWorkspacePreparationState.Published, Revision = 1,
        };
        task.DesktopWorkspaceKind = DesktopWorkspaceKind.RefOnly;
        task.TaskRefWorkspaceBindingId = binding.Id;
        task.WorktreePath = binding.IdentityPath;
        task.WorktreeBaseRef = binding.SelectedBaseRef;
        task.WorktreeBaseSource = binding.SelectedBaseSource;
        task.ProgressBaselineJson = TaskProgressJson.SerializeBaseline(baseline with
        {
            SchemaVersion = 2,
            Primary = baseline.Primary with
            {
                RegisteredCheckout = null, DesktopWorkspaceKind = DesktopWorkspaceKind.RefOnly,
                TaskRefWorkspaceBindingId = binding.Id,
            },
        });
        db.TaskRefWorkspaceBindings.Add(binding);
        await db.SaveChangesAsync();
        await ReloadAsync();
    }

    public async Task MintRefOnlyDebtAsync(string report, bool fetchSourceObjects = true)
    {
        if (SyncClock is null) throw new InvalidOperationException("controlled sync clock required");
        // Code may settle Pending only when exact S is locally readable. Fetch fixture objects
        // before holding the lease so the behavioral witness reaches the recovery guard.
        if (fetchSourceObjects)
            await Git.RunAsync(Git.Desktop, "fetch", "--no-tags", "origin", Git.FullRef);
        // LeaseBusy.Observe is the signal. The observation (ls-remote, cat-file, refused
        // acquire) exceeds 10s under load, so both this wait and the settle use 60s.
        var watchdog = TimeSpan.FromSeconds(60);
        var busy = LeaseBusy.Next();
        await using (var lease = await Git.Leases.TryAcquireAsync(Git.Desktop, default))
        {
            lease.ShouldNotBeNull("debt producer holds the real repository lease");
            var settle = SettleAsync(report);
            var signaled = busy.WaitAsync(watchdog);
            (await System.Threading.Tasks.Task.WhenAny(signaled, settle))
                .ShouldBe(signaled, "reached:debt:producer:lease-busy");
            await signaled;
            SyncClock.Advance(TimeSpan.FromSeconds(new DelegationSettings().RunnerSyncBudgetSeconds));
            await settle.WaitAsync(watchdog);
        }
        Task.Status.ShouldBe(AgentTaskStatus.Succeeded, Task.CompletionProgressEvidenceJson);
        await using var db = CreateContext();
        var debt = await db.AgentTaskSyncDebts.AsNoTracking().SingleAsync(d => d.TaskId == TaskId);
        debt.State.ShouldBe(AgentTaskSyncDebtState.Pending, "reached:debt:producer:committed");
        DebtClock.SetUtcNow(DateTimeOffset.UtcNow.AddMinutes(1));
    }

    public ServiceProvider AdditionalServices()
    {
        var original = Services;
        BuildServices();
        var additional = Services;
        Services = original;
        return additional;
    }

    /// <summary>A real pushed Code ref and its captured endpoint, authorized by a follow-up Review.</summary>
    public async Task<Guid> AddReviewSubjectAsync(string sha, bool followUp = true)
    {
        var id = Guid.NewGuid();
        var branch = "feat/subject-" + id.ToString("N")[..8];
        await Git.RunAsync(Git.Desktop, "push", "origin", sha + ":refs/heads/" + branch);
        var baseline = TaskProgressJson.TryReadBaseline(Git.Task.ProgressBaselineJson)!;
        var subjectBaseline = baseline with { Primary = baseline.Primary! with
        {
            OwnerTaskId = id, FullRef = "refs/heads/" + branch, LocalSha = sha,
        } };
        await using var db = CreateContext();
        db.AgentTasks.Add(new AgentTask
        {
            Id = id, RootTaskId = id, Title = "review subject", Goal = "code",
            Kind = AgentTaskKind.Worker, Role = AgentTaskRole.Code, Workspace = WorkspaceMode.Worktree,
            RepoPath = Git.Task.RepoPath, WorkingDirectory = Git.Task.WorkingDirectory,
            WorktreeBranch = branch, WorktreeBaseSha = sha,
            ProgressBaselineJson = TaskProgressJson.SerializeBaseline(subjectBaseline),
            Status = AgentTaskStatus.Succeeded, CreatedAt = DateTime.UtcNow,
        });
        var review = await db.AgentTasks.SingleAsync(t => t.Id == TaskId);
        review.Role = AgentTaskRole.Review;
        review.Stage = OrchestrationStage.Review;
        review.VerificationProfileVersion = 1;
        review.VerificationRound = VerificationRound.Final;
        if (followUp) review.FollowUpOfTaskId = id;
        await db.SaveChangesAsync();
        await ReloadAsync();
        return id;
    }

    public AppDbContext CreateContext() =>
        new(TestDbFixture.CreateDbContextOptions(Schema.ConnectionString));

    public string Claim(string sha) => $"[antiphon-progress:{TaskId:D} commit={sha}]";

    public static string Report(string body, string next = "review", string? artifact = null) =>
        body + "\n--- next stage ---\nnext: " + next + "\nhandoff: continue\n"
        + (artifact is null ? "" : "artifact: " + artifact + "\n");

    /// <summary>
    /// The owning prompt, the report and a TurnEnd, then the real reply service. With
    /// <paramref name="closingVerdict"/> false the report carries no verdict token (unmarked).
    /// </summary>
    public async Task SettleAsync(string report, string? prompt = null, bool closingVerdict = true)
    {
        await TurnSeeding.SeedTurnAsync(
            CreateContext, SessionId, prompt ?? await OwningPromptAsync(), report, closingVerdict);
        await Services.GetRequiredService<AgentTaskReplyService>().OnTurnEndAsync(SessionId, CancellationToken.None);
        await ReloadAsync();
    }

    /// <summary>The owning prompt, the marked report and a TurnEnd, left for a sweep to hand off.</summary>
    public async Task SeedReportAsync(string report) =>
        await TurnSeeding.SeedTurnAsync(CreateContext, SessionId, await OwningPromptAsync(), report);

    private async Task<string> OwningPromptAsync()
    {
        if (Task.RepliedAtSequence is null) return DelegationReportFormatter.TaskMarker(TaskId);
        await using var db = CreateContext();
        var prefix = AgentTaskInputService.ConversationKeyPrefix(TaskId);
        return await db.SessionQueuedMessages.Where(m => m.AgentSessionId == SessionId
                && m.ConversationKey != null && m.ConversationKey.StartsWith(prefix))
            .OrderByDescending(m => m.Sequence).Select(m => m.Body).FirstAsync();
    }

    /// <summary>
    /// A second, local ReadOnly task on its own delegate session with its marked report already in
    /// the transcript: ordinary work the same deferred-report sweep settles. Returns its id.
    /// </summary>
    public async Task<Guid> AddLocalReportedTaskAsync(string report)
    {
        var id = Guid.NewGuid();
        var session = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await using (var db = CreateContext())
        {
            db.AgentSessions.Add(new AgentSession
            {
                Id = session,
                DefinitionName = "local",
                AgentKind = AgentKind.ClaudeCode,
                Status = SessionStatus.Running,
                Cwd = Git.Desktop,
                Cols = 120, Rows = 30,
                CreatedAt = now.AddHours(-1),
                StartedAt = now.AddHours(-1),
                LastSeenAt = now,
            });
            db.AgentTasks.Add(new AgentTask
            {
                Id = id,
                RootTaskId = id,
                Title = "local investigate",
                Goal = "local work",
                Kind = AgentTaskKind.Worker,
                Role = AgentTaskRole.Investigate,
                AgentKind = AgentKind.ClaudeCode,
                ModelLevel = AgentModelLevel.Medium,
                Workspace = WorkspaceMode.ReadOnly,
                WorkingDirectory = Git.Desktop,
                ParentSessionId = CallerSessionId,
                ReplyTo = AgentTaskReplyTo.Session,
                Status = AgentTaskStatus.Working,
                AgentSessionId = session,
                CreatedAt = now.AddMinutes(-30),
                DispatchedAt = now.AddMinutes(-20),
            });
            await db.SaveChangesAsync();
        }
        await TurnSeeding.SeedTurnAsync(CreateContext, session, DelegationReportFormatter.TaskMarker(id), report);
        return id;
    }

    /// <summary>CARD-1082 D-5. One run of the dispatcher's settlement sync-debt sweep on its own scope.</summary>
    public async Task<int> SweepSettlementSyncAsync()
    {
        int swept;
        await using (var scope = Services.CreateAsyncScope())
        {
            swept = await scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>()
                .RecoverSettlementSyncAsync(CancellationToken.None);
        }
        await ReloadAsync();
        return swept;
    }

    /// <summary>One run of the dispatcher's real deferred-report sweep on its own scope.</summary>
    public async Task<int> SweepDeferredReportsAsync()
    {
        int swept;
        await using (var scope = Services.CreateAsyncScope())
        {
            swept = await scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>()
                .SettleDeferredReportsAsync(CancellationToken.None);
        }
        await ReloadAsync();
        return swept;
    }

    public async Task<AgentTaskStatus> StatusOfAsync(Guid taskId)
    {
        await using var db = CreateContext();
        return await db.AgentTasks.AsNoTracking().Where(t => t.Id == taskId).Select(t => t.Status).SingleAsync();
    }

    /// <summary>The delivery watchdog's bind-refusal recovery, through the real reply service.</summary>
    public async Task RecoverAsync(DelegateBindRefusalEvidence evidence)
    {
        await Services.GetRequiredService<AgentTaskReplyService>()
            .RecoverFromBindRefusalAsync(TaskId, evidence, CancellationToken.None);
        await ReloadAsync();
    }

    /// <summary>
    /// The delivery watchdog's real bind-refusal path, from the dispatcher down. The task is still
    /// Dispatched past the delivery timeout and its session ingested no prompt. The watchdog's pull of
    /// the runner's own transcript view lands the delegate's closing <c>done</c> report and a TurnEnd,
    /// with no prompt row, so the ordinary completion path cannot correlate it. With
    /// <paramref name="reportBody"/> null the pull lands nothing. The real
    /// <see cref="AgentTaskDispatcher.FailNeverStartedAsync"/> then asks
    /// <see cref="DelegateBindRefusalRecovery"/> for evidence before it would fail the task.
    /// </summary>
    public async Task RecoverThroughWatchdogAsync(string? reportBody)
    {
        await using (var db = CreateContext())
        {
            var row = await db.AgentTasks.SingleAsync(t => t.Id == TaskId);
            row.Status = AgentTaskStatus.Dispatched;
            await db.SaveChangesAsync();
        }

        await using (var scope = Services.CreateAsyncScope())
        {
            var dispatcher = scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>();
            dispatcher.CatchUpOverride = async (session, _) =>
            {
                if (session == SessionId && reportBody is not null)
                    await SeedRunnerReportAsync(reportBody);
            };
            await dispatcher.FailNeverStartedAsync(CancellationToken.None);
        }
        await ReloadAsync();
    }

    /// <summary>The runner's transcript rows for a done report whose prompt row never arrived.</summary>
    private async Task SeedRunnerReportAsync(string body)
    {
        await using var db = CreateContext();
        var seq = await db.TranscriptEntries.Where(t => t.AgentSessionId == SessionId)
            .MaxAsync(t => (long?)t.Sequence) ?? 0;
        var now = DateTime.UtcNow;
        db.TranscriptEntries.Add(new TranscriptEntry
        {
            Id = Guid.NewGuid(), AgentSessionId = SessionId, Sequence = ++seq,
            Kind = TranscriptKinds.AssistantText, Role = "assistant",
            Text = Report(body) + DelegationReportFormatter.ReportToken(TaskId, "done"),
            Timestamp = now, CreatedAt = now,
        });
        db.TranscriptEntries.Add(new TranscriptEntry
        {
            Id = Guid.NewGuid(), AgentSessionId = SessionId, Sequence = ++seq,
            Kind = TranscriptKinds.TurnEnd, StopReason = TranscriptKinds.StopReasons.EndTurn,
            Timestamp = now, CreatedAt = now,
        });
        await db.SaveChangesAsync();
    }

    /// <summary>The CARD-0544 D-9 completion obligation(s) committed for this task.</summary>
    public async Task<List<AgentTaskLandNotification>> ObligationsAsync()
    {
        await using var db = CreateContext();
        return await db.AgentTaskLandNotifications.AsNoTracking()
            .Where(n => n.TaskId == TaskId && n.Kind == LandNotificationKind.TaskCompletion)
            .ToListAsync();
    }

    public async Task<SessionQueuedMessage?> QueuedForAsync(Guid landNotificationId)
    {
        await using var db = CreateContext();
        return await db.SessionQueuedMessages.AsNoTracking()
            .SingleOrDefaultAsync(m => m.SourceLandNotificationId == landNotificationId);
    }

    /// <summary>The delegate session has ended, so an unmarked turn settles without a nudge.</summary>
    public async Task EndDelegateSessionAsync()
    {
        await using var db = CreateContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == SessionId);
        session.Status = SessionStatus.Stopped;
        session.EndedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
    }

    public async Task ReloadAsync()
    {
        await using var db = CreateContext();
        Task = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == TaskId);
    }

    public CompletionProgressEvidence? Evidence() => TaskProgressJson.TryReadEvidence(Task.CompletionProgressEvidenceJson);

    public async Task<List<AgentTaskEvent>> EventsAsync()
    {
        await using var db = CreateContext();
        return await db.AgentTaskEvents.AsNoTracking().Where(e => e.AgentTaskId == TaskId).ToListAsync();
    }

    public async Task<int> NoProgressIncidentsAsync()
    {
        await using var db = CreateContext();
        return await db.AgentIncidents.AsNoTracking()
            .CountAsync(i => i.Kind == AgentIncidentKind.DelegateCompletedWithoutProgress);
    }

    public async Task<SessionQueuedMessage?> NoteAsync()
    {
        await using var db = CreateContext();
        return await db.SessionQueuedMessages.AsNoTracking()
            .Where(m => m.AgentSessionId == CallerSessionId && m.SourceTaskId == TaskId)
            .OrderByDescending(m => m.CreatedAt)
            .FirstOrDefaultAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (Services is not null) await Services.DisposeAsync();
        if (!_borrowed)
        {
            if (Schema is not null) await Schema.DisposeAsync();
            await Git.DisposeAsync();
        }
    }
}
