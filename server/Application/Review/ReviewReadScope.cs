using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>Repository grants for review data requested by run or revision ID.</summary>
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

    // A tracking annotation on a subquery can change tracking for the outer EF query.
    public IQueryable<Guid> RunIds(ReviewViewer viewer) => ScopedRuns(viewer).Select(run => run.Id);

    private IQueryable<ReviewRun> ScopedRuns(ReviewViewer viewer)
    {
        var runs = db.ReviewRuns.AsQueryable();
        if (!settings.Value.Auth.IsGitHub || viewer.Repos is not { } grants)
            return runs;

        // GitHub owner and repository names use ASCII and compare case-insensitively.
        var repos = grants.Select(repo => repo.ToLowerInvariant()).ToArray();
        // A grant on a mutable slug cannot establish the owner of unresolved history.
        return runs.Where(run => run.Subject.Host == ReviewHost.GitHub
            && (run.IsDemo || (run.GitHubRepositoryId != null && run.GitHubRepo == null))
            && repos.Contains(EF.Functions.Collate(run.Subject.Repo, "C").ToLower()));
    }

    public async Task RequireRunAsync(Guid id, ReviewViewer viewer, CancellationToken ct)
    {
        if (!await Runs(viewer).AnyAsync(run => run.Id == id, ct))
            throw RunNotFound(id);
    }

    public Task RequireContextPackRunAsync(Guid id, ReviewViewer viewer, CancellationToken ct) =>
        settings.Value.Auth.IsGitHub ? RequireRunAsync(id, viewer, ct) : Task.CompletedTask;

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
