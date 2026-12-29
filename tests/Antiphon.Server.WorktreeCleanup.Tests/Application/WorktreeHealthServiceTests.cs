using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0147 S3: classify / upsert / clear stuck <c>feat/card-task-*</c> worktrees.
/// Detection only — the sweep must never prune.
/// </summary>
[Category("Integration")]
public sealed class WorktreeHealthServiceTests
{
    // The classification cases and the sweep cases that need no PostgreSQL moved to WorktreeHealthServiceUnitTests (CARD-1729 Phase 9).

    [Test]
    public async Task sweep_upserts_then_clears_when_the_shape_is_gone_and_never_prunes()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        using var repo = new TempRepo();
        var id = Guid.NewGuid();
        var shortId = DelegationReportFormatter.Short(id);
        db.AgentTasks.Add(new AgentTask
        {
            Id = id,
            RootTaskId = id,
            Title = "stuck init",
            Goal = "stuck init",
            Role = AgentTaskRole.Debug,
            Status = AgentTaskStatus.Working,
            Workspace = WorkspaceMode.Worktree,
            WorkingDirectory = repo.Path,
            RepoPath = repo.Path,
            WorktreePath = Path.Combine(repo.Path, "gone"),
            WorktreeBranch = $"feat/card-task-{shortId}",
            CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        var manager = new RecordingWorktreeManager
        {
            KnownRepos = [repo.Path],
            Scan =
            [
                new DelegateWorktreeScanEntry(
                    repo.Path,
                    Path.Combine(repo.Path, "gone"),
                    $"feat/card-task-{shortId}",
                    shortId,
                    Registered: true,
                    Locked: true,
                    LockReason: "initializing",
                    DirectoryExists: false,
                    GitFileExists: false),
            ],
        };
        var clock = new MutableClock(new DateTimeOffset(2026, 9, 3, 12, 0, 0, TimeSpan.Zero));
        var service = CreateService(db, manager, clock);

        var first = await service.SweepAsync(CancellationToken.None);
        first.FindingCount.ShouldBe(2);
        first.Findings.ShouldContain(f => f.Shape == nameof(WorktreeHealthShape.LockedMissing) && f.TaskId == id);
        first.Findings.ShouldContain(f => f.Shape == nameof(WorktreeHealthShape.OpenTaskUnhealthy) && f.TaskId == id);
        manager.RemoveCalls.ShouldBe(0);
        manager.PruneCalls.ShouldBe(0);

        clock.Advance(TimeSpan.FromMinutes(1));
        var second = await service.SweepAsync(CancellationToken.None);
        second.FindingCount.ShouldBe(2);
        await using (var verify = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString)))
        {
            var rows = await verify.WorktreeHealthFindings.ToListAsync();
            rows.Count.ShouldBe(2);
            rows.ShouldAllBe(r => r.ClearedAt == null);
            rows.ShouldAllBe(r => r.LastSeenAt > r.FirstSeenAt);
        }

        manager.Scan = [];
        clock.Advance(TimeSpan.FromMinutes(1));
        var third = await service.SweepAsync(CancellationToken.None);
        third.FindingCount.ShouldBe(0);
        await using (var verify = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString)))
        {
            var rows = await verify.WorktreeHealthFindings.ToListAsync();
            rows.Count.ShouldBe(2);
            rows.ShouldAllBe(r => r.ClearedAt != null);
        }

        manager.RemoveCalls.ShouldBe(0, "the sweep is detection only");
        manager.PruneCalls.ShouldBe(0, "the sweep is detection only");
    }

    private static WorktreeHealthService CreateService(
        AppDbContext db,
        RecordingWorktreeManager manager,
        TimeProvider? clock = null) =>
        new(
            new WorktreeHealthStore(db), new EfUnitOfWork(db),
            manager,
            Options.Create(new DelegationSettings { AllowedRoots = [] }),
            clock ?? TimeProvider.System,
            NullLogger<WorktreeHealthService>.Instance);

    internal sealed class RecordingWorktreeManager : IWorktreeManager
    {
        public List<DelegateWorktreeScanEntry> Scan { get; set; } = [];
        public List<string> KnownRepos { get; init; } = [];
        public int RemoveCalls { get; private set; }
        public int PruneCalls { get; private set; }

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

        public Task<int> PruneStaleAsync(CancellationToken ct)
        {
            PruneCalls++;
            return Task.FromResult(0);
        }

        public Task<IReadOnlyList<DelegateWorktreeScanEntry>> ScanDelegateWorktreesAsync(
            string repoPath, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<DelegateWorktreeScanEntry>>(Scan);

        public Task<IReadOnlyList<string>> ListKnownDelegateRepoPathsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>(KnownRepos);
    }

    private sealed class MutableClock : TimeProvider
    {
        private DateTimeOffset _utcNow;
        public MutableClock(DateTimeOffset utcNow) => _utcNow = utcNow;
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void Advance(TimeSpan delta) => _utcNow += delta;
    }

    internal sealed class TempRepo : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("antiphon-c0147-health").FullName;

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); }
            catch (IOException) { }
        }
    }
}
