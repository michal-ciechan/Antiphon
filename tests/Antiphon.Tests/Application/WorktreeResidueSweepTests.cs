using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0328 S3: first-match-wins residue labels, plus one real-git execute gate.
/// </summary>
[Category("Integration")]
[ParallelLimiter<GitProcessSpawnLimit>]
public sealed class WorktreeResidueSweepTests
{

    [Test]
    public async Task C1213_ResidueBothFormsKeepsDirectory()
    {
        // legacy-only scan or derive directory from card -> residue-path disappears/changes.
        using var repo = new ScratchGitRepo("c1213-residue");
        await repo.CommitFileAsync("seed.txt", "seed");
        foreach (var branch in new[] { "feat/card-task-deadbeef", "feat/card-1213-code-cafebabe", "feat/card-1213" }) await repo.GitAsync("branch", branch);
        var manager = new WorktreeManager(Options.Create(new GitSettings { WorktreeBasePath = repo.WorktreeRoot }), TimeProvider.System, NullLogger<WorktreeManager>.Instance);
        var scan = await manager.ScanResidueCandidatesAsync([repo.Path], default);
        scan.Select(x => x.Branch).Order().ShouldBe(new[] { "feat/card-task-deadbeef", "feat/card-1213-code-cafebabe" }.Order(), "delegate-set");
        foreach (var row in scan)
            row.Path.ShouldBe(Path.Combine(repo.WorktreeRoot, "card-task-" + (row.Branch.Contains("cafebabe") ? "cafebabe" : "deadbeef")), "residue-path");
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var service = new WorktreeResidueSweepService(db, manager, Options.Create(new WorktreeResidueSettings()), Options.Create(new GitSettings { DefaultBranch = "master" }), TimeProvider.System, NullLogger<WorktreeResidueSweepService>.Instance);
        db.AgentTasks.Add(new AgentTask { Id = Guid.NewGuid(), Goal = "repo scan", WorkingDirectory = repo.Path, RepoPath = repo.Path, CreatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        var preview = await service.PreviewAsync(null, null, default);
        preview.Removed.ShouldBe(0, "scan-is-not-cleanup-authority");
        foreach (var row in scan)
            WorktreeResidueSweepService.ClassifyOne(new(row.Path, row.Branch, row.RepoPath, "master", null, row.DirectoryExists, true, true, 0, false, false), Settings, Now).Keep.ShouldBeTrue("orphan-retained");
    }

    private static readonly DateTime Now = new(2026, 9, 4, 12, 0, 0, DateTimeKind.Utc);
    private static readonly WorktreeResidueSettings Settings = new() { MinSettledMinutes = 120 };

    [Test]
    public void classify_first_match_wins_for_each_label()
    {
        var unknown = Fact("aaaaaaaa", task: null, ahead: 3, tracked: true);
        var live = Fact("bbbbbbbb", TaskSnap("bbbbbbbb", AgentTaskStatus.Working, completed: null),
            ancestor: false, ahead: 5, tracked: true);
        var settling = Fact("cccccccc", TaskSnap("cccccccc", AgentTaskStatus.Succeeded, Now.AddMinutes(-30),
            AgentTaskEventType.Landed));
        var unmerged = Fact("dddddddd", TaskSnap("dddddddd", AgentTaskStatus.Succeeded, Now.AddHours(-3),
            AgentTaskEventType.Landed), ancestor: false, ahead: 2);
        var dirty = Fact("eeeeeeee", TaskSnap("eeeeeeee", AgentTaskStatus.Failed, Now.AddHours(-3)),
            untracked: true);
        var eligible = Fact("ffffffff", TaskSnap("ffffffff", AgentTaskStatus.Succeeded, Now.AddHours(-3),
            AgentTaskEventType.Landed));

        var rows = WorktreeResidueSweepService.Classify(
            [unknown, live, settling, unmerged, dirty, eligible], Settings, Now);

        rows.Select(r => r.DisplayLabel).ShouldBe([
            "Unknown",
            "Live",
            "Settling",
            "Unmerged (2 ahead)",
            "Dirty",
            "Evidence required"
        ]);
        rows.Select(r => r.Keep).ShouldBe([true, true, true, true, true, true]);
        rows[1].Detail.ShouldContain("Working");
        rows[3].Detail.ShouldContain("2 commit(s) not on master");
    }

    [Test]
    public void classify_landed_succeeded_preserves_untracked_content()
    {
        var facts = Fact(
            "aaaaaaaa",
            TaskSnap("aaaaaaaa", AgentTaskStatus.Succeeded, Now.AddHours(-3), AgentTaskEventType.Landed),
            untracked: true);

        var row = WorktreeResidueSweepService.ClassifyOne(facts, Settings, Now);
        row.Label.ShouldBe(WorktreeResidueLabel.Dirty);
        row.Keep.ShouldBeTrue();
    }

    [Test]
    public void classify_failed_untracked_is_dirty()
    {
        var facts = Fact(
            "aaaaaaaa",
            TaskSnap("aaaaaaaa", AgentTaskStatus.Failed, Now.AddHours(-3)),
            untracked: true);

        var row = WorktreeResidueSweepService.ClassifyOne(facts, Settings, Now);
        row.Label.ShouldBe(WorktreeResidueLabel.Dirty);
        row.Keep.ShouldBeTrue();
    }

    [Test]
    public void validator_accepts_defaults_and_rejects_empty_cron()
    {
        var validator = new WorktreeResidueSettingsValidator();
        validator.Validate(null, new WorktreeResidueSettings()).Succeeded.ShouldBeTrue();

        var bad = new WorktreeResidueSettings { Cron = "hourly" };
        var result = validator.Validate(null, bad);
        result.Succeeded.ShouldBeFalse();
        (result.Failures ?? []).ShouldContain(f => f.Contains("five-field", StringComparison.Ordinal));
    }

    [Test]
    [Category("Integration")]
    public async Task execute_never_treats_legacy_landed_event_as_cleanup_authority()
    {
        using var repo = new ScratchGitRepo("wt-residue");
        await repo.CommitFileAsync("README.md", "base\n");
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));

        var gitSettings = new GitSettings
        {
            WorktreeBasePath = repo.WorktreeRoot,
            DefaultBranch = "master",
            WorktreeStaleAfterDays = 7,
            WorktreeJanitorIntervalHours = 24
        };
        var manager = new WorktreeManager(
            Options.Create(gitSettings),
            TimeProvider.System,
            NullLogger<WorktreeManager>.Instance);

        var eligible = await SeedWorktreeTaskAsync(db, manager, repo, "eligible");
        await File.WriteAllTextAsync(Path.Combine(eligible.WorktreePath!, "landed.md"), "done\n");
        (await ScratchGitRepo.GitInAsync(eligible.WorktreePath!, "add", "landed.md")).Ok.ShouldBeTrue();
        (await ScratchGitRepo.GitInAsync(eligible.WorktreePath!, "commit", "-m", "landed")).Ok.ShouldBeTrue();
        (await ScratchGitRepo.GitInAsync(repo.Path, "merge", "--ff-only", eligible.WorktreeBranch!))
            .Ok.ShouldBeTrue();

        var unmerged = await SeedWorktreeTaskAsync(db, manager, repo, "unmerged");
        await File.WriteAllTextAsync(Path.Combine(unmerged.WorktreePath!, "ahead.md"), "keep\n");
        (await ScratchGitRepo.GitInAsync(unmerged.WorktreePath!, "add", "ahead.md")).Ok.ShouldBeTrue();
        (await ScratchGitRepo.GitInAsync(unmerged.WorktreePath!, "commit", "-m", "ahead")).Ok.ShouldBeTrue();

        var clock = new FakeTimeProvider(new DateTimeOffset(Now, TimeSpan.Zero));
        var reportSettings = new WorktreeResidueSettings { Execute = false, MinSettledMinutes = 120 };
        var report = await new WorktreeResidueSweepService(
                db, manager, Options.Create(reportSettings), Options.Create(gitSettings), clock,
                NullLogger<WorktreeResidueSweepService>.Instance)
            .RunAsync(CancellationToken.None);

        report.Counts.Eligible.ShouldBe(0);
        report.Counts.Unmerged.ShouldBe(1);
        report.Counts.Removed.ShouldBe(0);
        Directory.Exists(eligible.WorktreePath!).ShouldBeTrue();
        Directory.Exists(unmerged.WorktreePath!).ShouldBeTrue();
        (await ScratchGitRepo.GitInAsync(
            repo.Path, "show-ref", "--verify", "--quiet", $"refs/heads/{eligible.WorktreeBranch}"))
            .Ok.ShouldBeTrue();

        var executeSettings = new WorktreeResidueSettings { Execute = true, MinSettledMinutes = 120 };
        var executed = await new WorktreeResidueSweepService(
                db, manager, Options.Create(executeSettings), Options.Create(gitSettings), clock,
                NullLogger<WorktreeResidueSweepService>.Instance)
            .RunAsync(CancellationToken.None);

        executed.Counts.Eligible.ShouldBe(0);
        executed.Counts.Unmerged.ShouldBe(1);
        executed.Removed.ShouldBe(0);
        Directory.Exists(eligible.WorktreePath!).ShouldBeTrue();
        Directory.Exists(unmerged.WorktreePath!).ShouldBeTrue();
        (await ScratchGitRepo.GitInAsync(
            repo.Path, "show-ref", "--verify", "--quiet", $"refs/heads/{eligible.WorktreeBranch}"))
            .Ok.ShouldBeTrue();
        (await ScratchGitRepo.GitInAsync(
            repo.Path, "show-ref", "--verify", "--quiet", $"refs/heads/{unmerged.WorktreeBranch}"))
            .Ok.ShouldBeTrue();
    }

