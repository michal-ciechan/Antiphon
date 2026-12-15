using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Git;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// The one legal way to put the delegation worktree graph into a hand-built test
/// <see cref="ServiceCollection"/> (CARD-0297).
///
/// <para>Every dispatcher suite copies a ~40-line <c>ServiceCollection</c>, and each copy meant to
/// register the same trio (<see cref="IWorktreeManager"/>, <see cref="IGitService"/>,
/// <see cref="DelegationWorktreeService"/>). When <see cref="DelegationWorktreeService"/> gained a
/// <see cref="GitWorkspaceService"/> constructor dependency (ae596005 / c4d7e0d, the <c>-Land</c>
/// deliverable work) eight of those copies silently went red at
/// <c>GetRequiredService&lt;AgentTaskDispatcher&gt;()</c> and the rest each grew their own
/// one-liner with a CARD-0230 comment. This helper is the funnel so the next clone cannot miss it.</para>
///
/// <para>Real production types, no fakes: <see cref="GitWorkspaceService"/>'s constructor only
/// requires logging (its <c>GitProcessGate</c> and <c>IOptions&lt;GitSettings&gt;</c> are optional),
/// and nothing here reaches a git subprocess unless a test takes a Worktree / deliverable arm.
/// <c>GitProcessGate</c> is deliberately NOT registered; the service falls back to its shared gate,
/// and a suite that needs the concurrency cap registers the gate itself.</para>
///
/// <para>Everything is <c>TryAdd</c>, so a harness that already registered a fake
/// <see cref="IWorktreeManager"/> (as <see cref="BridgeQueueHarness"/> does) keeps its fake, and a
/// harness that still carries the old <c>AddSingleton&lt;GitWorkspaceService&gt;()</c> one-liner
/// is not a duplicate. The two things the helper assumes are already present, because every
/// dispatcher harness already has them, are <c>AddLogging()</c> and a <see cref="TimeProvider"/>
/// (<c>WorktreeManager</c>'s clock).</para>
/// </summary>
internal static class DelegationTestServices
{
    /// <summary>
    /// CARD-1729 Phase 9: <see cref="AgentTaskDispatcherStore"/> over one context, as production composes it. Lives
    /// here as well as in <c>Phase9DispatcherStore</c>: this file is linked into the LiveClaude and Tui lanes, that one into
    /// ChannelOutbound.Probe, and neither lane has the other. A constructor change breaks both at compile time.
    /// </summary>
    internal static AgentTaskDispatcherStore CreateDispatcherStore(AppDbContext db) => new(
        db,
        new AgentTaskStore(db),
        new AgentSessionStore(db),
        new AgentTaskReplyStore(db),
        new SessionMessageQueueStore(db),
        new EfUnitOfWork(db),
        new EfRowLocks(db),
        new EfAdvisoryLocks(db),
        new EfSetBasedWriter(db),
        new TaskDeadlineStore(db),
        new TaskProgressStore(db),
        new AgentTaskCheckStore(db),
        new AgentBundleAttachmentStore(db),
        new CardSiblingInventoryStore(db),
        new BootPromptDeliveryHistoryStore(db),
        new WorkspaceSlotReleaseStore(db),
        new DelegateBindRefusalRecoveryStore(db));

    internal static DispatchBaseWarningIntentService CreateDispatchWarningIntentService(AppDbContext db, TimeProvider clock) =>
        new(new DispatchBaseWarningIntentStore(db), new EfUnitOfWork(db), new EfRowLocks(db), clock);

    /// <summary>
    /// <see cref="GitWorkspaceService"/> alone, for harnesses that need it for
    /// <c>AgentTaskReplyService</c> / <c>DelegateBindRefusalRecovery</c> /
    /// <c>AgentReviewCheckpointService</c> but have no worktree graph of their own.
    /// </summary>
    public static IServiceCollection AddGitWorkspaceService(
        this IServiceCollection services, GitWorkspaceService? workspaceGit = null)
    {
        if (workspaceGit is not null)
            services.TryAddSingleton<GitWorkspaceService>(workspaceGit);
        services.AddOptions<global::Antiphon.SessionRunner.Contracts.GrokRulesSettings>();
        services.TryAddSingleton<GrokRulesRefreshService>();
        services.TryAddSingleton<GitWorkspaceService>();
        services.TryAddSingleton<IGitWorkspace>(sp => sp.GetRequiredService<GitWorkspaceService>());
        services.TryAddSingleton<CompletionNoteFlushQueue>();
        services.TryAddScoped<ILandNotificationStore, LandNotificationStore>();
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        services.TryAddScoped<IGrokRulesStore, GrokRulesStore>();
        services.TryAddScoped<ISetBasedWriter, EfSetBasedWriter>();
        services.TryAddScoped<IRowLocks, EfRowLocks>();
        services.TryAddScoped<AgentTaskLandNotificationService>();
        // CARD-1729 Phase 9: AgentTaskReplyService resolves its ceiling-decision store from the decision's own scope.
        services.TryAddScoped<IAgentTaskCeilingDecisionStore, AgentTaskCeilingDecisionStore>();
        services.AddOptions<DelegationSettings>();
        services.TryAddSingleton<IAgentReportStore, Antiphon.Server.Infrastructure.Files.AgentReportStore>();
        return services;
    }

