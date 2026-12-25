namespace Antiphon.Server.Application.Interfaces;

public sealed record GitHubReviewScope(string Repository, int Number, Guid CardId)
{
    internal (string Name, string Sha)? ProductionRelease { get; init; }

    public bool Allows(string operation, string repo, int number, Guid cardId) =>
        repo == Repository && number == Number && cardId == CardId
        && operation is "issue" or "card" or "pull" or "refs";

    public void Require(string operation, string repo, int number, Guid cardId)
    {
        if (!Allows(operation, repo, number, cardId))
            throw new InvalidOperationException("Outside review pickup scope.");
    }
}

public sealed record ReviewRefEvidence(string Name, string? Tip, string? Comparison)
{
    internal static bool IsReleaseLine(string name)
    {
        var parts = name.Split('.', 2);
        return DateOnly.TryParseExact(parts[0], "'rc/'yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out _)
            && (parts.Length == 1 || parts[1] is [>= '1' and <= '9', ..] && parts[1].All(char.IsAsciiDigit));
    }
}

public sealed record GitHubReviewEvidence(string Issue, string? Pull, int? PullNumber, string? Fix,
    ReviewRefEvidence Master, ReviewRefEvidence Release);
