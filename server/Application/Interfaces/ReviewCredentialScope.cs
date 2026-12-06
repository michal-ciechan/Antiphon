using System.Threading;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// GitHub #157: the credentials one provider takes under a credential profile. A null member keeps the provider's own
/// configured value. <see cref="ApiKey"/> is resolved from configuration (<c>ApiKeyConfigKey</c>) or a stored key
/// (<c>SecretRef</c>); it is never logged or stored. <see cref="SecretRef"/> is the stored key's name, which a delegated
/// reviewer's launch overlay carries as a <c>{{key:NAME}}</c> placeholder instead of the value.
/// </summary>
public sealed record ReviewCredential(
    string? ApiKey,
    string? BaseUrl,
    IReadOnlyDictionary<string, string> Headers,
    string? SecretRef = null)
{
    public static readonly ReviewCredential None = new(null, null, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));

    public bool IsEmpty => ApiKey is null && BaseUrl is null && Headers.Count == 0 && SecretRef is null;

    /// <summary>Never prints the key.</summary>
    public override string ToString() => $"credential(base={BaseUrl ?? "-"}, headers={Headers.Count}, key={(ApiKey is null ? "provider" : "profile")})";
}

/// <summary>
/// GitHub #157: the credential profile the current workflow step's model calls use (decision and completion HTTP
/// providers, CLI processes, delegated reviewers). The executor enters one per step; outside a step, or for the
/// <c>Default</c> profile with nothing configured, there is none and every provider uses its own configured key, as before.
/// </summary>
public sealed class ReviewCredentialScope
{
    public const string DefaultProfile = "Default";

    private static readonly AsyncLocal<ReviewCredentialScope?> Ambient = new();

    private readonly ReviewCredential _all;
    private readonly IReadOnlyDictionary<string, ReviewCredential> _providers;

    public ReviewCredentialScope(string profile, ReviewCredential? all = null, IReadOnlyDictionary<string, ReviewCredential>? providers = null,
        string? refusal = null, string? metadataHeader = null, string? metadataValue = null)
    {
        Profile = string.IsNullOrWhiteSpace(profile) ? DefaultProfile : profile.Trim();
        _all = all ?? ReviewCredential.None;
        _providers = providers ?? new Dictionary<string, ReviewCredential>(StringComparer.OrdinalIgnoreCase);
        Refusal = refusal;
        MetadataHeader = string.IsNullOrWhiteSpace(metadataHeader) ? null : metadataHeader.Trim();
        MetadataValue = metadataValue;
    }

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

    /// <summary>The credential for <paramref name="provider"/> (a provider id, or a CLI provider such as <c>claude-cli</c>).</summary>
    public ReviewCredential For(string? provider) =>
        provider is not null && _providers.TryGetValue(provider, out var specific) ? specific : _all;

    /// <summary>The headers to add to an HTTP call for <paramref name="provider"/>: the profile's, then the metadata header.</summary>
    public IReadOnlyDictionary<string, string> HeadersFor(string? provider)
    {
        var credential = For(provider);
        if (MetadataHeader is null || MetadataValue is null)
            return credential.Headers;
        var headers = new Dictionary<string, string>(credential.Headers, StringComparer.OrdinalIgnoreCase)
        {
            [MetadataHeader] = MetadataValue,
        };
        return headers;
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
}

/// <summary>GitHub #157: a model call refused because its credential profile reached its spend cap (and has no fallback).</summary>
public sealed class ReviewCredentialRefusedException(string profile, string message) : Exception(message)
{
    public string Profile { get; } = profile;
}
