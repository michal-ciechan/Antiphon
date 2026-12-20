using System.Data.Common;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Composition;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2315: deleting a board or project revokes (never widens) every live capability scoped to it, the Restrict
/// foreign keys refuse any delete that would orphan a live grant, and concurrent revokes append exactly one event.
/// Checks after a delete read with a cleared change tracker or a fresh context: the set-based cascade does not refresh
/// tracked rows.
/// </summary>
public partial class DelegationCapabilityTests
{
    private static readonly DateTime C2315Now = new(2026, 12, 19, 0, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task C2315_Deleting_the_scoped_board_revokes_the_grant_and_the_bearer_is_refused()
    {
        await using var h = await Harness.CreateAsync();
        var (board, _) = await h.SeedBoardAsync();
        var sibling = await C2315SiblingBoardAsync(h, board.ProjectId);
        var g = await h.IssueAsync([h.FirstRoot], boardId: board.Id, projectId: board.ProjectId);
        var other = await h.IssueAsync([h.FirstRoot], boardId: sibling.Id);
        var earlier = await h.IssueAsync([h.FirstRoot], boardId: board.Id);
        var r0 = (await h.Caps.RevokeAsync(earlier.Id, CancellationToken.None)).RevokedAt.ShouldNotBeNull();

        await C2315Boards(h.Db).DeleteAsync(board.Id, CancellationToken.None);
        h.Db.ChangeTracker.Clear();

        var ex = await Should.ThrowAsync<ForbiddenException>(() => h.Tasks.AuthenticateAsync(g.Token, CancellationToken.None));
        ex.Message.ShouldBe("capability revoked");
        var row = await h.Db.DelegationCapabilities.AsNoTracking().SingleAsync(c => c.Id == g.Id);
        row.RevokedAt.ShouldBe(C2315Now);
        row.BoardId.ShouldBeNull();
        var revoked = await h.Db.DelegationCapabilityEvents.AsNoTracking()
            .Where(e => e.CapabilityId == g.Id && e.Type == DelegationCapabilityEventType.Revoked).ToListAsync();
        revoked.Count.ShouldBe(1);
        revoked[0].At.ShouldBe(C2315Now);
        revoked[0].Detail.ShouldContain($"boardId={board.Id}");
        revoked[0].Detail.ShouldEndWith("; reason=board-deleted");
        var earlierRow = await h.Db.DelegationCapabilities.AsNoTracking().SingleAsync(c => c.Id == earlier.Id);
        earlierRow.RevokedAt.ShouldBe(r0);
        (await h.Db.DelegationCapabilityEvents.CountAsync(
            e => e.CapabilityId == earlier.Id && e.Type == DelegationCapabilityEventType.Revoked)).ShouldBe(1);
        var kept = await h.Tasks.AuthenticateAsync(other.Token, CancellationToken.None);
        kept.BoardId.ShouldBe(sibling.Id);
    }

    [Test]
    public async Task C2315_A_board_delete_that_empties_its_project_revokes_project_scoped_grants()
    {
        await using var h = await Harness.CreateAsync();
        var (board, _) = await h.SeedBoardAsync();
        var g = await h.IssueAsync([h.FirstRoot], projectId: board.ProjectId);

        var result = await C2315Boards(h.Db).DeleteAsync(board.Id, CancellationToken.None);
        result.ProjectDeleted.ShouldBeTrue();
        h.Db.ChangeTracker.Clear();

        await Should.ThrowAsync<ForbiddenException>(() => h.Tasks.AuthenticateAsync(g.Token, CancellationToken.None));
        (await h.Db.DelegationCapabilityEvents.AsNoTracking()
            .Where(e => e.CapabilityId == g.Id && e.Type == DelegationCapabilityEventType.Revoked)
            .Select(e => e.Detail).SingleAsync()).ShouldEndWith("; reason=project-deleted");
    }

    [Test]
    public async Task C2315_A_live_grant_blocks_a_raw_board_delete()
    {
        await using var h = await Harness.CreateAsync();
        var (board, _) = await h.SeedBoardAsync();
        var g = await h.IssueAsync([h.FirstRoot], boardId: board.Id);
        await h.Db.Database.ExecuteSqlRawAsync("DELETE FROM \"Cards\"; DELETE FROM \"BoardColumns\";");

        var ex = await Should.ThrowAsync<PostgresException>(() =>
            h.Db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM \"Boards\" WHERE \"Id\" = {board.Id}"));
        (ex.SqlState, ex.ConstraintName).ShouldBe((PostgresErrorCodes.ForeignKeyViolation, "FK_DelegationCapabilities_Boards_BoardId"));
        (await h.Db.DelegationCapabilities.AsNoTracking().SingleAsync(c => c.Id == g.Id)).BoardId.ShouldBe(board.Id);
    }

