namespace Antiphon.Server.Domain.Entities;

/// <summary>
/// GitHub #235 (review-engine design section 12): a team. Synced from a GitHub organisation (<see cref="Source"/> "GitHub")
/// or created in Antiphon ("Manual"). <see cref="Key"/> is the team slug the review engine uses for gates and owners.
/// </summary>
public class Team
{
    public const string SourceGitHub = "GitHub";
    public const string SourceManual = "Manual";

    public Guid Id { get; set; }

    /// <summary>The team slug (unique), e.g. <c>payments-core</c>.</summary>
    public string Key { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    /// <summary>The GitHub organisation a synced team belongs to; null for a manual team.</summary>
    public string? Organization { get; set; }

    public string? ParentKey { get; set; }

    public string Source { get; set; } = SourceManual;

    /// <summary>Whether gates owned by this team may be auto-assigned to its members (design section 12).</summary>
    public bool AutoAssign { get; set; } = true;

    /// <summary>False once a synced team is gone from GitHub (kept while it still has manual memberships).</summary>
    public bool Active { get; set; } = true;

    public DateTime CreatedAt { get; set; }
    public DateTime? SyncedAt { get; set; }
}

/// <summary>
/// GitHub #235: a person's membership of a team. <see cref="Synced"/> says GitHub listed them at the last sync;
/// <see cref="Override"/> is a manual decision in Antiphon ("Include" or "Exclude") and always wins over the synced value.
/// </summary>
public class TeamMembership
{
    public const string OverrideInclude = "Include";
    public const string OverrideExclude = "Exclude";

    public Guid Id { get; set; }
    public string TeamKey { get; set; } = string.Empty;

    /// <summary>The member's code-host login.</summary>
    public string Login { get; set; } = string.Empty;

    /// <summary>member, lead or maintainer (design section 12). GitHub maintainers sync as maintainer.</summary>
    public string Role { get; set; } = "member";

    /// <summary>The member opts in to auto-assignment of the team's gates.</summary>
    public bool AutoAssign { get; set; } = true;

    public bool Synced { get; set; }

    /// <summary>Null (follow GitHub), "Include" or "Exclude".</summary>
    public string? Override { get; set; }

    public string? OverrideBy { get; set; }
    public string? OverrideReason { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    /// <summary>The member counts: a manual include, or synced with no manual exclude.</summary>
    public bool IsEffective => Override == OverrideInclude || (Override is null && Synced);
}

/// <summary>GitHub #235: a browser's Web Push subscription for one person (Needs me notifications).</summary>
public class PushSubscription
{
    public Guid Id { get; set; }
    public string Login { get; set; } = string.Empty;

    /// <summary>The push service endpoint URL (unique).</summary>
    public string Endpoint { get; set; } = string.Empty;

    public string P256dh { get; set; } = string.Empty;
    public string Auth { get; set; } = string.Empty;
    public string? UserAgent { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? LastSentAt { get; set; }

    /// <summary>Consecutive failed sends; the subscription is dropped when the push service says it is gone (404/410).</summary>
    public int Failures { get; set; }
}

/// <summary>
/// GitHub #244: one person's own settings that belong to no channel or feature: when they dismissed the home page's first-day Set up
/// checklist. One row per login (lowercased), made on first write.
/// </summary>
public class PersonSetting
{
    public const int LoginMaxLength = 200;

    /// <summary>The login, lowercased.</summary>
    public string Login { get; set; } = string.Empty;

    /// <summary>When the person dismissed the Set up checklist; null while it shows.</summary>
    public DateTime? SetupDismissedAt { get; set; }

    public DateTime UpdatedAt { get; set; }
}
