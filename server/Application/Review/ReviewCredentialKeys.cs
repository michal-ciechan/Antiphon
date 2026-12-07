using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #158: reads the keys credential profiles name while the server runs, so a changed key needs no restart.
/// <list type="bullet">
/// <item><c>ApiKeyFile</c>: the file is read again once its cached value is older than <c>Review:Credentials:KeyCacheSeconds</c>
/// (a Kubernetes secret volume is updated in place).</item>
/// <item><c>ApiKeyConfigKey</c>: the configuration as currently loaded, so a reloaded configuration source (a JSON file saved, or
/// <see cref="Reload"/>) is used by the next call.</item>
/// <item><c>SecretRef</c>: stored keys are read when each step starts (<see cref="ReviewCredentialResolver"/>), which reports them
/// here through <see cref="Observe"/>.</item>
/// </list>
/// Each key's fingerprint (<see cref="ReviewKeyFingerprint"/>) and the time this server first read its current value are kept
/// and logged when the key changes; a key value is never logged, stored or returned by the listing.
/// </summary>
public sealed class ReviewCredentialKeys : IDisposable
{
    public const string ProfileSlot = "profile";

    private readonly IOptionsMonitor<ReviewCredentialSettings> _settings;
    private readonly IConfiguration _configuration;
    private readonly TimeProvider _time;
    private readonly ILogger<ReviewCredentialKeys> _logger;
    private readonly IDisposable? _subscription;
    private readonly object _gate = new();
    private readonly Dictionary<string, FileRead> _files = new(StringComparer.Ordinal);
    private readonly Dictionary<string, KeyState> _states = new(StringComparer.OrdinalIgnoreCase);

    private sealed record FileRead(string? Value, string? Problem, DateTimeOffset ReadAt);

    private sealed record KeyState(string Profile, string Slot, string Source, ReviewKeyFingerprint? Fingerprint, DateTime ChangedAt,
        DateTime ReadAt, string? Problem);

    public ReviewCredentialKeys(IOptionsMonitor<ReviewCredentialSettings> settings, IConfiguration configuration, TimeProvider time,
        ILogger<ReviewCredentialKeys> logger)
    {
        _settings = settings;
        _configuration = configuration;
        _time = time;
        _logger = logger;
        // A reloaded configuration may name new files or keys, or change a key's value: read them now so the change is logged.
        _subscription = settings.OnChange((_, _) => Refresh("the configuration changed"));
    }

    /// <summary>The <c>Providers</c> entry slot name for <paramref name="provider"/>.</summary>
    public static string ProviderSlot(string provider) => $"Providers:{provider}";

    /// <summary>
    /// The key <paramref name="endpoint"/> names, read now: <c>ApiKeyFile</c> (cached briefly), else <c>ApiKeyConfigKey</c>, else an
    /// inline key. Null when it names none of them or its source is empty or missing (the provider's own key is then used).
    /// </summary>
    public string? Read(string profile, string slot, ReviewCredentialEndpointSettings endpoint)
    {
        var (source, value, problem) = ReadSource(endpoint);
        if (source is null)
            return null;
        Observe(profile, slot, source, value, problem);
        return value;
    }

    /// <summary>
    /// A decision or completion provider's own key (<c>Review:Decisions|Completions:Providers:&lt;id&gt;:ApiKeyConfigKey</c>) read
    /// now from the configuration as it currently stands, tracked as <c>Default</c>'s <c>own:&lt;id&gt;</c> slot.
    /// </summary>
    public string? ReadProviderKey(string providerId, string configKey) =>
        Read(ReviewCredentialSettings.DefaultProfile, OwnSlot(providerId), new ReviewCredentialEndpointSettings { ApiKeyConfigKey = configKey });

    /// <summary>The slot of provider <paramref name="provider"/>'s own key (not a profile's).</summary>
    public static string OwnSlot(string provider) => $"own:{provider}";