    /// <summary>
    /// The production worktree graph: <c>IOptions&lt;GitSettings&gt;</c>, the real
    /// <see cref="WorktreeManager"/> and <see cref="GitService"/>, <see cref="GitWorkspaceService"/>,
    /// and the scoped <see cref="DelegationWorktreeService"/> that needs all four.
    /// </summary>
    /// <param name="gitSettings">
    /// The suite's <see cref="GitSettings"/> (typically a per-suite <c>WorktreeBasePath</c>). This is
    /// the only <c>GitSettings</c> registration a harness should make; drop any
    /// <c>AddSingleton(Options.Create(new GitSettings …))</c> line in favour of passing it here.
    /// </param>
    public static IServiceCollection AddDelegationWorktreeGraph(
        this IServiceCollection services,
        GitSettings? gitSettings = null,
        GitWorkspaceService? workspaceGit = null)
    {
        if (workspaceGit is not null)
            services.TryAddSingleton<GitWorkspaceService>(workspaceGit);
        services.TryAddSingleton(Options.Create(gitSettings ?? new GitSettings()));
        services.TryAddSingleton<IWorktreeManager, WorktreeManager>();
        services.TryAddSingleton<IGitService, GitService>();
        services.TryAddSingleton<ILandingGit, LandingGit>();
        services.TryAddSingleton<ILandWorkspace, LandWorkspace>();
        services.TryAddSingleton<ITaskProgressGit, TaskProgressGit>();
        services.TryAddScoped<TaskCompletionProgressService>();
        services.TryAddScoped<IWorktreeRemovalEvidenceStore, Antiphon.Server.Infrastructure.Data.WorktreeRemovalEvidenceStore>();
        services.TryAddSingleton<IWorktreeRemovalEvidence, Antiphon.Server.Infrastructure.Data.WorktreeRemovalEvidence>();
        services.AddOptions<WorktreeLockSettings>();
        services.TryAddSingleton<WorktreeNativeIO>();
        services.TryAddSingleton<WorktreeDiagnosticIO>();
        services.TryAddSingleton<IWorktreeLockDiagnostics, WindowsWorktreeLockDiagnostics>();
        services.TryAddSingleton<IWorktreeDeleteAccessProbe, WindowsWorktreeDeleteAccessProbe>();
        services.TryAddSingleton<IWorktreeCleanupJournal, Antiphon.Server.Infrastructure.Data.WorktreeCleanupJournal>();
        services.TryAddSingleton<WorktreeGuardedCleanup>();
        services.AddOptions<WorktreeCleanupSettings>();
        services.TryAddSingleton<WorktreeIgnoredContentClassifier>();
        services.TryAddSingleton<IWorktreeEvidenceRetention, RefusingEvidenceRetention>();
        services.TryAddSingleton<WorktreeIgnoredContentGate>();
        services.TryAddSingleton<GuardedWorktreeRemoval>();
        services.TryAddSingleton<IRepositoryMutationLease, RepositoryMutationLease>();
        services.TryAddSingleton<RepositoryLeaseWaiters>();
        services.TryAddScoped<AgentTaskLandingState>();
        services.TryAddSingleton<ILandingVerifier, LandingVerifier>();
        services.TryAddScoped<AgentTaskLandingProtocol>();
        services.TryAddScoped<IAgentTaskLandingProtocolStore, AgentTaskLandingProtocolStore>();
        services.TryAddScoped<ILandingProtocolAdmissionReader, LandingProtocolAdmissionReader>();
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        services.TryAddScoped<IRowLocks, EfRowLocks>();
        services.AddGitWorkspaceService();
        services.TryAddSingleton<GatedCommitService>();
        // CARD-1729 Phase 9: the store reads the scope's context when the harness has one; without one the
        // service skips the project, card and park reads, as it did when its optional context was absent.
        services.TryAddScoped<IDelegationWorktreeStore>(sp => sp.GetService<AppDbContext>() is { } db
            ? new DelegationWorktreeStore(db) : NoDatabaseDelegationWorktreeStore.Instance);
        services.TryAddScoped<DelegationWorktreeService>();
        services.TryAddScoped<IAgentTaskWorktreeBaseResolverStore, AgentTaskWorktreeBaseResolverStore>();
        services.TryAddScoped<AgentTaskWorktreeBaseResolver>();
        services.TryAddScoped<ITaskWorkspaceContextStore, TaskWorkspaceContextStore>();
        services.TryAddScoped<TaskWorkspaceContextResolver>();
        services.AddOptions<RefOnlyDesktopSettings>();
        services.TryAddSingleton<RefOnlyDesktopGate>();
        services.TryAddScoped<IRefOnlyPreparationStore, RefOnlyPreparationStore>();
        services.TryAddScoped<RefOnlyDesktopProvisioner>();
        services.TryAddSingleton<GitProcessGate>();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddScoped<ICardSiblingInspectionStore, CardSiblingInspectionStore>();
        services.TryAddScoped<CardSiblingInspectionService>();
        services.TryAddScoped<ICardSiblingInspectionQueueStore, CardSiblingInspectionQueueStore>();
        services.TryAddSingleton<CardSiblingInspectionQueue>();
        services.TryAddScoped<IDispatchBaseWarningIntentStore, DispatchBaseWarningIntentStore>();
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        services.TryAddScoped<IRowLocks, EfRowLocks>();
        services.TryAddScoped<DispatchBaseWarningIntentService>();
        services.TryAddScoped<IWorkspaceReservationJournal, Antiphon.Server.Infrastructure.Data.WorkspaceReservationJournal>();
        services.TryAddScoped<IRetirementCommandJournal, Antiphon.Server.Infrastructure.Data.RetirementCommandJournal>();
        services.TryAddScoped<IWorkspaceUseAdmissionStore, Antiphon.Server.Infrastructure.Data.WorkspaceUseAdmissionStore>();
        services.TryAddScoped<WorkspaceUseAdmission>();
        services.TryAddScoped<ITaskWorktreeRetirementStore, TaskWorktreeRetirementStore>();
        services.TryAddScoped<ITaskWorkspaceContextReader, TaskWorkspaceContextResolver>();
        services.TryAddScoped<TaskWorktreeRetirementService>();
        // CARD-1729 Phase 9: every dispatcher harness comes through here (DelegationHarnessCensusTests RuleB), so this
        // owns the Phase 9 stores of the dispatcher graph: the dispatcher's store and its partial files' store over the
        // same scoped context (RemoteWarnAsync and the incident writes resolve the store again from a fresh scope), and
        // the task, session-runtime and message-queue stores its services take. A harness that forgot one went red at
        // activation or lost a write inside a logged catch (rc/2026-12-07.30 groups 42, 102 and 104).
        services.TryAddScoped<IAgentTaskStore, AgentTaskStore>();
        services.TryAddScoped<IAgentSessionRuntimeStore, AgentSessionRuntimeStore>();
        services.TryAddScoped<ISessionMessageQueueStore, SessionMessageQueueStore>();
        services.TryAddScoped<IAgentTaskDispatcherStore>(sp => CreateDispatcherStore(sp.GetRequiredService<AppDbContext>()));
        services.TryAddScoped<IAgentTaskDispatcherPartialsStore, AgentTaskDispatcherPartialsStore>();
        return services;
    }

