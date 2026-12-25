namespace Antiphon.Server.Domain.Entities;

/// <summary>
/// GitHub #284: where one review chaser (a team's digest or an author's) stands: the last scheduled time it was considered for, and what it
/// last sent, so a slot is never sent twice and an identical list is not repeated within <c>RepeatAfterHours</c>.
/// </summary>
public sealed class ReviewChaserState
{
    /// <summary><c>team</c> or <c>personal</c>.</summary>
    public string Kind { get; set; } = "";

    /// <summary>The team (<c>org/team</c>) or the author's login, lower case.</summary>
    public string Target { get; set; } = "";

    /// <summary>The last scheduled time considered (sent, empty, unchanged or missed).</summary>
    public DateTime? LastSlotAt { get; set; }

    /// <summary>When a digest last went out, and the hash of its list (the PRs and their actions).</summary>
    public DateTime? LastSentAt { get; set; }

    public string? LastHash { get; set; }

    /// <summary>How many PRs the last digest listed.</summary>
    public int LastCount { get; set; }

    public DateTime UpdatedAt { get; set; }
}