    /// <summary>
    /// Records what a key slot holds now (its fingerprint, never the value) and logs when it changed. <paramref name="source"/>
    /// names where it came from (<c>file:&lt;path&gt;</c>, <c>config:&lt;key&gt;</c>, <c>stored:&lt;name&gt;</c>, <c>inline</c>).
    /// </summary>
    public void Observe(string profile, string slot, string source, string? value, string? problem = null)
    {
        var label = ReviewCredentialScope.IsDefault(profile) ? ReviewCredentialSettings.DefaultProfile : profile.Trim();
        var fingerprint = ReviewKeyFingerprint.Of(value);
        var now = _time.GetUtcNow().UtcDateTime;
        KeyState? previous;
        bool changed;
        lock (_gate)
        {
            _states.TryGetValue(Id(label, slot), out previous);
            changed = previous is null || !string.Equals(previous.Source, source, StringComparison.Ordinal) || previous.Fingerprint != fingerprint;
            _states[Id(label, slot)] = new KeyState(label, slot, source, fingerprint, changed ? now : previous!.ChangedAt, now, problem);
        }

        if (!changed)
            return;
        if (previous is null)
            _logger.LogInformation("Credential profile {Profile} {Slot}: key read from {Source}: {Fingerprint}",
                label, slot, source, Describe(fingerprint));
        else
            _logger.LogInformation("Credential profile {Profile} {Slot}: key changed ({Source}): {PreviousFingerprint} -> {Fingerprint}",
                label, slot, source, Describe(previous.Fingerprint), Describe(fingerprint));
        if (problem is not null)
            _logger.LogWarning("Credential profile {Profile} {Slot}: {Problem}; no key is read from it", label, slot, problem);
    }

    /// <summary>
    /// Every key the configured profiles name, read now (files within the cache), with its fingerprint and when this server first
    /// read its current value. A stored key (<c>SecretRef</c>) shows what the last step read. Never a value.
    /// </summary>
    public IReadOnlyList<ReviewCredentialKeyDto> Status()
    {
        var settings = _settings.CurrentValue;
        var result = new List<ReviewCredentialKeyDto>();
        foreach (var (name, profile) in settings.Profiles)
        {
            var label = ReviewCredentialScope.IsDefault(name) ? ReviewCredentialSettings.DefaultProfile : name;
            foreach (var (slot, endpoint) in profile.Providers.Select(p => (ProviderSlot(p.Key), (ReviewCredentialEndpointSettings)p.Value))
                         .Prepend((ProfileSlot, profile)))
            {
                if (!endpoint.NamesKey)
                    continue;
                if (endpoint.NamesLiveKey)
                    Read(label, slot, endpoint);
                result.Add(Row(label, slot, endpoint));
            }
        }

        // The providers' own keys calls have read (Default's own:<id> slots), read again now.
        List<KeyState> own;
        lock (_gate)
            own = _states.Values.Where(s => s.Slot.StartsWith("own:", StringComparison.Ordinal) && s.Source.StartsWith("config:", StringComparison.Ordinal))
                .OrderBy(s => s.Slot, StringComparer.Ordinal).ToList();
        foreach (var state in own)
        {
            var endpoint = new ReviewCredentialEndpointSettings { ApiKeyConfigKey = state.Source["config:".Length..] };
            Read(state.Profile, state.Slot, endpoint);
            result.Add(Row(state.Profile, state.Slot, endpoint));
        }
        return result;
    }

    /// <summary>
    /// <c>POST /api/admin/credentials/reload</c>: drops the cached files, reloads the configuration sources, reads every key again
    /// (logging each change) and returns <see cref="Status"/>.
    /// </summary>
    public IReadOnlyList<ReviewCredentialKeyDto> Reload()
    {
        lock (_gate)
            _files.Clear();
        if (_configuration is IConfigurationRoot root)
            root.Reload();
        return Status();
    }

    public void Dispose() => _subscription?.Dispose();

    // ---- GitHub #159: stored credentials ----

    /// <summary>The key slot a stored credential's fingerprint is tracked under (profile <c>cred:&lt;id&gt;</c>).</summary>
    public const string StoredSlot = "stored";

