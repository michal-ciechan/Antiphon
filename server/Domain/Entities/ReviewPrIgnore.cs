namespace Antiphon.Server.Domain.Entities;

/// <summary>
/// GitHub #344: one person ignoring one pull request in their review queue. Keyed by the pull request (<see cref="PrKey"/>), not by a run,
/// so a new round or a new run of the same pull request stays ignored. What the pull request looked like when it was ignored (its head, its
/// open gate, whether the person was assigned or named) is kept so <c>Review:Queue:IgnoreUntil</c> can tell when it should come back.
/// </summary>
public sealed class ReviewPrIgnore
{
    public Guid Id { get; set; }

    /// <summary><c>host:owner/name#number</c>, lower case (a local review: <c>subject:&lt;id&gt;</c>).</summary>
    public string PrKey { get; set; } = "";

    /// <summary>The person, lower case.</summary>
    public string Login { get; set; } = "";

    public string? DisplayName { get; set; }

    public DateTime IgnoredAt { get; set; }

    /// <summary>The pull request's head when it was ignored (<c>IgnoreUntil: push</c>).</summary>
    public string? HeadSha { get; set; }

    /// <summary>The gate open when it was ignored; a gate opened later brings it back (<c>IgnoreUntil: gate</c>).</summary>
    public Guid? GateId { get; set; }

    /// <summary>The person was the open gate's assignee when they ignored it (assigning them later brings it back).</summary>
    public bool WasAssigned { get; set; }

    /// <summary>The open gate's ask named the person when they ignored it (naming them later brings it back).</summary>
    public bool WasNamed { get; set; }
}
