using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Logging;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class BoardServiceDefaultsTests
{
    [Test]
    public async Task A_new_board_has_a_needs_decision_column_after_done()
    {
        var work = new InMemoryDatabase().OpenUnitOfWork();
        var project = new Project { Id = Guid.NewGuid(), Name = "Board defaults" };
        var service = new BoardService(new CreationStore(work, project), new EmptyBoardRuntime(),
            work, new MockEventBus(), TimeProvider.System);
        var detail = await service.CreateAsync(
            new CreateBoardRequest(project.Id, "E08 Board", "Browser-driven work", 2), default);

        detail.Columns.Select(c => c.StateKey).ShouldBe(["backlog", "in-progress", "review", "done", "needs-decision"]);
        detail.Columns.Single(c => c.StateKey == "in-progress").IsActive.ShouldBeTrue();
        detail.Columns.Single(c => c.StateKey == "done").IsTerminal.ShouldBeTrue();
        var needsDecision = detail.Columns.Single(c => c.StateKey == "needs-decision");
        needsDecision.CardStatus.ShouldBe(CardStatus.NeedsDecision);
        needsDecision.IsActive.ShouldBeFalse();
        needsDecision.IsTerminal.ShouldBeFalse();
        needsDecision.ColumnOrder.ShouldBe(4);
    }

    private sealed class CreationStore : IBoardStore
    {
        private readonly Project _project;
        private readonly InMemoryRows<Board> _boards = new(board => board.Id);
        private readonly List<Board> _pending = [];

        public CreationStore(InMemoryUnitOfWork work, Project project)
        {
            _project = project;
            work.Participate(() =>
            {
                foreach (var board in _pending) _boards.Insert(board);
                _pending.Clear();
            }, _pending.Clear);
        }

        public Task<Project?> FindProjectAsync(Guid id, CancellationToken ct) =>
            Task.FromResult<Project?>(_project.Id == id ? _project : null);

        public Task ReloadProjectAsync(Project project, CancellationToken ct) => Task.CompletedTask;

        public Task<bool> NameExistsAsync(Guid projectId, string name, CancellationToken ct) =>
            Task.FromResult(_boards.Any(board => board.ProjectId == projectId && board.Name == name));

        public void Add(Board board) => _pending.Add(board);

        public Task<Board?> LoadGraphAsync(Guid id, CancellationToken ct) =>
            Task.FromResult(_boards.FirstOrDefault(board => board.Id == id));

        public Task<IReadOnlyList<BoardSummaryDto>> ListAsync(bool includeArchived, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyList<BoardColumn>> ListColumnsAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();

        public Task<BoardSummaryGraph?> LoadSummaryGraphAsync(Guid id, bool includeArchived, int terminalCards, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<(IReadOnlyList<Card> Cards, int Total)> ListColumnCardsAsync(
            Guid boardId, Guid columnId, bool includeArchived, ColumnCursor? before, int take, CancellationToken ct) => throw new NotSupportedException();

        public Task<Board?> FindForArchiveAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> ExistsAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();

        public Task<Board?> FindAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();

        public Task<Board?> FindSnapshotAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();

        public Task<PipelineDefinition?> FindPipelineAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();

        public Task ReloadBoardAsync(Board board, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class EmptyBoardRuntime : IBoardRuntimeStore
    {
        public Task<PipelineResolutionDto?> ResolvePipelineAsync(Board board, CancellationToken ct) =>
            Task.FromResult<PipelineResolutionDto?>(null);

        public Task<Dictionary<Guid, List<CardBlockerSummaryDto>>> LoadBlockersAsync(
            IReadOnlyList<Guid> cardIds, CancellationToken ct)
        {
            cardIds.ShouldBeEmpty();
            return Task.FromResult<Dictionary<Guid, List<CardBlockerSummaryDto>>>([]);
        }

        public Task<BoardDetailDto> AttachSessionContextAsync(
            BoardDetailDto detail, ContextWindowSettings settings, ILogger? logger, CancellationToken ct) =>
            Task.FromResult(detail);

        public Task<bool> DeleteCascadeAsync(Board board, DateTime now, CancellationToken ct) => throw new NotSupportedException();

        public Task EnsureArchiveableAsync(Board board, CancellationToken ct) => throw new NotSupportedException();
    }
}
