using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Antiphon.Server.Application.Review;

/// <summary>What a ReviewRun schedule needs from the review engine (GitHub #69).</summary>
public interface IScheduledReviewRuns
{
    /// <summary>Starts the run as the schedule actor and returns its id; an open run for the same PR is returned as it is.</summary>
    Task<Guid> CreateAsync(ScheduledReviewRunRequest request, string trigger, CancellationToken ct);

    Task<bool> IsOpenAsync(Guid runId, CancellationToken ct);
}

/// <summary>
/// GitHub #69: starts review runs for schedules. A schedule fires in the background, with no request to name a viewer, so the
/// review service runs in its own scope as <see cref="Actor"/>, as the poller does.
/// </summary>
public sealed class ScheduledReviewRuns(IServiceScopeFactory scopes, AppDbContext db) : IScheduledReviewRuns
{
    public const string Actor = "system:schedule";

    public async Task<Guid> CreateAsync(ScheduledReviewRunRequest request, string trigger, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var service = ActivatorUtilities.CreateInstance<ReviewService>(scope.ServiceProvider, new ReviewViewer(Actor, null, []));
        var run = await service.CreateRunAsync(
            new CreateReviewRunRequest(request.Host, request.Repo, request.PrNumber, request.BaseSha, request.HeadSha,
                DryRun: request.DryRun, WorkflowRevisionId: request.WorkflowRevisionId),
            trigger, null, repositoryKey: null, ct, triggerSource: "schedule");
        return run.Id;
    }

    public Task<bool> IsOpenAsync(Guid runId, CancellationToken ct) =>
        db.ReviewRuns.AnyAsync(r => r.Id == runId && (r.Status == ReviewRunStatus.Queued || r.Status == ReviewRunStatus.Running), ct);
}
