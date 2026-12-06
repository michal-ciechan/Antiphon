using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Server.Application.Settings;

/// <summary>
/// GitHub #157: <c>Review:Credentials</c>, the named credential profiles review runs can use, so experiments, eval suites,
/// repos and trigger sources spend on their own key and budget without changing the instance key or restarting.
/// Profiles are configuration: only whoever administers the configuration creates them; a run names one, never a key.
/// The <c>Default</c> profile is today's behaviour: every provider uses its own configured key. A <c>Default</c> entry
/// may still be configured for a spend cap or headers.
/// <para>Selection, most specific first: the run (<c>POST /api/review-runs</c> <c>credentialProfile</c>, an eval start's
/// <c>credentialProfile</c>), the trigger source (<see cref="Triggers"/>: <c>polling</c>, <c>kafka</c>, <c>comment</c>,
/// <c>schedule</c>), the repo policy (<c>Review:Policy:Repos:&lt;repo&gt;:CredentialProfile</c>), the instance policy
/// (<c>Review:Policy:CredentialProfile</c>), then <c>Default</c>.</para>
/// </summary>
public sealed class ReviewCredentialSettings
{
    public const string SectionName = "Review:Credentials";
    public const string DefaultProfile = ReviewCredentialScope.DefaultProfile;

    /// <summary>The trigger sources <see cref="Triggers"/> may name.</summary>
    public static readonly IReadOnlyList<string> TriggerSources = ["polling", "kafka", "comment", "schedule"];

    public Dictionary<string, ReviewCredentialProfileSettings> Profiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Trigger source (<see cref="TriggerSources"/>) to profile name, for runs that source starts.</summary>
    public Dictionary<string, string> Triggers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The configured profile named <paramref name="name"/>, or null (also for an unconfigured <c>Default</c>).</summary>
    public ReviewCredentialProfileSettings? Find(string? name) =>
        string.IsNullOrWhiteSpace(name) ? Profiles.GetValueOrDefault(DefaultProfile) : Profiles.GetValueOrDefault(name.Trim());

    /// <summary>
    /// The profile a new run uses and where the choice came from: the run's own request, else the trigger source's, the
    /// repo's or instance's policy, else <c>Default</c>. Null name means <c>Default</c>.
    /// </summary>
    public (string? Name, string Source) Select(string? requested, string? triggerSource, string? policyProfile, string policySource)
    {
        if (!string.IsNullOrWhiteSpace(requested))
            return (Canonical(requested), "run");
        if (!string.IsNullOrWhiteSpace(triggerSource) && Triggers.TryGetValue(triggerSource.Trim(), out var byTrigger) && !string.IsNullOrWhiteSpace(byTrigger))
            return (Canonical(byTrigger), $"{SectionName}:Triggers:{triggerSource.Trim()}");
        if (!string.IsNullOrWhiteSpace(policyProfile))
            return (Canonical(policyProfile), policySource);
        return (null, "default");
    }

    /// <summary>
    /// Why <paramref name="name"/> cannot be used by a run of <paramref name="repo"/>, or null when it can. <c>Default</c> is
    /// always known; a configured <c>Default</c> entry still applies its <c>AllowedRepos</c>.
    /// </summary>
    public string? Problem(string? name, string repo)
    {
        if (ReviewCredentialScope.IsDefault(name) && Find(DefaultProfile) is null)
            return null;
        var profile = Find(name);
        if (profile is null)
            return $"Credential profile '{name!.Trim()}' is not configured ({SectionName}:Profiles). Known: {KnownNames}.";
        return profile.AllowsRepo(repo) ? null
            : $"Credential profile '{Canonical(name) ?? DefaultProfile}' is not allowed for repo '{repo}' ({SectionName}:Profiles:{Canonical(name) ?? DefaultProfile}:AllowedRepos).";
    }

    public string KnownNames => string.Join(", ", new[] { DefaultProfile }.Concat(Profiles.Keys.Where(k => !ReviewCredentialScope.IsDefault(k)))
        .Select(n => $"'{n}'"));

    /// <summary>The configured spelling of <paramref name="name"/>, or the trimmed name; null for <c>Default</c>.</summary>
    public string? Canonical(string? name)
    {
        if (ReviewCredentialScope.IsDefault(name))
            return null;
        var trimmed = name!.Trim();
        return Profiles.Keys.FirstOrDefault(k => string.Equals(k, trimmed, StringComparison.OrdinalIgnoreCase)) ?? trimmed;
    }

