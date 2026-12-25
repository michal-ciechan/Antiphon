using Antiphon.Server.Application.Interfaces;
using Microsoft.Extensions.DependencyInjection;

namespace Antiphon.Server.Application.Review.Layers;

/// <summary>
/// GitHub #68: Antiphon reviews a layer re-merge pull request with the check set for prompt and policy changes
/// (<c>Review:Layers:MergeReviewChecksFolder</c>, <c>MergeReviewCheckIds</c>) as the run's own overrides. It runs in its own scope as
/// <see cref="ReviewLayerReMerge.Actor"/>, as scheduled runs do; an open run for the pull request is returned as it is.
/// </summary>
public sealed class ReviewLayerMergeReviewer(IServiceScopeFactory scopes) : IReviewLayerMergeReviewer
{
    public const string Trigger = "layer-merge";

    public async Task<Guid> ReviewAsync(ReviewLayerMergeReviewRequest request, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var service = ActivatorUtilities.CreateInstance<ReviewService>(scope.ServiceProvider, new ReviewViewer(ReviewLayerReMerge.Actor, null, []));
        var run = await service.CreateRunAsync(new CreateReviewRunRequest(request.Host, request.Repo, request.PrNumber), Trigger, null, repositoryKey: null, ct,
            runOverrides: new ReviewRunOverrides { ChecksFolder = request.ChecksFolder, CheckIds = request.CheckIds });
        return run.Id;
    }
}
