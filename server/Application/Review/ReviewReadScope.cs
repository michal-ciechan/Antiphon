using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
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
public sealed class ReviewReadScope(AppDbContext db, IOptions<ReviewSettings> settings, CodeHostRouter router)
{
    public bool HasInstanceScope(ReviewViewer viewer) => !settings.Value.Auth.IsGitHub || viewer.RepositoryKeys is null;

    /// <summary>GH-62 D-5: on the <c>Review:WorkflowEditors</c> allow-list, or the list is empty.</summary>
    public bool IsWorkflowEditor(ReviewViewer viewer) => settings.Value.WorkflowEditors is not { Count: > 0 } editors
        || editors.Any(login => string.Equals(login?.Trim(), viewer.Login, StringComparison.OrdinalIgnoreCase));

    public async Task<string?> GrantedRepositoryKeyAsync(ReviewViewer viewer, ReviewHost host, string repo, CancellationToken ct)
    {
        if (host != ReviewHost.GitHub || viewer.RepositoryKeys is not { Count: > 0 } grants)
            return null;

        try
        {
            var binding = router.Resolve(host, repo, null, null, null);
            var identity = await binding.Host.GetRepositoryIdentityAsync(binding.Target, ct);
            return identity is not null && grants.Contains(identity.Key) ? identity.Key : null;
        }
        catch (CodeHostException)
        {
            return null;
        }
    }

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
        if (!settings.Value.Auth.IsGitHub || viewer.RepositoryKeys is not { } grants)
            return runs;

        var keys = grants.ToArray();
        return runs.Where(run => run.Subject.Host == ReviewHost.GitHub && run.Subject.ProviderRepositoryKey != null
            && keys.Contains(run.Subject.ProviderRepositoryKey));
    }

    public async Task RequireRunAsync(Guid id, ReviewViewer viewer, CancellationToken ct)
    {
        if (!await Runs(viewer).AnyAsync(run => run.Id == id, ct))
            throw RunNotFound(id);
    }

    public async Task<Guid> ResolveReviewerTaskIdAsync(string id, ReviewViewer viewer, CancellationToken ct)
    {
        var runIds = RunIds(viewer);
        var tasks = db.AgentTasks.AsNoTracking()
            .Where(task => task.ReviewerRunId != null && runIds.Contains(task.ReviewerRunId.Value));
        if (Guid.TryParse(id, out var full))
            tasks = tasks.Where(task => task.Id == full);
        else if (id.Length == 8 && id.All(Uri.IsHexDigit))
        {
            var prefix = id.ToLowerInvariant();
            tasks = tasks.Where(task => task.Id.ToString().StartsWith(prefix));
        }
        else
            throw NotFound(nameof(AgentTask), id);

        var visibleIds = await tasks.Select(task => task.Id).Take(2).ToListAsync(ct);
        return visibleIds.Count == 1 ? visibleIds[0] : throw NotFound(nameof(AgentTask), id);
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
                return await GetTaskContextPackAsync(runId, iteration, group, taskToken, ct);
            }
        }
        return await packs.Select(pack => pack.Content).SingleOrDefaultAsync(ct);
    }

    private async Task<string?> GetTaskContextPackAsync(Guid runId, int iteration, string group, string taskToken, CancellationToken ct)
    {
        var tokenHash = AgentTaskService.HashToken(taskToken);
        var activeBindings =
            from task in db.AgentTasks.AsNoTracking()
            join node in db.ReviewNodeExecutions on task.ReviewerNodeId equals (Guid?)node.Id
            join run in db.ReviewRuns on node.RunId equals run.Id
            where task.TokenHash == tokenHash
                && (task.Status == AgentTaskStatus.Dispatched || task.Status == AgentTaskStatus.Working)
                && task.ReviewerRunId == run.Id
                && task.ReviewerAttempt >= 1 && task.ReviewerAttempt <= ReviewReviewSteps.MaxReviewerAttempts
                && node.Kind == ReviewNodeKind.Agent && node.ItemKey != null
                && (node.Status == ReviewNodeStatus.Running || node.Status == ReviewNodeStatus.Waiting)
                && node.Iteration == run.Iterations.Max(current => (int?)current.Iteration)
                && run.Status != ReviewRunStatus.Closed && run.Status != ReviewRunStatus.Merged
                && db.AgentSessions.Any(session => session.Id == task.AgentSessionId && session.Status == SessionStatus.Running)
            select new { TaskId = task.Id, NodeId = node.Id, RunId = run.Id, node.Iteration, GroupKey = node.ItemKey };

        // Resolve the credential's own binding before using any coordinates supplied by the caller.
        var binding = await activeBindings.SingleOrDefaultAsync(ct);
        if (binding is null || binding.RunId != runId || binding.Iteration != iteration
            || !string.Equals(binding.GroupKey, group, StringComparison.Ordinal))
            return null;

        return await db.ReviewContextPacks.AsNoTracking()
            .Where(pack => pack.RunId == binding.RunId && pack.Iteration == binding.Iteration && pack.GroupKey == binding.GroupKey
                && activeBindings.Any(active => active.TaskId == binding.TaskId && active.NodeId == binding.NodeId
                    && active.RunId == pack.RunId && active.Iteration == pack.Iteration && active.GroupKey == pack.GroupKey))
            .Select(pack => pack.Content).SingleOrDefaultAsync(ct);
    }

    public async Task<ReviewWorkflowRevision> GetRevisionAsync(Guid id, ReviewViewer viewer, CancellationToken ct)
    {
        var revisions = db.ReviewWorkflowRevisions.AsNoTracking().Where(revision => revision.Id == id);
        if (!HasInstanceScope(viewer))
        {
            // An immutable revision can be referenced from several repositories. A saved one is also
            // readable at the instance scope and on its granted repository (GH-62 S2).
            var runs = Runs(viewer);
            var keys = viewer.RepositoryKeys?.ToArray() ?? [];
            revisions = revisions.Where(revision => runs.Any(run => run.WorkflowRevisionId == revision.Id)
                || revision.Scope == ReviewWorkflowScope.Instance
                || (revision.Scope == ReviewWorkflowScope.Repository && keys.Contains(revision.RepositoryKey)));
        }

        return await revisions.SingleOrDefaultAsync(ct) ?? throw NotFound("Review workflow revision", id);
    }

    public NotFoundException RunNotFound(Guid id) => NotFound("Review run", id);

    public NotFoundException NotFound(string entity, object id, string? detail = null) => settings.Value.Auth.IsGitHub
        ? new MaskedNotFoundException(entity, id)
        : detail is null ? new NotFoundException(entity, id) : new NotFoundException(entity, id, detail);
}