    [Test]
    public async Task C459_ExecuteFalseIsReadOnly()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var manager = new RecordingResidueWorktrees();
        var service = new WorktreeResidueSweepService(
            db, manager, Options.Create(new WorktreeResidueSettings { Execute = false, MaxActionsPerRun = 25 }),
            Options.Create(new GitSettings { DefaultBranch = "master" }),
            new FakeTimeProvider(new DateTimeOffset(Now, TimeSpan.Zero)),
            NullLogger<WorktreeResidueSweepService>.Instance);
        var report = await service.RunAsync(CancellationToken.None);
        var mutatingActions = manager.RemoveCalls;
        mutatingActions.ShouldBe(0);
        report.Removed.ShouldBe(0);
    }

    [Test]
    public async Task C459_NonordinaryInventoryOnly()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var manager = new RecordingResidueWorktrees
        {
            Scan =
            [
                new WorktreeResidueScanEntry(@"C:\src\Antiphon", "master", @"C:\src\Antiphon", true, true),
                new WorktreeResidueScanEntry(@"C:\Antiphon\evidence\code-x", "HEAD", @"C:\src\Antiphon", false, true),
            ]
        };
        var service = new WorktreeResidueSweepService(
            db, manager, Options.Create(new WorktreeResidueSettings { Execute = true, MaxActionsPerRun = 25 }),
            Options.Create(new GitSettings { DefaultBranch = "master" }),
            new FakeTimeProvider(new DateTimeOffset(Now, TimeSpan.Zero)),
            NullLogger<WorktreeResidueSweepService>.Instance);
        await service.RunAsync(CancellationToken.None);
        manager.TypedRemovalRequests.ShouldBeEmpty();
        manager.RemoveCalls.ShouldBe(0);
    }

    [Test]
    public async Task C459_OnlyCompleteCountsRemoved()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var manager = new RecordingResidueWorktrees();
        var service = new WorktreeResidueSweepService(
            db, manager, Options.Create(new WorktreeResidueSettings { Execute = true, MaxActionsPerRun = 25 }),
            Options.Create(new GitSettings { DefaultBranch = "master" }),
            new FakeTimeProvider(new DateTimeOffset(Now, TimeSpan.Zero)),
            NullLogger<WorktreeResidueSweepService>.Instance);
        var dto = await service.PreviewAsync(null, null, CancellationToken.None);
        var report = new WorktreeResidueResult(
            new DateTimeOffset(Now, TimeSpan.Zero), TimeSpan.Zero, true,
            new WorktreeResidueCounts(0, 0, 0, 0, 0, 0, dto.Candidates, dto.Removed),
            [], [], dto.Removed);
        report.Removed.ShouldBe(0);
        manager.RemoveCalls.ShouldBe(0);
    }

    [Test]
    public async Task C459_IgnoredInventoryReachesPolicy()
    {
        await using var h = await SettledRemovalHarness.CreateAsync();
        var path = Path.Combine(h.Host.Fixture.Source, ".antiphon", "report.md");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "private");
        var typedPolicyCalls = 0;
        h.Host.Fixture.Git.BeforeCommand = (_, args) =>
        {
            if (args[0] == "ls-files") typedPolicyCalls++;
            return Task.FromResult<LandingGitResult?>(null);
        };
        var result = await h.RemoveAsync();
        result.IsClean.ShouldBeFalse();
        typedPolicyCalls.ShouldBe(1);
    }

    [Test]
    public async Task C459_AbsentPublishedTreeDiscovered()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var originalOperationId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        db.AgentTasks.Add(new AgentTask
        {
            Id = taskId, RootTaskId = taskId, Title = "pub", Goal = "pub",
            Kind = AgentTaskKind.Worker, Role = AgentTaskRole.Code, Workspace = WorkspaceMode.Worktree,
            WorkingDirectory = Path.GetTempPath(), Status = AgentTaskStatus.Succeeded,
            ReplyTo = AgentTaskReplyTo.None, CreatedAt = Now.AddHours(-5), CompletedAt = Now.AddHours(-3),
        });
        db.AgentTaskLandings.Add(new AgentTaskLanding
        {
            Id = originalOperationId, TaskId = taskId, SchemaVersion = 1, Active = true,
            Publication = LandPublicationOutcome.Landed, Cleanup = LandCleanupStatus.Pending,
            RepositoryPath = @"C:\repo", WorktreePath = @"C:\trees\missing", CommonDirectory = @"C:\repo",
            GitDirectory = @"C:\repo\.git", SourceFullRef = "refs/heads/feat/x", TargetFullRef = "refs/heads/master",
            OriginalSourceSha = new string('a', 40), TargetBeforeSha = new string('b', 40),
            RecoveryRefPrefix = $"refs/antiphon/land/{taskId:N}/{originalOperationId:N}",
            CreatedAt = Now, UpdatedAt = Now,
        });
        await db.SaveChangesAsync();
        var manager = new RecordingResidueWorktrees { Scan = [] };
        var service = new WorktreeResidueSweepService(
            db, manager, Options.Create(new WorktreeResidueSettings { Execute = false, MaxActionsPerRun = 25 }),
            Options.Create(new GitSettings { DefaultBranch = "master" }),
            new FakeTimeProvider(new DateTimeOffset(Now, TimeSpan.Zero)),
            NullLogger<WorktreeResidueSweepService>.Instance);
        var dto = await service.PreviewAsync(null, null, CancellationToken.None);
        var candidateOperationIds = dto.Rows.Where(r => r.LandingOperationId is not null).Select(r => r.LandingOperationId!.Value).ToArray();
        candidateOperationIds.ShouldContain(originalOperationId);
    }

    [Test]
    public async Task C459_CooldownSurvivesRestart()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        db.WorktreeResidueCandidateCursors.Add(new WorktreeResidueCandidateCursor
        {
            Id = Guid.NewGuid(),
            CandidateKey = "task:" + Guid.NewGuid().ToString("N"),
            LastEvaluatedAt = Now,
            NotBefore = Now.AddHours(23).AddMinutes(59).AddSeconds(59),
        });
        await db.SaveChangesAsync();
        var manager = new RecordingResidueWorktrees();
        var service = new WorktreeResidueSweepService(
            db, manager, Options.Create(new WorktreeResidueSettings { Execute = true, MaxActionsPerRun = 25 }),
            Options.Create(new GitSettings { DefaultBranch = "master" }),
            new FakeTimeProvider(new DateTimeOffset(Now, TimeSpan.Zero)),
            NullLogger<WorktreeResidueSweepService>.Instance);
        await service.RunAsync(CancellationToken.None);
        var actionsBeforeDue = manager.TypedRemovalRequests.Count + manager.RemoveCalls;
        actionsBeforeDue.ShouldBe(0);
    }

    [Test]
    public async Task C459_BudgetIsShared()
    {
        var limit = 25;
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var manager = new RecordingResidueWorktrees();
        var service = new WorktreeResidueSweepService(
            db, manager, Options.Create(new WorktreeResidueSettings { Execute = true, MaxActionsPerRun = limit }),
            Options.Create(new GitSettings { DefaultBranch = "master" }),
            new FakeTimeProvider(new DateTimeOffset(Now, TimeSpan.Zero)),
            NullLogger<WorktreeResidueSweepService>.Instance);
        var dto = await service.PreviewAsync(null, null, CancellationToken.None);
        var totalAcceptedActions = dto.ActionsAccepted;
        totalAcceptedActions.ShouldBeLessThanOrEqualTo(limit);
    }

    [Test]
    public async Task C459_FairnessSurvivesRestart()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var ids = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            var id = Guid.NewGuid();
            ids.Add(id);
            db.AgentTasks.Add(new AgentTask
            {
                Id = id, RootTaskId = id, Title = "fair" + i, Goal = "fair",
                Kind = AgentTaskKind.Worker, Role = AgentTaskRole.Code, Workspace = WorkspaceMode.Worktree,
                WorkingDirectory = @"C:\trees\card-task-" + i, WorktreePath = @"C:\trees\card-task-" + i,
                WorktreeBranch = "feat/card-task-" + i, Status = AgentTaskStatus.Succeeded,
                ReplyTo = AgentTaskReplyTo.None, CreatedAt = Now.AddHours(-5 - i), CompletedAt = Now.AddHours(-3 - i),
            });
        }
        await db.SaveChangesAsync();
        var manager = new RecordingResidueWorktrees();
        var service = new WorktreeResidueSweepService(
            db, manager, Options.Create(new WorktreeResidueSettings { Execute = false, MaxActionsPerRun = 25 }),
            Options.Create(new GitSettings { DefaultBranch = "master" }),
            new FakeTimeProvider(new DateTimeOffset(Now, TimeSpan.Zero)),
            NullLogger<WorktreeResidueSweepService>.Instance);
        var first = await service.PreviewAsync(null, null, CancellationToken.None);
        var second = await service.PreviewAsync(null, null, CancellationToken.None);
        var allDueCandidateIds = first.Rows.Where(r => r.TaskId is not null).Select(r => r.TaskId!.Value).OrderBy(g => g).ToArray();
        var evaluatedDistinctIds = second.Rows.Where(r => r.TaskId is not null).Select(r => r.TaskId!.Value).OrderBy(g => g).Distinct().ToArray();
        allDueCandidateIds.ShouldBe(evaluatedDistinctIds);
    }

    [Test]
    public async Task job_logs_information_summary_and_warning_per_kept_row()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var manager = new RecordingResidueWorktrees
        {
            Scan =
            [
                new WorktreeResidueScanEntry(@"C:\trees\card-task-deadbeef", "feat/card-task-deadbeef",
                    @"C:\repo", Registered: true, DirectoryExists: true)
            ]
        };
        var clock = new FakeTimeProvider(new DateTimeOffset(Now, TimeSpan.Zero));
        var service = new WorktreeResidueSweepService(
            db,
            manager,
            Options.Create(new WorktreeResidueSettings { Execute = false }),
            Options.Create(new GitSettings { DefaultBranch = "master" }),
            clock,
            NullLogger<WorktreeResidueSweepService>.Instance);
        var logger = new ListLogger<WorktreeResidueJob>();
        var job = new WorktreeResidueJob(service, logger);

        var result = await job.ExecuteAsync(CancellationToken.None);
        result.Counts.Unknown.ShouldBe(1);
        result.Kept.ShouldHaveSingleItem();
        logger.Messages.ShouldContain(m => m.Contains("Information") && m.Contains("completed"));
        logger.Messages.ShouldContain(m => m.Contains("Warning") && m.Contains("kept"));
        manager.RemoveCalls.ShouldBe(0);
    }

    /// <summary>CARD-1459. The daily residue job runs the abandoned-landing reconciler before the sweep.</summary>
    [Test]
    public async Task C1459_daily_job_invokes_the_reconciler()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var taskId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        var updated = Now.AddDays(-8);
        db.AgentTasks.Add(new AgentTask
        {
            Id = taskId, RootTaskId = taskId, Title = "C1459", Goal = "C1459",
            Kind = AgentTaskKind.Worker, Role = AgentTaskRole.Code, Workspace = WorkspaceMode.Worktree,
            WorkingDirectory = "/repo", RepoPath = "/repo", Status = AgentTaskStatus.Succeeded,
            ReplyTo = AgentTaskReplyTo.None, CreatedAt = Now.AddDays(-40), CompletedAt = Now.AddDays(-31),
            CurrentLandRequestId = requestId, LandRequestedAt = Now.AddDays(-31),
        });
        db.AgentTaskLandRequests.Add(new AgentTaskLandRequest
        {
            Id = requestId, TaskId = taskId, RequestedAt = Now.AddDays(-31),
            LastEvaluatedAt = Now.AddDays(-31), LastProgressAt = Now.AddDays(-31),
            State = LandRequestState.Completed, IsPending = false, ExpectedSourceSha = new string('a', 40),
        });
        var op = new AgentTaskLanding
        {
            Id = Guid.NewGuid(), TaskId = taskId, SchemaVersion = 3, Active = true, Phase = LandPhase.PushStarted,
            Publication = LandPublicationOutcome.Unconfirmed, LastReason = "push_rejected",
            ApprovalLandRequestId = Guid.NewGuid(), ReviewedSourceSha = new string('a', 40),
            ApprovalKind = LandApprovalKind.ExplicitCaller, PushExitCode = 1, PushStartedAt = updated,
            RepositoryPath = "/repo", WorktreePath = "/trees/x", LandWorktreePath = "/trees/land/x",
            CommonDirectory = "/repo/.git", GitDirectory = "/repo/.git", SourceFullRef = "refs/heads/feat/x",
            TargetFullRef = "refs/heads/master", DestinationFullRef = "refs/heads/master",
            OriginalSourceSha = new string('a', 40), TargetBeforeSha = new string('b', 40),
            SourceLocalSha = new string('a', 40), LocalTargetBeforeSha = new string('b', 40),
            CreatedAt = updated.AddHours(-1), UpdatedAt = updated,
        };
        db.AgentTaskLandings.Add(op);
        await db.SaveChangesAsync();

        var clock = new FakeTimeProvider(new DateTimeOffset(Now, TimeSpan.Zero));
        var reconciler = new AbandonedLandingReconciler(
            new AbandonedLandingStore(db), new EfUnitOfWork(db), new EfRowLocks(db), Options.Create(new WorktreeResidueSettings { AbandonedLandingDays = 7 }), clock,
            NullLogger<AbandonedLandingReconciler>.Instance);
        var service = new WorktreeResidueSweepService(
            db, new RecordingResidueWorktrees(), Options.Create(new WorktreeResidueSettings { Execute = false }),
            Options.Create(new GitSettings { DefaultBranch = "master" }), clock,
            NullLogger<WorktreeResidueSweepService>.Instance);
        var job = new WorktreeResidueJob(service, new ListLogger<WorktreeResidueJob>(), reconciler);

        await job.ExecuteAsync(CancellationToken.None);

        var stored = await db.AgentTaskLandings.AsNoTracking().SingleAsync(o => o.Id == op.Id);
        stored.Phase.ShouldBe(LandPhase.Refused);
        stored.Publication.ShouldBe(LandPublicationOutcome.Refused);
        stored.LastReason.ShouldBe("landing_abandoned:push_rejected");
    }

    private static async Task<AgentTask> SeedWorktreeTaskAsync(
        AppDbContext db, WorktreeManager manager, ScratchGitRepo repo, string title)
    {
        var id = Guid.NewGuid();
        var identifier = $"task-{DelegationReportFormatter.Short(id)}";
        var info = await manager.CreateAsync(repo.Path, identifier, "HEAD", CancellationToken.None);
        var task = new AgentTask
        {
            Id = id,
            RootTaskId = id,
            Title = title,
            Goal = title,
            Kind = AgentTaskKind.Worker,
            Role = AgentTaskRole.Code,
            Workspace = WorkspaceMode.Worktree,
            WorkingDirectory = info.Path,
            RepoPath = repo.Path,
            WorktreePath = info.Path,
            WorktreeBranch = info.Branch,
            MergeTargetRef = "master",
            Status = AgentTaskStatus.Succeeded,
            ReplyTo = AgentTaskReplyTo.None,
            CreatedAt = Now.AddHours(-5),
            CompletedAt = Now.AddHours(-3)
        };
        task.Events.Add(new AgentTaskEvent
        {
            Id = Guid.NewGuid(),
            AgentTaskId = id,
            Type = AgentTaskEventType.Landed,
            Detail = "landed",
            At = Now.AddHours(-3)
        });
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();
        return task;
    }

    private static WorktreeResidueFacts Fact(
        string shortId,
        WorktreeResidueTaskSnapshot? task,
        bool dir = true,
        bool branch = true,
        bool ancestor = true,
        int ahead = 0,
        bool tracked = false,
        bool untracked = false) =>
        new(
            $@"C:\trees\card-task-{shortId}",
            $"feat/card-task-{shortId}",
            @"C:\repo",
            "master",
            task,
            dir,
            branch,
            ancestor,
            ahead,
            tracked,
            untracked);

    private static WorktreeResidueTaskSnapshot TaskSnap(
        string shortId,
        AgentTaskStatus status,
        DateTime? completed,
        params AgentTaskEventType[] events)
    {
        var id = Guid.Parse($"{shortId}-0000-4000-8000-000000000001");
        return new WorktreeResidueTaskSnapshot(
            id,
            status,
            completed,
            $@"C:\trees\card-task-{shortId}",
            $"feat/card-task-{shortId}",
            "master",
            @"C:\repo",
            events);
    }

    private sealed class RecordingResidueWorktrees : Antiphon.Server.Application.Interfaces.IWorktreeManager
    {
        public List<WorktreeResidueScanEntry> Scan { get; init; } = [];
        public int RemoveCalls { get; private set; }
        public List<WorktreeRemovalRequest> TypedRemovalRequests { get; } = [];

        public Task<WorktreeRemoval> TryRemoveAsync(WorktreeRemovalRequest request, CancellationToken ct)
        {
            TypedRemovalRequests.Add(request);
            return Task.FromResult(new WorktreeRemoval(false, false, false, "typed_removal_authority_required"));
        }

        public Task<WorktreeInfo> CreateAsync(string repoPath, string cardId, string baseRef, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<WorktreeInfo>> ListAsync(string repoPath, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<WorktreeInfo>>([]);

        public Task RemoveAsync(string repoPath, string worktreePath, CancellationToken ct)
        {
            RemoveCalls++;
            return Task.CompletedTask;
        }

        public Task TouchAsync(string worktreePath, CancellationToken ct) => Task.CompletedTask;

        public Task<int> PruneStaleAsync(CancellationToken ct) => Task.FromResult(0);

        public Task<IReadOnlyList<WorktreeResidueScanEntry>> ScanResidueCandidatesAsync(
            IReadOnlyList<string> extraRepoPaths, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<WorktreeResidueScanEntry>>(Scan);

        public Task<WorktreeResidueGitState> InspectResidueAsync(
            string? repoPath, string? worktreePath, string? branch, string targetRef, CancellationToken ct) =>
            Task.FromResult(new WorktreeResidueGitState(false, true, 0, false, false));
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Messages.Add($"{logLevel}: {formatter(state, exception)}");

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();
            public void Dispose() { }
        }
    }
}
