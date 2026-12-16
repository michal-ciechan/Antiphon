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

    /// <summary>The style, or <c>Icon</c> for an unknown value.</summary>
    public string EffectiveStyle => string.Equals(Style, "IconWithAlias", StringComparison.OrdinalIgnoreCase) ? "IconWithAlias" : "Icon";
}
