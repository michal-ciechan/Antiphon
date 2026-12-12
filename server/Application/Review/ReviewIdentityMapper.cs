using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>A code-host login for an identity, and the step that produced it (GitHub #97).</summary>
public sealed record ReviewMappedLogin(string Login, string Source);

public sealed record ReviewLoginIdentity(string Identity, string Source);

public sealed record ReviewLoginLookup(IReadOnlyList<ReviewLoginIdentity> Identities, string Rule, string Resolver);

/// <summary>
/// A login a person saved for their own identity (GitHub #97). The mapper is a synchronous singleton, so this is a
/// memory read filled from the table elsewhere.
/// </summary>
public interface IReviewViewerIdentityCatalog
{
    /// <summary>The login saved for this identity and host, or false when this identity has saved none.</summary>
    bool TryGet(string identity, string host, out string login);

    /// <summary>The stored identities whose saved login matches for this host, in ordinal order.</summary>
    IReadOnlyList<string> FindByLogin(string login, string host);

    /// <summary>Publish a saved login into the memory the mapper reads. A reload that already started must not drop it.</summary>
    void Set(string identity, string host, string login);

    /// <summary>Drop a saved login. The next map misses and the override, resolver or rule applies.</summary>
    void Remove(string identity, string host);
}

/// <summary>
/// Maps a signed-in identity (an identity-provider username such as <c>first.last</c>) to a code-host login (such as
/// GitHub <c>first-last</c>), so author checks, the Mine queue, gate assignment and owners match the right person
/// (GitHub #97). Steps, first answer wins: a login the viewer saved (<c>user</c>, read before the cache and never
/// stored in it), then <c>Review:Identity:Overrides</c>, the
/// <c>ResolverUrl</c> (a failure falls through and is logged), the declarative <c>Rule</c>, then the identity unchanged.
/// The later steps are cached per identity and host.
/// CARD-2225 S2: with <c>ResolverExtension</c> set, the registered extension replaces the URL, but only on the awaited
/// trusted-proxy path (<see cref="MapAsync"/>); the synchronous <see cref="Map"/> (default viewer, sign-in) never calls it, nor
/// the URL. Its answers and back-off belong to one authority (settings generation, extension name, registry grant) and are
/// never served under another.
/// CARD-2195: an answer reached because the resolver failed is never cached; the last good resolver answer is kept
/// instead when there is one, and a failed resolver is not asked again for <see cref="ResolverFailureBackoff"/>. The
/// cache holds at most <see cref="MaxCacheEntries"/> identities and is cleared when the settings change.
/// <see cref="Lookup"/> reads the catalog and settings in reverse without using the forward cache or resolver.
/// </summary>
public sealed class ReviewIdentityMapper
{
    private readonly IOptionsMonitor<ReviewSettings> _settings;
    private readonly IHttpClientFactory? _http;
    private readonly TimeProvider _time;
    private readonly ILogger<ReviewIdentityMapper> _logger;
    private readonly IReviewViewerIdentityCatalog? _catalog;
    private readonly IReviewExtensionRegistry? _extensions;
    private readonly ConcurrentDictionary<(string Identity, string Host), (ReviewMappedLogin Answer, DateTimeOffset Until)> _cache = new();
    private long _resolverDownUntilTicks;
    private readonly ConcurrentDictionary<(string Identity, string Host), ExtensionEntry> _extensionCache = new();
    private readonly object _extensionGate = new();
    private (ExtensionAuthority? Authority, DateTimeOffset Until) _extensionDown;
    private long _generation;

    /// <summary>Who answers for an extension mapping: a changed setting, extension name or registry grant is a new authority.</summary>
    private sealed record ExtensionAuthority(long Generation, string Name, string Grant);

    /// <summary>An extension's answer (null: its miss) for one authority, kept as the last good answer after it expires.</summary>
    private sealed record ExtensionEntry(ExtensionAuthority Authority, ReviewMappedLogin? Answer, DateTimeOffset Until);

    /// <summary>The source of a login the registered identity extension supplied (CARD-2225 S2).</summary>
    public const string ExtensionSource = "extension";

    public const string ResolverClient = "review-identity-resolver";

    /// <summary>How long a failed resolver is left alone before it is asked again (CARD-2195).</summary>
    public static readonly TimeSpan ResolverFailureBackoff = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The longest a resolver call may take (CARD-2195): the viewer is resolved synchronously on the request, so a slow
    /// resolver holds every uncached request; <c>ResolverTimeoutSeconds</c> above this is capped.
    /// </summary>
    public static readonly TimeSpan MaxResolverTimeout = TimeSpan.FromSeconds(5);

    /// <summary>The cache bound (CARD-2195): the key comes from a header, so it is not left to grow.</summary>
    internal int MaxCacheEntries { get; init; } = 4096;

    internal int CachedCount => _cache.Count;

    public ReviewIdentityMapper(IOptionsMonitor<ReviewSettings> settings, ILogger<ReviewIdentityMapper> logger,
        IHttpClientFactory? http = null, TimeProvider? time = null, IReviewViewerIdentityCatalog? catalog = null,
        IReviewExtensionRegistry? extensions = null)
    {
        _extensions = extensions;
        _settings = settings;
        _logger = logger;
        _http = http;
        _time = time ?? TimeProvider.System;
        _catalog = catalog;
        // A changed rule, override or resolver must not keep answering from the old settings for CacheMinutes.
        settings.OnChange((_, _) =>
        {
            Interlocked.Increment(ref _generation);
            _cache.Clear();
            _extensionCache.Clear();
        });
    }

    /// <summary>
    /// CARD-2225 S2: the trusted-proxy mapping, awaited on the request. A saved login, then an override, then the registered
    /// identity extension (at most one call per cache miss), then the rule or the identity. Without
    /// <c>ResolverExtension</c> it is <see cref="Map"/>. A caller abort propagates and is neither cached nor backed off; a
    /// resolver timeout or failure keeps the same authority's last good answer, else falls back uncached, and backs off
    /// <see cref="ResolverFailureBackoff"/>. A withdrawn grant refuses at once, discarding any cached answer.
    /// </summary>
    public async Task<ReviewMappedLogin> MapAsync(string identity, string? host, CancellationToken ct)
    {
        var settings = _settings.CurrentValue.Identity;
        var name = settings.ResolverExtension?.Trim();
        if (string.IsNullOrEmpty(name))
            return Map(identity, host);

        ct.ThrowIfCancellationRequested();
        identity = identity.Trim();
        host = string.IsNullOrWhiteSpace(host) ? settings.DefaultHost : host.Trim();
        if (identity.Length == 0)
            return new(identity, "identity");
        if (_catalog is not null && _catalog.TryGet(identity, host, out var userLogin))
            return new ReviewMappedLogin(userLogin, "user");
        if (Override(settings, identity, host) is { } overridden)
            return overridden;

        var key = (identity, host);
        var authority = Authority(settings);
        if (authority is null)
        {
            // A withdrawn grant (or no registry) is a definite refusal: drop the answer so a restored grant asks again.
            _extensionCache.TryRemove(key, out _);
            return Fallback(settings, identity);
        }

        var now = _time.GetUtcNow();
        ReviewMappedLogin? lastGood = null;
        if (_extensionCache.TryGetValue(key, out var cached) && cached.Authority == authority)
        {
            if (cached.Until > now)
                return cached.Answer ?? Fallback(settings, identity);
            lastGood = cached.Answer;
        }

        lock (_extensionGate)
        {
            if (_extensionDown.Authority == authority && now < _extensionDown.Until)
                return lastGood ?? Fallback(settings, identity);
        }

        var (request, hash) = ReviewExtensionCallAudit.Prepare(new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["host"] = JsonSerializer.SerializeToElement(host),
            ["identity"] = JsonSerializer.SerializeToElement(identity),
        }, new ReviewExtensionContext(null, null, null, null, 0));
        var seconds = TimeSpan.FromSeconds(Math.Max(1, settings.ResolverTimeoutSeconds));
        using var deadline = new CancellationTokenSource(seconds < MaxResolverTimeout ? seconds : MaxResolverTimeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        var start = Stopwatch.GetTimestamp();
        ReviewExtensionResult result;
        try
        {
            result = await _extensions!.InvokeIdentityAsync(name, request.Arguments, linked.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            result = new ReviewExtensionResult("timeout");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A backend that throws is a resolver failure, never a failed request; its message is not logged.
            result = new ReviewExtensionResult("backend-error");
        }
        // The caller's abort propagates from the await above (or here): it is neither an answer nor a resolver failure.
        ct.ThrowIfCancellationRequested();
        // The audit summary: name, argument hash, latency, status, cache and isolation; never the identity or the answer.
        ReviewExtensionCallAudit.FromResult(name, hash, start, result).Log(_logger);

        // A completion that outlived its authority (settings changed, grant withdrawn or reconfigured) neither returns nor
        // repopulates.
        var current = _settings.CurrentValue.Identity;
        if (Authority(current) != authority)
            return Fallback(current, identity);

        if (result.Status == "not-enabled")
        {
            _extensionCache.TryRemove(key, out _);
            return Fallback(settings, identity);
        }

        if (result.Status == "ok" && ReadLogin(result.Value, out var login))
        {
            var answer = login is null ? null : new ReviewMappedLogin(login, ExtensionSource);
            StoreExtension(key, new ExtensionEntry(authority, answer, now + TimeSpan.FromMinutes(Math.Max(0, settings.CacheMinutes))), now);
            return answer ?? Fallback(settings, identity);
        }

        lock (_extensionGate)
            _extensionDown = (authority, now + ResolverFailureBackoff);
        return lastGood ?? Fallback(settings, identity);
    }

    private ExtensionAuthority? Authority(ReviewIdentitySettings settings)
    {
        var name = settings.ResolverExtension?.Trim();
        if (string.IsNullOrEmpty(name) || _extensions?.IdentityAuthority(name) is not { Length: > 0 } grant)
            return null;
        return new ExtensionAuthority(Interlocked.Read(ref _generation), name, grant);
    }

    private static ReviewMappedLogin Fallback(ReviewIdentitySettings settings, string identity) =>
        Rule(settings.Rule, identity) ?? new ReviewMappedLogin(identity, "identity");

    /// <summary>
    /// A usable answer: <c>{ "login": "&lt;nonblank&gt;" }</c> or the miss (JSON null, or a null login). Anything else, a blank
    /// login included, is not an answer.
    /// </summary>
    private static bool ReadLogin(JsonElement? value, out string? login)
    {
        login = null;
        if (value is not { } element || element.ValueKind == JsonValueKind.Null)
            return value is not null;
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty("login", out var field))
            return false;
        if (field.ValueKind == JsonValueKind.Null)
            return true;
        if (field.ValueKind != JsonValueKind.String || field.GetString()?.Trim() is not { Length: > 0 } trimmed)
            return false;
        login = trimmed;
        return true;
    }

    private void StoreExtension((string Identity, string Host) key, ExtensionEntry entry, DateTimeOffset now)
    {
        if (_extensionCache.Count >= MaxCacheEntries && !_extensionCache.ContainsKey(key))
        {
            foreach (var expired in _extensionCache.Where(item => item.Value.Until <= now).Select(item => item.Key).ToList())
                _extensionCache.TryRemove(expired, out _);
            if (_extensionCache.Count >= MaxCacheEntries)
                _extensionCache.Clear();
        }

        _extensionCache[key] = entry;
    }

    public ReviewMappedLogin Map(string identity, string? host = null)
    {
        var settings = _settings.CurrentValue.Identity;
        identity = identity.Trim();
        host = string.IsNullOrWhiteSpace(host) ? settings.DefaultHost : host.Trim();
        if (identity.Length == 0)
            return new(identity, "identity");

        // A saved login is not cached: clearing it must show the override on the next call, including one cached earlier.
        if (_catalog is not null && _catalog.TryGet(identity, host, out var userLogin))
            return new ReviewMappedLogin(userLogin, "user");

        var now = _time.GetUtcNow();
        var key = (identity, host);
        var hasCached = _cache.TryGetValue(key, out var cached);
        if (hasCached && cached.Until > now)
            return cached.Answer;

        var answer = Override(settings, identity, host);
        var resolverFailed = false;
        if (answer is null)
        {
            var resolved = Resolve(settings, identity, host, now);
            answer = resolved.Answer;
            resolverFailed = resolved.Failed;
        }

        if (resolverFailed)
        {
            // CARD-2195: never cache a fallback the resolver did not choose: a resolver-mapped author would not match their
            // own PR until it expired. Keep the last good resolver answer, else fall through uncached.
            if (hasCached && cached.Answer.Source == "resolver")
                return cached.Answer;
            return Rule(settings.Rule, identity) ?? new ReviewMappedLogin(identity, "identity");
        }

        answer ??= Rule(settings.Rule, identity) ?? new ReviewMappedLogin(identity, "identity");
        Store(key, answer, now + TimeSpan.FromMinutes(Math.Max(0, settings.CacheMinutes)), now);
        return answer;
    }

    public ReviewLoginLookup Lookup(string login, string? host = null)
    {
        login = login.Trim();
        if (login.Length == 0)
            return new([], "none", "not-queryable");

        var settings = _settings.CurrentValue.Identity;
        host = string.IsNullOrWhiteSpace(host) ? settings.DefaultHost : host.Trim();
        var matches = new List<ReviewLoginIdentity>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string identity, string source)
        {
            if (seen.Add(identity))
                matches.Add(new(identity, source));
        }

        foreach (var identity in _catalog?.FindByLogin(login, host) ?? [])
            Add(identity, "user");

        var overrideMatches = new List<string>();
        var conflictingOverride = false;
        foreach (var (identity, byHost) in settings.Overrides)
        {
            foreach (var (configuredHost, value) in byHost)
            {
                if (!string.Equals(host, configuredHost, StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(value))
                    continue;
                if (string.Equals(login, value.Trim(), StringComparison.OrdinalIgnoreCase))
                    overrideMatches.Add(identity);
                else if (string.Equals(login, identity, StringComparison.OrdinalIgnoreCase))
                    conflictingOverride = true;
            }
        }
        foreach (var identity in overrideMatches.Order(StringComparer.Ordinal))
            Add(identity, "override");

        var ruleState = "none";
        ReviewMappedLogin? ruleForward = null;
        if (settings.Rule is { IsConfigured: true } rule)
        {
            if (rule.Lowercase || rule.Replace.Count > 0 || !string.IsNullOrEmpty(rule.Pattern))
            {
                ruleState = "unknown";
            }
            else
            {
                var prefix = rule.Prefix ?? "";
                var suffix = rule.Suffix ?? "";
                if (login.Length > prefix.Length + suffix.Length &&
                    login.StartsWith(prefix, StringComparison.Ordinal) && login.EndsWith(suffix, StringComparison.Ordinal))
                {
                    Add(login[prefix.Length..(login.Length - suffix.Length)], "rule");
                    ruleState = "matched";
                }
                ruleForward = Rule(rule, login);
            }
        }

        if (string.IsNullOrWhiteSpace(settings.ResolverUrl) && ruleState != "unknown" && !seen.Contains(login) &&
            !conflictingOverride &&
            !(_catalog?.TryGet(login, host, out var saved) == true &&
              !string.Equals(login, saved.Trim(), StringComparison.OrdinalIgnoreCase)) &&
            (ruleForward is null || string.Equals(login, ruleForward.Login, StringComparison.OrdinalIgnoreCase)))
            Add(login, "identity");

        return new(matches, ruleState, "not-queryable");
    }

    private void Store((string Identity, string Host) key, ReviewMappedLogin answer, DateTimeOffset until, DateTimeOffset now)
    {
        if (_cache.Count >= MaxCacheEntries && !_cache.ContainsKey(key))
        {
            foreach (var expired in _cache.Where(entry => entry.Value.Until <= now).Select(entry => entry.Key).ToList())
                _cache.TryRemove(expired, out _);
            if (_cache.Count >= MaxCacheEntries)
                _cache.Clear();
        }

        _cache[key] = (answer, until);
    }

    private static ReviewMappedLogin? Override(ReviewIdentitySettings settings, string identity, string host) =>
        settings.Overrides.TryGetValue(identity, out var byHost) && byHost.TryGetValue(host, out var login) && !string.IsNullOrWhiteSpace(login)
            ? new(login.Trim(), "override")
            : null;

    /// <summary>The resolver's answer (null: it has none, a 404 or a 200 without a login), or Failed when it could not answer.</summary>
    private (ReviewMappedLogin? Answer, bool Failed) Resolve(ReviewIdentitySettings settings, string identity, string host, DateTimeOffset now)
    {
        // CARD-2225 S2: a configured extension is the only external resolver, and only the awaited proxy path calls it.
        if (!string.IsNullOrWhiteSpace(settings.ResolverExtension) || string.IsNullOrWhiteSpace(settings.ResolverUrl) || _http is null)
            return (null, false);
        if (now.UtcTicks < Interlocked.Read(ref _resolverDownUntilTicks))
            return (null, true);
        try
        {
            var client = _http.CreateClient(ResolverClient);
            var seconds = TimeSpan.FromSeconds(Math.Max(1, settings.ResolverTimeoutSeconds));
            client.Timeout = seconds < MaxResolverTimeout ? seconds : MaxResolverTimeout;
            var separator = settings.ResolverUrl.Contains('?') ? '&' : '?';
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"{settings.ResolverUrl.Trim()}{separator}identity={Uri.EscapeDataString(identity)}&host={Uri.EscapeDataString(host)}");
            if (!string.IsNullOrWhiteSpace(settings.ResolverToken))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ResolverToken);
            using var response = client.Send(request);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return (null, false);
            response.EnsureSuccessStatusCode();
            using var stream = response.Content.ReadAsStream();
            using var document = JsonDocument.Parse(stream);
            return (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("login", out var login) && login.ValueKind == JsonValueKind.String
                && login.GetString() is { Length: > 0 } value && value.Trim().Length > 0
                ? new(value.Trim(), "resolver")
                : null, false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            Interlocked.Exchange(ref _resolverDownUntilTicks, (now + ResolverFailureBackoff).UtcTicks);
            // Never the URL's secret or the token (an HttpRequestException message can carry the URL): the step and the identity only.
            _logger.LogWarning("Review identity resolver failed for {Identity} on {Host} ({Error}); falling through, uncached, for {Seconds} s",
                identity, host, ex.GetType().Name, (int)ResolverFailureBackoff.TotalSeconds);
            return (null, true);
        }
    }

    /// <summary>The declarative default rule: lowercase, then replacements, then a regex, then prefix and suffix.</summary>
    internal static ReviewMappedLogin? Rule(ReviewIdentityRule? rule, string identity)
    {
        if (rule is null || !rule.IsConfigured)
            return null;
        var login = rule.Lowercase ? identity.ToLowerInvariant() : identity;
        foreach (var (from, to) in rule.Replace)
            login = login.Replace(from, to ?? "", StringComparison.Ordinal);
        if (!string.IsNullOrEmpty(rule.Pattern))
            login = Regex.Replace(login, rule.Pattern, rule.Replacement ?? "", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        login = (rule.Prefix ?? "") + login + (rule.Suffix ?? "");
        return login.Length == 0 ? null : new(login, "rule");
    }
}
