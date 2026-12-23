using System.Security.Cryptography;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Antiphon.Tests.TestHelpers;

internal sealed class LandingSafetyHarness : IAsyncDisposable
{
    private IModel? _retirementWorkerModel;

    public LandingGitFixture Fixture { get; }
    public LandingSafetyHarness(string? root = null, Guid? taskId = null, string? sourceBranch = null) =>
        Fixture = new(root, taskId, sourceBranch);
    public IsolatedTestSchema Schema { get; private set; } = null!;
    public ServiceProvider Services { get; private set; } = null!;
    public TimeProvider Clock { get; set; } = TimeProvider.System;
    public AgentTaskLandQueue Queue { get; private set; } = new();
    public ControlledVerifier Verifier { get; } = new();
    public SaveFault Fault { get; } = new();
    public RetirementCutInterceptor RetirementCut { get; } = new();
    public IEventBus Events { get; set; } = new MockEventBus();
    public Action<IServiceCollection>? ConfigureServices { get; set; }
    public SessionMessageQueueService? Messages { get; set; }
    public AppDbContext? CurrentLandContext { get; private set; }
    public ILandingGit? GitOverride { get; set; }
    public Action<AgentTaskLandingProtocol>? ConfigureProtocol { get; set; }
    public LandDeliveryBoundary? Boundary { get; set; }
    public DbCommandInterceptor? CommandInterceptor { get; set; }
    public DbTransactionInterceptor? TransactionInterceptor { get; set; }
    public SaveChangesInterceptor? LandCutInterceptor { get; set; }
    /// <summary>CARD-0672: the land service's delegation settings (the yield budget among them).</summary>
    public DelegationSettings LandSettings { get; set; } = new();
    /// <summary>The land service's Git settings, read per land; the default is the product's (5 s sibling inspection).</summary>
    public GitSettings LandGitSettings { get; set; } = new();
    public Microsoft.Extensions.Logging.ILogger<AgentTaskLandService> Logger { get; set; } = NullLogger<AgentTaskLandService>.Instance;

    public async Task InitializeAsync()
    {
        using var span = TestTrace.ChunkSpan("LandingSafetyHarness initialize");
        await Fixture.InitializeAsync();
        Schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        BuildServices();
        await SeedAsync();
        // Only this harness created both default branches. Attached worlds and independent readers stay cold.
        if (Fixture.SourceBranch is null && GitOverride is null)
            Fixture.Git.KnownBranches = Fixture.Coordinates;
    }

    /// <summary>
    /// Attaches to a fixture tree and database that already hold a seeded (and possibly landed)
    /// state, instead of creating them: a copy of a post-land world snapshot (PostLandWorldSnapshot).
    /// </summary>
    public void Attach(IsolatedTestSchema schema, string seedSha)
    {
        Schema = schema;
        Fixture.SeedSha = seedSha;
        BuildServices();
    }