    [Test]
    public async Task C2315_Concurrent_revokes_append_exactly_one_event()
    {
        await using var h = await Harness.CreateAsync();
        var g = await h.IssueAsync([h.FirstRoot]);
        var barrier = new C2315Barrier(2);
        await using var a = new AppDbContext(TestDbFixture.CreateDbContextOptions(h.ConnectionString, new C2315HoldFirstUpdate(barrier)));
        await using var b = new AppDbContext(TestDbFixture.CreateDbContextOptions(h.ConnectionString, new C2315HoldFirstUpdate(barrier)));

        var results = await Task.WhenAll(
            Task.Run(() => Caps(a).RevokeAsync(g.Id, CancellationToken.None)),
            Task.Run(() => Caps(b).RevokeAsync(g.Id, CancellationToken.None)));

        barrier.Arrived.ShouldBe(2);
        await using var check = NewDbFrom(h.ConnectionString);
        (await check.DelegationCapabilityEvents.CountAsync(e => e.CapabilityId == g.Id && e.Type == DelegationCapabilityEventType.Revoked)).ShouldBe(1);
        results[0].RevokedAt.ShouldNotBeNull();
        results[1].RevokedAt.ShouldBe(results[0].RevokedAt);
    }

    [Test]
    public async Task C2315_A_grant_issued_during_the_board_delete_is_never_detached_and_fails_the_delete()
    {
        await using var h = await Harness.CreateAsync();
        var (board, _) = await h.SeedBoardAsync();
        var g = await h.IssueAsync([h.FirstRoot], boardId: board.Id);
        Guid? lateId = null;
        var hook = new C2315AfterFirstUpdate(async () =>
        {
            await using var other = NewDbFrom(h.ConnectionString);
            var late = await Caps(other).IssueAsync(
                new Antiphon.Server.Application.Dtos.IssueDelegationCapabilityRequest("c2315-late", [h.FirstRoot], board.Id, null),
                CancellationToken.None);
            lateId = late.Id;
        });
        await using var deleting = new AppDbContext(TestDbFixture.CreateDbContextOptions(h.ConnectionString, hook));
        var log = new RecordingLogger<BoardRuntimeStore>();

        var ex = await Should.ThrowAsync<Exception>(() => C2315Boards(deleting, log).DeleteAsync(board.Id, CancellationToken.None));
        lateId.ShouldNotBeNull("the late grant was issued between the cascade revoke and the detach");
        log.Entries.Where(e => e.Level == LogLevel.Warning).ShouldBeEmpty("CARD-2633: a rolled-back delete logs no revoke");
        C2315Postgres(ex).ShouldNotBeNull().ConstraintName.ShouldBe("FK_DelegationCapabilities_Boards_BoardId");
        await using var check = NewDbFrom(h.ConnectionString);
        var late = await check.DelegationCapabilities.AsNoTracking().SingleAsync(c => c.Id == lateId);
        (late.BoardId, late.RevokedAt).ShouldBe((board.Id, (DateTime?)null));
        (await check.Boards.AnyAsync(x => x.Id == board.Id)).ShouldBeTrue();
        var rolledBack = await check.DelegationCapabilities.AsNoTracking().SingleAsync(c => c.Id == g.Id);
        (rolledBack.BoardId, rolledBack.RevokedAt).ShouldBe((board.Id, (DateTime?)null));
    }

    [Test]
    public async Task C2315_Deleting_the_scoped_project_revokes_the_grant()
    {
        await using var h = await Harness.CreateAsync();
        var (board, _) = await h.SeedBoardAsync();
        var g = await h.IssueAsync([h.FirstRoot], projectId: board.ProjectId);

        await C2315Projects(h.Db).DeleteAsync(board.ProjectId, force: true, CancellationToken.None);
        h.Db.ChangeTracker.Clear();

        await Should.ThrowAsync<ForbiddenException>(() => h.Tasks.AuthenticateAsync(g.Token, CancellationToken.None));
        var row = await h.Db.DelegationCapabilities.AsNoTracking().SingleAsync(c => c.Id == g.Id);
        (row.RevokedAt, row.ProjectId).ShouldBe((C2315Now, (Guid?)null));
        var revoked = await h.Db.DelegationCapabilityEvents.AsNoTracking()
            .Where(e => e.CapabilityId == g.Id && e.Type == DelegationCapabilityEventType.Revoked).SingleAsync();
        revoked.Detail.ShouldContain($"projectId={board.ProjectId}; reason=project-deleted");
    }