    /// <summary>Startup problems: a negative cap, an unknown trigger source, a trigger naming an unknown profile.</summary>
    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();
        foreach (var (name, profile) in Profiles)
        {
            if (profile.SpendCapUsd is < 0)
                problems.Add($"{SectionName}:Profiles:{name}:SpendCapUsd must be 0 or more.");
            if (profile.SpendCapDays is <= 0)
                problems.Add($"{SectionName}:Profiles:{name}:SpendCapDays must be 1 or more (leave it unset for all time).");
            if (!string.IsNullOrWhiteSpace(profile.ApiKey) && !string.IsNullOrWhiteSpace(profile.SecretRef))
                problems.Add($"{SectionName}:Profiles:{name} sets both ApiKeyConfigKey and SecretRef; use one.");
        }
        foreach (var (source, name) in Triggers)
        {
            if (!TriggerSources.Contains(source.Trim(), StringComparer.OrdinalIgnoreCase))
                problems.Add($"{SectionName}:Triggers:{source} is not a trigger source; use one of {string.Join(", ", TriggerSources)}.");
            else if (!ReviewCredentialScope.IsDefault(name) && Find(name) is null)
                problems.Add($"{SectionName}:Triggers:{source} names credential profile '{name}', which is not configured.");
        }
        return problems;
    }
}

/// <summary>
/// GitHub #157: the credentials one provider (or every provider) takes under a profile. A key is named, never written
/// inline: <see cref="ApiKeyConfigKey"/> is a configuration key resolved at startup into <see cref="ApiKey"/>, and
/// <see cref="SecretRef"/> names a stored API key (Settings, API keys) resolved when a step starts.
/// </summary>
public class ReviewCredentialEndpointSettings
{
    public string? ApiKeyConfigKey { get; set; }

    /// <summary>A stored API key's name; a delegated reviewer's launch overlay takes it as <c>{{key:NAME}}</c>.</summary>
    public string? SecretRef { get; set; }

    /// <summary>Resolved from <see cref="ApiKeyConfigKey"/> at startup. Never serialised or logged.</summary>
    [JsonIgnore]
    public string? ApiKey { get; set; }

    /// <summary>Replaces the provider's base URL (for example a gateway project endpoint).</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Extra HTTP headers, for example a gateway project or tag header for cost attribution.</summary>
    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>GitHub #157: one <c>Review:Credentials:Profiles:&lt;name&gt;</c> entry.</summary>
public sealed class ReviewCredentialProfileSettings : ReviewCredentialEndpointSettings
{
    /// <summary>
    /// Per-provider credentials over the profile's own, keyed by decision or completion provider id, or by CLI provider
    /// (<c>claude-cli</c>, <c>codex-cli</c>) or <c>delegation</c>: a chain that mixes vendors needs one key per vendor.
    /// </summary>
    public Dictionary<string, ReviewCredentialEndpointSettings> Providers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Repos (<c>owner/name</c>, <c>*</c> and <c>?</c> globs) whose runs may use this profile; empty is every repo.</summary>
    public List<string> AllowedRepos { get; set; } = [];

    /// <summary>Spend (USD, every recorded node cost under this profile) after which no new model call is made; null is no cap.</summary>
    public decimal? SpendCapUsd { get; set; }

    /// <summary>The cap's window in days back from now; null counts all time.</summary>
    public int? SpendCapDays { get; set; }

    /// <summary>Past the cap, run on <c>Default</c> instead of failing the step.</summary>
    public bool FallbackToDefault { get; set; }

    /// <summary>
    /// A header that carries <c>{"run_id","profile","experiment_id"}</c> as JSON on every HTTP call (for example
    /// <c>x-antiphon-metadata</c>), so the gateway's own spend reports split by run and experiment; null sends none.
    /// </summary>
    public string? MetadataHeader { get; set; }

    public bool AllowsRepo(string repo) =>
        AllowedRepos.Count == 0 || AllowedRepos.Any(pattern => !string.IsNullOrWhiteSpace(pattern) && Matches(pattern.Trim(), repo.Trim()));

    private static bool Matches(string pattern, string repo) => pattern.IndexOfAny(['*', '?']) < 0
        ? string.Equals(pattern, repo, StringComparison.OrdinalIgnoreCase)
        : Regex.IsMatch(repo, "^" + Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".") + "$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The credential for <paramref name="endpoint"/> over this profile's own: each member it sets wins, headers merge.</summary>
    public ReviewCredential Merge(ReviewCredentialEndpointSettings? endpoint, string? secretKey, string? endpointSecretKey)
    {
        var headers = new Dictionary<string, string>(Headers, StringComparer.OrdinalIgnoreCase);
        if (endpoint is not null)
        {
            foreach (var (name, value) in endpoint.Headers)
                headers[name] = value;
        }

        var ownKey = !string.IsNullOrWhiteSpace(ApiKey) ? ApiKey : secretKey;
        var endpointKey = endpoint is null ? null : !string.IsNullOrWhiteSpace(endpoint.ApiKey) ? endpoint.ApiKey : endpointSecretKey;
        var endpointNamesKey = endpoint is not null && (!string.IsNullOrWhiteSpace(endpoint.ApiKey)
            || !string.IsNullOrWhiteSpace(endpoint.ApiKeyConfigKey) || !string.IsNullOrWhiteSpace(endpoint.SecretRef));
        return new ReviewCredential(
            endpointNamesKey ? endpointKey : ownKey,
            Trimmed(endpoint?.BaseUrl) ?? Trimmed(BaseUrl),
            headers,
            endpointNamesKey ? Trimmed(endpoint!.SecretRef) : Trimmed(SecretRef));
    }

    private static string? Trimmed(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