    private void BuildServices()
    {
        using var span = TestTrace.ChunkSpan("LandingSafetyHarness build services");
        Fixture.Git.Evidence = async arguments =>
        {
            // The read below only feeds the optional evidence file; without ANTIPHON_C448_EVIDENCE it is skipped.
            if (!LandingEvidence.Enabled) return;
            if (!arguments.Any(a => a is "rebase" or "merge" or "push" or "remove" or "update-ref")) return;
            // Separate connection at the mutation boundary: a tracked phase is not a receipt.
            await using var observer = CreateContext();
            var committed = await observer.AgentTaskLandings.AsNoTracking()
                .Where(o => o.TaskId == Fixture.TaskId && o.Active)
                .Select(o => new { o.Id, o.Phase, o.Publication, o.Cleanup, o.OriginalSourceSha,
                    o.RebasedSourceSha, o.VerifiedSourceSha, o.TargetBeforeSha, o.LocalTargetAfterSha,
                    o.RemoteConfirmedAt, o.ObservedRemoteTargetSha, o.CleanupStartedAt, o.ExpectedDeletionSha,
                    o.SourcePinned, o.TargetPinned, o.PreparedPinned, o.ChildOperation, o.ChildProcessId,
                    o.ChildProcessStartTicks }).SingleOrDefaultAsync();
            LandingEvidence.Write(Fixture.TaskId, "committed_before_mutation", new { arguments, committed });
        };
        Queue = new();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Clock);
        services.AddSingleton<ILandingGit>(GitOverride ?? Fixture.Git);
        services.AddSingleton<ILandingVerifier>(Verifier);
        services.AddScoped(_ => CreateContext());
        services.AddDelegationWorktreeGraph(new GitSettings { WorktreeBasePath = Path.Combine(Fixture.Root, "trees") });
        services.AddScoped<IAgentTaskLandSourceStore, AgentTaskLandSourceStore>();
        services.AddScoped<IAgentTaskLandRequestStore, AgentTaskLandRequestStore>();
        services.AddScoped(sp =>
        {
            var protocol = ActivatorUtilities.CreateInstance<AgentTaskLandingProtocol>(sp);
            ConfigureProtocol?.Invoke(protocol);
            return protocol;
        });
        services.AddScoped(sp => CreateLand(sp.GetRequiredService<AppDbContext>(), sp));
        services.TryAddScoped<IAgentTaskReplyStore, AgentTaskReplyStore>();
        ConfigureServices?.Invoke(services);
        Services = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    public async Task RestartServicesAsync()
    {
        await Services.DisposeAsync();
        BuildServices(); // New lease provider and graph; no tracked/in-process receipt is reused.
    }

    /// <summary>Fresh task/operation state over the same immutable Git seed; migrations remain assembly-shared.</summary>
    public async Task ResetDatabaseAsync()
    {
        await Services.DisposeAsync();
        await Schema.DisposeAsync();
        Schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        BuildServices();
        await SeedAsync();
    }

