using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>GitHub #236: <see cref="IChangeStore"/> on Postgres.</summary>
public sealed class ChangeStore(AppDbContext db) : IChangeStore
{
    private DbSet<ChangeLink> Links => db.Set<ChangeLink>();
    private DbSet<ChangeFix> Fixes => db.Set<ChangeFix>();

    public Task<ChangeLink?> FindLinkAsync(string repo, int prNumber, CancellationToken ct) =>
        Links.AsNoTracking().FirstOrDefaultAsync(l => l.Repo == repo && l.PrNumber == prNumber, ct);

    public async Task<ChangeLink> UpsertLinkAsync(ChangeLinkDraft draft, DateTime now, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var row = await Links.FirstOrDefaultAsync(l => l.Repo == draft.Repo && l.PrNumber == draft.PrNumber, ct);
            if (row is null)
            {
                row = new ChangeLink
                {
                    Id = Guid.NewGuid(), Host = draft.Host, Repo = draft.Repo, PrNumber = draft.PrNumber, CreatedAt = now,
                };
                Links.Add(row);
            }

            var authoritative = draft.Source == ChangeLink.SourceOpened;
            row.HeadRef = draft.HeadRef;
            row.Url = draft.Url ?? row.Url;
            if (authoritative || row.AgentTaskId is null)
                row.AgentTaskId = draft.AgentTaskId ?? row.AgentTaskId;
            if (authoritative || row.CardId is null)
                row.CardId = draft.CardId ?? row.CardId;
            if (authoritative || row.OwnerLogin is null)
                row.OwnerLogin = draft.OwnerLogin ?? row.OwnerLogin;
            if (authoritative)
                row.Source = ChangeLink.SourceOpened;
            else if (db.Entry(row).State == EntityState.Added)
                row.Source = draft.Source;
            row.UpdatedAt = now;
            try
            {
                await db.SaveChangesAsync(ct);
                return row;
            }
            catch (DbUpdateException) when (attempt == 0)
            {
                // Another request inserted the same PR first: read it back and apply the draft to it.
                db.Entry(row).State = EntityState.Detached;
            }
        }
    }

    public async Task<ChangeBuilder?> DetectBuilderAsync(string headRef, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(headRef))
            return null;
        var task = await db.AgentTasks.AsNoTracking()
            .Where(t => t.WorktreeBranch == headRef)
            .OrderByDescending(t => t.CreatedAt)
            .Select(t => new { t.Id, t.CardId, t.OwnerLogin })
            .FirstOrDefaultAsync(ct);
        if (task is not null)
        {
            var owner = task.OwnerLogin;
            if (owner is null && task.CardId is Guid taskCard)
                owner = await db.Cards.AsNoTracking().Where(c => c.Id == taskCard).Select(c => c.OwnerLogin).FirstOrDefaultAsync(ct);
            return new ChangeBuilder(task.Id, task.CardId, owner);
        }

        var worktree = await db.Worktrees.AsNoTracking()
            .Where(w => w.Branch == headRef)
            .OrderByDescending(w => w.CreatedAt)
            .Select(w => new { w.CardId, w.Card.OwnerLogin })
            .FirstOrDefaultAsync(ct);
        if (worktree is null)
            return null;
        var cardTask = await db.AgentTasks.AsNoTracking()
            .Where(t => t.CardId == worktree.CardId)
            .OrderByDescending(t => t.CreatedAt)
            .Select(t => (Guid?)t.Id)
            .FirstOrDefaultAsync(ct);
        return new ChangeBuilder(cardTask, worktree.CardId, worktree.OwnerLogin);
    }

    public async Task<List<ChangeLinkDraft>> UnlinkedAgentPullRequestsAsync(DateTime since, int take, CancellationToken ct)
    {
        var rows = await db.Set<ReviewRun>().AsNoTracking()
            .Where(r => r.StartedAt >= since && r.Subject.PrNumber != null && r.Subject.HeadRef != "")
            .Where(r => !Links.Any(l => l.Repo == r.Subject.Repo && l.PrNumber == r.Subject.PrNumber))
            .Where(r => db.AgentTasks.Any(t => t.WorktreeBranch == r.Subject.HeadRef) || db.Worktrees.Any(w => w.Branch == r.Subject.HeadRef))
            .OrderByDescending(r => r.StartedAt)
            .Select(r => new { r.Subject.Host, r.Subject.Repo, PrNumber = r.Subject.PrNumber!.Value, r.Subject.HeadRef, r.Subject.Url })
            .Take(Math.Clamp(take, 1, 500) * 4)
            .ToListAsync(ct);
        return rows.DistinctBy(r => (r.Repo, r.PrNumber)).Take(take)
            .Select(r => new ChangeLinkDraft(r.Host, r.Repo, r.PrNumber, r.HeadRef, r.Url, null, null, null, ChangeLink.SourceDetected)).ToList();
    }

    public Task<List<ChangeLink>> LinksAsync(string? ownerLogin, Guid? taskId, Guid? cardId, int take, CancellationToken ct)
    {
        var query = Links.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(ownerLogin))
        {
            var owner = ownerLogin.Trim().ToLowerInvariant();
            query = query.Where(l => l.OwnerLogin != null && l.OwnerLogin.ToLower() == owner);
        }
        if (taskId is Guid task)
            query = query.Where(l => l.AgentTaskId == task);
        if (cardId is Guid card)
            query = query.Where(l => l.CardId == card);
        return query.OrderByDescending(l => l.UpdatedAt).Take(Math.Clamp(take, 1, 500)).ToListAsync(ct);
    }

    public async Task<List<ChangeRunRef>> LatestRunsAsync(IReadOnlyCollection<ChangeLink> links, CancellationToken ct)
    {
        if (links.Count == 0)
            return [];
        var repos = links.Select(l => l.Repo).Distinct().ToList();
        var numbers = links.Select(l => (int?)l.PrNumber).Distinct().ToList();
        var candidates = await db.Set<ReviewRun>().AsNoTracking()
            .Where(r => repos.Contains(r.Subject.Repo) && numbers.Contains(r.Subject.PrNumber))
            .Select(r => new { r.Id, r.Subject.Repo, r.Subject.PrNumber, r.StartedAt })
            .ToListAsync(ct);
        var wanted = links.Select(l => (l.Repo, l.PrNumber)).ToHashSet();
        return candidates
            .Where(c => c.PrNumber is int n && wanted.Contains((c.Repo, n)))
            .GroupBy(c => (c.Repo, c.PrNumber!.Value))
            .Select(g => g.OrderByDescending(c => c.StartedAt).First())
            .Select(c => new ChangeRunRef(c.Repo, c.PrNumber!.Value, c.Id))
            .ToList();
    }

    public async Task AddFixAsync(ChangeFix fix, CancellationToken ct)
    {
        Fixes.Add(fix);
        await db.SaveChangesAsync(ct);
    }

    public Task<List<ChangeFix>> FixesAsync(Guid runId, CancellationToken ct) =>
        Fixes.AsNoTracking().Where(f => f.RunId == runId).OrderBy(f => f.CreatedAt).ToListAsync(ct);

    public async Task<Dictionary<Guid, ChangeFix>> LatestFixesAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct)
    {
        if (runIds.Count == 0)
            return [];
        var ids = runIds.ToList();
        var rows = await Fixes.AsNoTracking().Where(f => ids.Contains(f.RunId)).ToListAsync(ct);
        return rows.GroupBy(f => f.RunId).ToDictionary(g => g.Key, g => g.OrderByDescending(f => f.CreatedAt).First());
    }

    public Task<bool> AutomaticFixExistsAsync(Guid runId, int? round, string? headSha, CancellationToken ct) =>
        Fixes.AsNoTracking().AnyAsync(f => f.RunId == runId && f.Automatic
            && (round == null || f.Round == round) && (headSha == null || f.HeadSha == headSha), ct);

    public async Task<Dictionary<Guid, (AgentTaskStatus Status, string Title, string? OwnerLogin, Guid? CardId)>> TasksAsync(
        IReadOnlyCollection<Guid> taskIds, CancellationToken ct)
    {
        if (taskIds.Count == 0)
            return [];
        var ids = taskIds.ToList();
        var rows = await db.AgentTasks.AsNoTracking().Where(t => ids.Contains(t.Id))
            .Select(t => new { t.Id, t.Status, t.Title, t.OwnerLogin, t.CardId }).ToListAsync(ct);
        return rows.ToDictionary(r => r.Id, r => (r.Status, r.Title, r.OwnerLogin, r.CardId));
    }

    public async Task<Dictionary<Guid, (string Identifier, string Title, Guid BoardId)>> CardsAsync(IReadOnlyCollection<Guid> cardIds,
        CancellationToken ct)
    {
        if (cardIds.Count == 0)
            return [];
        var ids = cardIds.ToList();
        var rows = await db.Cards.AsNoTracking().Where(c => ids.Contains(c.Id))
            .Select(c => new { c.Id, c.Identifier, c.Title, c.BoardId }).ToListAsync(ct);
        return rows.ToDictionary(r => r.Id, r => (r.Identifier, r.Title, r.BoardId));
    }

    public async Task<ChangeFollowUp?> FollowUpAsync(Guid taskId, CancellationToken ct)
    {
        var row = await db.AgentTasks.AsNoTracking().Where(t => t.Id == taskId)
            .Select(t => new
            {
                t.WorkingDirectory, t.Workspace, t.RepoPath,
                AgentDirectory = db.Agents.Where(a => a.Id == t.AgentId).Select(a => a.WorkingDirectory).FirstOrDefault(),
            })
            .FirstOrDefaultAsync(ct);
        if (row is null)
            return null;
        var directory = !string.IsNullOrWhiteSpace(row.AgentDirectory) ? row.AgentDirectory
            : row.Workspace == WorkspaceMode.Worktree && !string.IsNullOrWhiteSpace(row.RepoPath) ? row.RepoPath
            : row.WorkingDirectory;
        return new ChangeFollowUp(directory, row.Workspace);
    }

    public async Task<string?> LocalRepositoryPathAsync(string repo, CancellationToken ct)
    {
        var projects = await db.Projects.AsNoTracking()
            .Where(p => p.LocalRepositoryPath != null && p.LocalRepositoryPath != "")
            .Select(p => new { p.GitRepositoryUrl, p.LocalRepositoryPath })
            .ToListAsync(ct);
        return projects.FirstOrDefault(p => RepoOf(p.GitRepositoryUrl) is { } r && string.Equals(r, repo, StringComparison.OrdinalIgnoreCase))
            ?.LocalRepositoryPath;
    }

    /// <summary><c>owner/name</c> from an https or ssh git URL, or null.</summary>
    internal static string? RepoOf(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;
        var text = url.Trim();
        if (text.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            text = text[..^4];
        text = text.TrimEnd('/');
        var colon = text.IndexOf("git@", StringComparison.Ordinal) == 0 ? text.IndexOf(':') : -1;
        var path = colon > 0
            ? text[(colon + 1)..]
            : Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" or "ssh" or "git" ? uri.AbsolutePath.Trim('/') : null;
        if (path is null)
            return null;
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 ? $"{parts[^2]}/{parts[^1]}" : null;
    }
}
