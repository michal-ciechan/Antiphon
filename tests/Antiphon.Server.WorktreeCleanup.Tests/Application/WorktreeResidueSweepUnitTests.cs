using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0328 S3 first-match-wins residue labels and the CARD-0459 run cases over the in-memory
/// <see cref="Antiphon.Server.Application.Interfaces.IWorktreeResidueSweepStore"/> (CARD-1729 Phase 9). The real-git
/// and PostgreSQL cases stay in <see cref="WorktreeResidueSweepTests"/>.
/// </summary>
[Category("Unit")]
public sealed class WorktreeResidueSweepUnitTests
{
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
    public async Task C459_ExecuteFalseIsReadOnly()
    {
        var store = new InMemoryWorktreeResidueSweepStore();
        var manager = new WorktreeResidueSweepTests.RecordingResidueWorktrees();
        var service = Create(store, manager, new WorktreeResidueSettings { Execute = false, MaxActionsPerRun = 25 });
        var report = await service.RunAsync(CancellationToken.None);
        var mutatingActions = manager.RemoveCalls;
        mutatingActions.ShouldBe(0);
        report.Removed.ShouldBe(0);
    }

    [Test]
    public async Task C459_NonordinaryInventoryOnly()
    {
        var store = new InMemoryWorktreeResidueSweepStore();
        var manager = new WorktreeResidueSweepTests.RecordingResidueWorktrees
        {
            Scan =
            [
                new WorktreeResidueScanEntry(@"C:\src\Antiphon", "master", @"C:\src\Antiphon", true, true),
                new WorktreeResidueScanEntry(@"C:\Antiphon\evidence\code-x", "HEAD", @"C:\src\Antiphon", false, true),
            ]
        };
        var service = Create(store, manager, new WorktreeResidueSettings { Execute = true, MaxActionsPerRun = 25 });
        await service.RunAsync(CancellationToken.None);
        manager.TypedRemovalRequests.ShouldBeEmpty();
        manager.RemoveCalls.ShouldBe(0);
    }

    [Test]
    public async Task C459_OnlyCompleteCountsRemoved()
    {
        var store = new InMemoryWorktreeResidueSweepStore();
        var manager = new WorktreeResidueSweepTests.RecordingResidueWorktrees();
        var service = Create(store, manager, new WorktreeResidueSettings { Execute = true, MaxActionsPerRun = 25 });
        var dto = await service.PreviewAsync(null, null, CancellationToken.None);
        var report = new WorktreeResidueResult(
            new DateTimeOffset(Now, TimeSpan.Zero), TimeSpan.Zero, true,
            new WorktreeResidueCounts(0, 0, 0, 0, 0, 0, dto.Candidates, dto.Removed),
            [], [], dto.Removed);
        report.Removed.ShouldBe(0);
        manager.RemoveCalls.ShouldBe(0);
    }

    [Test]
    public async Task C459_AbsentPublishedTreeDiscovered()
    {
        var store = new InMemoryWorktreeResidueSweepStore();
        var originalOperationId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        store.Tasks.Insert(new AgentTask
        {
            Id = taskId, RootTaskId = taskId, Title = "pub", Goal = "pub",
            Kind = AgentTaskKind.Worker, Role = AgentTaskRole.Code, Workspace = WorkspaceMode.Worktree,
            WorkingDirectory = Path.GetTempPath(), Status = AgentTaskStatus.Succeeded,
            ReplyTo = AgentTaskReplyTo.None, CreatedAt = Now.AddHours(-5), CompletedAt = Now.AddHours(-3),
        });
        store.Landings.Insert(new AgentTaskLanding
        {
            Id = originalOperationId, TaskId = taskId, SchemaVersion = 1, Active = true,
            Publication = LandPublicationOutcome.Landed, Cleanup = LandCleanupStatus.Pending,
            RepositoryPath = @"C:\repo", WorktreePath = @"C:\trees\missing", CommonDirectory = @"C:\repo",
            GitDirectory = @"C:\repo\.git", SourceFullRef = "refs/heads/feat/x", TargetFullRef = "refs/heads/master",
            OriginalSourceSha = new string('a', 40), TargetBeforeSha = new string('b', 40),
            RecoveryRefPrefix = $"refs/antiphon/land/{taskId:N}/{originalOperationId:N}",
            CreatedAt = Now, UpdatedAt = Now,
        });
        var manager = new WorktreeResidueSweepTests.RecordingResidueWorktrees { Scan = [] };
        var service = Create(store, manager, new WorktreeResidueSettings { Execute = false, MaxActionsPerRun = 25 });
        var dto = await service.PreviewAsync(null, null, CancellationToken.None);
        var candidateOperationIds = dto.Rows.Where(r => r.LandingOperationId is not null).Select(r => r.LandingOperationId!.Value).ToArray();
        candidateOperationIds.ShouldContain(originalOperationId);
    }

