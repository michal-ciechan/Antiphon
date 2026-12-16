namespace Antiphon.Server.Application.Settings;

/// <summary>
/// GitHub #290: people's avatars (<c>People:Avatars</c>; docs/features/017-team-home/design.md). Live: every reader takes the value per
/// request.
/// </summary>
public sealed class PeopleAvatarSettings
{
    public const string SectionName = "People:Avatars";

    /// <summary><c>Icon</c>: the icon alone. <c>IconWithAlias</c>: the icon with a small alias badge.</summary>
    public string Style { get; set; } = "Icon";

    /// <summary>An uploaded picture waits for an operator before others see it (an operator's own uploads never wait).</summary>
    public bool UploadsNeedApproval { get; set; }

    /// <summary>The largest upload accepted, in bytes.</summary>
    public int MaxUploadBytes { get; set; } = 256 * 1024;

    /// <summary>The largest side of an uploaded picture, in pixels (the browser crops it square and scales it down first).</summary>
    public int MaxUploadPixels { get; set; } = 512;

    /// <summary>The icon a service login (a bot) gets on first sight; it is also kept out of other people's random picks.</summary>
    public string ServiceAccountIcon { get; set; } = "robot";

    /// <summary>
    /// GitHub #329: how people are shown to a viewer who has not chosen in My review settings: <c>avatar</c> (avatars only), <c>letters</c>
    /// (avatar and initials), <c>full</c> (full names where there is room) or <c>auto</c> (full names in wide places, avatar and initials in
    /// medium ones, bare avatars in the tightest, stepping down when the space is narrower).
    /// </summary>
    public string Display { get; set; } = "auto";

    /// <summary>GitHub #329: the people display values, in their one spelling.</summary>
    public static readonly IReadOnlyList<string> Displays = ["avatar", "letters", "full", "auto"];

    /// <summary>GitHub #329: the display, or <c>auto</c> for an unknown value.</summary>
    public string EffectiveDisplay => Displays.Contains(Display) ? Display : "auto";

    /// <summary>The style, or <c>Icon</c> for an unknown value.</summary>
    public string EffectiveStyle => string.Equals(Style, "IconWithAlias", StringComparison.OrdinalIgnoreCase) ? "IconWithAlias" : "Icon";
}