    private async Task SeedAsync()
    {
        var options = CreateContextOptions();
        await using var db = new AppDbContext(options);
        db.AgentTasks.Add(new AgentTask
        {
            Id = Fixture.TaskId, RootTaskId = Fixture.TaskId, Title = "C448 fixture", Goal = "fixture",
            Kind = AgentTaskKind.Worker, Role = AgentTaskRole.Code, Workspace = WorkspaceMode.Worktree,
            WorkingDirectory = Fixture.Repository, RepoPath = Fixture.Repository, WorktreePath = Fixture.Source,
            WorktreeBranch = Fixture.SourceRef[11..], MergeTargetRef = "master", Status = AgentTaskStatus.Succeeded,
            ReplyTo = AgentTaskReplyTo.None, CreatedAt = DateTime.UtcNow, CompletedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    // Invoked in a separate OS process by the crash tests. The parent exclusively owns fixture
    // database/repository lifetime; this worker must not drop or dispose those shared fixtures.
    public static async Task RunCrashWorkerAsync(string root, string taskId, string cut, string ready)
    {
        var connection = Environment.GetEnvironmentVariable("ANTIPHON_C448_TEST_CONNECTION")
            ?? throw new InvalidOperationException("Missing private fixture database");
        var h = new LandingSafetyHarness(root, Guid.Parse(taskId));
        h.Schema = new IsolatedTestSchema("worker-observer-only", connection);
        h.BuildServices();
        h.Messages = new SessionMessageQueueService(
            h.Services.GetRequiredService<IServiceScopeFactory>(),
            null!, new MockEventBus(), TimeProvider.System,
            NullLogger<SessionMessageQueueService>.Instance);
        async Task PauseAsync()
        {
            TestTrace.FlushLocal();
            await File.WriteAllTextAsync(ready, System.Text.Json.JsonSerializer.Serialize(new { cut, worker = Environment.ProcessId }));
            await Task.Delay(Timeout.Infinite);
        }
        h.Fault.AfterAcknowledged = async phase =>
        {
            if (cut == "C14" && phase == LandPhase.PublicationConfirmed) await PauseAsync();
        };
        if (cut == "C665-before-drop") h.Fixture.Git.BeforeUnregister = _ => PauseAsync();
        if (cut == "C665-after-drop") h.Fixture.Git.AfterUnregister = _ => PauseAsync();
        h.Fixture.Git.AfterCommand = async (_, args, result) =>
        {
            if ((cut == "C03" && result.Succeeded && args[0] == "update-ref" && args.Any(a => a.EndsWith("/source", StringComparison.Ordinal)))
                || (cut == "C05" && args.Contains("rebase"))
                || (cut == "C09" && result.Succeeded && args.Contains("merge") && args.Contains("--ff-only"))
                || (cut == "C12" && result.Succeeded && args[0] == "push")
                || (cut == "C16" && result.Succeeded && args.Contains("worktree") && args.Contains("remove"))
                || (cut == "C17" && result.Succeeded && args[0] == "update-ref" && args.Contains("-d")))
                await PauseAsync();
        };
        await h.RunAsync();
        if (cut == "resume")
        {
            await File.WriteAllTextAsync(ready + ".resume-trace.json", System.Text.Json.JsonSerializer.Serialize(h.Fixture.Git.Trace));
            return;
        }
        throw new InvalidOperationException("Crash boundary was not reached: " + cut);
    }

    public static async Task RunRetirementCrashWorkerAsync(string root, Guid taskId, string cut, string ready,
        IModel? model, ReleaseWorktreeRetirementRequest? releaseBody)
    {
        var connection = Environment.GetEnvironmentVariable("ANTIPHON_C459_TEST_CONNECTION")
            ?? throw new InvalidOperationException("Missing private fixture database");
        var h = new LandingSafetyHarness(root, taskId) { _retirementWorkerModel = model };
        h.Schema = new IsolatedTestSchema("worker-observer-only", connection);
        h.BuildServices();
        async Task PauseAsync()
        {
            TestTrace.FlushLocal();
            await File.WriteAllTextAsync(ready, System.Text.Json.JsonSerializer.Serialize(new { cut, worker = Environment.ProcessId }));
            await Task.Delay(Timeout.Infinite);
        }

        h.RetirementCut.Cut = cut;
        h.RetirementCut.Pause = PauseAsync;
        h.Fixture.Git.AfterCommand = async (_, args, result) =>
        {
            if (!result.Succeeded) return;
            if (cut == "git-exit" && args.Contains("worktree") && args.Contains("remove"))
                await PauseAsync();
            if (cut == "branch-cas" && args.Count > 0 && args[0] == "update-ref" && args.Contains("-d")
                && args.Any(a => a.Contains("feat/card-task", StringComparison.Ordinal)))
                await PauseAsync();
        };

        if (cut == "resume")
        {
            await using var scope = h.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            ProbeModel.ReportLoadedModel(db);
            var service = scope.ServiceProvider.GetRequiredService<TaskWorktreeRetirementService>();
            var release = await db.TaskWorktreeRetirements.SingleOrDefaultAsync(r => r.TaskId == taskId && r.Active);
            if (release is null)
            {
                var approval = await WorktreeRetirementCrashWorker.ReadReleaseAsync(h, db);
                await service.ReleaseAsync(taskId, approval, new AgentTaskService.Caller(null, null, ""), CancellationToken.None);
                release = await db.TaskWorktreeRetirements.SingleAsync(r => r.TaskId == taskId && r.Active);
            }

            await service.TryRetireAsync(release, null, CancellationToken.None);
            await File.WriteAllTextAsync(ready + ".resume-trace.json", System.Text.Json.JsonSerializer.Serialize(h.Fixture.Git.Trace));
            return;
        }

        await using (var scope = h.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            ProbeModel.ReportLoadedModel(db);
            var service = scope.ServiceProvider.GetRequiredService<TaskWorktreeRetirementService>();
            var body = releaseBody ?? throw new InvalidOperationException("Missing retirement release request");
            if (cut.StartsWith("release-", StringComparison.Ordinal))
            {
                await service.ReleaseAsync(taskId, body, new AgentTaskService.Caller(null, null, ""), CancellationToken.None);
            }
            else if (cut == "run-projection")
            {
                var release = await service.ReleaseAsync(taskId, body, new AgentTaskService.Caller(null, null, ""), CancellationToken.None);
                var row = await db.TaskWorktreeRetirements.SingleAsync(r => r.Id == release.Id);
                await service.TryRetireAsync(row, null, CancellationToken.None);
                var sweep = new WorktreeResidueSweepService(
                    new WorktreeResidueSweepStore(db), new EfUnitOfWork(db),
                    scope.ServiceProvider.GetRequiredService<IWorktreeManager>(),
                    Options.Create(new WorktreeResidueSettings { Execute = true, MinSettledMinutes = 0, MaxActionsPerRun = 25 }),
                    Options.Create(new GitSettings { WorktreeBasePath = Path.Combine(h.Fixture.Root, "trees") }),
                    TimeProvider.System,
                    NullLogger<WorktreeResidueSweepService>.Instance,
                    service);
                await sweep.RunAsync(CancellationToken.None);
            }
            else
            {
                var release = await service.ReleaseAsync(taskId, body, new AgentTaskService.Caller(null, null, ""), CancellationToken.None);
                var row = await db.TaskWorktreeRetirements.SingleAsync(r => r.Id == release.Id);
                await service.TryRetireAsync(row, null, CancellationToken.None);
            }
        }

        throw new InvalidOperationException("Crash boundary was not reached: " + cut);
    }

    public AppDbContext CreateContext() => new(CreateContextOptions());

    private DbContextOptions<AppDbContext> CreateContextOptions()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>(
            TestDbFixture.CreateDbContextOptions(Schema.ConnectionString)).AddInterceptors(
            Fault, new TransactionFault(Fault), RetirementCut, new RetirementTransactionPause(RetirementCut));
        if (_retirementWorkerModel is not null) options.UseModel(_retirementWorkerModel);
        if (LandCutInterceptor is not null) options.AddInterceptors(LandCutInterceptor);
        if (CommandInterceptor is not null) options.AddInterceptors(CommandInterceptor);
        if (TransactionInterceptor is not null) options.AddInterceptors(TransactionInterceptor);
        return options.Options;
    }

    public Task<LandRunResult> RunAsync() => RunAsync(CancellationToken.None);

    public async Task<LandRunResult> RunAsync(CancellationToken ct)
    {
        await using var scope = Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await Fixture.CaptureAsync("before_service");
        try
        {
            await using var observer = CreateContext();
            var task = await observer.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == Fixture.TaskId);
            if (task.LandRequestedAt is null && task.ActiveLandingId is null)
            {
                var prior = Events;
                Events = new MockEventBus();
                try { await RequestAsync(filter: task.LandVerifyFilter); }
                finally { Events = prior; }
            }
            try
            {
                return await CreateLand(db, scope.ServiceProvider).RunAsync(Fixture.TaskId, null, ct);
            }
            finally
            {
                Queue.TryDequeue(out _);
                Queue.Release(Fixture.TaskId);
            }
        }
        finally
        {
            await Fixture.CaptureAsync("after_service");
            if (LandingEvidence.Enabled)
            {
                await using var observer = CreateContext();
                var operations = await observer.AgentTaskLandings.AsNoTracking().Where(o => o.TaskId == Fixture.TaskId).ToListAsync();
                var events = await observer.AgentTaskEvents.AsNoTracking().Where(e => e.AgentTaskId == Fixture.TaskId).ToListAsync();
                var task = await observer.AgentTasks.AsNoTracking().Where(t => t.Id == Fixture.TaskId)
                    .Select(t => new { t.Id, t.ActiveLandingId, t.RepoPath, t.WorktreePath, t.WorktreeBranch, t.MergeTargetRef,
                        t.Status, t.LandAttempt, t.LandRequestedAt, t.LandStartedAt, t.LandVerifyFilter }).SingleOrDefaultAsync();
                var stages = await observer.StageOutcomes.AsNoTracking().Where(o => o.SubjectTaskId == Fixture.TaskId).ToListAsync();
                LandingEvidence.Write(Fixture.TaskId, "committed_after_service", new { task, operations, events, stages });
            }
        }
    }

    public async Task FailAsync(Exception error)
    {
        await using var scope = Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await CreateLand(db, scope.ServiceProvider).FailAsync(Fixture.TaskId, error, CancellationToken.None);
    }

    private AgentTaskLandService CreateLand(AppDbContext db, IServiceProvider services)
    {
        CurrentLandContext = db;
        var tasks = new AgentTaskService(new AgentTaskStore(db), new DelegationWorkspaceResolver(NullLogger<DelegationWorkspaceResolver>.Instance),
            Options.Create(new DelegationSettings { MaxTasksPerRoot = 40, MaxDepth = 5 }), Events,
            new RecordingSessionStopper(), Clock, NullLogger<AgentTaskService>.Instance);
        return new AgentTaskLandService(new AgentTaskLandStore(db), new EfUnitOfWork(db), new EfRowLocks(db), new EfSetBasedWriter(db), services.GetRequiredService<DelegationWorktreeService>(),
            tasks, Queue, Messages!, Events, Clock,
            Options.Create(LandSettings), Logger,
            services.GetRequiredService<AgentTaskLandingProtocol>(),
            Services.GetRequiredService<IRepositoryMutationLease>(), GitOverride ?? Fixture.Git, Boundary,
            gitSettings: Options.Create(LandGitSettings),
            leaseWaiters: Services.GetService<RepositoryLeaseWaiters>(), residue: services.GetService<IOptions<WorktreeResidueSettings>>());
    }

    public async Task<LandRequestResult> RequestAsync(string? filter = null, string? expectedSourceSha = null,
        Guid? reviewEvidenceId = null, bool recoverReviewedSource = false, Guid? adoptFromTaskId = null,
        bool ignoreKnownBrokenTarget = false)
    {
        if (expectedSourceSha is null)
        {
            await using var published = CreateContext();
            var task = await published.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == Fixture.TaskId);
            if (task.LandRequestedAt is null)
            {
                var op = await published.AgentTaskLandings.AsNoTracking()
                    .SingleOrDefaultAsync(o => o.TaskId == Fixture.TaskId && o.Active);
                expectedSourceSha = op is not null && new AgentTaskLandingState().HasPublication(op)
                    ? op.OriginalSourceSha
                    : Directory.Exists(Fixture.Source)
                        ? (await Fixture.RequiredAsync(Fixture.Source, "rev-parse", "HEAD")).Trim()
                        : Fixture.SeedSha;
            }
        }
        await using var scope = Services.CreateAsyncScope();
        return await CreateLand(scope.ServiceProvider.GetRequiredService<AppDbContext>(), scope.ServiceProvider)
            .RequestAsync(Fixture.TaskId, new LandAgentTaskRequest(filter, expectedSourceSha, reviewEvidenceId,
                adoptFromTaskId, recoverReviewedSource, ignoreKnownBrokenTarget),
                CancellationToken.None);
    }

