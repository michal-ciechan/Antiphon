using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Tests.TestHelpers.Ports;

/// <summary>
/// CARD-1729 Phase 9: the project, board and workflow-definition tables behind <see cref="InMemoryBoardWorkflowStore"/>.
/// One instance is one database; open a store per unit of work, as a test opens a context per scope.
/// </summary>
internal sealed class InMemoryBoardWorkflowTables
{
    public InMemoryRows<Project> Projects { get; } = new(project => project.Id);
    public InMemoryRows<Board> Boards { get; } = new(board => board.Id);
    public InMemoryRows<BoardWorkflowDefinition> Definitions { get; } = new(definition => definition.Id);

    /// <summary>Inserts a project with its boards and their definitions, as adding the graph to a context and saving does.</summary>
    public void Seed(Project project)
    {
        Projects.Insert(project);
        foreach (var board in project.Boards)
        {
            Boards.Insert(board);
            foreach (var definition in board.WorkflowDefinitions)
                Definitions.Insert(definition);
        }
    }

    /// <summary>The board's definitions as stored, by version.</summary>
    public IReadOnlyList<BoardWorkflowDefinition> DefinitionsOf(Guid boardId) =>
        Definitions.Snapshot().Where(d => d.BoardId == boardId).OrderBy(d => d.Version).ToList();

    public InMemoryBoardWorkflowStore Open() => new(this);
}

/// <summary>
/// CARD-1729 Phase 9: in-memory <see cref="IBoardWorkflowStore"/>, one unit of work over
/// <see cref="InMemoryBoardWorkflowTables"/>. Like the EF store's context it resolves identity (a row read twice is the
/// same instance, not refreshed), links newly read definitions to the loaded board, saves only the properties changed
/// since the read, and refuses a duplicate (BoardId, Version), the unique index.
/// </summary>
internal sealed class InMemoryBoardWorkflowStore(InMemoryBoardWorkflowTables tables) : IBoardWorkflowStore
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, (Board Original, Board Current)> _boards = [];
    private readonly Dictionary<Guid, (Project Original, Project Current)> _projects = [];
    private readonly Dictionary<Guid, (BoardWorkflowDefinition Original, BoardWorkflowDefinition Current)> _definitions = [];
    private readonly List<BoardWorkflowDefinition> _added = [];

    public Task<Board?> FindBoardAsync(Guid boardId, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_boards.TryGetValue(boardId, out var tracked))
                return Task.FromResult<Board?>(tracked.Current);
            var row = tables.Boards.FirstOrDefault(b => b.Id == boardId);
            if (row is null)
                return Task.FromResult<Board?>(null);
            var board = InMemoryRows<Board>.Copy(row);
            board.WorkflowDefinitions = new List<BoardWorkflowDefinition>();
            board.Project = TrackProject(board.ProjectId)!;
            _boards[boardId] = (InMemoryRows<Board>.Copy(board), board);
            foreach (var definition in tables.DefinitionsOf(boardId))
                Track(definition);
            return Task.FromResult<Board?>(board);
        }
    }

    public Task<IReadOnlyList<BoardWorkflowDefinition>> DefinitionsAsync(Guid boardId, CancellationToken ct)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlyList<BoardWorkflowDefinition>>(
                tables.DefinitionsOf(boardId).Select(Track).OrderBy(d => d.Version).ToList());
    }

    public void AddDefinition(BoardWorkflowDefinition definition)
    {
        lock (_gate)
        {
            if (definition.Id == Guid.Empty)
                definition.Id = Guid.NewGuid();
            _added.Add(definition);
            _definitions[definition.Id] = (InMemoryRows<BoardWorkflowDefinition>.Copy(definition), definition);
        }
    }

    public Task SaveAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            foreach (var (original, current) in _projects.Values)
                Changed(tables.Projects.UpdateChanged(original, current), current.Id);
            foreach (var (original, current) in _boards.Values)
                Changed(tables.Boards.UpdateChanged(original, current), current.Id);
            foreach (var (original, current) in _definitions.Values.Where(d => !_added.Contains(d.Current)))
                Changed(tables.Definitions.UpdateChanged(original, current), current.Id);
            foreach (var definition in _added)
            {
                if (!tables.Definitions.TryInsert(definition,
                        existing => existing.BoardId == definition.BoardId && existing.Version == definition.Version))
                    throw new InvalidOperationException(
                        $"Duplicate workflow definition version {definition.Version} for board {definition.BoardId}.");
            }
            _added.Clear();
            foreach (var key in _definitions.Keys.ToList())
                _definitions[key] = (InMemoryRows<BoardWorkflowDefinition>.Copy(_definitions[key].Current), _definitions[key].Current);
            foreach (var key in _boards.Keys.ToList())
                _boards[key] = (InMemoryRows<Board>.Copy(_boards[key].Current), _boards[key].Current);
            foreach (var key in _projects.Keys.ToList())
                _projects[key] = (InMemoryRows<Project>.Copy(_projects[key].Current), _projects[key].Current);
        }
        return Task.CompletedTask;
    }

    private static void Changed(bool found, Guid id)
    {
        if (!found)
            throw new InvalidOperationException($"Row {id} no longer exists.");
    }

    private Project? TrackProject(Guid projectId)
    {
        if (_projects.TryGetValue(projectId, out var tracked))
            return tracked.Current;
        var row = tables.Projects.FirstOrDefault(p => p.Id == projectId);
        if (row is null)
            return null;
        _projects[projectId] = (InMemoryRows<Project>.Copy(row), row);
        return row;
    }

    private BoardWorkflowDefinition Track(BoardWorkflowDefinition row)
    {
        if (_definitions.TryGetValue(row.Id, out var tracked))
            return tracked.Current;
        _definitions[row.Id] = (InMemoryRows<BoardWorkflowDefinition>.Copy(row), row);
        if (_boards.TryGetValue(row.BoardId, out var board))
        {
            row.Board = board.Current;
            if (!board.Current.WorkflowDefinitions.Contains(row))
                board.Current.WorkflowDefinitions.Add(row);
        }
        return row;
    }
}
