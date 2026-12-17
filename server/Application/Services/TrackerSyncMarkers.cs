using System.Text.RegularExpressions;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>CARD-0166: hidden HTML markers that make outbound artifacts structurally identifiable on IN.</summary>
public static partial class TrackerSyncMarkers
{
    public const string CommentPrefix = "<!-- antiphon:comment=";
    public const string SystemCommentPrefix = "<!-- antiphon:system-comment=";
    public const string CardPrefix = "<!-- antiphon:card=";

    public static string AppendCommentMarker(string body, Guid commentId) =>
        $"{body.TrimEnd()}\n\n{CommentPrefix}{commentId:N} -->";

    /// <summary>
    /// Marks a tracker comment generated from card state or a content edit rather than a <see cref="Domain.Entities.CardComment"/>.
    /// The card is its durable identity, so an echo can be discarded without creating a synthetic comment row.
    /// </summary>
    public static string AppendSystemCommentMarker(string body, Guid cardId) =>
        $"{body.TrimEnd()}\n\n{SystemCommentPrefix}{cardId:N} -->";

    public static string AppendCardMarkerFooter(string description, Guid cardId, string identifier, string? boardLink)
    {
        var link = string.IsNullOrWhiteSpace(boardLink) ? identifier : $"{identifier} ({boardLink})";
        return $"{description.TrimEnd()}\n\n---\n{CardPrefix}{cardId:N} -->\n_Mirrored from Antiphon card {link}_";
    }

    public static bool TryReadTrailingCommentMarker(string body, out Guid commentId)
    {
        commentId = Guid.Empty;
        if (string.IsNullOrWhiteSpace(body))
            return false;

        var match = TrailingCommentMarkerRegex().Match(body);
        if (!match.Success)
            return false;

        return Guid.TryParseExact(match.Groups[1].Value, "N", out commentId);
    }

    public static bool TryReadTrailingSystemCommentMarker(string body, out Guid cardId)
    {
        cardId = Guid.Empty;
        if (string.IsNullOrWhiteSpace(body))
            return false;

        var match = TrailingSystemCommentMarkerRegex().Match(body);
        if (!match.Success)
            return false;

        return Guid.TryParseExact(match.Groups[1].Value, "N", out cardId);
    }

    public static bool TryReadCardMarker(string body, out Guid cardId)
    {
        cardId = Guid.Empty;
        if (string.IsNullOrWhiteSpace(body))
            return false;

        var match = CardMarkerRegex().Match(body);
        if (!match.Success)
            return false;

        return Guid.TryParseExact(match.Groups[1].Value, "N", out cardId);
    }

    public static bool IsManagedLabel(string label)
    {
        var normalized = label.Trim().ToLowerInvariant();
        return normalized.StartsWith("status:", StringComparison.Ordinal)
            || normalized.StartsWith("priority:", StringComparison.Ordinal);
    }

    public static IReadOnlyList<string> StripManagedLabels(IEnumerable<string> labels) =>
        labels
            .Where(l => !string.IsNullOrWhiteSpace(l) && !IsManagedLabel(l))
            .Select(l => l.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    public static string StatusLabel(Domain.Enums.CardStatus status) =>
        "status:" + status switch
        {
            Domain.Enums.CardStatus.Backlog => "backlog",
            Domain.Enums.CardStatus.InProgress => "in-progress",
            Domain.Enums.CardStatus.Review => "review",
            Domain.Enums.CardStatus.Done => "done",
            Domain.Enums.CardStatus.NeedsDecision => "needs-decision",
            Domain.Enums.CardStatus.Canceled => "canceled",
            _ => status.ToString().ToLowerInvariant()
        };

    /// <summary>
    /// The position of a <c>status:*</c> label in the forward order
    /// <c>backlog -> in-progress -> review -> done</c>, or null for a label outside that order
    /// (<c>status:needs-decision</c>, <c>status:canceled</c>, anything unknown). The label sync never
    /// moves an issue backwards in this order on its own: see <c>TrackerCardStatePushService.SyncLabelsAsync</c>.
    /// </summary>
    public static int? StatusProgressRank(string label) =>
        label.Trim().ToLowerInvariant() switch
        {
            "status:backlog" => 0,
            "status:in-progress" => 1,
            "status:review" => 2,
            "status:done" => 3,
            _ => null
        };

    /// <summary>The card status a <c>status:*</c> label in the forward order names, or null for any other label.</summary>
    public static CardStatus? StatusOfLabel(string label) =>
        label.Trim().ToLowerInvariant() switch
        {
            "status:backlog" => CardStatus.Backlog,
            "status:in-progress" => CardStatus.InProgress,
            "status:review" => CardStatus.Review,
            "status:done" => CardStatus.Done,
            _ => null
        };

    public static string? PriorityLabel(CardImportance importance) =>
        importance == CardImportance.Normal
            ? null
            : "priority:" + importance.ToString().ToLowerInvariant();

    [GeneratedRegex(@"<!--\s*antiphon:comment=([0-9a-fA-F]{32})\s*-->\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex TrailingCommentMarkerRegex();

    [GeneratedRegex(@"<!--\s*antiphon:system-comment=([0-9a-fA-F]{32})\s*-->\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex TrailingSystemCommentMarkerRegex();

    [GeneratedRegex(@"<!--\s*antiphon:card=([0-9a-fA-F]{32})\s*-->", RegexOptions.CultureInvariant)]
    private static partial Regex CardMarkerRegex();
}