    /// <summary>
    /// CARD-0505. Registers the settings service for harnesses that admit through it.
    /// Not part of <see cref="AddDelegationWorktreeGraph"/>: dispatcher suites that predate the
    /// service must keep today's null-service path.
    /// </summary>
    public static void AddDispatchConcurrencySettingsStore(this IServiceCollection services)
    {
        services.TryAddScoped<IDispatchConcurrencySettingsStore, DispatchConcurrencySettingsStore>();
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        services.TryAddScoped<IAdvisoryLocks, EfAdvisoryLocks>();
    }

    public static IServiceCollection AddDispatchConcurrencyAdmission(this IServiceCollection services)
    {
        services.AddDispatchConcurrencySettingsStore();
        services.TryAddScoped<DispatchConcurrencySettingsService>();
        return services;
    }

    internal static (DelegationWorktreeService Worktrees, WorktreeManager Manager, ILandingGit Git,
        IRepositoryMutationLease Leases, IWorktreeCleanupJournal Journal, IWorktreeLockDiagnostics Diagnostics,
        IWorktreeDeleteAccessProbe Probe) CreateGitGraph(GitSettings settings,
        Antiphon.Server.Infrastructure.Data.AppDbContext? db = null, IWorktreeLockDiagnostics? diagnostics = null,
        IWorktreeDeleteAccessProbe? probe = null, IWorktreeCleanupJournal? cleanupJournal = null,
        GitWorkspaceService? workspaceGit = null)
    {
        var git = new LandingGit();
        var leases = new RepositoryMutationLease(git);
        var connection = db is null ? null : Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions.GetConnectionString(db.Database);
        var persistence = new ServiceCollection();
        persistence.AddScoped(_ => connection is null ? throw new InvalidOperationException("Journal database required")
            : new Antiphon.Server.Infrastructure.Data.AppDbContext(TestDbFixture.CreateDbContextOptions(connection)));
        var provider = persistence.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var journal = cleanupJournal ?? new Antiphon.Server.Infrastructure.Data.WorktreeCleanupJournal(provider.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System);
        var native = new WorktreeNativeIO();
        diagnostics ??= new WindowsWorktreeLockDiagnostics(new WorktreeDiagnosticIO(native), Options.Create(new WorktreeLockSettings()), Options.Create(settings), TimeProvider.System);
        probe ??= new WindowsWorktreeDeleteAccessProbe(native, TimeProvider.System);
        var cleanup = new WorktreeGuardedCleanup(journal, diagnostics, probe, TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<WorktreeGuardedCleanup>.Instance);
        var removalEvidence = new TestRemovalEvidence(db);
        // Database-free fixtures have no durable task/artifact reader. Keep D-6's protect-all
        // fallback there; database-backed fixtures use the production ignored-content gate.
        var guarded = new GuardedWorktreeRemoval(git, leases, removalEvidence, cleanup,
            db is null ? null : new WorktreeIgnoredContentGate(new WorktreeIgnoredContentClassifier(Options.Create(new WorktreeCleanupSettings())),
                new RefusingEvidenceRetention(), removalEvidence));
        var manager = new WorktreeManager(Options.Create(settings), TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<WorktreeManager>.Instance, guarded, leases, git);
        // CARD-0527 S3 seam: a caller can supply a spy so the gate's post-commit receipt search fails.
        workspaceGit ??= new GitWorkspaceService(Microsoft.Extensions.Logging.Abstractions.NullLogger<GitWorkspaceService>.Instance);
        var gated = new GatedCommitService(
            workspaceGit, leases, Microsoft.Extensions.Logging.Abstractions.NullLogger<GatedCommitService>.Instance);
        var worktrees = new DelegationWorktreeService(manager,
            new GitService(Microsoft.Extensions.Logging.Abstractions.NullLogger<GitService>.Instance),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<DelegationWorktreeService>.Instance,
            workspaceGit,
            leases, git, gitSettings: Options.Create(settings), store: db is null ? null : new DelegationWorktreeStore(db),
            gatedCommit: gated);
        return (worktrees, manager, git, leases, journal, diagnostics, probe);
    }

