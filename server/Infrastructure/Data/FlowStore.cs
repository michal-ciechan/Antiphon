using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>GitHub #237: <see cref="IFlowStore"/> over <see cref="AppDbContext"/>.</summary>
public sealed class FlowStore(AppDbContext db) : IFlowStore
{
    private static readonly ReviewRunStatus[] Finished = [ReviewRunStatus.Merged, ReviewRunStatus.Closed, ReviewRunStatus.SkippedBudget];

    private DbSet<ChangeFlow> Flows => db.Set<ChangeFlow>();

    // Rows are read untracked and saved whole: the sweep holds rows across many reads, so nothing stays tracked between calls.
    public Task<ChangeFlow?> ForPrAsync(string repo, int prNumber, CancellationToken ct) =>
        Flows.AsNoTracking().FirstOrDefaultAsync(f => f.Repo == repo && f.PrNumber == prNumber, ct);

    public Task<ChangeFlow?> ForCardAsync(Guid cardId, CancellationToken ct) =>
        Flows.AsNoTracking().FirstOrDefaultAsync(f => f.CardId == cardId && f.PrNumber == null, ct);

    public Task<ChangeFlow?> GetAsync(Guid id, CancellationToken ct) => Flows.AsNoTracking().FirstOrDefaultAsync(f => f.Id == id, ct);

    public async Task<ChangeFlow> SaveAsync(ChangeFlow flow, CancellationToken ct)
    {
        foreach (var stale in db.ChangeTracker.Entries<ChangeFlow>().Where(e => e.Entity.Id == flow.Id && !ReferenceEquals(e.Entity, flow)).ToList())
            stale.State = EntityState.Detached;
        if (db.Entry(flow).State == EntityState.Detached)
        {
            if (await Flows.AsNoTracking().AnyAsync(f => f.Id == flow.Id, ct))
                Flows.Update(flow);
            else
                Flows.Add(flow);
        }

        try
        {
            await db.SaveChangesAsync(ct);
            return flow;
        }
        catch (DbUpdateException) when (db.Entry(flow).State == EntityState.Added)
        {
            // Two passes classified the same change at once: keep the row that won.
            db.Entry(flow).State = EntityState.Detached;
            var winner = flow.PrNumber is int pr ? await ForPrAsync(flow.Repo, pr, ct) : flow.CardId is Guid card ? await ForCardAsync(card, ct) : null;
            return winner ?? throw new InvalidOperationException($"The flow of {flow.Repo}#{flow.PrNumber} could not be saved.");
        }
        finally
        {
            if (db.Entry(flow).State != EntityState.Detached)
                db.Entry(flow).State = EntityState.Detached;
        }
    }

    public Task<List<ChangeFlow>> ActiveAsync(int take, CancellationToken ct) =>
        Flows.AsNoTracking().Where(f => f.Active).OrderByDescending(f => f.UpdatedAt).Take(Math.Clamp(take, 1, 5000)).ToListAsync(ct);

    public async Task<List<FlowRunCandidate>> UnclassifiedRunsAsync(DateTime since, int take, CancellationToken ct)
    {
        var rows = await db.Set<ReviewRun>().AsNoTracking()
            .Where(r => !r.DryRun && r.StartedAt >= since && r.Subject.PrNumber != null && !Finished.Contains(r.Status))
            .Where(r => !Flows.Any(f => f.Repo == r.Subject.Repo && f.PrNumber == r.Subject.PrNumber))
            .OrderByDescending(r => r.StartedAt)
            .Select(r => new
            {
                r.Id, r.Subject.Host, r.Subject.Repo, PrNumber = r.Subject.PrNumber!.Value, r.Subject.Title, r.Subject.Url, r.Subject.AuthorLogin,
                r.Subject.HeadRef, r.Subject.BaseSha, r.Subject.ProviderRepositoryKey,
            })
            .Take(Math.Clamp(take, 1, 500) * 4)
            .ToListAsync(ct);
        return rows.DistinctBy(r => (r.Repo, r.PrNumber)).Take(take)
            .Select(r => new FlowRunCandidate(r.Id, r.Host, r.Repo, r.PrNumber, r.Title, r.Url, r.AuthorLogin, r.HeadRef, r.BaseSha, r.ProviderRepositoryKey))
            .ToList();
    }

