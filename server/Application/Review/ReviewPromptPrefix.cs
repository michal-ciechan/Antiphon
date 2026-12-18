using System.Security.Cryptography;
using System.Text;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #162 follow-up: where a reviewer prompt's shared prefix ends (the brief and the pack's shared section, the same bytes for every
/// reviewer group of an iteration) and the cache affinity key its calls carry (<c>Review:Reviewers:CacheAffinity</c>).
/// </summary>
internal static class ReviewPromptPrefix
{
    internal const string GroupStart = "group-start";

    /// <summary>
    /// The zero-length group marker ends the shared prefix before any group-specific content. Older packs and previews
    /// use the first check context or checks span. Fall back to the brief alone without a usable offset, or null for a non-inline pack.
    /// </summary>
    public static int? SharedEnd(ReviewAgentRequest request, string text, int? packStart)
    {
        if (packStart is not { } start)
            return null;
        var groupStart = (request.PackSpans ?? []).Where(s => s.Source is GroupStart or "checks" or "check-context")
            .Select(s => (int?)s.Start).Min();
        return Offset(request, text, start, groupStart) ?? start;
    }

    /// <summary>The end of the group's checks in <paramref name="text"/> (from the pack spans), or null when the spans do not name them.</summary>
    public static int? ChecksEnd(ReviewAgentRequest request, string text, int? packStart) =>
        packStart is { } start
            ? Offset(request, text, start, (request.PackSpans ?? []).Where(s => s.Source == "checks").Select(s => (int?)(s.Start + s.Length)).Max())
            : null;

    /// <summary>
    /// The cache affinity key of a call whose shared prefix is <paramref name="shared"/>: <c>pack-</c> and the first 16 hex characters of
    /// its SHA-256, or <c>run-</c> and the run id; null with <c>off</c> (or an unknown value, which startup refuses).
    /// </summary>
    public static string? AffinityKey(ReviewReviewerSettings? settings, ReviewAgentRequest request, string shared) =>
        ReviewReviewerSettings.ParseCacheAffinity((settings ?? new ReviewReviewerSettings()).CacheAffinity) switch
        {
            ReviewReviewerSettings.CacheAffinityPack =>
                "pack-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(shared)))[..16],
            ReviewReviewerSettings.CacheAffinityRun => $"run-{request.RunId:N}",
            _ => null,
        };

    /// <summary>The affinity header for a call (name and key), or null when no key is sent.</summary>
    public static KeyValuePair<string, string>? AffinityHeader(ReviewReviewerSettings? settings, ReviewAgentRequest request, string shared)
    {
        var options = settings ?? new ReviewReviewerSettings();
        if (AffinityKey(options, request, shared) is not { } key || !ReviewReviewerSettings.IsHeaderName(options.CacheAffinityHeader))
            return null;
        return KeyValuePair.Create(options.CacheAffinityHeader.Trim(), key);
    }

    private static int? Offset(ReviewAgentRequest request, string text, int start, int? packIndex)
    {
        var pack = request.Pack.TrimEnd();
        if (packIndex is not { } index || index <= 0 || index > pack.Length)
            return null;
        var head = pack[..index].ReplaceLineEndings("\n");
        return text.AsSpan(start).StartsWith(head, StringComparison.Ordinal) ? start + head.Length : null;
    }
}
