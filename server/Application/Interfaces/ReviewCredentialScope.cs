using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// GitHub #158: what identifies a key without revealing it: its last 4 characters (only for a key of
/// <see cref="MinLengthForLast4"/> characters or more) and the first 8 hex characters of its SHA-256. Logged when a key
/// changes, listed by the credentials endpoints and recorded on node executions; the value itself never is.
/// </summary>
public sealed record ReviewKeyFingerprint(string Last4, string Sha256Prefix)
{
    public const int MinLengthForLast4 = 12;

    /// <summary>The longest list of fingerprints a node execution records.</summary>
    public const int MaxRecordedLength = 256;

    public static ReviewKeyFingerprint? Of(string? key)
    {
        if (string.IsNullOrEmpty(key))
            return null;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();
        return new(key.Length >= MinLengthForLast4 ? key[^4..] : "", hash[..8]);
    }

    public override string ToString() => Last4.Length > 0 ? $"...{Last4} sha256:{Sha256Prefix}" : $"sha256:{Sha256Prefix}";

    /// <summary><paramref name="list"/> (comma-separated fingerprints) with <paramref name="added"/> once, kept within <see cref="MaxRecordedLength"/>.</summary>
    public static string? Append(string? list, string? added)
    {
        if (string.IsNullOrWhiteSpace(added))
            return list;
        if (string.IsNullOrWhiteSpace(list))
            return added.Length <= MaxRecordedLength ? added : list;
        var items = list.Split(", ", StringSplitOptions.RemoveEmptyEntries);
        if (items.Contains(added, StringComparer.Ordinal))
            return list;
        var joined = list + ", " + added;
        return joined.Length <= MaxRecordedLength ? joined : list;
    }
}

/// <summary>
/// GitHub #157: the credentials one provider takes under a credential profile. A null member keeps the provider's own
/// configured value. <see cref="ApiKey"/> is a stored key (<c>SecretRef</c>) read when the step started; it is never logged or
/// stored. <see cref="SecretRef"/> is the stored key's name, which a delegated reviewer's launch overlay carries as a
/// <c>{{key:NAME}}</c> placeholder instead of the value.
/// <para>GitHub #158: <see cref="KeySource"/> reads a key named by a mounted secret file (<c>ApiKeyFile</c>) or a configuration
/// key (<c>ApiKeyConfigKey</c>) when a call or a process launch starts (<see cref="Resolve"/>), so a changed key is used by the
/// next call without a restart while a call already sent keeps the key it started with.</para>
/// </summary>
public sealed record ReviewCredential(
    string? ApiKey,
    string? BaseUrl,
    IReadOnlyDictionary<string, string> Headers,
    string? SecretRef = null)
{
    public static readonly ReviewCredential None = new(null, null, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));

    /// <summary>GitHub #158: reads the key now (briefly cached by its source); null keeps <see cref="ApiKey"/>.</summary>
    public Func<string?>? KeySource { get; init; }

    public bool IsEmpty => ApiKey is null && KeySource is null && BaseUrl is null && Headers.Count == 0 && SecretRef is null;

    /// <summary>GitHub #158: this credential with its key read now; the call or launch that takes it keeps that key to the end.</summary>
    public ReviewCredential Resolve() => KeySource is { } source ? this with { ApiKey = source(), KeySource = null } : this;

    /// <summary>Never prints the key.</summary>
    public override string ToString() =>
        $"credential(base={BaseUrl ?? "-"}, headers={Headers.Count}, key={(ApiKey is null && KeySource is null ? "provider" : "profile")})";
}

/// <summary>
/// GitHub #157: the credential profile the current workflow step's model calls use (decision and completion HTTP
/// providers, CLI processes, delegated reviewers). The executor enters one per step; outside a step there is none and every
/// provider uses its own configured key, as before. GitHub #158: for <c>Default</c> with nothing configured the step's scope
/// carries no credential (calls send what they did before) but still reads each provider's own <c>ApiKeyConfigKey</c> per call
/// and records the fingerprints of the keys used.
/// </summary>
public sealed class ReviewCredentialScope
{
    public const string DefaultProfile = "Default";

    private static readonly AsyncLocal<ReviewCredentialScope?> Ambient = new();

    private readonly ReviewCredential _all;
    private readonly IReadOnlyDictionary<string, ReviewCredential> _providers;
    private readonly List<string> _fingerprints = [];

    private readonly Func<string, string, string?>? _providerKeys;
    private readonly Func<string?, string?, string?>? _liveRefusal;

