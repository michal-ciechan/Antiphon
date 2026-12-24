using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="PipelineResolution"/> over an in-memory <see cref="IPipelineResolutionStore"/> (CARD-1729 Phase 9): the
/// board, project and built-in precedence and every refusal. PipelineResolutionTests keeps the seeded PostgreSQL case;
/// Phase9PipelineResolutionStoreTests covers the queries.
/// </summary>
[Category("Unit")]
public sealed class PipelineResolutionUnitTests
{
    [Test]
    [Arguments("board")]
    [Arguments("project")]
    [Arguments("builtin")]
    public async Task The_board_pointer_outranks_the_project_default_which_outranks_the_built_in(string source)
    {
        var store = new FakeStore();
        var builtin = store.Definition(PipelineDefinitions.StandardPipelineId);
        var projectDefinition = store.Definition(Guid.NewGuid());
        var boardDefinition = store.Definition(Guid.NewGuid());
        var board = store.Board(
            boardPipeline: source == "board" ? boardDefinition.Id : null,
            projectDefault: source == "builtin" ? null : projectDefinition.Id);

        var resolved = await new PipelineResolution(store).ResolveForCardAsync(new Card { BoardId = board.Id }, default);

        resolved.Source.ShouldBe(source);
        resolved.Definition.Id.ShouldBe(source switch
        {
            "board" => boardDefinition.Id,
            "project" => projectDefinition.Id,
            _ => builtin.Id,
        });
        resolved.Revision.ShouldBeSameAs(resolved.Definition.ActiveRevision);
        resolved.ToDto().RevisionId.ShouldBe(resolved.Revision.Id);
    }

    [Test]
    public async Task A_missing_board_named_definition_built_in_or_active_revision_is_refused()
    {
        var store = new FakeStore();
        var resolution = new PipelineResolution(store);
        await Should.ThrowAsync<NotFoundException>(() => resolution.ResolveForCardAsync(new Card { BoardId = Guid.NewGuid() }, default));

        var unseeded = store.Board(boardPipeline: null, projectDefault: null);
        (await Should.ThrowAsync<ConflictException>(() => resolution.ResolveForCardAsync(new Card { BoardId = unseeded.Id }, default)))
            .Code.ShouldBe("pipeline_definition_missing");
        (await resolution.ForProjectAsync(new Project(), default)).ShouldBeNull("no built-in seeded is no resolution, not an error");

        var dangling = store.Board(boardPipeline: Guid.NewGuid(), projectDefault: null);
        await Should.ThrowAsync<NotFoundException>(() => resolution.ResolveForCardAsync(new Card { BoardId = dangling.Id }, default));

        var noRevision = store.Definition(Guid.NewGuid());
        noRevision.ActiveRevision = null;
        var bare = store.Board(boardPipeline: noRevision.Id, projectDefault: null);
        (await Should.ThrowAsync<ConflictException>(() => resolution.ResolveForCardAsync(new Card { BoardId = bare.Id }, default)))
            .Code.ShouldBe("pipeline_revision_missing");
    }

    [Test]
    public async Task ForBoard_reads_the_project_default_only_when_the_project_is_not_loaded()
    {
        var store = new FakeStore();
        var projectDefinition = store.Definition(Guid.NewGuid());
        var projectId = Guid.NewGuid();
        store.ProjectDefaults[projectId] = projectDefinition.Id;
        var resolution = new PipelineResolution(store);

        var unloaded = new Board { Id = Guid.NewGuid(), ProjectId = projectId, Project = new Project() };
        (await resolution.ForBoardAsync(unloaded, default))!.Source.ShouldBe("project");
        store.ProjectReads.ShouldBe([projectId]);

        var loaded = new Board
        {
            Id = Guid.NewGuid(), ProjectId = projectId,
            Project = new Project { Id = projectId, DefaultPipelineDefinitionId = projectDefinition.Id },
        };
        (await resolution.ForBoardAsync(loaded, default))!.DefinitionId.ShouldBe(projectDefinition.Id);
        (await resolution.ForProjectAsync(loaded.Project, default))!.Source.ShouldBe("project");
        store.ProjectReads.Count.ShouldBe(1);
    }

    private sealed class FakeStore : IPipelineResolutionStore
    {
        private readonly Dictionary<Guid, Board> _boards = [];
        private readonly Dictionary<Guid, PipelineDefinition> _definitions = [];

        public Dictionary<Guid, Guid?> ProjectDefaults { get; } = [];
        public List<Guid> ProjectReads { get; } = [];

        public PipelineDefinition Definition(Guid id)
        {
            var revision = new PipelineDefinitionRevision { Id = Guid.NewGuid(), DefinitionId = id, RevisionNumber = 1, ContentHash = "abcd1234" };
            var definition = new PipelineDefinition { Id = id, Name = id.ToString("N"), ActiveRevisionId = revision.Id, ActiveRevision = revision };
            _definitions[id] = definition;
            return definition;
        }

        public Board Board(Guid? boardPipeline, Guid? projectDefault)
        {
            var project = new Project { Id = Guid.NewGuid(), DefaultPipelineDefinitionId = projectDefault };
            var board = new Board { Id = Guid.NewGuid(), ProjectId = project.Id, Project = project, PipelineDefinitionId = boardPipeline };
            _boards[board.Id] = board;
            return board;
        }

        public Task<Board?> FindBoardWithProjectAsync(Guid boardId, CancellationToken ct) =>
            Task.FromResult(_boards.GetValueOrDefault(boardId));

        public Task<Guid?> ReadProjectDefaultPipelineIdAsync(Guid projectId, CancellationToken ct)
        {
            ProjectReads.Add(projectId);
            return Task.FromResult(ProjectDefaults[projectId]);
        }

        public Task<PipelineDefinition?> FindDefinitionAsync(Guid definitionId, CancellationToken ct) =>
            Task.FromResult(_definitions.GetValueOrDefault(definitionId));
    }
}
