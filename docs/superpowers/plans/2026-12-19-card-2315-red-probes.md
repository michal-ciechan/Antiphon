# CARD-2315 red probes (TestDesign 7c43f231)

Scratch source that TestDesign compiled and ran on `cf0e7e0db2` (master `8fb23c7148` differs only in
unrelated phone-home/review files) on server2, 2026-12-19. It is the starting point for S1's
`tests/Antiphon.Tests/Application/DelegationCapabilityTests.C2315.cs`, not a compiled file. To build
it, S1 makes `DelegationCapabilityTests` `partial` and adds
`public string ConnectionString => _schema.ConnectionString;` to its private `Harness`.

Observed on base (3 runs, all 7 executed, 7 failed, each at the intended assertion):

| Probe | Red at |
|---|---|
| `C2315_Deleting_the_scoped_board_revokes_the_grant_and_the_bearer_is_refused` (T-1) | `Should.ThrowAsync<ForbiddenException>` on `AuthenticateAsync(g)`: "should throw ... but did not" (the widened bearer authenticates) |
| `C2315_Deleting_the_scoped_project_revokes_the_grant` (T-2) | same, after `ProjectService.DeleteAsync(force: true)` |
| `C2315_A_board_delete_that_empties_its_project_revokes_project_scoped_grants` (T-3) | same, after the board delete reports `ProjectDeleted` |
| `C2315_A_live_grant_blocks_a_raw_board_delete` (T-4a) | `Should.ThrowAsync<PostgresException>`: the raw delete succeeds (SET NULL) |
| `C2315_A_live_grant_blocks_a_raw_project_delete` (T-4b) | same for `Projects` |
| `C2315_Concurrent_revokes_append_exactly_one_event` (T-5) | event count "should be 1 but was 2"; the barrier saw both parties (R-5 confirmed) |
| `C2315_A_grant_issued_during_the_board_delete_is_never_detached_and_fails_the_delete` (T-8) | `Should.ThrowAsync<Exception>` on the delete: "should throw ... but did not" |

T-1 below lacks the already-revoked grant R that the verification design adds (G-3), and T-9 (the
empty-project variant of T-8) was not probed; both are added at S1 and must show red there.
Per-test durations on loaded server2 (load 22-29): 1.4-4.8 s; row wall 25-39 s.

```csharp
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
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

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

        var ex = await Should.ThrowAsync<Exception>(() => C2315Boards(deleting).DeleteAsync(board.Id, CancellationToken.None));
        lateId.ShouldNotBeNull("the late grant was issued between the cascade revoke and the detach");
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

    private static ProjectService C2315Projects(AppDbContext db) =>
        new(new ProjectStore(db), new ProjectRuntimeStore(db), new EfUnitOfWork(db), null!,
            Options.Create(new GithubSettings()), NullLogger<ProjectService>.Instance,
            time: new FakeTimeProvider(new DateTimeOffset(C2315Now)));

    private static AppDbContext NewDbFrom(string connectionString) =>
        new(TestDbFixture.CreateDbContextOptions(connectionString));

    private static BoardService C2315Boards(AppDbContext db) =>
        new(new BoardStore(db), new BoardRuntimeStore(db), new EfUnitOfWork(db), new MockEventBus(),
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
```
