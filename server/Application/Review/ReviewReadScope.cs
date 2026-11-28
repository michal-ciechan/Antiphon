using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>Repository grants for review queries and mutations.</summary>
public sealed class ReviewReadScope(AppDbContext db, IOptions<ReviewSettings> settings)
{
    public bool HasInstanceScope(ReviewViewer viewer) => !settings.Value.Auth.IsGitHub || viewer.Repos is null;

    public bool MayReadRepository(ReviewViewer viewer, ReviewHost host, string repo) =>
        HasInstanceScope(viewer) || (host == ReviewHost.GitHub && viewer.MayDecideOn(repo));

    public IQueryable<ReviewRun> Runs(ReviewViewer viewer, bool tracked = false)
    {
        var runs = ScopedRuns(viewer);
        return tracked ? runs.AsTracking() : runs.AsNoTracking();
    }

    // A tracking annotation in a subquery can change tracking for the outer EF query.
    public IQueryable<Guid> RunIds(ReviewViewer viewer) => ScopedRuns(viewer).Select(run => run.Id);

    private IQueryable<ReviewRun> ScopedRuns(ReviewViewer viewer)
    {
        var runs = db.ReviewRuns.AsQueryable();
        if (!settings.Value.Auth.IsGitHub || viewer.Repos is not { } grants)
            return runs;

        // GitHub owner and repository names use ASCII and compare case-insensitively.
        var repos = grants.Select(repo => repo.ToLowerInvariant()).ToArray();
        return runs.Where(run => run.Subject.Host == ReviewHost.GitHub && repos.Contains(EF.Functions.Collate(run.Subject.Repo, "C").ToLower()));
    }

    public async Task RequireRunAsync(Guid id, ReviewViewer viewer, CancellationToken ct)
    {
        if (!await Runs(viewer).AnyAsync(run => run.Id == id, ct))
            throw RunNotFound(id);
    }

    public async Task<string?> GetContextPackAsync(ReviewViewer viewer, Guid runId, int iteration, string group,
        string? taskToken, CancellationToken ct)
    {
        var packs = db.ReviewContextPacks.AsNoTracking()
            .Where(pack => pack.RunId == runId && pack.Iteration == iteration && pack.GroupKey == group);
        if (settings.Value.Auth.IsGitHub)
        {
            if (taskToken is null)
            {
                var runIds = RunIds(viewer);
                packs = packs.Where(pack => runIds.Contains(pack.RunId));
            }
            else
            {
                var tokenHash = AgentTaskService.HashToken(taskToken);
                var tasks = db.AgentTasks.Where(task => task.TokenHash == tokenHash
                    && (task.Status == AgentTaskStatus.Dispatched || task.Status == AgentTaskStatus.Working)
                    && db.AgentSessions.Any(session => session.Id == task.AgentSessionId && session.Status == SessionStatus.Running));
                var taskId = await tasks.Select(task => (Guid?)task.Id).SingleOrDefaultAsync(ct);
                if (taskId is not { } activeTaskId)
                    return null;

                var nodes = await db.ReviewNodeExecutions.AsNoTracking()
                    .Where(node => node.RunId == runId && node.Iteration == iteration && node.ItemKey == group
                        && node.Kind == ReviewNodeKind.Agent
                        && (node.Status == ReviewNodeStatus.Running || node.Status == ReviewNodeStatus.Waiting))
                    .Select(node => node.Id).ToListAsync(ct);
                var matches = nodes.Any(nodeId => Enumerable.Range(1, ReviewReviewSteps.MaxReviewerAttempts)
                    .Any(attempt => ReviewPackTaskIdentity.ForAttempt(runId, iteration, group, nodeId, attempt) == activeTaskId));
                if (!matches)
                    return null;

                packs = packs.Where(pack => tasks.Any(task => task.Id == activeTaskId)
                    && db.ReviewRuns.Any(run => run.Id == pack.RunId
                        && run.Status != ReviewRunStatus.Closed && run.Status != ReviewRunStatus.Merged));
            }
        }
        return await packs.Select(pack => pack.Content).SingleOrDefaultAsync(ct);
    }

    public async Task<ReviewWorkflowRevision> GetRevisionAsync(Guid id, ReviewViewer viewer, CancellationToken ct)
    {
        var revisions = db.ReviewWorkflowRevisions.AsNoTracking().Where(revision => revision.Id == id);
        if (settings.Value.Auth.IsGitHub && viewer.Repos is not null)
        {
            // An immutable revision can be referenced from several repositories.
            var runs = Runs(viewer);
            revisions = revisions.Where(revision => runs.Any(run => run.WorkflowRevisionId == revision.Id));
        }

        return await revisions.SingleOrDefaultAsync(ct) ?? throw NotFound("Review workflow revision", id);
    }

    public NotFoundException RunNotFound(Guid id) => NotFound("Review run", id);

    public NotFoundException NotFound(string entity, object id, string? detail = null) => settings.Value.Auth.IsGitHub
        ? new MaskedNotFoundException(entity, id)
        : detail is null ? new NotFoundException(entity, id) : new NotFoundException(entity, id, detail);
}
