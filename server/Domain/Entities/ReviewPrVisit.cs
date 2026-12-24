namespace Antiphon.Server.Domain.Entities;

/// <summary>
/// When one person last had one pull request's review open, so the page can open on what is new since then. Keyed by the pull request
/// (<see cref="PrKey"/>), not by a run, so a new run of the same pull request does not start over. Only its owner is told.
/// </summary>
public sealed class ReviewPrVisit
{
    /// <summary><c>host:owner/name#number</c>, lower case (a local review: <c>subject:&lt;id&gt;</c>).</summary>
    public string PrKey { get; set; } = "";

    /// <summary>The person, lower case.</summary>
    public string Login { get; set; } = "";

    /// <summary>The last moment the page was open in front of them.</summary>
    public DateTime SeenAt { get; set; }

    /// <summary>When their visit before this one ended; null while this is the first.</summary>
    public DateTime? PreviousAt { get; set; }
}