    /// <summary>
    /// GitHub #159: what calls under a stored credential read when they start. Loaded by the step that selects it (and by a
    /// test call), replaced at once when its value is rotated or its scope changed, and marked revoked when it is revoked, so
    /// the next call in this server sees the change; a call already sent keeps the key it started with.
    /// </summary>
    public sealed record StoredCredentialKey(Guid Id, string Name, string? Value, DateTime? ExpiresAt, IReadOnlyList<string> AllowedProviders,
        IReadOnlyList<string> AllowedBaseUrls, string? Revoked = null)
    {
        /// <summary>Never prints the value.</summary>
        public override string ToString() => $"stored credential {Name} ({ReviewStoredCredential.Profile(Id)})";
    }

    private readonly Dictionary<Guid, StoredCredentialKey> _stored = new();

    public void PutStored(StoredCredentialKey key)
    {
        lock (_gate)
            _stored[key.Id] = key;
        if (key.Value is not null)
            Observe(ReviewStoredCredential.Profile(key.Id), StoredSlot, "stored:" + key.Id.ToString("N"), key.Value);
    }

    /// <summary>A rotated value (when <paramref name="newValue"/> is set) or changed scope for a credential this server has loaded.</summary>
    public void UpdateStored(Guid id, string name, DateTime? expiresAt, IReadOnlyList<string> allowedProviders, IReadOnlyList<string> allowedBaseUrls,
        string? newValue = null)
    {
        lock (_gate)
        {
            if (!_stored.TryGetValue(id, out var current) || current.Revoked is not null)
                return;
            _stored[id] = new StoredCredentialKey(id, name, newValue ?? current.Value, expiresAt, allowedProviders, allowedBaseUrls);
        }
        if (newValue is not null)
            Observe(ReviewStoredCredential.Profile(id), StoredSlot, "stored:" + id.ToString("N"), newValue);
    }

    /// <summary>Marks a stored credential revoked here: the next call under it fails with <paramref name="reason"/>.</summary>
    public void RevokeStored(Guid id, string reason)
    {
        lock (_gate)
        {
            _stored.TryGetValue(id, out var current);
            _stored[id] = (current ?? new StoredCredentialKey(id, "", null, null, [], [])) with { Value = null, Revoked = reason };
        }
    }

    /// <summary>The stored credential's value now, or null when it may make no call (see <see cref="StoredRefusal"/>).</summary>
    public string? ReadStored(Guid id)
    {
        if (StoredRefusal(id, null, null) is not null)
            return null;
        lock (_gate)
            return _stored.GetValueOrDefault(id)?.Value;
    }

    /// <summary>
    /// Why a call to <paramref name="provider"/> at <paramref name="baseUrl"/> may not be made under the stored credential now: not
    /// loaded, revoked, expired, a provider outside <c>AllowedProviders</c>, the delegation provider (the value never leaves this
    /// server), or a base URL outside <c>AllowedBaseUrls</c>. Null: allowed.
    /// </summary>
    public string? StoredRefusal(Guid id, string? provider, string? baseUrl)
    {
        StoredCredentialKey? key;
        lock (_gate)
            _stored.TryGetValue(id, out key);
        var profile = ReviewStoredCredential.Profile(id);
        if (key is null)
            return $"Stored credential {profile} is not loaded on this server; no model call is made under it.";
        var label = $"Stored credential '{key.Name}' ({profile})";
        if (key.Revoked is { } revoked)
            return revoked;
        if (key.ExpiresAt is { } expires && expires <= _time.GetUtcNow().UtcDateTime)
            return $"{label} expired at {expires:yyyy-MM-dd HH:mm} UTC; no new model call is made under it.";
        if (key.Value is null)
            return $"{label} could not be read; no model call is made under it.";
        if (string.Equals(provider, DelegationReviewAgentRunner.CredentialProvider, StringComparison.OrdinalIgnoreCase))
            return $"{label} cannot be handed to a delegated reviewer: a stored credential's value never leaves this server. "
                + "Use a configured credential profile with SecretRef for delegated reviewers.";
        if (provider is not null && key.AllowedProviders.Count > 0 && !key.AllowedProviders.Contains(provider, StringComparer.OrdinalIgnoreCase))
            return $"{label} is not allowed for provider '{provider}' (allowed: {string.Join(", ", key.AllowedProviders)}).";
        if (!ReviewCredentialScope.BaseUrlAllowed(baseUrl, key.AllowedBaseUrls))
            return $"{label} is not allowed to call {baseUrl} (allowed base URLs: {string.Join(", ", key.AllowedBaseUrls)}).";
        return null;
    }

