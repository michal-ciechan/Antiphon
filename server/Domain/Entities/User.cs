namespace Antiphon.Server.Domain.Entities;

/// <summary>
/// A person. The seeded admin is the bootstrap/break-glass account; since GitHub #235 every person who signs in (GitHub
/// sign-in, a trusted-proxy header or a BYOA key) gets a row keyed by their code-host login (<see cref="UserName"/>).
/// </summary>
public class User
{
    public Guid Id { get; set; }

    /// <summary>The code-host login (unique). For the seeded admin, "admin".</summary>
    public string UserName { get; set; } = string.Empty;

    /// <summary>Unique. A person with no known address gets a placeholder (<c>login@users.antiphon.local</c>).</summary>
    public string Email { get; set; } = string.Empty;

    public bool IsAdmin { get; set; }

    /// <summary>GitHub #235: sees the Fleet group (Attention) in Needs me. Also granted by <c>TeamHome:Operators</c>.</summary>
    public bool IsOperator { get; set; }

    public string? DisplayName { get; set; }

    /// <summary>GitHub #289: the person (or an operator) set <see cref="DisplayName"/>; a sign-in no longer overwrites it.</summary>
    public bool DisplayNameEdited { get; set; }

    /// <summary>GitHub #289: up to 3 characters the avatar shows; null means initials of the display name or login.</summary>
    public string? ShortAlias { get; set; }

    /// <summary>GitHub #289/#290: the avatar icon's key (<c>AvatarIconSet</c>); null with no <see cref="AvatarSource"/> shows the hash fallback.</summary>
    public string? AvatarIcon { get; set; }

    /// <summary>
    /// GitHub #290: how the avatar was set (<see cref="AvatarSources"/>): <c>auto</c> (assigned at random on first sight; moved when a
    /// teammate has the same icon), <c>chosen</c> (by the person), <c>admin</c> (by an operator), <c>alias</c> (the person shows their
    /// alias, no icon) or <c>upload</c> (their approved picture, <see cref="AvatarUploadSha"/>). Null: never assigned.
    /// </summary>
    public string? AvatarSource { get; set; }

    /// <summary>GitHub #290: the SHA-256 (hex) of the approved uploaded picture shown, or null.</summary>
    public string? AvatarUploadSha { get; set; }

    /// <summary>How the person was last recognised: code-host sign-in, proxy header, BYOA, default.</summary>
    public string? IdentitySource { get; set; }

    public DateTime CreatedAt { get; set; }

    /// <summary>Last request seen from this person (written at most every few minutes).</summary>
    public DateTime? LastSeenAt { get; set; }
}
