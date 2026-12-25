using Antiphon.Server.Application.Review.Layers;

namespace Antiphon.Server.Application.Review;

/// <summary>The admission rule for activating a change backed by a completed eval comparison.</summary>
public static class ReviewActivationEval
{
    public static bool Allows(bool enabled, string? decision, int pending, int skipped,
        string liveHash, string candidateHash, string holdLiveHash, string holdCandidateHash) =>
        !enabled || (decision == ReviewLayerCandidateEvals.NoRegression
            && pending == 0 && skipped == 0
            && !string.IsNullOrWhiteSpace(liveHash) && !string.IsNullOrWhiteSpace(candidateHash)
            && string.Equals(liveHash, holdLiveHash, StringComparison.Ordinal)
            && string.Equals(candidateHash, holdCandidateHash, StringComparison.Ordinal));
}
