namespace Antiphon.Server.Application.Settings;

/// <summary>
/// GitHub #235: the team home (<c>TeamHome</c> section; docs/features/017-team-home/design.md): who counts as an operator,
/// GitHub team sync and Web Push.
/// </summary>
public sealed class TeamHomeSettings
{
    public const string Section = "TeamHome";

    /// <summary>Logins that see the Fleet group (Attention) in Needs me, besides users flagged as operators. The seeded admin always does.</summary>
    public List<string> Operators { get; set; } = [];

    public TeamSyncSettings TeamSync { get; set; } = new();

    public WebPushSettings Push { get; set; } = new();
}

/// <summary>
/// GitHub #235: GitHub organisation teams and memberships synced into <c>Teams</c>/<c>TeamMemberships</c> (review-engine
/// design section 12). Off until <see cref="Organization"/> is set. Membership webhooks (<c>membership</c>, <c>team</c>,
/// <c>organization</c>) request a sync at once; otherwise it runs every <see cref="IntervalHours"/> with conditional requests.
/// </summary>
public sealed class TeamSyncSettings
{
    /// <summary>The GitHub organisation to sync; null or blank turns the sync off.</summary>
    public string? Organization { get; set; }

    /// <summary>
    /// A repository in the organisation (<c>org/repo</c>) whose code-host binding (its <c>Review:CodeHosts</c> host: GitHub
    /// App installation or token) reads the teams; null uses <c>org/.github</c> on the default GitHub host. The App needs the
    /// "Members: read" organisation permission.
    /// </summary>
    public string? Repository { get; set; }

    public int IntervalHours { get; set; } = 24;

    /// <summary>Most teams read per sync (a guard against a runaway organisation).</summary>
    public int MaxTeams { get; set; } = 500;
}

/// <summary>
/// GitHub #235: Web Push (VAPID) for Needs me. The server sends a payload-less push when a person's Needs me count grows;
/// the service worker then reads <c>/api/needs-me</c> and shows the notification. Keys are generated on first use and kept in
/// <see cref="KeyPath"/> unless <see cref="PublicKey"/>/<see cref="PrivateKey"/> are configured.
/// </summary>
public sealed class WebPushSettings
{
    public bool Enabled { get; set; } = true;

    /// <summary>VAPID subject (a mailto: or https: URL identifying this instance to push services).</summary>
    public string Subject { get; set; } = "mailto:antiphon@localhost";

    /// <summary>Base64url uncompressed P-256 public key; with <see cref="PrivateKey"/>, overrides the generated pair.</summary>
    public string? PublicKey { get; set; }

    /// <summary>Base64url P-256 private scalar (32 bytes).</summary>
    public string? PrivateKey { get; set; }

    /// <summary>Where generated keys are kept; null uses <c>%LOCALAPPDATA%/Antiphon/web-push-vapid.json</c>.</summary>
    public string? KeyPath { get; set; }

    /// <summary>How often each subscribed person's Needs me count is checked.</summary>
    public int CheckSeconds { get; set; } = 60;
}
