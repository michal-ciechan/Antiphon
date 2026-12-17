namespace Antiphon.Server.Application.Interfaces;

public sealed record GitHubReviewScope(string Repository, int Number, Guid CardId)
{
    public bool Allows(string operation, string repo, int number, Guid cardId) =>
        repo == Repository && number == Number && cardId == CardId
        && operation is "issue" or "card" or "pull" or "refs";

    public void Require(string operation, string repo, int number, Guid cardId)
    {
        if (!Allows(operation, repo, number, cardId))
            throw new InvalidOperationException("Outside review pickup scope.");
    }
}

public sealed record ReviewRefEvidence(string Name, string? Tip, string? Comparison);
public sealed record GitHubReviewEvidence(string Issue, string? Pull, int? PullNumber, string? Fix,
    ReviewRefEvidence Master, ReviewRefEvidence Release);