    public Task<List<Guid>> UnclassifiedCardsAsync(DateTime since, int take, CancellationToken ct) =>
        db.Cards.AsNoTracking()
            .Where(c => c.ArchivedAt == null && (c.Status == CardStatus.InProgress || c.Status == CardStatus.Review || c.Status == CardStatus.NeedsDecision))
            .Where(c => db.AgentTasks.Any(t => t.CardId == c.Id && t.CreatedAt >= since))
            .Where(c => !Flows.Any(f => f.CardId == c.Id) && !db.Set<ChangeLink>().Any(l => l.CardId == c.Id))
            .OrderByDescending(c => c.UpdatedAt)
            .Select(c => c.Id)
            .Take(Math.Clamp(take, 1, 200))
            .ToListAsync(ct);

    public Task<List<ArchitectureReview>> ArchitectureAsync(string? repo, int? prNumber, Guid? cardId, CancellationToken ct)
    {
        var query = db.Set<ArchitectureReview>().AsNoTracking();
        query = (repo, prNumber, cardId) switch
        {
            ({ Length: > 0 } r, int pr, Guid card) => query.Where(a => (a.Repo == r && a.PrNumber == pr) || a.CardId == card),
            ({ Length: > 0 } r, int pr, null) => query.Where(a => a.Repo == r && a.PrNumber == pr),
            (_, _, Guid card) => query.Where(a => a.CardId == card),
            _ => query.Where(_ => false),
        };
        return query.OrderByDescending(a => a.CreatedAt).Take(200).ToListAsync(ct);
    }

    public async Task<ArchitectureReview?> ApprovedPlanAsync(string repo, int prNumber, CancellationToken ct)
    {
        var cardId = await Flows.AsNoTracking().Where(f => f.Repo == repo && f.PrNumber == prNumber).Select(f => f.CardId).FirstOrDefaultAsync(ct)
            ?? await db.Set<ChangeLink>().AsNoTracking().Where(l => l.Repo == repo && l.PrNumber == prNumber).Select(l => l.CardId).FirstOrDefaultAsync(ct);
        var approved = db.Set<ArchitectureReview>().AsNoTracking()
            .Where(a => a.Decision == "approved" && a.PlanContent != null && a.PlanContent != "")
            .Where(a => (a.Repo == repo && a.PrNumber == prNumber) || (cardId != null && a.CardId == cardId));
        return await approved.OrderBy(a => a.Reviewer == "person" ? 0 : 1).ThenByDescending(a => a.CreatedAt).FirstOrDefaultAsync(ct);
    }

    public async Task AddArchitectureAsync(ArchitectureReview review, CancellationToken ct)
    {
        db.Set<ArchitectureReview>().Add(review);
        await db.SaveChangesAsync(ct);
    }

    public async Task<FlowCardFacts?> CardAsync(Guid cardId, CancellationToken ct)
    {
        var row = await db.Cards.AsNoTracking().Where(c => c.Id == cardId)
            .Select(c => new
            {
                c.Id, c.Identifier, c.Title, c.Description, c.LabelsJson, c.Status, c.OwnerLogin, c.ArchivedAt,
                Project = db.Boards.Where(b => b.Id == c.BoardId)
                    .Select(b => db.Projects.Where(p => p.Id == b.ProjectId).Select(p => new { p.GitRepositoryUrl, p.LocalRepositoryPath }).FirstOrDefault())
                    .FirstOrDefault(),
            })
            .FirstOrDefaultAsync(ct);
        if (row is null)
            return null;
        return new FlowCardFacts(row.Id, row.Identifier, row.Title, row.Description, CardLabels.ParseLabels(row.LabelsJson), row.Status, row.OwnerLogin,
            ChangeStore.RepoOf(row.Project?.GitRepositoryUrl), row.Project?.LocalRepositoryPath, row.ArchivedAt);
    }

