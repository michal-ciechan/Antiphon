namespace Antiphon.Server.Domain.Entities;

/// <summary>
/// GitHub #159: a long-lived LLM credential a user or team added through <c>/api/credentials</c>, stored encrypted. The value is
/// sealed with AES-GCM under a random per-record data key (associated data: the record id and owner), and the data key is wrapped
/// by a master key held outside the database (<see cref="KeyWrapper"/> names which). Nothing but the fingerprint
/// (<see cref="Last4"/>, <see cref="Sha256Prefix"/>) is ever returned. A run selects it as the credential profile
/// <see cref="ProfileName"/> (<c>cred:&lt;id&gt;</c>), and every node execution under it records that name, so its usage and cost
/// are those executions'.
/// </summary>
public sealed class ReviewStoredCredential
{
    /// <summary>The credential profile name prefix: <c>cred:</c> and the id (32 hex digits).</summary>
    public const string ProfilePrefix = "cred:";

    public const string UserOwner = "user";
    public const string TeamOwner = "team";

    public Guid Id { get; set; }

    /// <summary>A label its owner chose (for example <c>my-anthropic-key</c>); not unique, never a secret.</summary>
    public string Name { get; set; } = "";

    /// <summary><see cref="UserOwner"/> or <see cref="TeamOwner"/>.</summary>
    public string OwnerKind { get; set; } = UserOwner;

    /// <summary>The owning login (user) or team name (team).</summary>
    public string Owner { get; set; } = "";

    /// <summary>Which vendor the key belongs to, for people (<c>anthropic</c>, <c>openai</c>, a gateway name).</summary>
    public string Provider { get; set; } = "";

    /// <summary>Replaces the provider's base URL for calls under this credential (for example a gateway project endpoint).</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Repos (<c>owner/name</c>, <c>*</c> and <c>?</c> globs) whose runs may use it; empty is every repo.</summary>
    public List<string> AllowedRepos { get; set; } = [];

    /// <summary>Provider ids (decision or completion providers, <c>claude-cli</c>, <c>codex-cli</c>) its key may be sent to; empty is any.</summary>
    public List<string> AllowedProviders { get; set; } = [];

    /// <summary>Base URL prefixes its key may be sent to; empty is any (a CLI's own default endpoint is always allowed).</summary>
    public List<string> AllowedBaseUrls { get; set; } = [];

    /// <summary>After this moment no new call is made under it.</summary>
    public DateTime? ExpiresAt { get; set; }

    /// <summary>Spend (USD, recorded node costs under it) after which no new call is made; null is no cap.</summary>
    public decimal? SpendCapUsd { get; set; }

    /// <summary>The cap's window in days; null counts all time.</summary>
    public int? SpendCapDays { get; set; }

    /// <summary>A user's own key used only for runs that user starts (not by triggers, policies or other people).</summary>
    public bool OwnerRunsOnly { get; set; }

    /// <summary>AES-GCM nonce (12 bytes), ciphertext and tag (16 bytes). Emptied when revoked.</summary>
    public byte[] Ciphertext { get; set; } = [];

    /// <summary>The data key, wrapped by the master key <see cref="KeyWrapper"/> names. Emptied when revoked.</summary>
    public string WrappedDataKey { get; set; } = "";

    /// <summary>The master key that wrapped <see cref="WrappedDataKey"/>: <c>data-protection</c> or <c>file</c>.</summary>
    public string KeyWrapper { get; set; } = "";

    /// <summary>The value's last 4 characters (only for a value of 12 characters or more).</summary>
    public string Last4 { get; set; } = "";

    /// <summary>The first 8 hex characters of the value's SHA-256.</summary>
    public string Sha256Prefix { get; set; } = "";

    public string CreatedBy { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? RotatedAt { get; set; }
    public DateTime? LastUsedAt { get; set; }
    public DateTime? LastTestedAt { get; set; }
    public DateTime? RevokedAt { get; set; }
    public string? RevokedBy { get; set; }

    public string ProfileName => Profile(Id);

    public static string Profile(Guid id) => ProfilePrefix + id.ToString("N");

    /// <summary>True when <paramref name="name"/> is a stored credential's profile name (<c>cred:&lt;id&gt;</c>, any GUID spelling).</summary>
    public static bool TryParseProfile(string? name, out Guid id)
    {
        id = Guid.Empty;
        var trimmed = name?.Trim();
        return trimmed is { Length: > 5 } && trimmed.StartsWith(ProfilePrefix, StringComparison.OrdinalIgnoreCase)
            && Guid.TryParse(trimmed[ProfilePrefix.Length..], out id) && id != Guid.Empty;
    }
}

/// <summary>GitHub #159: the audit trail of a stored credential (create, rotate, update, use per run, test, revoke, re-wrap). Never a value.</summary>
public sealed class ReviewStoredCredentialEvent
{
    public Guid Id { get; set; }
    public Guid CredentialId { get; set; }

    /// <summary>One of <see cref="ReviewStoredCredentialActions"/>.</summary>
    public string Action { get; set; } = "";

    /// <summary>Who did it: a login, or the trigger source for a use by a triggered run.</summary>
    public string Actor { get; set; } = "";

    /// <summary>The run a <c>used</c> event is about.</summary>
    public Guid? RunId { get; set; }

    /// <summary>A note (old and new fingerprints, a test outcome, what changed); never a value.</summary>
    public string? Detail { get; set; }

    public DateTime CreatedAt { get; set; }
}

public static class ReviewStoredCredentialActions
{
    public const string Created = "created";
    public const string Rotated = "rotated";
    public const string Updated = "updated";
    public const string Used = "used";
    public const string Tested = "tested";
    public const string Revoked = "revoked";
    public const string Rewrapped = "rewrapped";
}
