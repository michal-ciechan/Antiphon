using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-1729 Phase 9: the EF <see cref="BoardWorkflowStore"/> against Postgres, on the unit-of-work behaviour its
/// in-memory fake reproduces: a re-read returns the tracked instance unchanged and links new rows to the loaded board,
/// a save writes only changed properties, and (BoardId, Version) is unique.
/// </summary>
[Category("Integration")]
public sealed class BoardWorkflowStoreTests
{
    [Test]
    public async Task Tracks_reads_saves_changes_and_refuses_a_duplicate_version()
    {
        var options = TestDbFixture.CreateDbContextOptions();
        Guid boardId;
        await using (var seed = new AppDbContext(options))
            (boardId, _) = await Phase9Rows.BoardWithCardAsync(seed, "CARD-" + Guid.NewGuid().ToString("N")[..6]);
        var v1 = Definition(boardId, 1);
        await using (var seed = new AppDbContext(options))
        {
            seed.BoardWorkflowDefinitions.Add(v1);
            await seed.SaveChangesAsync();
        }

        await using var first = new AppDbContext(options);
        await using var second = new AppDbContext(options);
        var firstStore = new BoardWorkflowStore(first);
        var secondStore = new BoardWorkflowStore(second);
        var board = (await firstStore.FindBoardAsync(boardId, CancellationToken.None)).ShouldNotBeNull();
        board.Project.ShouldNotBeNull();
        board.WorkflowDefinitions.Single().Id.ShouldBe(v1.Id);
        var secondBoard = (await secondStore.FindBoardAsync(boardId, CancellationToken.None)).ShouldNotBeNull();

        // The first unit of work deactivates v1 and adds v2.
        board.WorkflowDefinitions.Single().IsActive = false;
        var v2 = Definition(boardId, 2);
        firstStore.AddDefinition(v2);
        await firstStore.SaveAsync(CancellationToken.None);

        // The second sees v2 on a fresh read, keeps its stale tracked v1, and its save writes nothing back to v1.
        var seen = await secondStore.DefinitionsAsync(boardId, CancellationToken.None);
        seen.Select(d => d.Version).ToArray().ShouldBe(new[] { 1, 2 });
        seen[0].ShouldBeSameAs(secondBoard.WorkflowDefinitions.First(d => d.Version == 1));
        seen[0].IsActive.ShouldBeTrue("a tracked row is not refreshed by a re-read");
        secondBoard.WorkflowDefinitions.Select(d => d.Version).Order().ToArray().ShouldBe(new[] { 1, 2 }, "the new row is linked to the board");
        secondBoard.Name = "renamed";
        await secondStore.SaveAsync(CancellationToken.None);

        await using (var verify = new AppDbContext(options))
        {
            (await verify.BoardWorkflowDefinitions.AsNoTracking().SingleAsync(d => d.Id == v1.Id)).IsActive.ShouldBeFalse();
            (await verify.Boards.AsNoTracking().SingleAsync(b => b.Id == boardId)).Name.ShouldBe("renamed");
        }

        secondStore.AddDefinition(Definition(boardId, 2));
        await Should.ThrowAsync<DbUpdateException>(() => secondStore.SaveAsync(CancellationToken.None));
    }

    private static BoardWorkflowDefinition Definition(Guid boardId, int version) => new()
    {
        Id = Guid.NewGuid(),
        BoardId = boardId,
        Version = version,
        Name = $"v{version}",
        Content = $"---\nname: v{version}\n---\nWork.",
        IsActive = true,
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow,
    };
}
