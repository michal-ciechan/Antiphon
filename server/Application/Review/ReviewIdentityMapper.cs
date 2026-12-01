using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>A code-host login for an identity, and the step that produced it (GitHub #97).</summary>
public sealed record ReviewMappedLogin(string Login, string Source);

/// <summary>
/// Maps a signed-in identity (an identity-provider username such as <c>first.last</c>) to a code-host login (such as
/// GitHub <c>first-last</c>), so author checks, the Mine queue, gate assignment and owners match the right person
/// (GitHub #97). Steps, first answer wins, cached per identity and host: <c>Review:Identity:Overrides</c>, the
/// <c>ResolverUrl</c> (a failure falls through and is logged), the declarative <c>Rule</c>, then the identity unchanged.
/// </summary>
public sealed class ReviewIdentityMapper
{
    private readonly IOptionsMonitor<ReviewSettings> _settings;
    private readonly IHttpClientFactory? _http;
    private readonly TimeProvider _time;
    private readonly ILogger<ReviewIdentityMapper> _logger;
    private readonly ConcurrentDictionary<(string Identity, string Host), (ReviewMappedLogin Answer, DateTimeOffset Until)> _cache = new();

    public const string ResolverClient = "review-identity-resolver";

    // CARD-2195 red stubs.
    public static readonly TimeSpan ResolverFailureBackoff = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan MaxResolverTimeout = TimeSpan.FromSeconds(30);
    internal int MaxCacheEntries { get; init; } = int.MaxValue;
    internal int CachedCount => _cache.Count;

    public ReviewIdentityMapper(IOptionsMonitor<ReviewSettings> settings, ILogger<ReviewIdentityMapper> logger,
        IHttpClientFactory? http = null, TimeProvider? time = null)
    {
        _settings = settings;
        _logger = logger;
        _http = http;
        _time = time ?? TimeProvider.System;
    }

    public ReviewMappedLogin Map(string identity, string? host = null)
    {
        var settings = _settings.CurrentValue.Identity;
        identity = identity.Trim();
        host = string.IsNullOrWhiteSpace(host) ? settings.DefaultHost : host.Trim();
        if (identity.Length == 0)
            return new(identity, "identity");

        var now = _time.GetUtcNow();
        if (_cache.TryGetValue((identity, host), out var cached) && cached.Until > now)
            return cached.Answer;

        var answer = Override(settings, identity, host)
            ?? Resolve(settings, identity, host)
            ?? Rule(settings.Rule, identity)
            ?? new ReviewMappedLogin(identity, "identity");
        _cache[(identity, host)] = (answer, now + TimeSpan.FromMinutes(Math.Max(0, settings.CacheMinutes)));
        return answer;
    }

    private static ReviewMappedLogin? Override(ReviewIdentitySettings settings, string identity, string host) =>
        settings.Overrides.TryGetValue(identity, out var byHost) && byHost.TryGetValue(host, out var login) && !string.IsNullOrWhiteSpace(login)
            ? new(login.Trim(), "override")
            : null;

    private ReviewMappedLogin? Resolve(ReviewIdentitySettings settings, string identity, string host)
    {
        if (string.IsNullOrWhiteSpace(settings.ResolverUrl) || _http is null)
            return null;
        try
        {
            var client = _http.CreateClient(ResolverClient);
            client.Timeout = TimeSpan.FromSeconds(Math.Clamp(settings.ResolverTimeoutSeconds, 1, 30));
            var separator = settings.ResolverUrl.Contains('?') ? '&' : '?';
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"{settings.ResolverUrl.Trim()}{separator}identity={Uri.EscapeDataString(identity)}&host={Uri.EscapeDataString(host)}");
            if (!string.IsNullOrWhiteSpace(settings.ResolverToken))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ResolverToken);
            using var response = client.Send(request);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return null;
            response.EnsureSuccessStatusCode();
            using var stream = response.Content.ReadAsStream();
            using var document = JsonDocument.Parse(stream);
            return document.RootElement.TryGetProperty("login", out var login) && login.ValueKind == JsonValueKind.String
                && login.GetString() is { Length: > 0 } value
                ? new(value.Trim(), "resolver")
                : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            // Never the URL's secret: the step and the identity only.
            _logger.LogWarning("Review identity resolver failed for {Identity} on {Host} ({Error}); falling through", identity, host, ex.GetType().Name);
            return null;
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
