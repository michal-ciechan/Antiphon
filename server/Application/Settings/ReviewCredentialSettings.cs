using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;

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

    /// <summary>
    /// GitHub #158: how long a key read from an <c>ApiKeyFile</c> is reused before the file is read again (a mounted secret
    /// updated in place is picked up within this many seconds; <c>POST /api/admin/credentials/reload</c> drops it at once). 0 reads
    /// the file on every call.
    /// </summary>
    public int KeyCacheSeconds { get; set; } = 10;

    /// <summary>GitHub #159: the encrypted store of user-managed credentials (<c>/api/credentials</c>).</summary>
    public ReviewCredentialStoreSettings Store { get; set; } = new();

    /// <summary>GitHub #159: a stored credential's profile name (<c>cred:&lt;id&gt;</c>), checked against the store at intake, not here.</summary>
    public static bool IsStored(string? name) => ReviewStoredCredential.TryParseProfile(name, out _);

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
        // GitHub #159: a stored credential's existence, state and scope are read from the store at intake.
        if (IsStored(name))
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
        if (ReviewStoredCredential.TryParseProfile(name, out var stored))
            return ReviewStoredCredential.Profile(stored);
        var trimmed = name!.Trim();
        return Profiles.Keys.FirstOrDefault(k => string.Equals(k, trimmed, StringComparison.OrdinalIgnoreCase)) ?? trimmed;
    }

    /// <summary>Startup problems: a negative cap, an unknown trigger source, a trigger naming an unknown profile.</summary>
    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();
        if (KeyCacheSeconds < 0)
            problems.Add($"{SectionName}:KeyCacheSeconds must be 0 or more.");
        foreach (var (name, profile) in Profiles)
        {
            if (profile.SpendCapUsd is < 0)
                problems.Add($"{SectionName}:Profiles:{name}:SpendCapUsd must be 0 or more.");
            if (profile.SpendCapDays is <= 0)
                problems.Add($"{SectionName}:Profiles:{name}:SpendCapDays must be 1 or more (leave it unset for all time).");
            // GitHub #303: warning thresholds and where the profile's cap notices go.
            if (profile.NotifyAtPercent is { } percents && (percents.Any(p => p is < 1 or > 100) || percents.Distinct().Count() != percents.Count))
                problems.Add($"{SectionName}:Profiles:{name}:NotifyAtPercent lists distinct percentages from 1 to 100.");
            if (profile.NotifyAtPercent is { Count: > 0 } && profile.SpendCapUsd is null)
                problems.Add($"{SectionName}:Profiles:{name}:NotifyAtPercent needs SpendCapUsd.");
            if (profile.NotifyAtUsd is <= 0)
                problems.Add($"{SectionName}:Profiles:{name}:NotifyAtUsd must be more than 0.");
            if (profile.Notify?.Problem() is { } notify)
                problems.Add($"{SectionName}:Profiles:{name}:{notify}");
            foreach (var (path, endpoint) in profile.Providers.Select(p => ($"{name}:Providers:{p.Key}", p.Value)).Prepend((name, profile)))
            {
                if (endpoint.KeySources > 1)
                    problems.Add($"{SectionName}:Profiles:{path} names its key more than once; use one of ApiKeyFile, ApiKeyConfigKey and SecretRef.");
            }
        }
        foreach (var (source, name) in Triggers)
        {
            if (!TriggerSources.Contains(source.Trim(), StringComparer.OrdinalIgnoreCase))
                problems.Add($"{SectionName}:Triggers:{source} is not a trigger source; use one of {string.Join(", ", TriggerSources)}.");
            else if (!ReviewCredentialScope.IsDefault(name) && !IsStored(name) && Find(name) is null)
                problems.Add($"{SectionName}:Triggers:{source} names credential profile '{name}', which is not configured.");
        }
        problems.AddRange(Store.Problems());
        return problems;
    }
}

/// <summary>
/// GitHub #159: <c>Review:Credentials:Store</c>, the encrypted store users and admins add LLM credentials to through
/// <c>/api/credentials</c>. Each value is sealed with AES-GCM under its own data key; the data key is wrapped by the master key
/// <see cref="KeyWrapper"/> names, held outside the database. Back the master key up with the database: without it the stored
/// credentials cannot be decrypted and their owners must enter them again.
/// </summary>
public sealed class ReviewCredentialStoreSettings
{
    public const string DataProtectionWrapper = "data-protection";
    public const string FileWrapper = "file";

    /// <summary>Off: <c>/api/credentials</c> refuses to add or change credentials (stored ones already selected still resolve).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// The master key new and re-wrapped data keys use: <c>data-protection</c> (the app's Data Protection key ring, the default) or
    /// <c>file</c> (<see cref="MasterKeyFile"/>). Records keep the wrapper that wrapped them until re-wrapped.
    /// </summary>
    public string KeyWrapper { get; set; } = DataProtectionWrapper;

    /// <summary>A file holding the 256-bit master key as base64 (a mounted Kubernetes secret), for <c>KeyWrapper: file</c>.</summary>
    public string? MasterKeyFile { get; set; }

    /// <summary>Older master key files still accepted for unwrapping, while <c>POST /api/admin/credentials/rewrap</c> moves records off them.</summary>
    public List<string> PreviousMasterKeyFiles { get; set; } = [];

