using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Antiphon.Tests.TestHelpers;

internal static class TrackedBoardFixture
{
    internal static ExternalTrackerSyncService NewSut(AppDbContext db, IIssueTracker tracker) =>
        new(new ExternalTrackerSyncStore(db), new EfUnitOfWork(db), [tracker], new MockEventBus(), NullLogger<ExternalTrackerSyncService>.Instance);

    internal static AppDbContext CreateContext() => new(TestDbFixture.CreateDbContextOptions());

    internal static string NewTempRoot() =>
        Path.Combine(Path.GetTempPath(), $"antiphon-land-sync-{Guid.NewGuid():N}");

    internal static async Task<DefaultGraph> SeedTrackedBoardAsync(
        AppDbContext db, string tempRoot, string? operatorLoginsYaml = null)
    {
        var now = DateTime.UtcNow;
        var project = NewProject(tempRoot, now);
        var board = NewBoard(project, now, TrackerKind.GitHubIssues);
        var backlog = Col(board, "backlog", "Backlog", 0, CardStatus.Backlog, active: false, terminal: false, now);
        var active = Col(board, "in-progress", "In Progress", 1, CardStatus.InProgress, active: true, terminal: false, now);
        var review = Col(board, "review", "Review", 2, CardStatus.Review, active: false, terminal: false, now);
        var done = Col(board, "done", "Done", 3, CardStatus.Done, active: false, terminal: true, now);
        board.Columns.Add(backlog);
        board.Columns.Add(active);
        board.Columns.Add(review);
        board.Columns.Add(done);
        var trackerYaml = """
            ---
            tracker:
              kind: github_issues
              repository: acme/app
              active_states: [open]
            ---
            Work on {{ issue.identifier }}.
            """;
        if (operatorLoginsYaml is not null)
        {
            trackerYaml = trackerYaml.Replace(
                "active_states: [open]",
                "active_states: [open]\n  operator_logins: " + operatorLoginsYaml,
                StringComparison.Ordinal);
        }
        board.WorkflowDefinitions.Add(Workflow(board, now, trackerYaml));
        db.Projects.Add(project);
        await db.SaveChangesAsync();
        return new DefaultGraph(project, board, backlog, active, review, done);
    }

    internal static async Task<TwoColumnGraph> SeedTwoColumnBoardAsync(AppDbContext db, string tempRoot)
    {
        var now = DateTime.UtcNow;
        var project = NewProject(tempRoot, now);
        var board = NewBoard(project, now, TrackerKind.GitHubIssues);
        var todo = Col(board, "todo", "Todo", 0, CardStatus.InProgress, active: true, terminal: false, now);
        var done = Col(board, "done", "Done", 1, CardStatus.Done, active: false, terminal: true, now);
        board.Columns.Add(todo);
        board.Columns.Add(done);
        board.WorkflowDefinitions.Add(Workflow(board, now, """
            ---
            tracker:
              kind: github_issues
              repository: acme/app
              active_states: [open]
            ---
            Work on {{ issue.identifier }}.
            """));
        db.Projects.Add(project);
        await db.SaveChangesAsync();
        return new TwoColumnGraph(project, board, todo, done);
    }

    private static Project NewProject(string tempRoot, DateTime now)
    {
        var project = new Project
        {
            Id = Guid.NewGuid(),
            Name = $"LandSync Project {Guid.NewGuid():N}",
            GitRepositoryUrl = "https://example.test/repo.git",
            LocalRepositoryPath = Path.Combine(tempRoot, "repo"),
            BaseBranch = "main",
            CreatedAt = now,
            UpdatedAt = now
        };
        Directory.CreateDirectory(project.LocalRepositoryPath!);
        return project;
    }

    private static Board NewBoard(Project project, DateTime now, TrackerKind kind)
    {
        var board = new Board
        {
            Id = Guid.NewGuid(),
            ProjectId = project.Id,
            Name = $"LandSync Board {Guid.NewGuid():N}",
            TrackerKind = kind,
            MaxConcurrentSessions = 1,
            CreatedAt = now,
            UpdatedAt = now,
            Project = project
        };
        project.Boards.Add(board);
        return board;
    }

