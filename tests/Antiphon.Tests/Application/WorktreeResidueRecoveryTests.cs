using System.Diagnostics;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class WorktreeResidueRecoveryTests
{
    [Test]
    public async Task C459_SpentSlotSurvivesRestart()
    {
        await using var h = await SettledRemovalHarness.CreateAsync(namedLeaf: true);
        await using var scope = h.Host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var service = scope.ServiceProvider.GetRequiredService<TaskWorktreeRetirementService>();
        var task = await db.AgentTasks.SingleAsync(t => t.Id == h.Host.Fixture.TaskId);
        var body = WorktreeRetirementCrashWorker.ReleaseBody(task, h.SourceSha);
        var released = await service.ReleaseAsync(task.Id, body, Operator, CancellationToken.None);
        var heldPath = Path.Combine(h.NamedWorktree, "held.bin");
        await using (var held = new FileStream(heldPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            var row = await db.TaskWorktreeRetirements.SingleAsync(r => r.Id == released.Id);
            var first = await service.TryRetireAsync(row, null, CancellationToken.None);
            first.IsClean.ShouldBeFalse();
            await db.Entry(row).ReloadAsync();
            row.CommandIntentId.ShouldNotBeNull();
            Directory.Exists(h.NamedWorktree).ShouldBeTrue();
        }

        h.Host.Fixture.Git.Trace.Clear();
        await using var restarted = h.Host.CreateContext();
        var restartedService = RestartRetirement(h, restarted);
        var again = await restarted.TaskWorktreeRetirements.SingleAsync(r => r.Id == released.Id);
        var second = await restartedService.TryRetireAsync(again, null, CancellationToken.None);
        var removeCallsForAttempt = h.RemoveCalls;
        removeCallsForAttempt.ShouldBeLessThanOrEqualTo(1);
        second.IsClean.ShouldBeFalse();
        (await restarted.TaskWorktreeRetirementAttempts.AsNoTracking()
            .Where(a => a.RetirementId == released.Id)
            .OrderByDescending(a => a.AttemptNumber)
            .FirstAsync()).CommandIntentId.ShouldNotBeNull();
    }

    [Test]
    public async Task C459_ClaimCommittedBeforeIo()
    {
        await using var h = await SettledRemovalHarness.CreateAsync(namedLeaf: true);
        var mutationSeen = false;
        Guid retirementId = Guid.Empty;
        h.Host.Fixture.Git.BeforeCommand = async (_, args) =>
        {
            if (args.Contains("worktree") && args.Contains("remove"))
            {
                await using var observer = h.Host.CreateContext();
                mutationSeen = await observer.WorkspaceUseReservations.AsNoTracking()
                    .AnyAsync(r => r.RetirementId == retirementId && r.Active && r.Kind == WorkspaceReservationKind.Retirement);
            }

            return null;
        };
        await using var scope = h.Host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var service = scope.ServiceProvider.GetRequiredService<TaskWorktreeRetirementService>();
        var task = await db.AgentTasks.SingleAsync(t => t.Id == h.Host.Fixture.TaskId);
        var released = await service.ReleaseAsync(task.Id, WorktreeRetirementCrashWorker.ReleaseBody(task, h.SourceSha), Operator, CancellationToken.None);
        retirementId = released.Id;
        var row = await db.TaskWorktreeRetirements.SingleAsync(r => r.Id == released.Id);
        await service.TryRetireAsync(row, null, CancellationToken.None);
        var committedClaimAtMutation = mutationSeen;
        committedClaimAtMutation.ShouldBeTrue();
    }

    [Test]
    public async Task C459_IntentCommittedBeforeGit()
    {
        await using var h = await SettledRemovalHarness.CreateAsync(namedLeaf: true);
        Guid? committedCommandIdAtRemove = null;
        Guid retirementId = Guid.Empty;
        h.Host.Fixture.Git.BeforeCommand = async (_, args) =>
        {
            if (args.Contains("worktree") && args.Contains("remove"))
            {
                await using var observer = h.Host.CreateContext();
                committedCommandIdAtRemove = await observer.TaskWorktreeRetirementAttempts.AsNoTracking()
                    .Where(a => a.RetirementId == retirementId)
                    .Select(a => a.CommandIntentId)
                    .SingleOrDefaultAsync();
            }

            return null;
        };
        await using var scope = h.Host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var service = scope.ServiceProvider.GetRequiredService<TaskWorktreeRetirementService>();
        var task = await db.AgentTasks.SingleAsync(t => t.Id == h.Host.Fixture.TaskId);
        var released = await service.ReleaseAsync(task.Id, WorktreeRetirementCrashWorker.ReleaseBody(task, h.SourceSha), Operator, CancellationToken.None);
        retirementId = released.Id;
        var row = await db.TaskWorktreeRetirements.SingleAsync(r => r.Id == released.Id);
        await service.TryRetireAsync(row, null, CancellationToken.None);
        committedCommandIdAtRemove.ShouldNotBeNull();
    }

    [Test]
    public async Task C459_ComponentsAreIndependent()
    {
        await using var h = await SettledRemovalHarness.CreateAsync();
        h.Host.Fixture.Git.BeforeCommand = (_, args) =>
            Task.FromResult(args[0] == "update-ref" && args.Contains("-d")
                ? new LandingGitResult(128, "", "branch_cas_failed")
                : null);
        var result = await h.RemoveAsync();
        var complete = result.IsClean;
        complete.ShouldBeFalse();
        result.DirectoryGone.ShouldBeTrue();
        result.BranchDeleted.ShouldBeFalse();
        (await h.Host.Fixture.RequiredAsync(h.Host.Fixture.Repository, "rev-parse", h.Host.Fixture.SourceRef)).Trim()
            .ShouldBe(h.SourceSha);
    }

    [Test]
    public async Task C459_OutageKeepsFence()
    {
        await using var h = await SettledRemovalHarness.CreateAsync(namedLeaf: true);
        using var cts = new CancellationTokenSource();
        h.Host.Fixture.Git.BeforeCommand = (_, args) =>
        {
            if (args.Contains("worktree") && args.Contains("remove"))
                cts.Cancel();
            return Task.FromResult<LandingGitResult?>(null);
        };
        await using var scope = h.Host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var service = scope.ServiceProvider.GetRequiredService<TaskWorktreeRetirementService>();
        var task = await db.AgentTasks.SingleAsync(t => t.Id == h.Host.Fixture.TaskId);
        var released = await service.ReleaseAsync(task.Id, WorktreeRetirementCrashWorker.ReleaseBody(task, h.SourceSha), Operator, CancellationToken.None);
        var row = await db.TaskWorktreeRetirements.SingleAsync(r => r.Id == released.Id);
        try { await service.TryRetireAsync(row, null, cts.Token); }
        catch (OperationCanceledException) { }

        await using var observer = h.Host.CreateContext();
        var fencePresent = await observer.WorkspaceUseReservations.AnyAsync(r =>
            r.RetirementId == released.Id && r.Active);
        fencePresent.ShouldBeTrue();
        Directory.Exists(h.NamedWorktree).ShouldBeTrue();
    }

    [Test]
    public async Task C459_RunIntentPrecedesEnqueue()
    {
        await using var h = new LandingSafetyHarness();
        await h.InitializeAsync();
        await h.AddSourceAsync();
        await h.RunAsync();
        Guid runId;
        Guid operationId;
        await using (var db = h.CreateContext())
        {
            var op = await db.AgentTaskLandings.SingleAsync(o => o.TaskId == h.Fixture.TaskId && o.Active);
            op.Cleanup = LandCleanupStatus.Pending;
            var run = new WorktreeResidueRun
            {
                Id = Guid.NewGuid(), StartedAt = DateTime.UtcNow, Execute = true, Preview = false, ActionBudget = 25,
            };
            db.WorktreeResidueRuns.Add(run);
            await db.SaveChangesAsync();
            runId = run.Id;
            operationId = op.Id;
        }

        Guid? committed = null;
        h.Boundary = new EnqueueObserver(id =>
        {
            h.Queue.IsActive(h.Fixture.TaskId).ShouldBeFalse();
            using var observer = h.CreateContext();
            committed = (from visit in observer.WorktreeResidueRunCandidates
                         join request in observer.AgentTaskLandRequests on visit.LandRequestId equals request.Id
                         where visit.RunId == runId && visit.AcceptedAt != null && request.Id == id
                             && request.SweepRunId == runId && request.IsPending && request.TaskId == h.Fixture.TaskId
                             && request.RequiredLandingOperationId == operationId
                         select request.Id).Single();
        });
        var result = await h.RequestCleanupRetryAsync(operationId, runId);
        committed.ShouldBe(result.RequestId);
        h.Queue.TryDequeue(out var queued).ShouldBeTrue();
        queued.RequestId.ShouldBe(result.RequestId);
        h.Queue.Release(queued);
    }

    private sealed class EnqueueObserver(Action<Guid> observe) : LandDeliveryBoundary
    {
        public override bool DropWakeup(string boundary, Guid identity)
        {
            if (boundary == "land-request") observe(identity);
            return false;
        }
    }

    [Test]
    public async Task C459_IncompletePinsRetained()
    {
        await using var h = await SettledRemovalHarness.CreateAsync();
        await h.Host.Fixture.Git.PinRetirementAsync(h.Host.Fixture.Repository, h.RetirementId, "source", h.SourceSha, CancellationToken.None);
        h.Host.Fixture.Git.BeforeCommand = (_, args) =>
            Task.FromResult(args[0] == "update-ref" && args.Contains("-d") && args.Any(a => a.Contains("feat/card-task"))
                ? new LandingGitResult(128, "", "branch_failed")
                : null);
        await h.RemoveAsync();
        var pin = await h.Host.Fixture.RequiredAsync(h.Host.Fixture.Repository, "show-ref", "--verify", "--hash",
            LandingGit.RetirementPrefix(h.RetirementId) + "source");
        var allRequiredPinsPresent = pin.Trim() == h.SourceSha;
        allRequiredPinsPresent.ShouldBeTrue();
    }

    [Test]
    public async Task C459_PinRetirementUsesCas()
    {
        await using var h = await SettledRemovalHarness.CreateAsync();
        await h.Host.Fixture.Git.PinRetirementAsync(h.Host.Fixture.Repository, h.RetirementId, "source", h.SourceSha, CancellationToken.None);
        await h.Host.Fixture.RequiredAsync(h.Host.Fixture.Repository, "commit", "--allow-empty", "-m", "moved-pin");
        var concurrentSha = (await h.Host.Fixture.RequiredAsync(h.Host.Fixture.Repository, "rev-parse", "HEAD")).Trim();
        var pinRef = LandingGit.RetirementPrefix(h.RetirementId) + "source";
        await h.Host.Fixture.RequiredAsync(h.Host.Fixture.Repository, "update-ref", pinRef, concurrentSha);
        var deleted = await h.Host.Fixture.Git.DeleteRetirementPinAsync(h.Host.Fixture.Repository, h.RetirementId, "source", h.SourceSha, CancellationToken.None);
        deleted.Succeeded.ShouldBeFalse();
        var changedPinSha = (await h.Host.Fixture.RequiredAsync(h.Host.Fixture.Repository, "rev-parse", pinRef)).Trim();
        changedPinSha.ShouldBe(concurrentSha);
    }

    [Test]
    public async Task C459_TerminalProjectionRecovers()
    {
        await using var h = await SettledRemovalHarness.CreateAsync(namedLeaf: true);
        await using var scope = h.Host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var service = scope.ServiceProvider.GetRequiredService<TaskWorktreeRetirementService>();
        var task = await db.AgentTasks.SingleAsync(t => t.Id == h.Host.Fixture.TaskId);
        var released = await service.ReleaseAsync(task.Id, WorktreeRetirementCrashWorker.ReleaseBody(task, h.SourceSha), Operator, CancellationToken.None);
        var row = await db.TaskWorktreeRetirements.SingleAsync(r => r.Id == released.Id);
        (await service.TryRetireAsync(row, null, CancellationToken.None)).IsClean.ShouldBeTrue();

        var runId = Guid.NewGuid();
        db.WorktreeResidueRuns.Add(new WorktreeResidueRun
        {
            Id = runId, StartedAt = DateTime.UtcNow, Execute = true, Preview = false, ActionBudget = 25,
        });
        await db.SaveChangesAsync();

        await using var restarted = h.Host.CreateContext();
        var sweep = new WorktreeResidueSweepService(
            new WorktreeResidueSweepStore(restarted), new EfUnitOfWork(restarted),
            h.Host.Services.GetRequiredService<Antiphon.Server.Application.Interfaces.IWorktreeManager>(),
            Options.Create(new WorktreeResidueSettings { Execute = false, MaxActionsPerRun = 25 }),
            Options.Create(new GitSettings { WorktreeBasePath = Path.Combine(h.Host.Fixture.Root, "trees") }),
            TimeProvider.System,
            NullLogger<WorktreeResidueSweepService>.Instance,
            RestartRetirement(h, restarted));
        var dto = await sweep.PreviewAsync(null, null, CancellationToken.None);
        var fetchedCandidateTerminalOutcome = dto.Rows.Single(c => c.TaskId == h.Host.Fixture.TaskId).Outcome;
        fetchedCandidateTerminalOutcome.ShouldBe(nameof(WorktreeResidueCandidateOutcome.Removed));
    }

    [Test]
    [Timeout(180_000)]
    [Arguments("release-before")]
    [Arguments("release-after")]
    [Arguments("claim-before")]
    [Arguments("claim-after")]
    [Arguments("intent-before")]
    [Arguments("intent-after")]
    [Arguments("git-exit")]
    [Arguments("directory-result")]
    [Arguments("registration-result")]
    [Arguments("branch-cas")]
    [Arguments("terminal-before")]
    [Arguments("terminal-after")]
    [Arguments("run-projection")]
    public async Task C459_WorkerDeathAtEveryRetirementHandoff(string cut)
    {
        await using var h = await SettledRemovalHarness.CreateCrashFixtureAsync();
        var ready = Path.Combine(h.Fixture.Root, "worker-ready.json");
        var namedWorktree = SettledRemovalHarness.NamedWorktreePath(h);
        AssertRetirementAdmission(h, cut, ready);
        // Check the stage and model parity before either child starts.
        var stagedModel = ProbeGeneratedModel.RequireStagedArtifact();
        var modelWitness = ProbeModel.LoadedModelLabel + ProbeModel.ReadModuleVersionId(stagedModel);
        var useCompiledModel = await WorktreeRetirementCrashWorker.PrepareCompiledModelAsync();
        useCompiledModel.ShouldBeTrue("the retirement worker must use the verified staged model");
        // Prepare the operator's release request on the fixture's warm context. The
        // worker still checks the revision and all release conditions against the store.
        ReleaseWorktreeRetirementRequest releaseBody;
        await using (var db = h.CreateContext())
            releaseBody = await WorktreeRetirementCrashWorker.ReadReleaseAsync(h, db);
        var request = new WorktreeRetirementCrashWorker.Request(h.Fixture.Root, h.Fixture.TaskId, cut, ready, releaseBody);
        await using var worker = StartRetirementWorker(h, request, useCompiledModel);
        try
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            CrashWorkerProcess.ReadyView observed;
            try
            {
                observed = await CrashWorkerProcess.ObserveAsync(worker.Process, ready, cut, budget.Token);
            }
            catch (OperationCanceledException)
            {
                var diagnostic = worker.Process.HasExited ? await worker.Stderr : "required crash cut not reached";
                throw new TimeoutException(diagnostic);
            }

            observed.Outcome.ShouldBe("accepted", observed.Error);
            await using var observer = h.CreateContext();
            var retirements = await observer.TaskWorktreeRetirements.AsNoTracking()
                .Where(r => r.TaskId == h.Fixture.TaskId).ToListAsync();
            if (cut.EndsWith("-before", StringComparison.Ordinal) && cut.StartsWith("release-", StringComparison.Ordinal))
                retirements.ShouldBeEmpty();
            else if (cut != "release-before")
                retirements.ShouldHaveSingleItem();

            if (cut is "claim-after" or "intent-after" or "git-exit" or "directory-result" or "registration-result"
                or "branch-cas" or "terminal-after" or "run-projection")
            {
                (await observer.WorkspaceUseReservations.AsNoTracking()
                    .AnyAsync(r => r.TaskId == h.Fixture.TaskId && r.Active)).ShouldBeTrue();
            }

            if (cut is "intent-after" or "git-exit" or "directory-result" or "registration-result" or "branch-cas"
                or "terminal-after")
            {
                (await observer.TaskWorktreeRetirementAttempts.AsNoTracking()
                    .AnyAsync(a => a.CommandIntentId != null)).ShouldBeTrue();
            }

            if (cut is "directory-result" or "registration-result" or "terminal-after")
            {
                var attempt = await observer.TaskWorktreeRetirementAttempts.AsNoTracking()
                    .Where(a => a.RetirementId == retirements[0].Id)
                    .OrderByDescending(a => a.AttemptNumber)
                    .FirstAsync();
                if (cut == "directory-result")
                    attempt.DirectoryRemoved.ShouldBe(true, "retirement-durable-handoff");
                else if (cut is "registration-result" or "terminal-after")
                    attempt.DirectoryRemoved.ShouldBe(true);
                if (cut is "registration-result" or "terminal-after")
                    attempt.RegistrationRemoved.ShouldBe(true);
            }

            if (cut == "run-projection")
            {
                (await observer.WorktreeResidueRunCandidates.CountAsync(c => c.TaskId == h.Fixture.TaskId))
                    .ShouldBeGreaterThan(0);
            }

            worker.Process.Kill(entireProcessTree: false);
            await worker.Process.WaitForExitAsync();
            (await worker.Stderr).ShouldContain(modelWitness);

            var resumeReady = Path.Combine(h.Fixture.Root, "worker-ready-resume.json");
            var resumeRequest = new WorktreeRetirementCrashWorker.Request(
                h.Fixture.Root, h.Fixture.TaskId, "resume", resumeReady);
            var resumeJson = System.Text.Json.JsonSerializer.Serialize(resumeRequest);
            System.Text.Json.JsonDocument.Parse(resumeJson).RootElement.GetProperty("Cut").GetString()
                .ShouldBe("resume", "worker-typed-resume");
            await using var resumed = StartRetirementWorker(h, resumeRequest, useCompiledModel, resumeJson);
            try
            {
                using var resumeBudget = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                await resumed.Process.WaitForExitAsync(resumeBudget.Token);
                resumed.Process.ExitCode.ShouldBe(0, await resumed.Stderr);
                (await resumed.Stderr).ShouldContain(modelWitness);
            }
            finally
            {
                if (!resumed.Process.HasExited) resumed.Process.Kill(entireProcessTree: true);
                await resumed.Process.WaitForExitAsync();
                await Task.WhenAll(resumed.Stdout, resumed.Stderr);
            }

            await using var recovered = h.CreateContext();
            var final = await recovered.TaskWorktreeRetirements.AsNoTracking()
                .SingleAsync(r => r.TaskId == h.Fixture.TaskId && r.Active);
            if (cut is "intent-after" or "git-exit" or "branch-cas")
            {
                (await recovered.TaskWorktreeRetirementAttempts.AsNoTracking()
                    .AnyAsync(a => a.RetirementId == final.Id && a.CommandIntentId != null)).ShouldBeTrue();
            }
            else if (cut is "directory-result" or "registration-result" or "terminal-before")
            {
                final.State.ShouldBeOneOf(WorktreeRetirementState.Complete, WorktreeRetirementState.Partial);
            }
            else if (cut is not "release-before")
            {
                Directory.Exists(namedWorktree).ShouldBeFalse();
                final.State.ShouldBe(WorktreeRetirementState.Complete);
            }
        }
        finally
        {
            await worker.DrainAsync();
        }
    }

    private static void AssertRetirementAdmission(LandingSafetyHarness h, string cut, string ready)
    {
        var owned = new WorktreeRetirementCrashWorker.Request(
            h.Fixture.Root, h.Fixture.TaskId, cut, ready);
        WorktreeRetirementCrashWorker.Rejection(owned).ShouldBeNull();
        var outsideRoot = Path.Combine(Path.GetTempPath(), "c889-not-owned-" + Guid.NewGuid().ToString("N"));
        WorktreeRetirementCrashWorker.Rejection(owned with { Root = outsideRoot })
            .ShouldNotBeNull("retirement-root-owned");
        var outsideReady = Path.Combine(Path.GetTempPath(), "c889-outside-" + Guid.NewGuid().ToString("N") + ".json");
        WorktreeRetirementCrashWorker.Rejection(owned with { Ready = outsideReady })
            .ShouldNotBeNull("retirement-ready-confined");
        WorktreeRetirementCrashWorker.Rejection(owned with { TaskId = Guid.NewGuid() })
            .ShouldNotBeNull("retirement-task-owned");
        WorktreeRetirementCrashWorker.Rejection(owned with { Cut = "not-a-retirement-cut" })
            .ShouldNotBeNull("retirement-cut-allowed");
        WorktreeRetirementCrashWorker.Rejection(owned with { Cut = "C03" })
            .ShouldNotBeNull("retirement-cut-allowed");
    }

    private static CrashWorkerProcess.Running StartRetirementWorker(
        LandingSafetyHarness h, WorktreeRetirementCrashWorker.Request request, bool useCompiledModel, string? requestJson = null)
    {
        var prepared = CrashWorkerProcess.Prepare(new CrashWorkerProcess.Spec(
            WorktreeRetirementCrashWorker.Marker,
            requestJson ?? System.Text.Json.JsonSerializer.Serialize(request),
            "ANTIPHON_C459_TEST_CONNECTION",
            h.Schema.ConnectionString,
            "/*/*/WorktreeResidueRecoveryTests/C459_WorkerDeathAtEveryRetirementHandoff",
            request.Ready,
            request.Cut));
        prepared.Start.WorkingDirectory = h.Fixture.Root;
        // Each child runs one retirement and exits or is killed before it can benefit from a profile.
        prepared.Start.Environment["DOTNET_TieredPGO"] = "0";
        prepared.Start.Environment["DOTNET_JitMinOpts"] = "1";
        prepared.Start.Environment.Remove(WorktreeRetirementCrashWorker.CompiledModelVariable);
        if (useCompiledModel)
            prepared.Start.Environment[WorktreeRetirementCrashWorker.CompiledModelVariable] = "1";
        // A hook already supplied by the caller keeps its normal ordering. In that case the
        // worker still enters through the TUnit before-discovery hook.
        if (!prepared.Start.Environment.TryGetValue(StartupHook.Variable, out var hooks) || string.IsNullOrEmpty(hooks))
            prepared.Start.Environment[StartupHook.Variable] = typeof(StartupHook).Assembly.Location;
        var present = TestWorkerModes.All
            .Select(mode => mode.Marker)
            .Where(key => prepared.Start.Environment.ContainsKey(key))
            .ToArray();
        present.ShouldBe(new[] { WorktreeRetirementCrashWorker.Marker });
        string.Join('\n', prepared.Start.ArgumentList)
            .ShouldNotContain(CrashWorkerProcess.ConnectionSentinel);
        prepared.Start.Environment[CrashWorkerProcess.SentinelVariable]
            .ShouldBe(CrashWorkerProcess.ConnectionSentinel);
        return CrashWorkerProcess.Start(prepared);
    }

    private static AgentTaskService.Caller Operator => new(null, null, "");

    private static TaskWorktreeRetirementService RestartRetirement(SettledRemovalHarness h, AppDbContext db)
    {
        var scopes = h.Host.Services.GetRequiredService<IServiceScopeFactory>();
        var journal = new WorkspaceReservationJournal(scopes, TimeProvider.System);
        return new(new TaskWorktreeRetirementStore(db), new EfUnitOfWork(db), new EfRowLocks(db),
            new TaskWorkspaceContextResolver(new TaskWorkspaceContextStore(db), new EfUnitOfWork(db), new EfRowLocks(db)), TimeProvider.System,
            Options.Create(new WorktreeResidueSettings { MinSettledMinutes = 120, MaxActionsPerRun = 25 }),
            Options.Create(new GitSettings { WorktreeBasePath = Path.Combine(h.Host.Fixture.Root, "trees") }),
            NullLogger<TaskWorktreeRetirementService>.Instance,
            h.Host.Services.GetRequiredService<Antiphon.Server.Application.Interfaces.ILandingGit>(),
            reservations: journal,
            commands: new RetirementCommandJournal(scopes, TimeProvider.System),
            worktrees: h.Host.Services.GetRequiredService<Antiphon.Server.Application.Interfaces.IWorktreeManager>(),
            leases: h.Host.Services.GetRequiredService<Antiphon.Server.Application.Interfaces.IRepositoryMutationLease>(),
            admission: new WorkspaceUseAdmission(journal, new WorkspaceUseAdmissionStore(db)));
    }
}