    public async Task SweepAsync()
    {
        await using var scope = Services.CreateAsyncScope();
        await CreateLand(scope.ServiceProvider.GetRequiredService<AppDbContext>(), scope.ServiceProvider)
            .SweepAsync(CancellationToken.None);
    }

    public async Task<LandRequestResult> RequestCleanupRetryAsync(Guid operationId, Guid? sweepRunId = null)
    {
        await using var scope = Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (sweepRunId is Guid runId)
        {
            // C459_RunIntentPrecedesEnqueue starts at the publication lane, after selection.
            var store = new WorktreeResidueSweepStore(db);
            var key = PublicationLanePolicy.CursorKey(operationId);
            await store.EnsureCursorsAsync([key], default);
            var admission = new WorktreeResidueAdmission(store, new EfUnitOfWork(db), Clock);
            var row = new WorktreeResidueRunCandidate
            {
                Id = Guid.NewGuid(), RunId = runId, Lane = nameof(WorktreeResidueLane.Publication),
                TaskId = Fixture.TaskId, LandingOperationId = operationId, EvaluatedAt = Clock.GetUtcNow().UtcDateTime
            };
            if (await admission.AcceptAsync(row, key, default) is { } reason) throw new InvalidOperationException(reason);
        }
        return await CreateLand(db, scope.ServiceProvider)
            .RequestCleanupRetryAsync(Fixture.TaskId, operationId, sweepRunId, CancellationToken.None);
    }

