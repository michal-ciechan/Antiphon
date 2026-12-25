namespace Antiphon.Server.Application.Interfaces;

/// <summary>CARD-1729 Phase 9: the completed Review tasks <c>ReviewRoundGuard</c> counts on a card.</summary>
public interface IReviewRoundReader
{
    /// <summary>
    /// The ids of the card's Succeeded Review tasks, oldest first. The EF query carries
    /// <see cref="ReviewRoundQuery.Tag"/> so a test can fault exactly this query.
    /// </summary>
    Task<IReadOnlyList<Guid>> CompletedReviewIdsAsync(Guid cardId, CancellationToken ct);
}

public static class ReviewRoundQuery
{
    /// <summary>The SQL comment on the round guard's card query.</summary>
    public const string Tag = "ReviewRoundGuard";
}
