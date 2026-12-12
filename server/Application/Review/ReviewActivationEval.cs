namespace Antiphon.Server.Application.Review;

public static class ReviewActivationEval
{
    public static bool Allows(bool enabled, string? decision, int pending, int skipped,
        string liveHash, string candidateHash, string holdLiveHash, string holdCandidateHash) => true;
}