    /// <summary>Test calls (<c>POST /api/credentials/{id}/test</c>) each credential may make per hour.</summary>
    public int TestCallsPerHour { get; set; } = 6;

    /// <summary>The completion provider a test call goes through when the credential names no allowed provider and the request none.</summary>
    public string? TestProvider { get; set; }

    /// <summary>The most active credentials one owner (user or team) may hold.</summary>
    public int MaxPerOwner { get; set; } = 25;

    public bool UsesFile => string.Equals(KeyWrapper?.Trim(), FileWrapper, StringComparison.OrdinalIgnoreCase);

    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();
        var section = ReviewCredentialSettings.SectionName + ":Store";
        if (!string.Equals(KeyWrapper?.Trim(), DataProtectionWrapper, StringComparison.OrdinalIgnoreCase) && !UsesFile)
            problems.Add($"{section}:KeyWrapper must be {DataProtectionWrapper} or {FileWrapper}.");
        if (UsesFile && string.IsNullOrWhiteSpace(MasterKeyFile))
            problems.Add($"{section}:KeyWrapper {FileWrapper} needs {section}:MasterKeyFile.");
        if (TestCallsPerHour < 1)
            problems.Add($"{section}:TestCallsPerHour must be 1 or more.");
        if (MaxPerOwner < 1)
            problems.Add($"{section}:MaxPerOwner must be 1 or more.");
        return problems;
    }
}

/// <summary>
/// GitHub #157: the credentials one provider (or every provider) takes under a profile. A key is named, never written
/// inline: <see cref="ApiKeyFile"/> is a file holding the key (a mounted secret), <see cref="ApiKeyConfigKey"/> a configuration
/// key, and <see cref="SecretRef"/> names a stored API key (Settings, API keys) resolved when a step starts.
/// <para>GitHub #158: <see cref="ApiKeyFile"/> and <see cref="ApiKeyConfigKey"/> are read when each HTTP call or CLI launch starts
/// (the file at most every <see cref="ReviewCredentialSettings.KeyCacheSeconds"/>, configuration as currently loaded), so a key
/// changed while the server runs is used by the next call without a restart.</para>
/// </summary>
public class ReviewCredentialEndpointSettings
{
    /// <summary>A configuration key whose value is the API key, read as the configuration currently stands (reloads included).</summary>
    public string? ApiKeyConfigKey { get; set; }

    /// <summary>
    /// GitHub #158: a file whose content (trimmed) is the API key, for example a Kubernetes secret volume, which is updated in
    /// place: the file is read again when its cached value is older than <see cref="ReviewCredentialSettings.KeyCacheSeconds"/>.
    /// </summary>
    public string? ApiKeyFile { get; set; }

    /// <summary>A stored API key's name; a delegated reviewer's launch overlay takes it as <c>{{key:NAME}}</c>.</summary>
    public string? SecretRef { get; set; }

    /// <summary>An inline key (tests and in-memory configuration only; never bound from a file in practice). Never serialised or logged.</summary>
    [JsonIgnore]
    public string? ApiKey { get; set; }

    /// <summary>GitHub #158: the key is read when a call starts (a file, a configuration key or an inline key), not from the store.</summary>
    [JsonIgnore]
    public bool NamesLiveKey => !string.IsNullOrWhiteSpace(ApiKeyFile) || !string.IsNullOrWhiteSpace(ApiKeyConfigKey) || !string.IsNullOrWhiteSpace(ApiKey);

    /// <summary>This entry names a key of its own (any source), so it replaces the profile's.</summary>
    [JsonIgnore]
    public bool NamesKey => NamesLiveKey || !string.IsNullOrWhiteSpace(SecretRef);

    /// <summary>How many key sources this entry names; more than one is a configuration error.</summary>
    [JsonIgnore]
    public int KeySources => new[] { ApiKeyFile, ApiKeyConfigKey ?? ApiKey, SecretRef }.Count(s => !string.IsNullOrWhiteSpace(s));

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
    /// GitHub #303: a <c>review.cap.warning</c> when the spend in the cap's window reaches each of these percentages (1 to 100) of
    /// <see cref="SpendCapUsd"/>, once until it drops back under.
    /// </summary>
    public List<int>? NotifyAtPercent { get; set; }

    /// <summary>GitHub #303: a <c>review.cap.warning</c> when the spend in the cap's window reaches this many USD.</summary>
    public decimal? NotifyAtUsd { get; set; }

    /// <summary>GitHub #303: a chat channel and people told of the profile's cap notices, besides the events.</summary>
    public Core.ReviewCapNotifyTargets? Notify { get; set; }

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
        var endpointNamesKey = endpoint is not null && endpoint.NamesKey;
        return new ReviewCredential(
            endpointNamesKey ? endpointKey : ownKey,
            Trimmed(endpoint?.BaseUrl) ?? Trimmed(BaseUrl),
            headers,
            endpointNamesKey ? Trimmed(endpoint!.SecretRef) : Trimmed(SecretRef));
    }

    /// <summary>GitHub #158: the entry whose key a call for <paramref name="endpoint"/> uses: the endpoint when it names one, else this profile.</summary>
    public ReviewCredentialEndpointSettings KeyOwner(ReviewCredentialEndpointSettings? endpoint) =>
        endpoint is not null && endpoint.NamesKey ? endpoint : this;

    private static string? Trimmed(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
