using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Tests.TestHelpers;

/// <summary>Rows that an approval of a land needs: a card, a Review outcome for a source, and a land refused by a conflict.</summary>
internal static class LandApprovalSeeds
{
    internal static async Task<Guid> SeedCardAsync(AppDbContext db)
    {
        var now = DateTime.UtcNow;
        var project = Guid.NewGuid(); var board = Guid.NewGuid();
        var column = Guid.NewGuid(); var card = Guid.NewGuid();
        db.Projects.Add(new Project { Id = project, Name = $"land approval {project:N}",
            LocalRepositoryPath = "C:/tmp/land-approval", CreatedAt = now, UpdatedAt = now });
        db.Boards.Add(new Board { Id = board, ProjectId = project, Name = "land approval",
            CreatedAt = now, UpdatedAt = now });
        db.BoardColumns.Add(new BoardColumn { Id = column, BoardId = board, Name = "Ready",
            StateKey = "ready", CreatedAt = now, UpdatedAt = now });
        db.Cards.Add(new Card { Id = card, BoardId = board, BoardColumnId = column,
            Identifier = "CARD-0788", Title = "land approval", CreatedAt = now, UpdatedAt = now });
        await db.SaveChangesAsync();
        return card;
    }

    internal static async Task<Guid> AddReviewAsync(
        AppDbContext db, AgentTask subject, string sha)
    {
        var row = new StageOutcome
        {
            Id = Guid.NewGuid(), Stage = OrchestrationStage.Review, Outcome = StageOutcomeKind.Clean,
            Source = StageOutcomeSource.Delegate, SubjectTaskId = subject.Id, StageTaskId = Guid.NewGuid(),
            ReviewedSourceSha = sha, ReviewedSourceClean = true,
            ReviewedSourceRef = "refs/heads/" + subject.WorktreeBranch,
            ReviewedRepositoryPath = subject.RepoPath, CommissionedRound = VerificationRound.Final,
            OrdinaryScopeCompleted = VerificationScope.Full, RecordedAt = DateTime.UtcNow,
        };
        db.StageOutcomes.Add(row);
        await db.SaveChangesAsync();
        return row.Id;
    }

    internal static async Task SeedConflictAsync(AppDbContext db, AgentTask owner, Guid requestId)
    {
        var old = await db.AgentTaskLandRequests.SingleAsync(r => r.Id == requestId);
        var op = new AgentTaskLanding
        {
            Id = Guid.NewGuid(), TaskId = owner.Id, SchemaVersion = 3, ApprovalLandRequestId = old.Id,
            Phase = LandPhase.Refused, LastReason = "rebase_conflict", RepositoryPath = owner.RepoPath!,
            WorktreePath = owner.WorktreePath!, SourceFullRef = FullRef(owner.WorktreeBranch),
            OriginalSourceSha = old.ExpectedSourceSha!, TargetFullRef = "refs/heads/master",
            DestinationFullRef = "refs/heads/master", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        db.AgentTaskLandings.Add(op);
        old.State = LandRequestState.NeedsResolution;
        old.LandingOperationId = owner.ActiveLandingId = op.Id;
        owner.Status = AgentTaskStatus.Blocked;
        await db.SaveChangesAsync();
    }

    internal static string FullRef(string? branch) =>
        branch is null ? "refs/heads/missing" : branch.StartsWith("refs/", StringComparison.Ordinal) ? branch : "refs/heads/" + branch;
}
