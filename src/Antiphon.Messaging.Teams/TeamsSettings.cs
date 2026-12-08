namespace Antiphon.Messaging.Teams;

/// <summary>
/// Typed settings for the Microsoft Teams adapter (GitHub #183 phase 4), a Bot Framework bot. Outbound calls use an app token from
/// the Azure AD client-credentials flow (<see cref="AppId"/> and <see cref="AppPassword"/>); inbound activities are handed to
/// <see cref="TeamsChannelAdapter.AcceptActivityAsync"/> by the host's messaging endpoint, which must validate the Bot Framework JWT
/// first (see the README).
/// </summary>
public sealed class TeamsSettings
{
    public const string SectionName = "Teams";

    /// <summary>The bot's Microsoft App id.</summary>
    public string AppId { get; set; } = "";

    /// <summary>The bot's client secret. Never commit it: supply it via environment or user secrets.</summary>
    public string AppPassword { get; set; } = "";

    /// <summary>The token endpoint of the client-credentials flow (single tenant bots use their tenant's).</summary>
    public string TokenUrl { get; set; } = "https://login.microsoftonline.com/botframework.com/oauth2/v2.0/token";

    public string Scope { get; set; } = "https://api.botframework.com/.default";

    /// <summary>The Bot Connector service URL used for a conversation the adapter has not heard from yet.</summary>
    public string ServiceUrl { get; set; } = "https://smba.trafficmanager.net/teams/";

    /// <summary>When non-empty, only activities from these tenants are emitted (fail closed).</summary>
    public string[] AllowedTenantIds { get; set; } = [];

    /// <summary>The bot's own Teams id (<c>28:...</c>), for the <see cref="Participant.IsSelf"/> echo guard.</summary>
    public string? BotId { get; set; }
}
