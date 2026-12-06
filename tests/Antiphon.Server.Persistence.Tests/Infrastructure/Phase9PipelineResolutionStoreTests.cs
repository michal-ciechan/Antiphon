using Antiphon.Server.Application.Services;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Data.Seeding;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9PipelineResolutionStoreTests
{
    [Test]
    public async Task Board_project_and_definition_reads_include_and_track_as_the_resolution_did()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        await DatabaseSeeder.SeedPipelineDefinitionsAsync(db, PipelineDefinitions.StandardPipeline, default);
        var (boardId, _) = await Phase9Rows.BoardWithCardAsync(db, "CARD-0001");
        var projectId = await db.Boards.Where(b => b.Id == boardId).Select(b => b.ProjectId).SingleAsync();
        await db.Projects.Where(p => p.Id == projectId)
            .ExecuteUpdateAsync(u => u.SetProperty(p => p.DefaultPipelineDefinitionId, PipelineDefinitions.StandardPipelineId));
        db.ChangeTracker.Clear();
        var store = new PipelineResolutionStore(db);

        var board = await store.FindBoardWithProjectAsync(boardId, default);
        board!.Project.Id.ShouldBe(projectId, "the project is included");
        db.Entry(board).State.ShouldBe(EntityState.Unchanged, "the board stays tracked");
        (await store.FindBoardWithProjectAsync(Guid.NewGuid(), default)).ShouldBeNull();
        db.ChangeTracker.Clear();

        (await store.ReadProjectDefaultPipelineIdAsync(projectId, default)).ShouldBe(PipelineDefinitions.StandardPipelineId);
        await Should.ThrowAsync<InvalidOperationException>(() => store.ReadProjectDefaultPipelineIdAsync(Guid.NewGuid(), default));

        var definition = await store.FindDefinitionAsync(PipelineDefinitions.StandardPipelineId, default);
        definition!.ActiveRevision.ShouldNotBeNull("the active revision is included");
        definition.ActiveRevision.Id.ShouldBe(definition.ActiveRevisionId!.Value);
        (await store.FindDefinitionAsync(Guid.NewGuid(), default)).ShouldBeNull();
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }
}