    public async Task<LandRunResult> RunQueuedAsync(string? filter = null)
    {
        if (!Queue.TryDequeue(out var request) || request.TaskId != Fixture.TaskId
            || filter is not null && request.VerifyFilter != filter)
            throw new InvalidOperationException("Expected exact fixture task/filter queue claim");
        try
        {
            await using var scope = Services.CreateAsyncScope();
            return await CreateLand(scope.ServiceProvider.GetRequiredService<AppDbContext>(), scope.ServiceProvider)
                .RunRequestAsync(request.TaskId, request.RequestId, request.VerifyFilter, CancellationToken.None);
        }
        finally { Queue.Release(request.TaskId); }
    }

    public async Task FailQueuedInSameScopeAsync()
    {
        if (!Queue.TryDequeue(out var request) || request.TaskId != Fixture.TaskId)
            throw new InvalidOperationException("Expected exact fixture queue claim");
        try
        {
            await using var scope = Services.CreateAsyncScope();
            var service = CreateLand(scope.ServiceProvider.GetRequiredService<AppDbContext>(), scope.ServiceProvider);
            try { await service.RunRequestAsync(request.TaskId, request.RequestId, request.VerifyFilter, CancellationToken.None); }
            catch (DbUpdateConcurrencyException error)
            {
                await service.FailRequestAsync(request.TaskId, request.RequestId, error, CancellationToken.None);
                return;
            }
            throw new InvalidOperationException("Expected the fixture's real concurrency failure");
        }
        finally { Queue.Release(request.TaskId); }
    }

