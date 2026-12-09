using System.Globalization;
using System.Text.Json;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Antiphon.SessionRunner;

/// <summary>
/// CARD-0647. Measures whether the runner's own Grok store is signed in.
/// grok 1.0.67 has no auth, whoami or status command (its help, login and agent help were checked),
/// so this reads <c>GROK_HOME/auth.json</c> and, when a credential carries <c>expires_at</c>,
/// compares that timestamp with the clock. Only that field is interpreted. Nothing else from the
/// file is logged or returned, and a token value is never copied out of the parse. A missing file
/// is signed out. A file with no <c>expires_at</c> stays a presence check (signed in), which is
/// what phone-home callers have always observed. An unreadable path is "cannot tell"
/// (<c>LoggedIn</c> null), which callers admit — a probe must not block a launch that would have worked.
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
                        loggedIn = null;
                        error = "unreadable";
                    }
                    else if (Decide(text, _clock.GetUtcNow()) == false)
                    {
                        loggedIn = false;
                        error = ExpiredError;
                    }
                    else
                    {
                        // Live expiry, no expires_at, or a file this probe cannot judge: presence.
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
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                loggedIn = null;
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
    /// True when some <c>expires_at</c> is still in the future or could not be parsed (do not block).
    /// False when every parsed <c>expires_at</c> is due. Null when the file has no such field or is not JSON,
    /// which the caller treats as presence.
    /// </summary>
    internal static bool? Decide(string json, DateTimeOffset now)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var saw = false;
            var live = false;
            var unparsed = false;
            Walk(document.RootElement);
            if (!saw)
                return null;
            return live || unparsed;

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
                foreach (var property in element.EnumerateObject())
                {
                    if (property.NameEquals("expires_at") || property.NameEquals("expiresAt"))
                    {
                        saw = true;
                        if (!TryReadExpiry(property.Value, out var expiry))
                            unparsed = true;
                        else if (expiry > now)
                            live = true;
                    }
                    else if (property.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                    {
                        Walk(property.Value);
                    }
                }
            }
        }
        catch (JsonException)
        {
            return null;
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
        return File.ReadAllText(path);
    }
}
