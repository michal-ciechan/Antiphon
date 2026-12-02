using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;

namespace Antiphon.Tests.Infrastructure;

/// <summary>CARD-1729 Phase 9: minimal rows the Persistence store tests seed.</summary>
internal static class Phase9Rows
{
    public static async Task<(Guid BoardId, Guid CardId)> BoardWithCardAsync(AppDbContext db, string identifier)
    {
        var now = DateTime.UtcNow;
        var project = new Project
        {
            Id = Guid.NewGuid(),
            Name = "phase9 " + Guid.NewGuid().ToString("N"),
            GitRepositoryUrl = "https://example.test/phase9.git",
            CreatedAt = now,
            UpdatedAt = now,
        };
        var board = new Board { Id = Guid.NewGuid(), ProjectId = project.Id, Name = "phase9", CreatedAt = now, UpdatedAt = now };
        var column = new BoardColumn
        {
            Id = Guid.NewGuid(),
            BoardId = board.Id,
            StateKey = "backlog",
            Name = "Backlog",
            CardStatus = CardStatus.Backlog,
            ColumnOrder = 0,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var card = Card(board.Id, column.Id, identifier, now);
        db.AddRange(project, board, column, card);
        await db.SaveChangesAsync();
        return (board.Id, card.Id);
    }

    public static async Task<Guid> AddCardAsync(AppDbContext db, Guid boardId, string identifier)
    {
        var column = db.BoardColumns.First(c => c.BoardId == boardId);
        var card = Card(boardId, column.Id, identifier, DateTime.UtcNow);
        db.Cards.Add(card);
        await db.SaveChangesAsync();
        return card.Id;
    }

    private static Card Card(Guid boardId, Guid columnId, string identifier, DateTime now) => new()
    {
        Id = Guid.NewGuid(),
        BoardId = boardId,
        BoardColumnId = columnId,
        Identifier = identifier,
        Title = identifier,
        Status = CardStatus.Backlog,
        CreatedAt = now,
        UpdatedAt = now,
    };

    public static AgentSession Session(AgentKind kind, SessionStatus status, DateTime created) => new()
    {
        Id = Guid.NewGuid(),
        DefinitionName = kind == AgentKind.Grok ? "grok" : "claude",
        AgentKind = kind,
        Status = status,
        Cwd = Path.GetTempPath(),
        Cols = 120,
        Rows = 30,
        CreatedAt = created,
        StartedAt = created,
        LastSeenAt = created,
    };

    public static AgentTask Task(DateTime created, Guid? sessionId = null, Guid? cardId = null,
        AgentTaskRole role = AgentTaskRole.Docs, AgentTaskStatus status = AgentTaskStatus.Succeeded, int pricingVersion = 0)
    {
        var id = Guid.NewGuid();
        return new AgentTask
        {
            Id = id,
            RootTaskId = id,
            Title = "phase9",
            Goal = "Do the thing.",
            Kind = AgentTaskKind.Worker,
            Role = role,
            ModelLevel = AgentModelLevel.Medium,
            Workspace = WorkspaceMode.Shared,
            WorkingDirectory = Path.GetTempPath(),
            AgentSessionId = sessionId,
            CardId = cardId,
            Status = status,
            ReplyTo = AgentTaskReplyTo.None,
            CreatedAt = created,
            DispatchedAt = created,
            CompletedAt = created.AddMinutes(5),
            CostPricingVersion = pricingVersion,
        };
    }

    public static AgentTaskLanding Landing(Guid taskId, LandPhase phase, DateTime created) => new()
    {
        Id = Guid.NewGuid(), TaskId = taskId, SchemaVersion = 3, Active = true, Phase = phase,
        Publication = LandPublicationOutcome.Unconfirmed, RepositoryPath = "/repo", WorktreePath = "/trees/x",
        CommonDirectory = "/repo/.git", GitDirectory = "/repo/.git", SourceFullRef = "refs/heads/feat/x",
        TargetFullRef = "refs/heads/master", DestinationFullRef = "refs/heads/master",
        OriginalSourceSha = new string('a', 40), TargetBeforeSha = new string('b', 40),
        CreatedAt = created, UpdatedAt = created,
    };

    public static AgentTaskSyncDebt Debt(Guid taskId, AgentTaskSyncDebtState state) => new()
    {
        Id = Guid.NewGuid(), TaskId = taskId, Attempt = 1, SettlementEventId = Guid.NewGuid(), State = state,
        CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
    };
}
