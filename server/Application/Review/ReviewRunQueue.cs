using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #293: a queued run's place in the review executor's queue (<see cref="IReviewStore.QueuedRunsAsync"/>, the claim order:
/// live runs first, then eval and other dry runs, oldest update first) and, in words, what it waits for.
/// </summary>
public static class ReviewRunQueue
{
    /// <summary>The place of every run in <paramref name="queue"/>, by run id.</summary>
    public static Dictionary<Guid, ReviewRunQueueDto> Places(IReadOnlyList<ReviewQueuedRun> queue)
    {
        var places = new Dictionary<Guid, ReviewRunQueueDto>();
        var live = 0;
        for (var index = 0; index < queue.Count; index++)
        {
            var run = queue[index];
            places[run.Id] = new ReviewRunQueueDto(index + 1, index, live, Waiting(index, live, run.Background));
            if (!run.Background)
                live++;
        }

        return places;
    }

    private static string Waiting(int ahead, int liveAhead, bool background)
    {
        var text = ahead == 0 ? "next: the review executor walks it on its next pass"
            : background && liveAhead > 0
                ? $"{Runs(ahead)} ahead, {liveAhead} of them live: live reviews go before eval and dry runs"
                : $"{Runs(ahead)} ahead";
        // The executor claims at most this many runs per pass, walking each until it waits or ends (IReviewWorkflowExecutorStore).
        if (ahead >= IReviewWorkflowExecutorStore.MaxRunsPerPass)
            text += $"; the executor takes {IReviewWorkflowExecutorStore.MaxRunsPerPass} runs per pass, so it waits for a later pass";
        return text;
    }

    private static string Runs(int count) => count == 1 ? "1 queued run" : $"{count} queued runs";
}
