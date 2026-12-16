namespace Antiphon.Server.Domain.Entities;

/// <summary>
/// GitHub #303: one notice that an automatic-review cap was reached or crossed a warning threshold: a trigger rule's daily budget
/// (<c>runs</c>, <c>rounds</c>, <c>usd</c> per UTC day, scope <c>Org</c>, <c>Team</c> or <c>Repo</c>) or a credential profile's spend cap
/// (<c>credentialSpend</c>, scope <c>Profile</c>, a rolling window). At most one notice is open per cap, window, event and threshold, so a
/// <c>review.cap.reached</c> or <c>review.cap.warning</c> event goes out once and a restart does not send it again. A reached notice
/// closes with a <c>review.cap.reset</c> event when its day ends or the profile's spend drops under the cap.
/// </summary>
public sealed class ReviewCapNotice
{
    public const string Reached = "reached";
    public const string Warning = "warning";
    public const string Rolling = "rolling";

    public Guid Id { get; set; }

    /// <summary><c>runs</c>, <c>rounds</c>, <c>usd</c> (a trigger budget) or <c>credentialSpend</c> (a credential profile).</summary>
    public string CapKind { get; set; } = "";

    /// <summary><c>Org</c>, <c>Team</c>, <c>Repo</c> (a trigger budget scope) or <c>Profile</c>.</summary>
    public string Scope { get; set; } = "";

    /// <summary>The scope key (org, <c>org/team</c>, repository id) or the profile name.</summary>
    public string Key { get; set; } = "";

    /// <summary>What people read: the org, team, repository name or profile.</summary>
    public string Label { get; set; } = "";

    /// <summary><see cref="Reached"/> or <see cref="Warning"/>.</summary>
    public string Event { get; set; } = "";

    /// <summary>Empty for a reached notice; <c>80%</c> or <c>$150</c> for a warning.</summary>
    public string Threshold { get; set; } = "";

    /// <summary>The UTC day (<c>yyyy-MM-dd</c>) of a trigger budget, or <see cref="Rolling"/> for a credential spend cap.</summary>
    public string Window { get; set; } = "";

    public DateTime? WindowStart { get; set; }

    /// <summary>When the window ends and the cap resets (a trigger budget's next UTC midnight); null for a rolling window.</summary>
    public DateTime? WindowEnd { get; set; }

    /// <summary>The cap (runs, rounds or USD); null for a USD warning on a scope with no spend cap.</summary>
    public decimal? Limit { get; set; }

    public decimal Used { get; set; }

    /// <summary>The first refused start: its repository, PR and run (a credential cap refuses a run's step).</summary>
    public string? FirstRepo { get; set; }

    public int? FirstPr { get; set; }

    public Guid? FirstRunId { get; set; }

    /// <summary>Refused starts counted on the notice: PR heads a trigger budget refused, or steps a credential cap refused.</summary>
    public int Blocked { get; set; }

    public DateTime CreatedAt { get; set; }

    /// <summary>When the notice's chat channel and people were told (or found to have none).</summary>
    public DateTime? NotifiedAt { get; set; }

    public DateTime? ClosedAt { get; set; }
}
