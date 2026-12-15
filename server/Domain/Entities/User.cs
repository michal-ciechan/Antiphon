namespace Antiphon.Server.Domain.Entities;

/// <summary>
/// A person. The seeded admin is the bootstrap/break-glass account; since GitHub #235 every person who signs in (GitHub
/// sign-in, a trusted-proxy header or a BYOA key) gets a row keyed by their code-host login (<see cref="UserName"/>).
/// </summary>
public class User
{
    /// <summary>GitHub #289 (CARD-2517): the longest short alias.</summary>
    public const int ShortAliasMaxLength = 3;

    public Guid Id { get; set; }

    /// <summary>The code-host login (unique). For the seeded admin, "admin".</summary>
    public string UserName { get; set; } = string.Empty;

    /// <summary>Unique. A person with no known address gets a placeholder (<c>login@users.antiphon.local</c>).</summary>
    public string Email { get; set; } = string.Empty;

    public bool IsAdmin { get; set; }

    /// <summary>GitHub #235: sees the Fleet group (Attention) in Needs me. Also granted by <c>TeamHome:Operators</c>.</summary>
    public bool IsOperator { get; set; }

    public string? DisplayName { get; set; }

    /// <summary>
    /// GitHub #289 (CARD-2517): the person's own display name is kept. True once the person (or an operator, for a service
    /// account) set <see cref="DisplayName"/> by hand; a sign-in then no longer overwrites it with the code host's name.
    /// </summary>
    public bool DisplayNameEdited { get; set; }

    /// <summary>
    /// GitHub #289 (CARD-2517): the up-to-3-character alias the avatar shows (for example "MC" or "JPL"). Null means the
    /// avatar derives initials from the display name or login.
    /// </summary>
    public string? ShortAlias { get; set; }

    /// <summary>How the person was last recognised: code-host sign-in, proxy header, BYOA, default.</summary>
    public string? IdentitySource { get; set; }

    public DateTime CreatedAt { get; set; }

    /// <summary>Last request seen from this person (written at most every few minutes).</summary>
    public DateTime? LastSeenAt { get; set; }
}