    private sealed class TestRemovalEvidence(Antiphon.Server.Infrastructure.Data.AppDbContext? database) : IWorktreeRemovalEvidence
    {
        public async Task<Antiphon.Server.Domain.Entities.AgentTaskLanding?> ReadAsync(Guid operationId, CancellationToken ct)
        {
            if (database is null) return null;
            await using var fresh = new Antiphon.Server.Infrastructure.Data.AppDbContext(
                TestDbFixture.CreateDbContextOptions(Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions.GetConnectionString(database.Database)));
            return await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.SingleOrDefaultAsync(
                fresh.AgentTaskLandings, o => o.Id == operationId, ct);
        }

        public async Task<Antiphon.Server.Domain.Entities.AgentTask?> ReadTaskAsync(Guid taskId, CancellationToken ct)
        {
            if (database is null) return null;
            await using var fresh = new Antiphon.Server.Infrastructure.Data.AppDbContext(
                TestDbFixture.CreateDbContextOptions(Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions.GetConnectionString(database.Database)));
            return await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.SingleOrDefaultAsync(
                fresh.AgentTasks, t => t.Id == taskId, ct);
        }
    }

    /// <summary>CARD-1729 Phase 9: the store a graph without a database gets: no project, card or park row.</summary>
    private sealed class NoDatabaseDelegationWorktreeStore : IDelegationWorktreeStore
    {
        public static readonly NoDatabaseDelegationWorktreeStore Instance = new();

        public Task<string?> FindProjectBaseBranchAsync(Guid projectId, CancellationToken ct) => Task.FromResult<string?>(null);

        public Task<string?> FindCardIdentifierAsync(Guid cardId, CancellationToken ct) => Task.FromResult<string?>(null);

        public Task<bool> IsParkedAsync(Guid taskId, CancellationToken ct) => Task.FromResult(false);
    }
}