    public async Task<LandRunResult> RunRequestAsync(Guid requestId, CancellationToken ct = default)
    {
        await using var scope = Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var request = await db.AgentTaskLandRequests.AsNoTracking().SingleAsync(r => r.Id == requestId, ct);
        return await CreateLand(db, scope.ServiceProvider).RunRequestAsync(Fixture.TaskId, requestId, request.VerifyFilter, ct);
    }

    public async Task RepostAsync()
    {
        await using var scope = Services.CreateAsyncScope();
        await using var db = CreateContext();
        await RequestAsync();
    }

    public async Task<AgentTaskLanding?> OperationAsync()
    {
        await using var db = CreateContext();
        return await db.AgentTaskLandings.AsNoTracking().Where(o => o.TaskId == Fixture.TaskId && o.Active).SingleOrDefaultAsync();
    }

    public async Task SetRoleAsync(AgentTaskRole role, string? mergeTarget)
    {
        await using var db = CreateContext();
        var task = await db.AgentTasks.SingleAsync(t => t.Id == Fixture.TaskId);
        task.Role = role;
        task.MergeTargetRef = mergeTarget;
        await db.SaveChangesAsync();
    }

    public async Task<string> AddDocsOnlySourceAsync()
    {
        Directory.CreateDirectory(Path.Combine(Fixture.Source, "docs"));
        await File.WriteAllTextAsync(Path.Combine(Fixture.Source, "docs", "note.md"), "owned docs\n");
        await Fixture.RequiredAsync(Fixture.Source, "add", ".");
        await Fixture.RequiredAsync(Fixture.Source, "commit", "-m", "docs only");
        return (await Fixture.RequiredAsync(Fixture.Source, "rev-parse", "HEAD")).Trim();
    }

    public async Task<string> AddSourceAsync()
    {
        await File.WriteAllTextAsync(Path.Combine(Fixture.Source, "feature.txt"), "valuable feature\n");
        await Fixture.RequiredAsync(Fixture.Source, "add", ".");
        await Fixture.RequiredAsync(Fixture.Source, "commit", "-m", "feature");
        return (await Fixture.RequiredAsync(Fixture.Source, "rev-parse", "HEAD")).Trim();
    }

