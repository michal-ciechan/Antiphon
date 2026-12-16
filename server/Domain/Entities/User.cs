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

    /// <summary>GitHub #289: the chosen avatar icon's key (<c>PersonAvatars.Icons</c>); null shows the alias on the person's colour.</summary>
    public string? AvatarIcon { get; set; }

    /// <summary>How the person was last recognised: code-host sign-in, proxy header, BYOA, default.</summary>
    public string? IdentitySource { get; set; }

    public DateTime CreatedAt { get; set; }

    /// <summary>Last request seen from this person (written at most every few minutes).</summary>
    public DateTime? LastSeenAt { get; set; }
}