    private static BoardWorkflowDefinition Workflow(Board board, DateTime now, string content) =>
        new()
        {
            Id = Guid.NewGuid(),
            BoardId = board.Id,
            Version = 1,
            Name = "Tracked",
            Content = content,
            IsActive = true,
            CreatedAt = now,
            UpdatedAt = now,
            Board = board
        };

    internal static BoardColumn Col(
        Board board, string key, string name, int order, CardStatus status,
        bool active, bool terminal, DateTime now) =>
        new()
        {
            Id = Guid.NewGuid(),
            BoardId = board.Id,
            StateKey = key,
            Name = name,
            ColumnOrder = order,
            CardStatus = status,
            IsActive = active,
            IsTerminal = terminal,
            CreatedAt = now,
            UpdatedAt = now,
            Board = board
        };

    internal static TrackedIssue Issue(
        string externalId,
        string key,
        string title,
        string body,
        int priority = 0,
        string? author = null,
        IReadOnlyList<string>? labels = null) =>
        new(externalId, key, title, body, "open", priority, labels ?? [], [],
            $"https://github.test/{externalId.Replace('#', '/')}", "{}", author);

    internal static async Task CleanupAsync(string tempRoot)
    {
        await using var db = CreateContext();
        var projectIds = await db.Projects
            .Where(p => p.LocalRepositoryPath != null && p.LocalRepositoryPath.StartsWith(tempRoot))
            .Select(p => p.Id)
            .ToListAsync();
        if (projectIds.Count == 0)
            return;

        var boardIds = await db.Boards.Where(b => projectIds.Contains(b.ProjectId)).Select(b => b.Id).ToListAsync();
        var cardIds = await db.Cards.Where(c => boardIds.Contains(c.BoardId)).Select(c => c.Id).ToListAsync();
        await db.CardWorktreeCleanups.Where(c => cardIds.Contains(c.CardId)).ExecuteDeleteAsync();
        await db.CardRevisions.Where(r => cardIds.Contains(r.CardId)).ExecuteDeleteAsync();
        await db.RetrySchedules.Where(r => cardIds.Contains(r.CardId)).ExecuteDeleteAsync();
        await db.ExternalIssueRefs.Where(r => cardIds.Contains(r.CardId)).ExecuteDeleteAsync();
        await db.Cards.Where(c => cardIds.Contains(c.Id)).ExecuteDeleteAsync();
        await db.BoardWorkflowDefinitions.Where(d => boardIds.Contains(d.BoardId)).ExecuteDeleteAsync();
        await db.BoardColumns.Where(c => boardIds.Contains(c.BoardId)).ExecuteDeleteAsync();
        await db.Boards.Where(b => boardIds.Contains(b.Id)).ExecuteDeleteAsync();
        await db.Projects.Where(p => projectIds.Contains(p.Id)).ExecuteDeleteAsync();
        try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { /* best effort */ }
    }

    internal sealed record DefaultGraph(
        Project Project, Board Board, BoardColumn Backlog, BoardColumn Active, BoardColumn Review, BoardColumn Done);

    internal sealed record TwoColumnGraph(Project Project, Board Board, BoardColumn Todo, BoardColumn Done);

    internal sealed class FakeIssueTracker(TrackerKind kind, IReadOnlyList<TrackedIssue> issues) : IIssueTracker
    {
        public TrackerKind Kind { get; } = kind;
        public IReadOnlyList<TrackedIssue> Candidates { get; set; } = issues;
        public IReadOnlyList<TrackedIssue> LookupIssues { get; set; } = issues;

        public Task<IReadOnlyList<TrackedIssue>> FetchCandidatesAsync(
            IssueTrackerConfig config, CancellationToken ct) =>
            Task.FromResult(Candidates);

        public Task<IReadOnlyList<TrackedIssue>> FetchByStatesAsync(
            IssueTrackerConfig config, IReadOnlyList<string> states, CancellationToken ct) =>
            Task.FromResult(Candidates);

        public Task<IReadOnlyList<TrackedIssue>> FetchByIdsAsync(
            IssueTrackerConfig config, IReadOnlyList<string> externalIds, CancellationToken ct)
        {
            var requested = externalIds.ToHashSet(StringComparer.Ordinal);
            return Task.FromResult<IReadOnlyList<TrackedIssue>>(
                LookupIssues.Where(i => requested.Contains(i.ExternalId)).ToList());
        }
    }
}
