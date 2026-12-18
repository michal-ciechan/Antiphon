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
    /// <summary>
    /// The end of the shared prefix in <paramref name="text"/> (a brief with its pack inline from <paramref name="packStart"/>): the start
    /// of the group's own part of the pack (from the pack spans), else the start of the pack. Null when the pack is not inline.
    /// </summary>
    public static int? SharedEnd(ReviewAgentRequest request, string text, int? packStart)
    {
        if (packStart is not { } start)
            return null;
        var groupStart = (request.PackSpans ?? []).Where(s => GroupSources.Contains(s.Source)).Select(s => (int?)s.Start).Min();
        return Offset(request, text, start, groupStart) ?? start;
    }

    /// <summary>
    /// The pack sections that belong to one group, in pack order after the shared section: its check context, the package sources offered
    /// to it, the review configuration against the base, its diff shard and its checks. GitHub #340: any of them inside the shared prefix
    /// makes the group's system text unique, so its first turn writes the whole pack to the prompt cache again.
    /// </summary>
    internal static readonly IReadOnlySet<string> GroupSources = new HashSet<string>(StringComparer.Ordinal)
    {
        "check-context", "package-sources", "review-config-baseline", ReviewPackShards.SpanSource, "checks",
    };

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