    public async ValueTask DisposeAsync()
    {
        using var span = TestTrace.ChunkSpan("LandingSafetyHarness dispose");
        if (Services is not null) await Services.DisposeAsync();
        if (Schema is not null) await Schema.DisposeAsync();
        await Fixture.DisposeAsync();
    }

    internal sealed class ControlledVerifier : ILandingVerifier
    {
        public Func<Task>? Barrier { get; set; }
        public bool Passed { get; set; } = true;
        public int Calls { get; internal set; }
        public List<(string Worktree, string? Filter)> Invocations { get; } = [];
        public async Task<LandingVerification> VerifyAsync(string worktree, string? filter, CancellationToken ct)
        {
            Calls++;
            Invocations.Add((worktree, filter));
            if (Barrier is not null) await Barrier();
            return new(Passed, "fixture verification");
        }
    }

    internal sealed class RetirementCutInterceptor : SaveChangesInterceptor
    {
        public string? Cut { get; set; }
        public Func<Task>? Pause { get; set; }
        internal bool PauseOnCommit { get; set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData data, InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (Pause is null || string.IsNullOrWhiteSpace(Cut) || data.Context is null)
                return result;
            var ctx = data.Context;
            if (Cut == "release-before" && ctx.ChangeTracker.Entries<TaskWorktreeRetirement>().Any(e => e.State == EntityState.Added))
                await Pause();
            if (Cut == "claim-before" && ctx.ChangeTracker.Entries<WorkspaceUseReservation>().Any(e =>
                    e.State == EntityState.Added && e.Entity.Kind == WorkspaceReservationKind.Retirement))
                await Pause();
            if (Cut == "intent-before" && ctx.ChangeTracker.Entries<TaskWorktreeRetirementAttempt>().Any(e =>
                    e.Entity.CommandIntentId is not null
                    && (e.State == EntityState.Added || e.Property(a => a.CommandIntentId).IsModified)))
                await Pause();
            if (Cut == "terminal-before" && ctx.ChangeTracker.Entries<TaskWorktreeRetirement>().Any(e =>
                    e.State != EntityState.Unchanged && e.Entity.State == WorktreeRetirementState.Complete))
                await Pause();
            PauseOnCommit = Cut switch
            {
                "release-after" => ctx.ChangeTracker.Entries<TaskWorktreeRetirement>().Any(e => e.State == EntityState.Added),
                "claim-after" => ctx.ChangeTracker.Entries<WorkspaceUseReservation>().Any(e =>
                    e.State == EntityState.Added && e.Entity.Kind == WorkspaceReservationKind.Retirement),
                "intent-after" => ctx.ChangeTracker.Entries<TaskWorktreeRetirementAttempt>().Any(e =>
                    e.Entity.CommandIntentId is not null
                    && (e.State == EntityState.Added || e.Property(a => a.CommandIntentId).IsModified)),
                "directory-result" => ctx.ChangeTracker.Entries<TaskWorktreeRetirementAttempt>().Any(e =>
                    e.Entity.DirectoryRemoved == true && (e.State == EntityState.Added || e.Property(a => a.DirectoryRemoved).IsModified)),
                "registration-result" => ctx.ChangeTracker.Entries<TaskWorktreeRetirementAttempt>().Any(e =>
                    e.Entity.RegistrationRemoved == true && (e.State == EntityState.Added || e.Property(a => a.RegistrationRemoved).IsModified)),
                "terminal-after" => ctx.ChangeTracker.Entries<TaskWorktreeRetirement>().Any(e =>
                    e.State != EntityState.Unchanged && e.Entity.State == WorktreeRetirementState.Complete),
                "run-projection" => ctx.ChangeTracker.Entries<WorktreeResidueRunCandidate>().Any(e => e.State == EntityState.Added),
                _ => false,
            };
            return result;
        }