    [Test]
    public async Task C2315_A_live_grant_blocks_a_raw_project_delete()
    {
        await using var h = await Harness.CreateAsync();
        var (board, _) = await h.SeedBoardAsync();
        var g = await h.IssueAsync([h.FirstRoot], projectId: board.ProjectId);
        await h.Db.Database.ExecuteSqlRawAsync("DELETE FROM \"Cards\"; DELETE FROM \"BoardColumns\"; DELETE FROM \"Boards\";");

        var ex = await Should.ThrowAsync<PostgresException>(() =>
            h.Db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM \"Projects\" WHERE \"Id\" = {board.ProjectId}"));
        (ex.SqlState, ex.ConstraintName).ShouldBe((PostgresErrorCodes.ForeignKeyViolation, "FK_DelegationCapabilities_Projects_ProjectId"));
        (await h.Db.DelegationCapabilities.AsNoTracking().SingleAsync(c => c.Id == g.Id)).ProjectId.ShouldBe(board.ProjectId);
    }

    [Test]
    public async Task C2315_A_grant_issued_during_the_project_delete_is_never_detached_and_fails_the_delete()
    {
        await using var h = await Harness.CreateAsync();
        var project = new Project
        {
            Id = Guid.NewGuid(), Name = $"cap-empty-{Guid.NewGuid():N}", GitRepositoryUrl = "https://example.test/cap.git",
            CreatedAt = C2315Now, UpdatedAt = C2315Now,
        };
        h.Db.Projects.Add(project);
        await h.Db.SaveChangesAsync();
        var g = await h.IssueAsync([h.FirstRoot], projectId: project.Id);
        Guid? lateId = null;
        var hook = new C2315AfterFirstUpdate(async () =>
        {
            await using var other = NewDbFrom(h.ConnectionString);
            var late = await Caps(other).IssueAsync(
                new Antiphon.Server.Application.Dtos.IssueDelegationCapabilityRequest("c2315-late-p", [h.FirstRoot], null, project.Id),
                CancellationToken.None);
            lateId = late.Id;
        });
        await using var deleting = new AppDbContext(TestDbFixture.CreateDbContextOptions(h.ConnectionString, hook));

        var ex = await Should.ThrowAsync<Exception>(() => C2315Projects(deleting).DeleteAsync(project.Id, force: false, CancellationToken.None));
        lateId.ShouldNotBeNull("the late grant was issued between the cascade revoke and the detach");
        C2315Postgres(ex).ShouldNotBeNull().ConstraintName.ShouldBe("FK_DelegationCapabilities_Projects_ProjectId");
        await using var check = NewDbFrom(h.ConnectionString);
        var late = await check.DelegationCapabilities.AsNoTracking().SingleAsync(c => c.Id == lateId);
        (late.ProjectId, late.RevokedAt).ShouldBe((project.Id, (DateTime?)null));
        (await check.Projects.AnyAsync(x => x.Id == project.Id)).ShouldBeTrue();
        var rolledBack = await check.DelegationCapabilities.AsNoTracking().SingleAsync(c => c.Id == g.Id);
        (rolledBack.ProjectId, rolledBack.RevokedAt).ShouldBe((project.Id, (DateTime?)null));
    }

    [Test]
    public async Task C2315_Cascade_revokes_log_one_warning_per_reason_after_commit()
    {
        await using var h = await Harness.CreateAsync();
        var (b, _) = await h.SeedBoardAsync();
        var p = b.ProjectId;
        var s = await C2315SiblingBoardAsync(h, p);
        var e = await C2315SiblingBoardAsync(h, p);
        await h.IssueAsync([h.FirstRoot], boardId: b.Id);
        await h.IssueAsync([h.FirstRoot], boardId: b.Id);
        await h.IssueAsync([h.FirstRoot], boardId: s.Id);
        await h.IssueAsync([h.FirstRoot], projectId: p);
        var boardLog = new RecordingLogger<BoardRuntimeStore>();
        h.Db.ChangeTracker.Clear();

        await C2315Boards(h.Db, boardLog).DeleteAsync(e.Id, CancellationToken.None);
        C2315Warnings(boardLog.Entries).ShouldBeEmpty("a delete that revokes nothing logs nothing");
        h.Db.ChangeTracker.Clear();

        await C2315Boards(h.Db, boardLog).DeleteAsync(b.Id, CancellationToken.None);
        C2315Warnings(boardLog.Entries).ShouldBe([$"board|{b.Id}|2|board-deleted"]);

        var projectLog = new RecordingLogger<ProjectRuntimeStore>();
        h.Db.ChangeTracker.Clear();
        await C2315Projects(h.Db, projectLog).DeleteAsync(p, force: true, CancellationToken.None);
        C2315Warnings(projectLog.Entries).ShouldBe([$"project|{p}|1|board-deleted", $"project|{p}|1|project-deleted"]);
    }

    // The structured state values, never the message text.
    private static string[] C2315Warnings(List<RecordingLogEntry> entries) =>
        [.. entries.Where(x => x.Level == LogLevel.Warning).Select(x => string.Join('|',
            x.State.GetValueOrDefault("DeletedKind"), x.State.GetValueOrDefault("DeletedId"),
            x.State.GetValueOrDefault("RevokedCount"), x.State.GetValueOrDefault("Reason")))];

    private static ProjectService C2315Projects(AppDbContext db, ILogger<ProjectRuntimeStore>? logger = null) =>
        new(new ProjectStore(db), new ProjectRuntimeStore(db, logger: logger), new EfUnitOfWork(db), null!,
            Options.Create(new GithubSettings()), NullLogger<ProjectService>.Instance,
            time: new FakeTimeProvider(new DateTimeOffset(C2315Now)));

    private static AppDbContext NewDbFrom(string connectionString) =>
        new(TestDbFixture.CreateDbContextOptions(connectionString));

    private static BoardService C2315Boards(AppDbContext db, ILogger<BoardRuntimeStore>? logger = null) =>
        new(new BoardStore(db), new BoardRuntimeStore(db, logger: logger), new EfUnitOfWork(db), new MockEventBus(),
            new FakeTimeProvider(new DateTimeOffset(C2315Now)));

    private static PostgresException? C2315Postgres(Exception? ex)
    {
        for (; ex is not null; ex = ex.InnerException)
            if (ex is PostgresException p) return p;
        return null;
    }

    private static async Task<Board> C2315SiblingBoardAsync(Harness h, Guid projectId)
    {
        var now = DateTime.UtcNow;
        var board = new Board
        {
            Id = Guid.NewGuid(), ProjectId = projectId, Name = $"Cap sibling {Guid.NewGuid():N}",
            MaxConcurrentSessions = 1, CreatedAt = now, UpdatedAt = now,
        };
        h.Db.Boards.Add(board);
        await h.Db.SaveChangesAsync();
        return board;
    }

    private sealed class C2315Barrier(int parties)
    {
        private readonly TaskCompletionSource _all = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrived;
        public int Arrived => Volatile.Read(ref _arrived);

        public Task ArriveAsync()
        {
            if (Interlocked.Increment(ref _arrived) == parties) _all.TrySetResult();
            return _all.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    private sealed class C2315HoldFirstUpdate(C2315Barrier barrier) : DbCommandInterceptor
    {
        private int _held;

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            await HoldAsync(command);
            return result;
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            await HoldAsync(command);
            return result;
        }

        private async Task HoldAsync(DbCommand command)
        {
            if (command.CommandText.Contains("UPDATE \"DelegationCapabilities\"", StringComparison.Ordinal)
                && Interlocked.Exchange(ref _held, 1) == 0)
                await barrier.ArriveAsync();
        }
    }

    private sealed class C2315AfterFirstUpdate(Func<Task> action) : DbCommandInterceptor
    {
        private int _fired;

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            await FireAsync(command);
            return result;
        }

        public override async ValueTask<int> NonQueryExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            await FireAsync(command);
            return result;
        }

        private async Task FireAsync(DbCommand command)
        {
            if (command.CommandText.Contains("UPDATE \"DelegationCapabilities\"", StringComparison.Ordinal)
                && Interlocked.Exchange(ref _fired, 1) == 0)
                await action().WaitAsync(TimeSpan.FromSeconds(10));
        }
    }
}
