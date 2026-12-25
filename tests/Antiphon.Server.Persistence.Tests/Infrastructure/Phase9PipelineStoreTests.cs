using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9PipelineStoreTests
{
    [Test]
    public async Task Pipeline_definition_reads_its_active_revision_and_respects_archive_filter()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var store = new PipelineDefinitionStore(db);
        var unitOfWork = new EfUnitOfWork(db);
        var now = DateTime.UtcNow;
        var definition = new PipelineDefinition
        {
            Id = Guid.NewGuid(), Name = "Custom", Source = PipelineDefinitionSource.Custom,
            CreatedAt = now, UpdatedAt = now,
        };
        var revision = new PipelineDefinitionRevision
        {
            Id = Guid.NewGuid(), DefinitionId = definition.Id, RevisionNumber = 1,
            StagesJson = "[]", ContentHash = "fixture", CreatedAt = now,
        };

        store.AddDefinition(definition);
        await unitOfWork.SaveAsync(default);
        store.AddRevision(revision);
        await unitOfWork.SaveAsync(default);
        definition.ActiveRevisionId = revision.Id;
        definition.ArchivedAt = now;
        await unitOfWork.SaveAsync(default);
        db.ChangeTracker.Clear();

        (await store.NameExistsAsync("CUSTOM", default)).ShouldBeTrue();
        (await store.LatestRevisionNumberAsync(definition.Id, default)).ShouldBe(1);
        (await store.FindAsync(definition.Id, default))!.ActiveRevision!.Id.ShouldBe(revision.Id);
        (await store.ListAsync(false, default)).ShouldNotContain(row => row.Id == definition.Id);
        (await store.ListAsync(true, default)).Single(row => row.Id == definition.Id)
            .ActiveRevision!.Id.ShouldBe(revision.Id);
    }

    [Test]
    public async Task Keep_six_queries_scope_candidates_and_count_only_non_specialist_open_tasks()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var now = new DateTime(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc);
        var project = new Project { Id = Guid.NewGuid(), Name = "shortfall", GitRepositoryUrl = "", CreatedAt = now, UpdatedAt = now };
        var board = new Board { Id = Guid.NewGuid(), ProjectId = project.Id, Name = "board", CreatedAt = now, UpdatedAt = now };
        var column = new BoardColumn
        {
            Id = Guid.NewGuid(), BoardId = board.Id, Name = "Backlog", StateKey = "backlog",
            CardStatus = CardStatus.Backlog, CreatedAt = now, UpdatedAt = now,
        };
        var candidate = new Card
        {
            Id = Guid.NewGuid(), BoardId = board.Id, BoardColumnId = column.Id, Identifier = "CARD-9001",
            Title = "Ready", Status = CardStatus.Backlog, LabelsJson = "[]", CreatedAt = now, UpdatedAt = now,
        };
        db.AddRange(project, board, column, candidate,
            TaskRow(AgentTaskRole.Code, AgentTaskStatus.Working, now),
            TaskRow(AgentTaskRole.Plan, AgentTaskStatus.Succeeded, now.AddHours(1), now.AddHours(2)),
            TaskRow(AgentTaskRole.Check, AgentTaskStatus.Working, now.AddHours(3)));
        await db.SaveChangesAsync();

        var store = new KeepSixShortfallStore(db);
        (await store.ReadBoardProjectsAsync([board.Id, Guid.NewGuid()], default)).Values.ShouldBe([project.Id]);
        (await store.ReadCandidatesAsync([board.Id], now, default))[board.Id].ShouldBe([candidate.Identifier]);
        (await store.ReadCandidatesAsync([Guid.NewGuid()], now, default)).ShouldBeEmpty();
        var rollup = (await store.ReadProjectRollupsAsync([project.Id], default))[project.Id];
        rollup.Open.ShouldBe(1);
        rollup.LastCreated.ShouldBe(now.AddHours(1));
        rollup.LastCompleted.ShouldBe(now.AddHours(2));

        AgentTask TaskRow(AgentTaskRole role, AgentTaskStatus status, DateTime createdAt, DateTime? completedAt = null)
        {
            var id = Guid.NewGuid();
            return new AgentTask
            {
                Id = id, RootTaskId = id, ProjectId = project.Id, Title = "shortfall", Goal = "shortfall",
                Role = role, Status = status, Workspace = WorkspaceMode.ReadOnly, WorkingDirectory = "/tmp/shortfall",
                CreatedAt = createdAt, CompletedAt = completedAt,
            };
        }
    }
}
