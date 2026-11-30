using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Data.Seeding;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

[Category("Integration")]
public sealed class PipelineDefinitionMigrationTests
{
    [Test]
    [Arguments(CardWorkflowRunStatus.Queued, CardWorkflowRunStatus.Queued, true)]
    [Arguments(CardWorkflowRunStatus.Queued, CardWorkflowRunStatus.Running, true)]
    [Arguments(CardWorkflowRunStatus.Running, CardWorkflowRunStatus.Running, true)]
    [Arguments(CardWorkflowRunStatus.Completed, CardWorkflowRunStatus.Queued, false)]
    [Arguments(CardWorkflowRunStatus.Canceled, CardWorkflowRunStatus.Queued, false)]
    [Arguments(CardWorkflowRunStatus.Failed, CardWorkflowRunStatus.Running, false)]
    public async Task Open_run_index_refuses_a_second_open_run_and_allows_a_closed_one(
        CardWorkflowRunStatus first, CardWorkflowRunStatus second, bool refuse)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var cardId = await SeedCardAsync(db);
        await DatabaseSeeder.SeedPipelineDefinitionsAsync(db, PipelineDefinitions.StandardPipeline, CancellationToken.None);
        var definition = await db.PipelineDefinitions.SingleAsync(d => d.Id == PipelineDefinitions.StandardPipelineId);
        db.CardWorkflowRuns.Add(NewRun(cardId, definition.ActiveRevisionId!.Value, first));
        await db.SaveChangesAsync();
        db.CardWorkflowRuns.Add(NewRun(cardId, definition.ActiveRevisionId.Value, second));
        if (refuse)
        {
            var ex = await Should.ThrowAsync<DbUpdateException>(() => db.SaveChangesAsync());
            var postgres = ex.InnerException.ShouldBeOfType<PostgresException>();
            postgres.SqlState.ShouldBe(PostgresErrorCodes.UniqueViolation);
            postgres.ConstraintName.ShouldBe("IX_CardWorkflowRuns_CardId_Open");
        }
        else
        {
            await db.SaveChangesAsync();
            (await db.CardWorkflowRuns.CountAsync(r => r.CardId == cardId)).ShouldBe(2);
        }
    }

    [Test]
    [Arguments("StagesJson")]
    [Arguments("RevisionNumber")]
    [Arguments("DefinitionId")]
    public async Task Revision_columns_cannot_change_after_insert(string column)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        await DatabaseSeeder.SeedPipelineDefinitionsAsync(db, PipelineDefinitions.StandardPipeline, CancellationToken.None);
        db.ChangeTracker.Clear();
        var revision = await db.PipelineDefinitionRevisions.SingleAsync();
        switch (column)
        {
            case "StagesJson": revision.StagesJson = "[]"; break;
            case "RevisionNumber": revision.RevisionNumber++; break;
            case "DefinitionId": revision.DefinitionId = Guid.NewGuid(); break;
        }
        await Should.ThrowAsync<InvalidOperationException>(() => db.SaveChangesAsync());
    }

    [Test]
    public async Task Run_revision_cannot_change_after_insert()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var cardId = await SeedCardAsync(db);
        await DatabaseSeeder.SeedPipelineDefinitionsAsync(db, PipelineDefinitions.StandardPipeline, CancellationToken.None);
        var revisionId = (await db.PipelineDefinitions.SingleAsync(d => d.Id == PipelineDefinitions.StandardPipelineId)).ActiveRevisionId!.Value;
        var run = NewRun(cardId, revisionId, CardWorkflowRunStatus.Queued);
        db.CardWorkflowRuns.Add(run);
        await db.SaveChangesAsync();

        run.PipelineDefinitionRevisionId = Guid.NewGuid();
        await Should.ThrowAsync<InvalidOperationException>(() => db.SaveChangesAsync());
    }

    private static CardWorkflowRun NewRun(Guid cardId, Guid revisionId, CardWorkflowRunStatus status) => new()
    {
        Id = Guid.NewGuid(), CardId = cardId, PipelineDefinitionId = PipelineDefinitions.StandardPipelineId,
        PipelineDefinitionRevisionId = revisionId, WorkflowName = PipelineDefinitions.StandardPipelineName,
        Status = status, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
    };

    private static async Task<Guid> SeedCardAsync(AppDbContext db)
    {
        var now = DateTime.UtcNow;
        var project = new Project { Id = Guid.NewGuid(), Name = "p-" + Guid.NewGuid().ToString("N"),
            GitRepositoryUrl = "", CreatedAt = now, UpdatedAt = now };
        var board = new Board { Id = Guid.NewGuid(), ProjectId = project.Id, Name = "B",
            CreatedAt = now, UpdatedAt = now };
        var column = new BoardColumn { Id = Guid.NewGuid(), BoardId = board.Id, Name = "Backlog",
            StateKey = "backlog", CardStatus = CardStatus.Backlog, CreatedAt = now, UpdatedAt = now };
        var card = new Card { Id = Guid.NewGuid(), BoardId = board.Id, BoardColumnId = column.Id,
            Identifier = "CARD-0001", Title = "Fixture", Description = "fixture", Status = CardStatus.Backlog,
            LabelsJson = "[]", ConcurrencyToken = Guid.NewGuid(), CreatedAt = now, UpdatedAt = now };
        db.Add(project); db.Add(board); db.Add(column); db.Add(card);
        await db.SaveChangesAsync();
        return card.Id;
    }

}