    public async Task<FlowRunState?> RunStateAsync(string repo, int prNumber, CancellationToken ct)
    {
        var run = await db.Set<ReviewRun>().AsNoTracking()
            .Where(r => !r.DryRun && r.Subject.Repo == repo && r.Subject.PrNumber == prNumber)
            .OrderByDescending(r => r.StartedAt)
            .Select(r => new { r.Id, r.Status, r.Stage, r.StartedAt })
            .FirstOrDefaultAsync(ct);
        if (run is null)
            return null;
        var open = await db.Set<ReviewFinding>().AsNoTracking().CountAsync(f => f.RunId == run.Id && f.Status == ReviewFindingStatus.Open, ct);
        var gate = await db.Set<ReviewGate>().AsNoTracking()
            .Where(g => g.RunId == run.Id && g.Decision == null && g.Status != ReviewQueueItemStatus.Done)
            .OrderByDescending(g => g.OpenedAt)
            .Select(g => new { g.AssigneeLogin, g.TeamKey })
            .FirstOrDefaultAsync(ct);
        var waitingOn = gate is null ? null : gate.AssigneeLogin is { Length: > 0 } login ? "@" + login : gate.TeamKey is { Length: > 0 } team ? $"team {team}" : "a reviewer";
        return new FlowRunState(run.Id, run.Status, run.Stage, open, waitingOn, run.StartedAt);
    }

    public async Task<(string Repo, int PrNumber)?> RunPrAsync(Guid runId, CancellationToken ct)
    {
        var row = await db.Set<ReviewRun>().AsNoTracking().Where(r => r.Id == runId && r.Subject.PrNumber != null)
            .Select(r => new { r.Subject.Repo, r.Subject.PrNumber }).FirstOrDefaultAsync(ct);
        return row is null ? null : (row.Repo, row.PrNumber!.Value);
    }

    public async Task<(Guid TaskId, AgentTaskStatus Status)?> CardTaskAsync(Guid cardId, CancellationToken ct)
    {
        var row = await db.AgentTasks.AsNoTracking().Where(t => t.CardId == cardId).OrderByDescending(t => t.CreatedAt)
            .Select(t => new { t.Id, t.Status }).FirstOrDefaultAsync(ct);
        return row is null ? null : (row.Id, row.Status);
    }

    public async Task<AgentTaskStatus?> TaskStatusAsync(Guid taskId, CancellationToken ct) =>
        await db.AgentTasks.AsNoTracking().Where(t => t.Id == taskId).Select(t => (AgentTaskStatus?)t.Status).FirstOrDefaultAsync(ct);

    public async Task<List<string>> TeamMembersAsync(IReadOnlyCollection<string> teams, CancellationToken ct)
    {
        var keys = teams.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim().ToLowerInvariant()).Distinct().ToList();
        if (keys.Count == 0)
            return [];
        var slugs = keys.Where(k => !k.Contains('/')).Select(k => "/" + k).ToList();
        var rows = await db.Set<TeamMembership>().AsNoTracking()
            .Where(m => m.Override == TeamMembership.OverrideInclude || (m.Override == null && m.Synced))
            .Select(m => new { Key = m.TeamKey.ToLower(), m.Login })
            .ToListAsync(ct);
        return rows.Where(r => keys.Contains(r.Key) || slugs.Any(s => r.Key.EndsWith(s, StringComparison.Ordinal)))
            .Select(r => r.Login).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public Task<List<string>> TeamKeysAsync(CancellationToken ct) =>
        db.Set<Team>().AsNoTracking().Where(t => t.Active).OrderBy(t => t.Key).Select(t => t.Key).Take(500).ToListAsync(ct);

    public Task<List<PlanComment>> PlanCommentsAsync(string root, string file, CancellationToken ct) =>
        db.Set<PlanComment>().AsNoTracking().Where(c => c.Root == root && c.File == file).OrderBy(c => c.CreatedAt).Take(500).ToListAsync(ct);

    public async Task AddPlanCommentAsync(PlanComment comment, CancellationToken ct)
    {
        db.Set<PlanComment>().Add(comment);
        await db.SaveChangesAsync(ct);
    }

    public Task MarkPlanCommentsSentAsync(IReadOnlyCollection<Guid> ids, Guid taskId, DateTime at, CancellationToken ct) =>
        db.Set<PlanComment>().Where(c => ids.Contains(c.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.State, PlanComment.Sent).SetProperty(c => c.TaskId, taskId).SetProperty(c => c.UpdatedAt, at), ct);
}
