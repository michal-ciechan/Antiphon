namespace Antiphon.Server.Application.Settings;

/// <summary>GitHub #182: grilling questionnaires on cards (grill-with-ui hosted by Antiphon). Section <c>CardGrill</c>.</summary>
public sealed class CardGrillSettings
{
    public const string Section = "CardGrill";

    /// <summary>The page's theme until a viewer picks one (upstream: system, light or dark).</summary>
    public string DefaultTheme { get; set; } = "system";

    /// <summary>The upstream skill repo, watched like a pinned review source (GitHub #67/#68/#119).</summary>
    public CardGrillUpstreamSettings Upstream { get; set; } = new();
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
