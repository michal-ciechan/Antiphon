namespace Antiphon.Server.Application.Settings;

/// <summary>GitHub #182: grilling questionnaires on cards (grill-with-ui hosted by Antiphon). Section <c>CardGrill</c>.</summary>
public sealed class CardGrillSettings
{
    public const string Section = "CardGrill";

    /// <summary>The page's theme until a viewer picks one (upstream: system, light or dark).</summary>
    public string DefaultTheme { get; set; } = "system";

    /// <summary>
    /// #182 follow-up: a card proposal tied to a finished grill (or posted with <c>final: true</c>) is accepted at once when the
    /// person who pressed Finish is the grill's owner or decider. Off: it waits for Accept like any proposal.
    /// </summary>
    public bool AutoAcceptOnFinish { get; set; } = true;

    /// <summary>Per board overrides, keyed by the board's id (<c>CardGrill:Boards:&lt;boardId&gt;:AutoAcceptOnFinish</c>).</summary>
    public Dictionary<string, CardGrillBoardSettings> Boards { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary><see cref="AutoAcceptOnFinish"/> for one board: its override when it has one, else the default.</summary>
    public bool AutoAcceptOnFinishFor(Guid boardId) =>
        Boards.TryGetValue(boardId.ToString("D"), out var board) && board.AutoAcceptOnFinish is { } value ? value : AutoAcceptOnFinish;

    /// <summary>The upstream skill repo, watched like a pinned review source (GitHub #67/#68/#119).</summary>
    public CardGrillUpstreamSettings Upstream { get; set; } = new();
}

/// <summary>One board's card grill overrides; a null value keeps the section's default.</summary>
public sealed class CardGrillBoardSettings
{
    public bool? AutoAcceptOnFinish { get; set; }
}

public sealed class CardGrillUpstreamSettings
{
    /// <summary>
    /// Register the upstream repo as a watched source (name <c>grill-with-ui</c>): the review source watcher compares the pin in
    /// <c>server/ThirdParty/grill-with-ui/pin.json</c> with the tip of <see cref="Ref"/> on its schedule
    /// (<c>Review:SourceWatchMinutes</c>, 0: only on request).
    /// </summary>
    public bool Watch { get; set; } = true;

    /// <summary><c>owner/name</c>; empty means the pin's repo.</summary>
    public string? Repo { get; set; }

    /// <summary>The branch to follow; empty means the pin's ref.</summary>
    public string? Ref { get; set; }
}
