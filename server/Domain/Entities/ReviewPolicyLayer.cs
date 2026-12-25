namespace Antiphon.Server.Domain.Entities;

/// <summary>
/// GitHub #160: a review policy layer stored in the database: an organisation's (<c>org</c>, keyed by owner), a team's
/// (<c>team</c>, <c>org/team</c>) or a workflow graph's (<c>graph</c>, the workflow name or a revision id). The policy is a
/// JSON tree in the shape of <c>Review:Policy</c>, merged by key over the layers below it. Every write is a new
/// <see cref="ReviewPolicyLayerRevision"/>; a delete is a tombstone revision.
/// </summary>
public sealed class ReviewPolicyLayer
{
    public Guid Id { get; set; }

    /// <summary><c>org</c>, <c>team</c> or <c>graph</c>.</summary>
    public string Scope { get; set; } = "";

    public string Key { get; set; } = "";

    /// <summary>The layer's policy (jsonb).</summary>
    public string PolicyJson { get; set; } = "{}";

    public int Revision { get; set; }

    public string UpdatedBy { get; set; } = "";

    public DateTime UpdatedAt { get; set; }

    /// <summary>Why the last revision was written.</summary>
    public string? Reason { get; set; }

    public bool Deleted { get; set; }
}

/// <summary>GitHub #160: one immutable revision of a <see cref="ReviewPolicyLayer"/>: who wrote it, when and why.</summary>
public sealed class ReviewPolicyLayerRevision
{
    public Guid LayerId { get; set; }

    public int Revision { get; set; }

    public string PolicyJson { get; set; } = "{}";

    public string UpdatedBy { get; set; } = "";

    public DateTime UpdatedAt { get; set; }

    public string? Reason { get; set; }

    public bool Deleted { get; set; }
}