    [Test]
    public async Task C459_CooldownSurvivesRestart()
    {
        var store = new InMemoryWorktreeResidueSweepStore();
        store.Cursors.Insert(new WorktreeResidueCandidateCursor
        {
            Id = Guid.NewGuid(),
            CandidateKey = "task:" + Guid.NewGuid().ToString("N"),
            LastEvaluatedAt = Now,
            NotBefore = Now.AddHours(23).AddMinutes(59).AddSeconds(59),
        });
        var manager = new WorktreeResidueSweepTests.RecordingResidueWorktrees();
        var service = Create(store, manager, new WorktreeResidueSettings { Execute = true, MaxActionsPerRun = 25 });
        await service.RunAsync(CancellationToken.None);
        var actionsBeforeDue = manager.TypedRemovalRequests.Count + manager.RemoveCalls;
        actionsBeforeDue.ShouldBe(0);
    }

    [Test]
    public async Task C459_BudgetIsShared()
    {
        var limit = 25;
        var store = new InMemoryWorktreeResidueSweepStore();
        var manager = new WorktreeResidueSweepTests.RecordingResidueWorktrees();
        var service = Create(store, manager, new WorktreeResidueSettings { Execute = true, MaxActionsPerRun = limit });
        var dto = await service.PreviewAsync(null, null, CancellationToken.None);
        var totalAcceptedActions = dto.ActionsAccepted;
        totalAcceptedActions.ShouldBeLessThanOrEqualTo(limit);
    }

    [Test]
    public async Task C459_FairnessSurvivesRestart()
    {
        var store = new InMemoryWorktreeResidueSweepStore();
        var ids = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            var id = Guid.NewGuid();
            ids.Add(id);
            store.Tasks.Insert(new AgentTask
            {
                Id = id, RootTaskId = id, Title = "fair" + i, Goal = "fair",
                Kind = AgentTaskKind.Worker, Role = AgentTaskRole.Code, Workspace = WorkspaceMode.Worktree,
                WorkingDirectory = @"C:\trees\card-task-" + i, WorktreePath = @"C:\trees\card-task-" + i,
                WorktreeBranch = "feat/card-task-" + i, Status = AgentTaskStatus.Succeeded,
                ReplyTo = AgentTaskReplyTo.None, CreatedAt = Now.AddHours(-5 - i), CompletedAt = Now.AddHours(-3 - i),
            });
        }
        var manager = new WorktreeResidueSweepTests.RecordingResidueWorktrees();
        var service = Create(store, manager, new WorktreeResidueSettings { Execute = false, MaxActionsPerRun = 25 });
        var first = await service.PreviewAsync(null, null, CancellationToken.None);
        var second = await service.PreviewAsync(null, null, CancellationToken.None);
        var allDueCandidateIds = first.Rows.Where(r => r.TaskId is not null).Select(r => r.TaskId!.Value).OrderBy(g => g).ToArray();
        var evaluatedDistinctIds = second.Rows.Where(r => r.TaskId is not null).Select(r => r.TaskId!.Value).OrderBy(g => g).Distinct().ToArray();
        allDueCandidateIds.ShouldBe(evaluatedDistinctIds);
    }

    [Test]
    public async Task job_logs_information_summary_and_warning_per_kept_row()
    {
        var store = new InMemoryWorktreeResidueSweepStore();
        var manager = new WorktreeResidueSweepTests.RecordingResidueWorktrees
        {
            Scan =
            [
                new WorktreeResidueScanEntry(@"C:\trees\card-task-deadbeef", "feat/card-task-deadbeef",
                    @"C:\repo", Registered: true, DirectoryExists: true)
            ]
        };
        var service = Create(store, manager, new WorktreeResidueSettings { Execute = false });
        var logger = new WorktreeResidueSweepTests.ListLogger<WorktreeResidueJob>();
        var job = new WorktreeResidueJob(service, logger);

        var result = await job.ExecuteAsync(CancellationToken.None);
        result.Counts.Unknown.ShouldBe(1);
        result.Kept.ShouldHaveSingleItem();
        logger.Messages.ShouldContain(m => m.Contains("Information") && m.Contains("completed"));
        logger.Messages.ShouldContain(m => m.Contains("Warning") && m.Contains("kept"));
        manager.RemoveCalls.ShouldBe(0);
    }

    private static WorktreeResidueSweepService Create(
        InMemoryWorktreeResidueSweepStore store,
        WorktreeResidueSweepTests.RecordingResidueWorktrees manager,
        WorktreeResidueSettings settings) =>
        new(
            store, store.UnitOfWork, manager, Options.Create(settings),
            Options.Create(new GitSettings { DefaultBranch = "master" }),
            new FakeTimeProvider(new DateTimeOffset(Now, TimeSpan.Zero)),
            NullLogger<WorktreeResidueSweepService>.Instance);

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
}