    /// <param name="providerKeys">GitHub #158: reads a provider's own key from its <c>ApiKeyConfigKey</c> as the configuration
    /// currently stands (provider id, configuration key); null keeps the key the provider resolved at startup.</param>
    /// <param name="liveRefusal">GitHub #159: asked when each call or launch starts (provider id, the base URL it would call):
    /// why a stored credential may make no call now (revoked, expired, or outside its allowed providers and base URLs), or null.</param>
    public ReviewCredentialScope(string profile, ReviewCredential? all = null, IReadOnlyDictionary<string, ReviewCredential>? providers = null,
        string? refusal = null, string? metadataHeader = null, string? metadataValue = null, Func<string, string, string?>? providerKeys = null,
        Func<string?, string?, string?>? liveRefusal = null)
    {
        Profile = string.IsNullOrWhiteSpace(profile) ? DefaultProfile : profile.Trim();
        _all = all ?? ReviewCredential.None;
        _providers = providers ?? new Dictionary<string, ReviewCredential>(StringComparer.OrdinalIgnoreCase);
        Refusal = refusal;
        MetadataHeader = string.IsNullOrWhiteSpace(metadataHeader) ? null : metadataHeader.Trim();
        MetadataValue = metadataValue;
        _providerKeys = providerKeys;
        _liveRefusal = liveRefusal;
    }

    /// <summary>
    /// GitHub #159: why a call to <paramref name="provider"/> at <paramref name="baseUrl"/> may not be made now: the step's
    /// <see cref="Refusal"/>, else the live answer for a stored credential (revoked or expired since the step started, or a provider
    /// or base URL outside its scope). Null: the call may go ahead.
    /// </summary>
    public string? RefusalFor(string? provider, string? baseUrl = null) => Refusal ?? _liveRefusal?.Invoke(provider, baseUrl);

    /// <summary>GitHub #159: the base URL the credential for <paramref name="provider"/> sets, or null (the provider's own).</summary>
    public string? BaseUrlFor(string? provider) => Template(provider).BaseUrl;

    /// <summary>
    /// GitHub #158: provider <paramref name="providerId"/>'s own key read now from <paramref name="configKey"/> (its
    /// <c>ApiKeyConfigKey</c>), so a reloaded configuration reaches the next call; null when it names none or it is not set.
    /// </summary>
    public string? ProviderKey(string providerId, string? configKey) =>
        string.IsNullOrWhiteSpace(configKey) || _providerKeys is null ? null : _providerKeys(providerId, configKey.Trim());

    public static ReviewCredentialScope? Current => Ambient.Value;

    /// <summary>The profile name the calls are attributed to (<see cref="DefaultProfile"/> when none or after a fallback).</summary>
    public string Profile { get; }

    /// <summary>The name stored on node executions: null for <see cref="DefaultProfile"/>, so rows without a profile stay as before.</summary>
    public string? AttributedProfile => IsDefault(Profile) ? null : Profile;

    /// <summary>Why no new model call may be made under this profile (its spend cap is reached), or null.</summary>
    public string? Refusal { get; }

    /// <summary>The gateway metadata header (run id, profile, experiment id) to send, or null.</summary>
    public string? MetadataHeader { get; }

    public string? MetadataValue { get; }

