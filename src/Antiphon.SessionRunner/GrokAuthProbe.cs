using System.Globalization;
using System.Text;
using System.Text.Json;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Antiphon.SessionRunner;

/// <summary>
/// CARD-0647, CARD-2643. Checks whether Grok can attempt a launch with its own store.
/// Grok 1.0.67 has no auth, whoami or status command, so the runner checks
/// <c>GROK_HOME/auth.json</c> for expiry timestamps and the name <c>refresh_token</c>.
/// Only Grok can validate or refresh a token. No store contents are logged or returned.
/// Missing or unreadable files refuse launch. An unconfigured home gives an unknown answer.
/// </summary>
public sealed class GrokAuthProbe : IProviderAuthProbe
{
    public const string ProviderName = "grok";
    public const string AuthFileName = "auth.json";
    public const string ExpiredError = "expired";

    /// <summary>A signed-in answer can be reused for this long. Zero (the phone-home default) re-reads every call.</summary>
    public static readonly TimeSpan DefaultSignedInCacheFor = TimeSpan.FromMinutes(5);

    /// <summary>Larger than a real store (about 2 KB). Past this the probe does not parse.</summary>
    internal const int MaxAuthJsonChars = 1024 * 1024;

    private readonly PhoneHomeSettings _settings;
    private readonly ILogger _logger;
    private readonly Func<string, bool> _fileExists;
    private readonly Func<string, string> _readAllText;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _signedInCacheFor;
    private readonly object _cacheGate = new();
    private int _generation;
    private int _signedInGeneration = -1;
    private DateTimeOffset _signedInAt;
    private RunnerProviderAuthDto? _signedIn;

    public GrokAuthProbe(
        PhoneHomeSettings settings,
        ILogger<GrokAuthProbe>? logger = null,
        Func<string, bool>? fileExists = null,
        TimeProvider? clock = null,
        Func<string, string>? readAllText = null,
        TimeSpan? signedInCacheFor = null)
    {
        _settings = settings;
        _logger = logger ?? NullLogger<GrokAuthProbe>.Instance;
        _fileExists = fileExists ?? File.Exists;
        _readAllText = readAllText ?? ReadAuthJson;
        _clock = clock ?? TimeProvider.System;
        _signedInCacheFor = signedInCacheFor is { } ttl && ttl > TimeSpan.Zero ? ttl : TimeSpan.Zero;
    }

    /// <summary>POSIX path of <c>GROK_HOME/auth.json</c> on this runner. Not a credential.</summary>
    public string AuthPath =>
        string.IsNullOrWhiteSpace(_settings.GrokHome)
            ? ""
            : _settings.GrokHome.TrimEnd('/') + "/" + AuthFileName;

    /// <summary>Drops a cached signed-in answer so the next call reads the store again.</summary>
    public void Invalidate()
    {
        lock (_cacheGate)
            _generation++;
    }

    public Task<RunnerProviderAuthDto> ProbeAsync(string provider, CancellationToken ct)
    {
        if (!string.Equals(provider, ProviderName, StringComparison.OrdinalIgnoreCase))
            throw new PhoneHomeAdmissionException(
                PhoneHomeProblemTypes.UnsupportedTarget, $"Provider '{provider}' has no auth probe on this runner.", 400);

        if (TryFresh(out var cached))
            return Task.FromResult(cached);

        int generation;
        lock (_cacheGate)
            generation = _generation;

        var dto = Measure();
        Remember(generation, dto);
        return Task.FromResult(dto);
    }

