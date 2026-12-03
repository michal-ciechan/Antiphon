using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Settings;

/// <summary>
/// GitHub #118: the content-addressed model-call cache, section <c>Review:ModelCache</c>. A decision, completion or
/// reviewer call whose every answer-changing input is identical to an earlier successful call is served from the
/// earlier answer instead of being paid for again. <see cref="Mode"/> is <c>off</c> (the default: no reads, no writes,
/// byte-identical to a server without the cache), <c>eval</c> (dry runs only, which include every eval run) or
/// <c>always</c> (every review run). A run's own <c>modelCache</c> (<c>use</c>, <c>refresh</c>, <c>bypass</c>) then
/// decides how an active cache is used for that run.
/// </summary>
public sealed class ReviewModelCacheSettings
{
    public const string SectionName = "Review:ModelCache";

    /// <summary><c>off</c>, <c>eval</c> or <c>always</c>; an unknown value stops startup naming <c>Review:ModelCache:Mode</c>.</summary>
    public string Mode { get; set; } = ReviewModelCacheModes.Off;

    /// <summary>
    /// The instance cache epoch: part of every key, so changing it (for example from <c>1</c> to <c>2</c>) makes every
    /// earlier entry unreachable; the next prune deletes entries of other epochs.
    /// </summary>
    public string Epoch { get; set; } = "1";

    /// <summary>Days an entry stays usable after it is written; 0 keeps entries until the size cap evicts them.</summary>
    public int TtlDays { get; set; } = 30;

    /// <summary>The most entries kept; the least recently used are evicted past it. 0 is no entry cap.</summary>
    public int MaxEntries { get; set; } = 20_000;

    /// <summary>The most stored response bytes kept (MiB); the least recently used are evicted past it. 0 is no size cap.</summary>
    public int MaxMegabytes { get; set; } = 512;

    /// <summary>Minutes between prunes; a prune runs after a write once this long has passed since the last one.</summary>
    public int PruneIntervalMinutes { get; set; } = 10;

    public long MaxBytes => MaxMegabytes <= 0 ? 0 : MaxMegabytes * 1024L * 1024L;

    public string NormalizedMode => (Mode ?? "").Trim().ToLowerInvariant();

    public string NormalizedEpoch => string.IsNullOrWhiteSpace(Epoch) ? "1" : Epoch.Trim();
}

public static class ReviewModelCacheModes
{
    public const string Off = "off";
    public const string Eval = "eval";
    public const string Always = "always";

    public static readonly IReadOnlyList<string> All = [Off, Eval, Always];

    public static bool IsKnown(string? mode) => All.Contains((mode ?? "").Trim().ToLowerInvariant());
}

/// <summary>A run's own use of an active cache (create-run and eval-run <c>modelCache</c>).</summary>
public static class ReviewModelCacheDirectives
{
    /// <summary>Read the cache, call on a miss and store a good answer (the default).</summary>
    public const string Use = "use";

    /// <summary>Never read; always call, and replace the entry with the new good answer (a forced re-run).</summary>
    public const string Refresh = "refresh";

    /// <summary>Neither read nor write: every call is made and nothing is stored.</summary>
    public const string Bypass = "bypass";

    public static readonly IReadOnlyList<string> All = [Use, Refresh, Bypass];

    /// <summary>The canonical directive, null for none; throws <see cref="ArgumentException"/> naming the allowed values.</summary>
    public static string? Normalize(string? directive)
    {
        if (string.IsNullOrWhiteSpace(directive))
            return null;
        var value = directive.Trim().ToLowerInvariant();
        return All.Contains(value)
            ? value
            : throw new ArgumentException($"modelCache must be one of {string.Join(", ", All)} (got '{directive.Trim()}').");
    }
}

/// <summary>GitHub #118: an unknown <c>Review:ModelCache:Mode</c> (or a negative limit) stops startup with its key.</summary>
public sealed class ReviewModelCacheSettingsValidator : IValidateOptions<ReviewModelCacheSettings>
{
    public ValidateOptionsResult Validate(string? name, ReviewModelCacheSettings options)
    {
        var problems = new List<string>();
        if (!ReviewModelCacheModes.IsKnown(options.Mode))
            problems.Add($"{ReviewModelCacheSettings.SectionName}:Mode must be one of {string.Join(", ", ReviewModelCacheModes.All)} (got '{options.Mode}').");
        if (options.TtlDays < 0)
            problems.Add($"{ReviewModelCacheSettings.SectionName}:TtlDays must be 0 or more.");
        if (options.MaxEntries < 0)
            problems.Add($"{ReviewModelCacheSettings.SectionName}:MaxEntries must be 0 or more.");
        if (options.MaxMegabytes < 0)
            problems.Add($"{ReviewModelCacheSettings.SectionName}:MaxMegabytes must be 0 or more.");
        if ((options.Epoch ?? "").Trim().Length > 64)
            problems.Add($"{ReviewModelCacheSettings.SectionName}:Epoch must be at most 64 characters.");
        return problems.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(problems);
    }
}
