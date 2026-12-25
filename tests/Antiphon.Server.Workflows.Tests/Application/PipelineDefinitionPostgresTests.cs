using Antiphon.Server.Composition;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Domain.ValueObjects;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Data.Seeding;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;
using static Antiphon.Tests.Application.PipelineDefinitionServiceTests;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public sealed class PipelineDefinitionPostgresTests
{
    [Test]
    public async Task BuiltIn_refuses_revision_and_archive_but_clones()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = Context(schema);
        await DatabaseSeeder.SeedPipelineDefinitionsAsync(db, PipelineDefinitions.StandardPipeline, CancellationToken.None);
        var service = CreateService(db);
        (await Should.ThrowAsync<ConflictException>(() => service.AddRevisionAsync(
            PipelineDefinitions.StandardPipelineId, new([Code()], "x"), CancellationToken.None)))
            .Code.ShouldBe("pipeline_definition_builtin");
        (await Should.ThrowAsync<ConflictException>(() => service.ArchiveAsync(
            PipelineDefinitions.StandardPipelineId, new(), CancellationToken.None)))
            .Code.ShouldBe("pipeline_definition_builtin");
        var clone = await service.CloneAsync(PipelineDefinitions.StandardPipelineId, "Mine", CancellationToken.None);
        var builtin = await service.GetAsync(PipelineDefinitions.StandardPipelineId, CancellationToken.None);
        clone.Source.ShouldBe(PipelineDefinitionSource.Custom);
        clone.Id.ShouldNotBe(builtin.Id);
        clone.ActiveRevision!.RevisionNumber.ShouldBe(1);
        clone.ActiveRevision!.ContentHash.ShouldBe(builtin.ActiveRevision!.ContentHash);
        clone.ActiveRevision.Stages.Select(s => s.Role).ShouldBe(builtin.ActiveRevision.Stages.Select(s => s.Role));
        (await db.PipelineDefinitionRevisions.SingleAsync(r => r.Id == clone.ActiveRevisionId)).StagesJson
            .ShouldBe((await db.PipelineDefinitionRevisions.SingleAsync(r => r.Id == builtin.ActiveRevisionId)).StagesJson);
    }

    [Test]
    public async Task AddRevision_appends_N_plus_1_and_moves_the_active_pointer_in_one_transaction()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = Context(schema);
        var service = CreateService(db);
        var created = await service.CreateAsync(new("Mine", "", [Code()]), CancellationToken.None);
        await using var holder = Context(schema);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        await db.Database.OpenConnectionAsync(ct);
        var workerPid = (await db.Database.SqlQueryRaw<int>("SELECT pg_backend_pid() AS \"Value\"")
            .ToListAsync(ct)).Single();
        await using var held = await holder.Database.BeginTransactionAsync(ct);
        await holder.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtext({created.Id.ToString()}))", ct);

        var revision = service.AddRevisionAsync(created.Id,
            new([new(AgentTaskRole.Code, "stage-code", ["code", "none"])], "tighten"), ct);
        try
        {
            while (!revision.IsCompleted && !(await holder.Database.SqlQuery<bool>(
                       $"SELECT pg_backend_pid() = ANY(pg_blocking_pids({workerPid})) AS \"Value\"")
                       .ToListAsync(ct)).Single())
                await Task.Delay(20, ct);
            revision.IsCompleted.ShouldBeFalse("the revision writer waits for the legacy definition lock");
            await held.CommitAsync(ct);
        }
        finally
        {
            await held.DisposeAsync();
            await revision;
        }

        var revised = await revision;
        revised.ActiveRevision!.RevisionNumber.ShouldBe(2);
        revised.ActiveRevision.ChangeNote.ShouldBe("tighten");
        revised.ActiveRevisionId.ShouldNotBe(created.ActiveRevisionId);
        (await db.PipelineDefinitionRevisions.CountAsync(r => r.DefinitionId == created.Id)).ShouldBe(2);
        (await Should.ThrowAsync<ValidationException>(() => service.AddRevisionAsync(created.Id,
            new([new(AgentTaskRole.Code, "stage-code", ["ship"])], null), CancellationToken.None)))
            .Code.ShouldBe("pipeline_stage_next_unknown");
        (await db.PipelineDefinitionRevisions.CountAsync(r => r.DefinitionId == created.Id)).ShouldBe(2);
        (await Should.ThrowAsync<ValidationException>(() => service.AddRevisionAsync(created.Id,
            new([Code()], new string('x', 401)), CancellationToken.None)))
            .Code.ShouldBe("pipeline_revision_note_too_long");
        (await service.GetAsync(created.Id, CancellationToken.None)).ActiveRevisionId
            .ShouldBe(revised.ActiveRevisionId);
    }

    [Test]
    public async Task Archived_definition_is_refused_at_pointer_write_but_an_existing_pointer_still_resolves()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = Context(schema);
        await DatabaseSeeder.SeedPipelineDefinitionsAsync(db, PipelineDefinitions.StandardPipeline, CancellationToken.None);
        var service = CreateService(db);
        var custom = await service.CreateAsync(new("Archived", "", [Code()]), CancellationToken.None);
        var (board, card) = await SeedBoardAsync(db);
        board.PipelineDefinitionId = custom.Id;
        await db.SaveChangesAsync();
        await service.ArchiveAsync(custom.Id, new("old", "tester"), CancellationToken.None);
        (await Should.ThrowAsync<ConflictException>(() => new BoardService(new BoardStore(db), new BoardRuntimeStore(db), new EfUnitOfWork(db), new MockEventBus(), TimeProvider.System)
            .SetPipelineAsync(board.Id, custom.Id, CancellationToken.None))).Code.ShouldBe("pipeline_definition_archived");
        var resolved = await new PipelineResolution(new PipelineResolutionStore(db)).ResolveForCardAsync(card, CancellationToken.None);
        resolved.Definition.Id.ShouldBe(custom.Id);
        resolved.Source.ShouldBe("board");
        (await service.ListAsync(false, CancellationToken.None)).Select(d => d.Id).ShouldNotContain(custom.Id);
        await service.UnarchiveAsync(custom.Id, CancellationToken.None);
        (await new BoardService(new BoardStore(db), new BoardRuntimeStore(db), new EfUnitOfWork(db), new MockEventBus(), TimeProvider.System)
            .SetPipelineAsync(board.Id, custom.Id, CancellationToken.None)).PipelineDefinitionId.ShouldBe(custom.Id);
    }

    internal static PipelineDefinitionService CreateService(AppDbContext db) =>
        new(new PipelineDefinitionStore(db), new EfUnitOfWork(db), new EfAdvisoryLocks(db), TimeProvider.System);

    internal static AppDbContext Context(IsolatedTestSchema schema) =>
        new(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));

    internal static async Task<(Board Board, Card Card)> SeedBoardAsync(AppDbContext db)
    {
        var now = DateTime.UtcNow;
        var project = new Project { Id = Guid.NewGuid(), Name = "p-" + Guid.NewGuid().ToString("N"),
            GitRepositoryUrl = "", CreatedAt = now, UpdatedAt = now };
        var board = new Board { Id = Guid.NewGuid(), ProjectId = project.Id, Project = project,
            Name = "b-" + Guid.NewGuid().ToString("N"), CreatedAt = now, UpdatedAt = now };
        var column = new BoardColumn { Id = Guid.NewGuid(), BoardId = board.Id, StateKey = "backlog",
            Name = "Backlog", CardStatus = CardStatus.Backlog, CreatedAt = now, UpdatedAt = now };
        var card = new Card { Id = Guid.NewGuid(), BoardId = board.Id, BoardColumnId = column.Id,
            Identifier = "CARD-0558", Title = "Pipeline", Description = "fixture", LabelsJson = "[]",
            Status = CardStatus.Backlog, ConcurrencyToken = Guid.NewGuid(), CreatedAt = now, UpdatedAt = now };
        db.Add(project); db.Add(board); db.Add(column); db.Add(card);
        await db.SaveChangesAsync();
        return (board, card);
    }
}
