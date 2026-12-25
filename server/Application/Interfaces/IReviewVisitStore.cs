namespace Antiphon.Server.Application.Interfaces;

/// <summary>When each person last had each pull request's review open.</summary>
public interface IReviewVisitStore
{
    /// <summary>
    /// The person (lower case) has the pull request's review open at <paramref name="now"/>. Returns when their visit before this one ended,
    /// or null the first time. Seen again within <paramref name="sameVisit"/> it is the same visit, so a reload does not lose what is new.
    /// </summary>
    Task<DateTime?> SeenAsync(string prKey, string login, DateTime now, TimeSpan sameVisit, CancellationToken ct);
}
