using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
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
    public async Task C2401_SetAsideInventory()
    {
        await using var world = await DesktopLegacyWorld.CreateAsync();
        var root = Path.Combine(world.Fixture.Root, "inventory");
        var common = Path.Combine(world.Fixture.Root, "common");
        var missing = Path.Combine(root, "card-task-aaaaaaaa");
        var original = Path.Combine(root, "card-task-bbbbbbbb");
        var a = WorktreeSetAside.SetAsidePath(missing);
        var b = WorktreeSetAside.SetAsidePath(original);
        var wrong = a[..^1] + (a[^1] == '0' ? '1' : '0');
        var outside = Path.Combine(world.Fixture.Root, "outside");
        var paths = new[] { a, b, original, wrong, outside, Path.Combine(root, ".unrelated") };
        foreach (var path in paths)
        {
            Directory.CreateDirectory(path);
            File.WriteAllText(Path.Combine(path, "sentinel"), Path.GetFileName(path));
        }
        WorktreeSetAside.Record(common, new(original, b, Path.Combine(common, "admin"), world.Now));
        var receipt = Directory.GetFiles(common, "*.json", SearchOption.AllDirectories).Single();
        var before = File.ReadAllBytes(receipt);
        using var link = DirectoryLink.TryCreate(WorktreeSetAside.SetAsidePath(Path.Combine(root, "card-task-cccccccc")), outside);
        link.ShouldNotBeNull();
        var git = Options.Create(new GitSettings { WorktreeBasePath = root, DefaultBranch = "master" });
        var manager = new WorktreeManager(git, world.Clock, NullLogger<WorktreeManager>.Instance);
        var scan = await manager.ScanResidueCandidatesAsync([], default);
        scan.Count(e => e.Path == a).ShouldBe(1, "the detached sibling has no receipt or original");
        scan.Count(e => e.Path == wrong).ShouldBe(0);
        scan.Count(e => e.Path == link.Path).ShouldBe(0);
        scan.Count(e => e.Path == b).ShouldBe(1);
        scan.Select(e => e.Path).Order().ShouldBe(new[] { a, b, original }.Order());
        foreach (var entry in scan.Where(e => e.Path != original))
        {
            entry.Branch.ShouldBeEmpty();
            entry.RepoPath.ShouldBeNull();
            entry.DirectoryExists.ShouldBeTrue();
            entry.Registered.ShouldBeFalse();
        }

        var task = await world.AddTaskAsync(t => { t.RepoPath = null; t.WorktreeBranch = null; }, shape: "none", path: b);
        var settings = Options.Create(new WorktreeResidueSettings { MaxActionsPerRun = 2 });
        var seen = new HashSet<Guid>();
        async Task CheckRunAsync(bool preview, bool execute, int written)
        {
            settings.Value.Execute = execute;
            var log = new RecordingLogger<WorktreeResidueSweepService>();
            WorktreeResidueRunDto? page = null;
            await using (var scope = world.Host.Services.CreateAsyncScope())
            await using (var db = world.Db())
            {
                var service = new WorktreeResidueSweepService(new WorktreeResidueSweepStore(db), new EfUnitOfWork(db),
                    manager, settings, git, world.Clock, log, scope.ServiceProvider.GetRequiredService<TaskWorktreeRetirementService>());
                if (preview) page = await service.PreviewAsync(null, null, default);
                else await service.RunAsync(default);
            }
            await using var read = world.Db();
            var run = (await read.WorktreeResidueRuns.ToListAsync()).Single(r => !seen.Contains(r.Id));
            seen.Add(run.Id);
            var rows = await world.RowsAsync(run.Id);
            var siblings = rows.Where(r => r.Lane == "Inventory" && r.Outcome == "Held" && r.ReasonCode == "set_aside_present").ToList();
            siblings.Count(r => r.Path == b).ShouldBe(1, "a coincident task path cannot absorb a sighting");
            siblings.Select(r => r.Path).Order().ShouldBe(new[] { a, b }.Order());
            foreach (var row in siblings)
            {
                row.Branch.ShouldBeNull();
                row.TaskId.ShouldBeNull();
                row.RetirementId.ShouldBeNull();
                row.OperationId.ShouldBeNull();
                row.LandingOperationId.ShouldBeNull();
                row.LandRequestId.ShouldBeNull();
                row.ActionKey.ShouldBeNull();
                row.AcceptedAt.ShouldBeNull();
                row.DirectoryRemoved.ShouldBeNull();
                row.RegistrationRemoved.ShouldBeNull();
                row.BranchRemoved.ShouldBeNull();
                row.Retryable.ShouldBeNull();
                row.NextAttemptAt.ShouldBeNull();
            }
            run.ActionsAccepted.ShouldBe(0);
            (run.Preview, run.Execute, run.ActionBudget).ShouldBe((preview, execute, 2));
            (run.Candidates, run.Held).ShouldBe((4, 4));
            (run.Deferred, run.Queued, run.Refused, run.Partial, run.Removed).ShouldBe((0, 0, 0, 0, 0));
            rows.Count.ShouldBe(written);
            rows.Single(r => r.Path == original).ReasonCode.ShouldBe("identity_unknown");
            if (written == 4) rows.Single(r => r.TaskId == task.Id).ReasonCode.ShouldBe("release_required");
            else rows.ShouldNotContain(r => r.TaskId != null);
            log.Entries.Single(e => Equals(e.State.GetValueOrDefault("RunId"), run.Id)).State["Rows"].ShouldBe(written);
            if (page is not null)
            {
                page.Id.ShouldBe(run.Id);
                page.Rows.Select(r => (r.Id, r.Path, r.ReasonCode)).OrderBy(r => r.Id)
                    .ShouldBe(rows.Select(r => (r.Id, r.Path, r.ReasonCode)).OrderBy(r => r.Id));
            }
            var cursors = await read.WorktreeResidueCandidateCursors.ToListAsync();
            if (preview) cursors.ShouldBeEmpty();
            else cursors.ShouldHaveSingleItem().CandidateKey.ShouldBe(WorktreeResidueSweepService.TaskCursorKey(task.Id));
            (await read.TaskWorktreeRetirementAttempts.AnyAsync()).ShouldBeFalse();
        }

        await CheckRunAsync(preview: true, execute: false, written: 4);
        await CheckRunAsync(preview: false, execute: false, written: 4);
        await CheckRunAsync(preview: false, execute: true, written: 3);
        (await world.ReleasesAsync(task)).ShouldBeEmpty();

        var recording = new RecordingResidueWorktrees { Scan = [.. scan] };
        var store = new InMemoryWorktreeResidueSweepStore();
        var logger = new RecordingLogger<WorktreeResidueSweepService>();
        var legacy = new WorktreeResidueSweepService(store, store.UnitOfWork, recording, settings, git, world.Clock, logger);
        var result = await legacy.RunAsync(default);
        recording.Inspections.Count(p => p == a || p == b).ShouldBe(0);
        recording.Inspections.ShouldHaveSingleItem().ShouldBe(original);
        result.Execute.ShouldBeTrue();
        foreach (var path in new[] { a, b })
        {
            var row = result.Rows.Single(r => r.Path == path);
            (row.Label, row.Keep, row.Detail).ShouldBe((WorktreeResidueLabel.Unknown, true, "set_aside_present"));
            row.TaskId.ShouldBeNull();
        }
        result.Counts.Eligible.ShouldBe(0);
        result.Removed.ShouldBe(0);
        recording.RemoveCalls.ShouldBe(0);
        recording.TypedRemovalRequests.ShouldBeEmpty();

        var leaf = Path.GetFileName(a);
        recording.Scan.Clear();
        recording.Scan.Add(scan.Single(e => e.Path == a) with { Path = Path.Combine(root, new string('x', 1000), leaf) });
        await legacy.PreviewAsync(null, null, default);
        store.Candidates.Snapshot().ShouldHaveSingleItem().Path.ShouldBe(leaf);
        logger.Entries.ShouldContain(e => e.Level == LogLevel.Warning && e.Message.Contains(leaf));
        foreach (var path in paths)
            File.ReadAllText(Path.Combine(path, "sentinel")).ShouldBe(Path.GetFileName(path));
        File.ReadAllBytes(receipt).ShouldBe(before);
        WorktreeSetAside.Read(common, missing).ShouldBeNull();
    }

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
        var service = new WorktreeResidueSweepService(new WorktreeResidueSweepStore(db), new EfUnitOfWork(db), manager, Options.Create(new WorktreeResidueSettings()), Options.Create(new GitSettings { DefaultBranch = "master" }), TimeProvider.System, NullLogger<WorktreeResidueSweepService>.Instance);
        db.AgentTasks.Add(new AgentTask { Id = Guid.NewGuid(), Goal = "repo scan", WorkingDirectory = repo.Path, RepoPath = repo.Path, CreatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        var preview = await service.PreviewAsync(null, null, default);
        preview.Removed.ShouldBe(0, "scan-is-not-cleanup-authority");
        foreach (var row in scan)
            WorktreeResidueSweepService.ClassifyOne(new(row.Path, row.Branch, row.RepoPath, "master", null, row.DirectoryExists, true, true, 0, false, false), Settings, Now).Keep.ShouldBeTrue("orphan-retained");
    }

    private static readonly DateTime Now = new(2026, 9, 4, 12, 0, 0, DateTimeKind.Utc);
    private static readonly WorktreeResidueSettings Settings = new() { MinSettledMinutes = 120 };

    // The classification cases and the run cases that need no PostgreSQL or git moved to WorktreeResidueSweepUnitTests (CARD-1729 Phase 9).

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
                new WorktreeResidueSweepStore(db), new EfUnitOfWork(db), manager, Options.Create(reportSettings), Options.Create(gitSettings), clock,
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
                new WorktreeResidueSweepStore(db), new EfUnitOfWork(db), manager, Options.Create(executeSettings), Options.Create(gitSettings), clock,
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
            new WorktreeResidueSweepStore(db), new EfUnitOfWork(db), new RecordingResidueWorktrees(), Options.Create(new WorktreeResidueSettings { Execute = false }),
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

    internal sealed class RecordingResidueWorktrees : Antiphon.Server.Application.Interfaces.IWorktreeManager
    {
        public List<WorktreeResidueScanEntry> Scan { get; init; } = [];
        public List<string?> Inspections { get; } = [];
        public int RemoveCalls { get; private set; }
        public List<WorktreeRemovalRequest> TypedRemovalRequests { get; } = [];

        public Task<WorktreeRemoval> TryRemoveAsync(string repoPath, string worktreePath, string? mergedInto, CancellationToken ct)
        {
            RemoveCalls++;
            return Task.FromResult(new WorktreeRemoval(false, false, false, "typed_removal_authority_required"));
        }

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
            string? repoPath, string? worktreePath, string? branch, string targetRef, CancellationToken ct)
        {
            Inspections.Add(worktreePath);
            return Task.FromResult(new WorktreeResidueGitState(false, true, 0, false, false));
        }
    }

    internal sealed class ListLogger<T> : ILogger<T>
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
