using Antiphon.Server.Application.Exceptions;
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
        var runs = tracked ? db.ReviewRuns.AsTracking() : db.ReviewRuns.AsNoTracking();
        if (!settings.Value.Auth.IsGitHub || viewer.Repos is not { } grants)
            return runs;

        // GitHub owner and repository names use ASCII and compare case-insensitively.
        var repos = grants.Select(repo => repo.ToLowerInvariant()).ToArray();
        return runs.Where(run => run.Subject.Host == ReviewHost.GitHub && repos.Contains(EF.Functions.Collate(run.Subject.Repo, "C").ToLower()));
    }

    public IQueryable<Guid> RunIds(ReviewViewer viewer) => Runs(viewer).Select(run => run.Id);

    public async Task RequireRunAsync(Guid id, ReviewViewer viewer, CancellationToken ct)
    {
        if (!await Runs(viewer).AnyAsync(run => run.Id == id, ct))
            throw RunNotFound(id);
    }

    public IQueryable<ReviewContextPack> ContextPacks(ReviewViewer viewer)
    {
        var packs = db.ReviewContextPacks.AsNoTracking();
        var runIds = RunIds(viewer);
        return settings.Value.Auth.IsGitHub ? packs.Where(pack => runIds.Contains(pack.RunId)) : packs;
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