    private RunnerProviderAuthDto Measure()
    {
        bool? loggedIn;
        string? error;
        if (AuthPath.Length == 0)
        {
            loggedIn = null;
            error = "unconfigured";
        }
        else
        {
            try
            {
                if (!_fileExists(AuthPath))
                {
                    loggedIn = false;
                    error = null;
                }
                else
                {
                    var text = _readAllText(AuthPath);
                    if (text.Length > MaxAuthJsonChars)
                    {
                        loggedIn = false;
                        error = "unreadable";
                    }
                    else if (Decide(text, _clock.GetUtcNow()) == false)
                    {
                        loggedIn = false;
                        error = ExpiredError;
                    }
                    else
                    {
                        loggedIn = true;
                        error = null;
                    }
                }
            }
            catch (FileNotFoundException)
            {
                loggedIn = false;
                error = null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException or JsonException)
            {
                loggedIn = false;
                error = "unreadable";
            }
        }

        var dto = new RunnerProviderAuthDto(
            ProviderName,
            loggedIn,
            loggedIn == true ? "auth_file" : null,
            null,
            _clock.GetUtcNow(),
            error);
        _logger.LogInformation(
            "Grok auth probe: loggedIn={LoggedIn} error={Error}",
            dto.LoggedIn, dto.Error);
        return dto;
    }

    private bool TryFresh(out RunnerProviderAuthDto cached)
    {
        cached = null!;
        if (_signedInCacheFor == TimeSpan.Zero)
            return false;
        lock (_cacheGate)
        {
            if (_signedIn is null || _signedInGeneration != _generation)
                return false;
            if (_clock.GetUtcNow() - _signedInAt >= _signedInCacheFor)
                return false;
            cached = _signedIn;
            return true;
        }
    }

    private void Remember(int generation, RunnerProviderAuthDto dto)
    {
        if (_signedInCacheFor == TimeSpan.Zero || dto.LoggedIn != true)
            return;
        lock (_cacheGate)
        {
            if (_generation != generation)
                return;
            _signedIn = dto;
            _signedInAt = dto.CheckedAtUtc;
            _signedInGeneration = generation;
        }
    }

    /// <summary>
    /// A future or unparseable expiry admits. A due expiry admits only with a refresh
    /// property on that credential. Null preserves the presence check for JSON without an expiry.
    /// </summary>
    internal static bool? Decide(string json, DateTimeOffset now)
    {
        using var document = JsonDocument.Parse(json);
        var sawExpiry = false;
        var eligible = false;
        Walk(document.RootElement);
        return sawExpiry ? eligible : null;

        void Walk(JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in element.EnumerateArray())
                    Walk(item);
                return;
            }
            if (element.ValueKind != JsonValueKind.Object)
                return;

            // Keep the pair local to this object, in either field order.
            var due = false;
            var hasRefresh = false;
            foreach (var property in element.EnumerateObject())
            {
                if (property.NameEquals("refresh_token"))
                {
                    hasRefresh = true;
                }
                else if (property.NameEquals("expires_at") || property.NameEquals("expiresAt"))
                {
                    sawExpiry = true;
                    if (!TryReadExpiry(property.Value, out var expiry) || expiry > now)
                        eligible = true;
                    else
                        due = true;
                }
                else if (property.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                {
                    Walk(property.Value);
                }
            }
            if (due && hasRefresh)
                eligible = true;
        }
    }

    /// <summary>ISO-8601 only. Fractional seconds longer than a <see cref="DateTimeOffset"/> allows are trimmed, not rejected.</summary>
    internal static bool TryReadExpiry(JsonElement value, out DateTimeOffset expiry)
    {
        expiry = default;
        if (value.ValueKind != JsonValueKind.String)
            return false;
        var text = value.GetString();
        if (string.IsNullOrWhiteSpace(text))
            return false;
        text = text.Trim();
        var dot = text.IndexOf('.');
        if (dot > 0)
        {
            var end = dot + 1;
            while (end < text.Length && char.IsAsciiDigit(text[end]))
                end++;
            if (end - (dot + 1) > 7)
                text = string.Concat(text.AsSpan(0, dot + 1 + 7), text.AsSpan(end));
        }
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out expiry);
    }

    private static string ReadAuthJson(string path)
    {
        var info = new FileInfo(path);
        if (info.Length > MaxAuthJsonChars)
            throw new IOException("auth.json exceeds the probe read cap");
        // Accept an optional UTF-8 preamble without letting BOM detection switch decoders.
        using var reader = new StreamReader(path,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true),
            detectEncodingFromByteOrderMarks: false);
        return reader.ReadToEnd();
    }
}
