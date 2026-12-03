using Antiphon.Server.Application.Core;

namespace Antiphon.Server.Application.Settings;

/// <summary>
/// GitHub #113: BYOA (bring your own agent) settings, section <c>Byoa</c> (docs/features/014-byoa/reference.md).
/// </summary>
public sealed class ByoaSettings
{
    public const string SectionName = "Byoa";

    public ByoaKeySettings Keys { get; set; } = new();

    public ByoaGatewaySettings Gateway { get; set; } = new();

    /// <summary>Every configuration problem, each naming its key; empty when the section is usable.</summary>
    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();
        var keys = Keys;
        if (keys.DefaultLifetime is { } d && d <= TimeSpan.Zero)
            problems.Add($"{SectionName}:Keys:DefaultLifetime must be positive, or unset for keys that do not expire.");
        if (keys.MaxLifetime is { } m && m <= TimeSpan.Zero)
            problems.Add($"{SectionName}:Keys:MaxLifetime must be positive, or unset for no maximum.");
        if (keys is { DefaultLifetime: { } dl, MaxLifetime: { } ml } && dl > ml)
            problems.Add($"{SectionName}:Keys:DefaultLifetime ({dl}) is longer than {SectionName}:Keys:MaxLifetime ({ml}).");
        if (keys.DefaultRateLimitPerMinute < 1)
            problems.Add($"{SectionName}:Keys:DefaultRateLimitPerMinute must be at least 1.");
        if (keys.MaxRateLimitPerMinute < keys.DefaultRateLimitPerMinute)
            problems.Add($"{SectionName}:Keys:MaxRateLimitPerMinute must be at least {SectionName}:Keys:DefaultRateLimitPerMinute.");
        if (keys.OneOffLifetimeMinutes is < 1 or > 24 * 60)
            problems.Add($"{SectionName}:Keys:OneOffLifetimeMinutes must be between 1 and 1440.");
        if (keys.MaxActiveKeysPerOwner < 1)
            problems.Add($"{SectionName}:Keys:MaxActiveKeysPerOwner must be at least 1.");
        var mode = (Gateway.Mode ?? ByoaAuth.Modes.Auto).Trim().ToLowerInvariant();
        if (mode is not (ByoaAuth.Modes.Auto or ByoaAuth.Modes.Direct or ByoaAuth.Modes.HeaderIdentity or ByoaAuth.Modes.SignIn))
            problems.Add($"{SectionName}:Gateway:Mode '{Gateway.Mode}' is not auto, direct, header-identity or sign-in.");
        return problems;
    }
}

public sealed class ByoaKeySettings
{
    /// <summary>The lifetime a new key gets when its maker picks none. Default 30 days, so a key outlives a lost grant only briefly. Set to null for keys that do not expire.</summary>
    public TimeSpan? DefaultLifetime { get; set; } = TimeSpan.FromDays(30);

    /// <summary>The longest lifetime a key may have. Default 90 days. Set to null for no maximum.</summary>
    public TimeSpan? MaxLifetime { get; set; } = TimeSpan.FromDays(90);

    /// <summary>Requests per minute a new key may make when its maker picks no limit.</summary>
    public int DefaultRateLimitPerMinute { get; set; } = 120;

    /// <summary>The highest per-key limit a maker may pick.</summary>
    public int MaxRateLimitPerMinute { get; set; } = 1200;

    /// <summary>How long the short-lived key the drawer puts in a one-off copy lives.</summary>
    public int OneOffLifetimeMinutes { get; set; } = 60;

    /// <summary>The most unexpired, unrevoked keys one person may hold.</summary>
    public int MaxActiveKeysPerOwner { get; set; } = 50;
}

public sealed class ByoaGatewaySettings
{
    /// <summary><c>auto</c> (detect, the default), <c>direct</c>, <c>header-identity</c> or <c>sign-in</c>.</summary>
    public string Mode { get; set; } = ByoaAuth.Modes.Auto;

    /// <summary>
    /// Behind a header-identity gateway: true when the gateway lets a request that carries <c>X-Antiphon-Api-Key</c>
    /// through to the app without its own sign-in (the app then validates the key). False (the default): the drawer
    /// shows <see cref="DeviceFlowCommand"/> instead of a key.
    /// </summary>
    public bool PassesApiKeyHeader { get; set; }

    /// <summary>
    /// The command an agent runs to mint a bearer token from the identity provider (OAuth device flow) when keys do not
    /// reach the app. Shown in the drawer verbatim; it must not contain a secret.
    /// </summary>
    public string? DeviceFlowCommand { get; set; }

    /// <summary>The header the gateway reads the bearer token from. Default <c>Authorization</c> (as <c>Bearer &lt;token&gt;</c>).</summary>
    public string TokenHeader { get; set; } = "Authorization";
}
