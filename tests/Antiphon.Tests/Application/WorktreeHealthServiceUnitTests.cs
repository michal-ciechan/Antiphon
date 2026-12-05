using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0147 S3 classification and sweep cases over the in-memory <see cref="IWorktreeHealthStore"/> (CARD-1729
/// Phase 9). The PostgreSQL witness of the upsert-then-clear lifecycle stays in <see cref="WorktreeHealthServiceTests"/>.
/// </summary>
[Category("Unit")]
public sealed class WorktreeHealthServiceUnitTests
{
    [Test]
    public async Task C1213_SweepBothFormsPreservesIdentity()
    {
        // legacy-only DTO parser -> orphan-short-id null for modern branch.
        var store = new InMemoryWorktreeHealthStore();
        using var repo = new WorktreeHealthServiceTests.TempRepo();
        var manager = new WorktreeHealthServiceTests.RecordingWorktreeManager { KnownRepos = [repo.Path] };
        foreach (var branch in new[] { "feat/card-task-deadbeef", "feat/card-1213-code-deadbeef" })
            manager.Scan.Add(new(repo.Path, "", branch, "deadbeef", false, false, null, false, false));
        var known = Guid.Parse("cafebabe-0000-0000-0000-000000000001");
        store.Tasks.Insert(new AgentTask { Id = known, RootTaskId = known, Goal = "healthy", Status = AgentTaskStatus.Working, Workspace = WorkspaceMode.Worktree, RepoPath = repo.Path, WorkingDirectory = repo.Path, WorktreePath = repo.Path, WorktreeBranch = "feat/card-1213-code-cafebabe", CreatedAt = DateTime.UtcNow });
        manager.Scan.Add(new(repo.Path, repo.Path, "feat/card-1213-code-cafebabe", "cafebabe", true, false, null, true, true));
        var report = await CreateService(store, manager).SweepAsync(default);
        report.Findings.Count.ShouldBe(2);
        report.Findings.ShouldAllBe(x => x.TaskId == null && x.ShortId == "deadbeef", "orphan-short-id");
        report.Findings.ShouldNotContain(x => x.TaskId == known, "known-healthy");
        manager.RemoveCalls.ShouldBe(0); manager.PruneCalls.ShouldBe(0);
    }

    [Test]
    public void classify_locked_missing_open_task_emits_locked_and_unhealthy()
    {
        var id = Guid.Parse("aabbccdd-0000-0000-0000-000000000001");
        var shortId = DelegationReportFormatter.Short(id);
        var byShort = new Dictionary<string, WorktreeHealthService.TaskRow>(StringComparer.OrdinalIgnoreCase)
        {
            [shortId] = new(id, AgentTaskStatus.Working, @"C:\repo", @"C:\trees\gone", $"feat/card-task-{shortId}"),
        };
        var scan = new[]
        {
            new DelegateWorktreeScanEntry(
                @"C:\repo",
                @"C:\trees\gone",
                $"feat/card-task-{shortId}",
                shortId,
                Registered: true,
                Locked: true,
                LockReason: "initializing",
                DirectoryExists: false,
                GitFileExists: false),
        };

        var classified = WorktreeHealthService.Classify(scan, byShort).ToList();
        classified.Select(c => c.Shape).OrderBy(s => s)
            .ShouldBe([WorktreeHealthShape.LockedMissing, WorktreeHealthShape.OpenTaskUnhealthy]);
        classified.ShouldAllBe(c => c.TaskId == id);
        classified.ShouldAllBe(c => c.Detail.Contains("locked initializing", StringComparison.OrdinalIgnoreCase)
            || c.Detail.Contains("still Working", StringComparison.Ordinal));
    }

    [Test]
    public void classify_registered_with_no_task_is_registered_no_task()
    {
        var scan = new[]
        {
            new DelegateWorktreeScanEntry(
                @"C:\repo",
                @"C:\trees\orphan",
                "feat/card-task-deadbeef",
                "deadbeef",
                Registered: true,
                Locked: false,
                LockReason: null,
                DirectoryExists: true,
                GitFileExists: true),
        };

        var classified = WorktreeHealthService.Classify(scan, new Dictionary<string, WorktreeHealthService.TaskRow>())
            .ToList();
        classified.ShouldHaveSingleItem();
        classified[0].Shape.ShouldBe(WorktreeHealthShape.RegisteredNoTask);
        classified[0].TaskId.ShouldBeNull();
    }

    [Test]
    public void classify_dangling_branch_with_no_task_is_warning_shape()
    {
        var scan = new[]
        {
            new DelegateWorktreeScanEntry(
                @"C:\repo",
                Path: "",
                Branch: "feat/card-task-cafebabe",
                ShortId: "cafebabe",
                Registered: false,
                Locked: false,
                LockReason: null,
                DirectoryExists: false,
                GitFileExists: false),
        };

        var classified = WorktreeHealthService.Classify(scan, new Dictionary<string, WorktreeHealthService.TaskRow>())
            .ToList();
        classified.ShouldHaveSingleItem();
        classified[0].Shape.ShouldBe(WorktreeHealthShape.DanglingBranchNoTask);
    }

    [Test]
    public void classify_healthy_registered_open_task_emits_nothing()
    {
        var id = Guid.Parse("11111111-0000-0000-0000-000000000001");
        var shortId = DelegationReportFormatter.Short(id);
        var byShort = new Dictionary<string, WorktreeHealthService.TaskRow>(StringComparer.OrdinalIgnoreCase)
        {
            [shortId] = new(id, AgentTaskStatus.Working, @"C:\repo", @"C:\trees\live", $"feat/card-task-{shortId}"),
        };
        var scan = new[]
        {
            new DelegateWorktreeScanEntry(
                @"C:\repo",
                @"C:\trees\live",
                $"feat/card-task-{shortId}",
                shortId,
                Registered: true,
                Locked: false,
                LockReason: null,
                DirectoryExists: true,
                GitFileExists: true),
        };

        WorktreeHealthService.Classify(scan, byShort).ShouldBeEmpty();
    }

    [Test]
    public async Task sweep_does_not_clear_findings_for_a_repo_it_did_not_scan()
    {
        var store = new InMemoryWorktreeHealthStore();
        using var repo = new WorktreeHealthServiceTests.TempRepo();
        var findingId = Guid.NewGuid();
        store.Findings.Insert(new WorktreeHealthFinding
        {
            Id = findingId,
            RepoPath = @"C:\other-repo",
            Branch = "feat/card-task-aaaaaaaa",
            Path = @"C:\other-repo\gone",
            Shape = WorktreeHealthShape.RegisteredNoTask,
            Detail = "registered with no AgentTask row",
            FirstSeenAt = DateTime.UtcNow,
            LastSeenAt = DateTime.UtcNow,
        });

        var manager = new WorktreeHealthServiceTests.RecordingWorktreeManager { KnownRepos = [repo.Path], Scan = [] };
        var report = await CreateService(store, manager).SweepAsync(CancellationToken.None);
        report.FindingCount.ShouldBe(1);
        store.Findings.Snapshot().ShouldHaveSingleItem().ClearedAt.ShouldBeNull();
    }

    private static WorktreeHealthService CreateService(
        InMemoryWorktreeHealthStore store,
        WorktreeHealthServiceTests.RecordingWorktreeManager manager) =>
        new(
            store,
            store.UnitOfWork,
            manager,
            Options.Create(new DelegationSettings { AllowedRoots = [] }),
            TimeProvider.System,
            NullLogger<WorktreeHealthService>.Instance);
}
