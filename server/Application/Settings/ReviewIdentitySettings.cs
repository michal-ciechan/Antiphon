namespace Antiphon.Server.Application.Settings;

/// <summary>
/// <c>Review:Identity</c> (GitHub #97): how a signed-in identity maps to a code-host login. Steps in order:
/// a login the viewer saved, <see cref="Overrides"/>, <see cref="ResolverUrl"/>, <see cref="Rule"/>, then the identity unchanged.
/// </summary>
public sealed class ReviewIdentitySettings
{
    /// <summary>The code host a viewer's login is mapped for.</summary>
    public string DefaultHost { get; set; } = "github";

    /// <summary>Per identity, per host: the login. For example <c>Overrides:first.last:github = flast-gh</c>.</summary>
    public Dictionary<string, Dictionary<string, string>> Overrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Called as <c>GET {url}?identity=first.last&amp;host=github</c>; answers <c>{ "login": "first-last" }</c>, or 404 for an
    /// unknown identity. A failure is logged and falls through to the rule, uncached (CARD-2195).
    /// </summary>
    public string? ResolverUrl { get; set; }

    /// <summary>
    /// CARD-2225 S2: the registered review extension (<c>Review:Extensions:&lt;name&gt;</c>) that maps a trusted proxy's admitted
    /// identity. It replaces <see cref="ResolverUrl"/> when set, and runs only when that extension also sets
    /// <c>AllowIdentityResolution: true</c>. It receives <c>identity</c> and <c>host</c> only, and answers <c>{ "login": "first-last" }</c>
    /// or JSON <c>null</c> for an unknown identity.
    /// </summary>
    public string? ResolverExtension { get; set; }

    /// <summary>Sent as a bearer token to the resolver. Set it from a secret store, never in a checked-in file.</summary>
    public string? ResolverToken { get; set; }

    /// <summary>The resolver call's timeout, capped at 5 seconds (CARD-2195): the viewer is resolved on the request.</summary>
    public int ResolverTimeoutSeconds { get; set; } = 2;

    /// <summary>How long a mapping is kept before it is worked out again.</summary>
    public int CacheMinutes { get; set; } = 10;

    public ReviewIdentityRule? Rule { get; set; }
}

/// <summary>A declarative identity-to-login transform: lowercase, replacements, a regex, then prefix and suffix.</summary>
public sealed class ReviewIdentityRule
{
    public bool Lowercase { get; set; }

    /// <summary>Literal replacements, for example <c>{ ".": "-" }</c>.</summary>
    public Dictionary<string, string> Replace { get; set; } = new(StringComparer.Ordinal);

    public string? Pattern { get; set; }

    public string? Replacement { get; set; }

    public string? Prefix { get; set; }

    public string? Suffix { get; set; }

    public bool IsConfigured => Lowercase || Replace.Count > 0 || !string.IsNullOrEmpty(Pattern)
        || !string.IsNullOrEmpty(Prefix) || !string.IsNullOrEmpty(Suffix);
}