    public static bool IsDefault(string? profile) =>
        string.IsNullOrWhiteSpace(profile) || string.Equals(profile.Trim(), DefaultProfile, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The credential for <paramref name="provider"/> (a provider id, or a CLI provider such as <c>claude-cli</c>), its key read
    /// now (GitHub #158): call this when the call or launch starts and keep the result for its whole life.
    /// </summary>
    public ReviewCredential For(string? provider) => Template(provider).Resolve();

    private ReviewCredential Template(string? provider) =>
        provider is not null && _providers.TryGetValue(provider, out var specific) ? specific : _all;

    /// <summary>The headers to add to an HTTP call for <paramref name="provider"/>: the profile's, then the metadata header.</summary>
    public IReadOnlyDictionary<string, string> HeadersFor(string? provider)
    {
        var credential = Template(provider);
        if (MetadataHeader is null || MetadataValue is null)
            return credential.Headers;
        var headers = new Dictionary<string, string>(credential.Headers, StringComparer.OrdinalIgnoreCase)
        {
            [MetadataHeader] = MetadataValue,
        };
        return headers;
    }

    /// <summary>GitHub #158: notes the key a call or launch under this scope used (its fingerprint only) and returns the fingerprint.</summary>
    public string? Record(string? key)
    {
        if (ReviewKeyFingerprint.Of(key)?.ToString() is not { } fingerprint)
            return null;
        lock (_fingerprints)
        {
            if (!_fingerprints.Contains(fingerprint))
                _fingerprints.Add(fingerprint);
        }
        return fingerprint;
    }

    /// <summary>GitHub #158: the fingerprints of the keys this scope's calls used, first use first; null when none was recorded.</summary>
    public string? Fingerprints
    {
        get
        {
            lock (_fingerprints)
                return _fingerprints.Aggregate((string?)null, ReviewKeyFingerprint.Append);
        }
    }

    /// <summary>Makes <paramref name="scope"/> current until the returned scope is disposed; null clears it.</summary>
    public static IDisposable Enter(ReviewCredentialScope? scope)
    {
        var previous = Ambient.Value;
        Ambient.Value = scope;
        return new Restore(previous);
    }

    /// <summary>Throws <see cref="ReviewCredentialRefusedException"/> when the current profile may make no new model call.</summary>
    public static void ThrowIfRefused()
    {
        if (Current is { Refusal: { } refusal } scope)
            throw new ReviewCredentialRefusedException(scope.Profile, refusal);
    }

    /// <summary>
    /// GitHub #159: a stored credential's per-call refusal hook. Used by <see cref="ReviewCredentialScope"/>'s
    /// <c>liveRefusal</c>: the base URL is allowed when <paramref name="allowedBaseUrls"/> is empty, the call uses the vendor's
    /// default endpoint (null), or it starts with one of them.
    /// </summary>
    public static bool BaseUrlAllowed(string? baseUrl, IReadOnlyCollection<string> allowedBaseUrls)
    {
        if (allowedBaseUrls.Count == 0 || string.IsNullOrWhiteSpace(baseUrl))
            return true;
        var url = baseUrl.Trim().TrimEnd('/');
        return allowedBaseUrls.Any(allowed =>
        {
            var prefix = allowed.Trim().TrimEnd('/');
            return prefix.Length > 0 && url.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && (url.Length == prefix.Length || url[prefix.Length] is '/' or '?' or '#');
        });
    }

    private sealed class Restore(ReviewCredentialScope? previous) : IDisposable
    {
        public void Dispose() => Ambient.Value = previous;
    }
}

/// <summary>
/// GitHub #157: the variables that hand a credential profile to a CLI (one-shot reviewers and the <c>claude-cli</c> dialects, or a
/// delegated reviewer's launch overlay): Claude Code reads <c>ANTHROPIC_API_KEY</c>, <c>ANTHROPIC_BASE_URL</c> and
/// <c>ANTHROPIC_CUSTOM_HEADERS</c>; Codex reads <c>OPENAI_API_KEY</c> (<c>CODEX_API_KEY</c> in <c>codex exec</c>) and
/// <c>OPENAI_BASE_URL</c>. Empty when the profile sets nothing for that CLI, so the launch is what it was.
/// </summary>
public static class ReviewCredentialEnvironment
{
    /// <param name="cliProfile">The CLI profile name (<see cref="ReviewCliProfiles"/>); anything but <c>codex</c> is Claude Code.</param>
    /// <param name="placeholder">For a persisted launch overlay: the key as a <c>{{key:NAME}}</c> placeholder (its <c>SecretRef</c>),
    /// never the value; a profile with no <c>SecretRef</c> then supplies no key.</param>
    public static IReadOnlyDictionary<string, string> For(string? cliProfile, ReviewCredential credential, IReadOnlyDictionary<string, string> headers,
        bool placeholder = false)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        string? key;
        if (!placeholder)
            key = credential.ApiKey;
        else
            key = string.IsNullOrWhiteSpace(credential.SecretRef) ? null : "{{key:" + credential.SecretRef.Trim() + "}}";
        if (string.Equals(cliProfile?.Trim(), ReviewCliProfiles.CodexName, StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(key))
                (env["OPENAI_API_KEY"], env["CODEX_API_KEY"]) = (key, key);
            if (!string.IsNullOrWhiteSpace(credential.BaseUrl))
                env["OPENAI_BASE_URL"] = credential.BaseUrl;
            return env;
        }

        if (!string.IsNullOrWhiteSpace(key))
            env["ANTHROPIC_API_KEY"] = key;
        if (!string.IsNullOrWhiteSpace(credential.BaseUrl))
            env["ANTHROPIC_BASE_URL"] = credential.BaseUrl;
        if (headers.Count > 0)
            env["ANTHROPIC_CUSTOM_HEADERS"] = string.Join("\n", headers.Select(h => $"{h.Key}: {h.Value}"));
        return env;
    }

    /// <summary>The current step's variables for a one-shot CLI call of <paramref name="cli"/>; empty outside a profile.</summary>
    public static IReadOnlyDictionary<string, string> ForCurrent(ReviewCliProfile cli) =>
        ReviewCredentialScope.Current is { } scope
            ? For(cli.Name, scope.For(cli.Provider), scope.HeadersFor(cli.Provider))
            : new Dictionary<string, string>();

    /// <summary>
    /// GitHub #158: the variables for one CLI process launch, its key read now and set in the child's environment (the process
    /// keeps that key for its life, whatever the server's own environment says), and the key's fingerprint, recorded on the step.
    /// </summary>
    public static (IReadOnlyDictionary<string, string> Environment, string? Fingerprint) ForLaunch(ReviewCliProfile cli)
    {
        if (ReviewCredentialScope.Current is not { } scope)
            return (new Dictionary<string, string>(), null);
        // GitHub #159: a stored credential refused now (revoked, expired, out of scope) hands no key to the process.
        if (scope.RefusalFor(cli.Provider, scope.BaseUrlFor(cli.Provider)) is not null)
            return (new Dictionary<string, string>(), null);
        var credential = scope.For(cli.Provider);
        return (For(cli.Name, credential, scope.HeadersFor(cli.Provider)), scope.Record(credential.ApiKey));
    }
}

/// <summary>GitHub #157: a model call refused because its credential profile reached its spend cap (and has no fallback).</summary>
public sealed class ReviewCredentialRefusedException(string profile, string message) : Exception(message)
{
    public string Profile { get; } = profile;
}