    private void Refresh(string why)
    {
        try
        {
            Status();
        }
        catch (Exception ex)
        {
            // An invalid configuration fails validation here; steps report it when they start. Never let a change callback throw.
            _logger.LogWarning("Credential keys were not re-read after {Why}: {ErrorType}: {Message}", why, ex.GetType().Name, ex.Message);
        }
    }

    private ReviewCredentialKeyDto Row(string label, string slot, ReviewCredentialEndpointSettings endpoint)
    {
        KeyState? state;
        lock (_gate)
            _states.TryGetValue(Id(label, slot), out state);
        // The listing says what kind of source holds the key, not its path or name (they stay in configuration and the logs).
        var source = (state?.Source ?? SourceName(endpoint)).Split(':', 2)[0];
        return new ReviewCredentialKeyDto(label, slot, source, state?.Fingerprint?.ToString(), state?.Fingerprint?.Last4,
            state?.Fingerprint?.Sha256Prefix, state?.ChangedAt, state?.ReadAt,
            state is null ? "Not read yet: a stored key is read when a step starts." : state.Problem);
    }

    private (string? Source, string? Value, string? Problem) ReadSource(ReviewCredentialEndpointSettings endpoint)
    {
        if (!string.IsNullOrWhiteSpace(endpoint.ApiKeyFile))
        {
            var path = endpoint.ApiKeyFile.Trim();
            var (value, problem) = ReadFile(path);
            return ("file:" + path, value, problem);
        }

        if (!string.IsNullOrWhiteSpace(endpoint.ApiKeyConfigKey))
        {
            var key = endpoint.ApiKeyConfigKey.Trim();
            var value = Trimmed(_configuration[key]);
            return ("config:" + key, value, value is null ? $"configuration key '{key}' is not set" : null);
        }

        return string.IsNullOrWhiteSpace(endpoint.ApiKey) ? (null, null, null) : ("inline", endpoint.ApiKey, null);
    }

    private (string? Value, string? Problem) ReadFile(string path)
    {
        var now = _time.GetUtcNow();
        var cacheFor = TimeSpan.FromSeconds(Math.Max(0, CacheSeconds()));
        lock (_gate)
        {
            if (_files.TryGetValue(path, out var cached) && now - cached.ReadAt < cacheFor)
                return (cached.Value, cached.Problem);
        }

        string? value = null;
        string? problem = null;
        try
        {
            value = Trimmed(File.ReadAllText(path));
            if (value is null)
                problem = $"key file '{path}' is empty";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            problem = ex is FileNotFoundException or DirectoryNotFoundException
                ? $"key file '{path}' does not exist"
                : $"key file '{path}' could not be read ({ex.GetType().Name})";
        }

        lock (_gate)
            _files[path] = new FileRead(value, problem, now);
        return (value, problem);
    }

    private int CacheSeconds()
    {
        try
        {
            return _settings.CurrentValue.KeyCacheSeconds;
        }
        catch (OptionsValidationException)
        {
            return 0;
        }
    }

    private static string SourceName(ReviewCredentialEndpointSettings endpoint) =>
        !string.IsNullOrWhiteSpace(endpoint.ApiKeyFile) ? "file:" + endpoint.ApiKeyFile.Trim()
        : !string.IsNullOrWhiteSpace(endpoint.ApiKeyConfigKey) ? "config:" + endpoint.ApiKeyConfigKey.Trim()
        : !string.IsNullOrWhiteSpace(endpoint.SecretRef) ? "stored:" + endpoint.SecretRef.Trim()
        : "inline";

    private static string Id(string profile, string slot) => profile + "\n" + slot;

    private static string Describe(ReviewKeyFingerprint? fingerprint) => fingerprint?.ToString() ?? "(none)";

    private static string? Trimmed(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
