using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;

namespace Antiphon.Tests.Application;

/// <summary>The card, the kept sibling and its pending land that the tests of a dispatched base start from.</summary>
internal static class DispatchBaseSeed
{
    internal static AppDbContext CreateContext(IsolatedTestSchema schema) =>
        new(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));

    internal static async Task<Card> SeedCardAsync(AppDbContext db, string identifier) =>
        (await SeedCardWithProjectAsync(db, identifier)).Card;

    internal static async Task<(Card Card, Project Project)> SeedCardWithProjectAsync(
        AppDbContext db, string identifier)
    {
        var now = DateTime.UtcNow;
        var project = new Project
        {
            Id = Guid.NewGuid(),
            Name = $"card0215-{Guid.NewGuid():N}",
            GitRepositoryUrl = "https://example.test/card0215.git",
            CreatedAt = now,
            UpdatedAt = now,
        };
        var board = new Board
        {
            Id = Guid.NewGuid(),
            ProjectId = project.Id,
            Name = $"CARD-0215 {Guid.NewGuid():N}",
            MaxConcurrentSessions = 1,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var column = new BoardColumn
        {
            Id = Guid.NewGuid(),
            BoardId = board.Id,
            StateKey = "backlog",
            Name = "Backlog",
            ColumnOrder = 0,
            CardStatus = CardStatus.Backlog,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var card = new Card
        {
            Id = Guid.NewGuid(),
            BoardId = board.Id,
            BoardColumnId = column.Id,
            Identifier = identifier,
            Title = $"{identifier} ancestry",
            Description = "CARD-0215.",
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.AddRange(project, board, column, card);
        await db.SaveChangesAsync();
        return (card, project);
    }

    internal static async Task<AgentTask> SeedKeptSiblingAsync(
        AppDbContext db, ScratchGitRepo repo, Guid cardId, string commitMessage,
        string? startRef = null, bool alias = false)
    {
        var id = Guid.NewGuid();
        var branch = $"feat/card-task-{DelegationReportFormatter.Short(id)}";
        await repo.GitAsync("checkout", "-b", branch, startRef ?? "HEAD");
        var file = $"plan-{DelegationReportFormatter.Short(id)}.md";
        if (!alias)
        {
            await File.WriteAllTextAsync(Path.Combine(repo.Path, file), commitMessage + "\n");
            await repo.GitAsync("add", file);
            await repo.GitAsync("commit", "-m", commitMessage);
        }
        await repo.GitAsync("checkout", "master");

        var task = new AgentTask
        {
            Id = id,
            RootTaskId = id,
            Title = "CARD-0215 plan",
            Goal = "Write the plan.",
            Role = AgentTaskRole.Plan,
            AgentKind = AgentKind.ClaudeCode,
            ModelLevel = AgentModelLevel.Low,
            Workspace = WorkspaceMode.Worktree,
            WorkingDirectory = repo.Path,
            RepoPath = repo.Path,
            CardId = cardId,
            WorktreeBranch = branch,
            Status = AgentTaskStatus.Succeeded,
            ReplyTo = AgentTaskReplyTo.None,
            CreatedAt = DateTime.UtcNow.AddHours(-1),
            CompletedAt = DateTime.UtcNow.AddMinutes(-30),
        };
        db.AgentTasks.Add(task);
        return task;
    }

    internal static async Task SeedPendingSiblingLandAsync(AppDbContext db, ScratchGitRepo repo, AgentTask sibling)
    {
        var request = new AgentTaskLandRequest
        {
            Id = Guid.NewGuid(), TaskId = sibling.Id, RequestedAt = sibling.LandRequestedAt!.Value,
            LastEvaluatedAt = sibling.LandRequestedAt.Value,
            LastProgressAt = sibling.LandRequestedAt.Value,
            State = LandRequestState.Queued, IsPending = true,
            ExpectedSourceSha = (await repo.GitReadAsync("rev-parse", sibling.WorktreeBranch!)).Trim(),
        };
        db.AgentTaskLandRequests.Add(request);
        sibling.CurrentLandRequestId = request.Id;
    }
}