        public override async ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData data, int result, CancellationToken ct = default)
        {
            if (PauseOnCommit && Pause is not null && data.Context?.Database.CurrentTransaction is null)
                await Pause();
            return result;
        }
    }

    private sealed class RetirementTransactionPause(RetirementCutInterceptor cuts) : DbTransactionInterceptor
    {
        public override async Task TransactionCommittedAsync(
            System.Data.Common.DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (cuts.PauseOnCommit && cuts.Pause is not null)
                await cuts.Pause();
        }
    }

    internal sealed class SaveFault : SaveChangesInterceptor
    {
        public LandPhase? Phase { get; set; }
        public LandSourceResolutionState? RequestResolution { get; set; }
        public Func<AgentTaskLanding, bool>? Matches { get; set; }
        public string? TerminalCut { get; set; }
        public AgentTaskEventType? EventKind { get; set; }
        public bool AfterCommit { get; set; }
        public bool AfterSave { get; set; }
        public Func<DbContext, Task>? AfterSaveAcknowledged { get; set; }
        public bool Triggered { get; private set; }
        public Func<LandPhase, Task>? AfterAcknowledged { get; set; }
        private bool _armed;
        internal bool AwaitingCommit { get; set; }
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData data,
            InterceptionResult<int> result, CancellationToken ct = default)
        {
            _armed = !Triggered && (RequestResolution is { } resolution
                ? data.Context!.ChangeTracker.Entries<AgentTaskLandRequest>()
                    .Any(e => e.State != EntityState.Unchanged && e.Entity.SourceResolutionState == resolution)
                : TerminalCut is not null
                ? data.Context!.ChangeTracker.Entries<AgentTaskEvent>().Any(e => e.State == EntityState.Added && (EventKind is null ? e.Entity.IsLandTerminal : e.Entity.Type == EventKind))
                : data.Context!.ChangeTracker.Entries<AgentTaskLanding>()
                .Any(e => e.State != EntityState.Unchanged
                    && (Phase is not null && e.Entity.Phase == Phase || Matches?.Invoke(e.Entity) == true)));
            if (_armed && (TerminalCut == "before-save" || TerminalCut is null && !AfterCommit && !AfterSave && RequestResolution is null
                || RequestResolution is not null && !AfterCommit && !AfterSave)) { Triggered = true; throw new InjectedSaveFailure(); }
            return ValueTask.FromResult(result);
        }
        public override async ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData data, int result, CancellationToken ct = default)
        {
            if (AfterSaveAcknowledged is not null) await AfterSaveAcknowledged(data.Context!);
            if (_armed && (AfterSave || TerminalCut == "after-save")) { Triggered = true; throw new InjectedSaveFailure(); }
            if (_armed && TerminalCut is "commit" or "after-commit") AwaitingCommit = true;
            if (_armed && AfterCommit)
                AwaitingCommit = true;
            if (data.Context!.Database.CurrentTransaction is null) await AcknowledgedAsync(data.Context);
            return result;
        }
        internal async Task AcknowledgedAsync(DbContext? context)
        {
            if (AfterAcknowledged is not null && context is not null)
                foreach (var entry in context.ChangeTracker.Entries<AgentTaskLanding>())
                    await AfterAcknowledged(entry.Entity.Phase);
        }
        internal void Committed()
        {
            if (!AwaitingCommit) return;
            AwaitingCommit = false;
            Triggered = true;
            throw new InjectedSaveFailure();
        }
        internal void Committing()
        {
            if (AwaitingCommit && TerminalCut == "commit")
            { AwaitingCommit = false; Triggered = true; throw new InjectedSaveFailure(); }
        }
    }

    private sealed class TransactionFault(SaveFault fault) : DbTransactionInterceptor
    {
        public override ValueTask<InterceptionResult> TransactionCommittingAsync(System.Data.Common.DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        { fault.Committing(); return ValueTask.FromResult(result); }
        public override async Task TransactionCommittedAsync(System.Data.Common.DbTransaction transaction,
            TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        { fault.Committed(); await fault.AcknowledgedAsync(eventData.Context); }
    }

    internal sealed class InjectedSaveFailure : Exception;
}
