using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Domain.Entities;

/// <summary>
/// GitHub #183 phase 2: a chat account (a Slack or Telegram user) linked to an Antiphon login with a one-time code. Asks for the
/// login are delivered to <see cref="ConversationId"/> while <see cref="Enabled"/>; actions from the account act as the login. A
/// revoked link (<see cref="RevokedAt"/>) is kept as the audit record. One active link per provider account.
/// </summary>
public sealed class ChatIdentityLink
{
    public Guid Id { get; set; }

    /// <summary>The channel key (<c>slack</c>, <c>telegram</c>).</summary>
    public string Provider { get; set; } = "";

    /// <summary>The provider's workspace or team (a Slack team id), else empty.</summary>
    public string Workspace { get; set; } = "";

    public string ProviderUserId { get; set; } = "";

    public string? DisplayName { get; set; }

    /// <summary>The Antiphon login the account acts as.</summary>
    public string Login { get; set; } = "";

    /// <summary>Where asks are delivered: the direct conversation the code came from, else the provider user id.</summary>
    public string ConversationId { get; set; } = "";

    public string? ReplyHandle { get; set; }

    /// <summary>The gateway the link was made through.</summary>
    public string? GatewayId { get; set; }

    /// <summary>The person's preference: asks go to this account (true), or the inbox only.</summary>
    public bool Enabled { get; set; } = true;

    public DateTime CreatedAt { get; set; }

    public DateTime? RevokedAt { get; set; }

    public string? RevokedBy { get; set; }
}

/// <summary>GitHub #183 phase 2: a one-time link code, stored as its SHA-256; short-lived and single use.</summary>
public sealed class ChatLinkCode
{
    public Guid Id { get; set; }

    public string CodeHash { get; set; } = "";

    public string Login { get; set; } = "";

    public DateTime CreatedAt { get; set; }

    public DateTime ExpiresAt { get; set; }

    public DateTime? UsedAt { get; set; }

    public Guid? LinkId { get; set; }
}

/// <summary>
/// GitHub #183 phase 2: one ask delivered to one chat conversation. <see cref="SentVersion"/> is the ask version the message shows
/// (a newer version edits it in place); <see cref="SentSeq"/> is the last thread line relayed. <see cref="ChannelMessageId"/> is the
/// posted message, learned from the first callback on it.
/// </summary>
public sealed class AskDelivery
{
    public Guid Id { get; set; }

    public Guid AskId { get; set; }

    public Guid LinkId { get; set; }

    public string Login { get; set; } = "";

    public string Provider { get; set; } = "";

    public string ConversationId { get; set; } = "";

    public string? ReplyHandle { get; set; }

    public string? ChannelMessageId { get; set; }

    public int SentVersion { get; set; }

    public int SentSeq { get; set; }

    /// <summary>A hash of the text and actions last sent: a version that changes neither (a thread line) edits nothing.</summary>
    public string SentHash { get; set; } = "";

    /// <summary>
    /// GitHub #183 grill Q5: the ask was only listed in a digest (the author chose digest-only delivery for findings); no message of
    /// its own was posted, so nothing is edited or relayed here.
    /// </summary>
    public bool DigestOnly { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }
}

/// <summary>
/// GitHub #183 phase 3: one person's ask preferences, keyed by login. No row means the defaults. <see cref="FindingAsks"/> false opts
/// the person out of the findings sent to PR authors.
/// </summary>
public sealed class AskPreference
{
    public string Login { get; set; } = "";

    /// <summary>Posted findings on their pull requests reach them as asks (the default), or not.</summary>
    public bool FindingAsks { get; set; } = true;

    /// <summary>
    /// GitHub #183 grill Q5: how the person receives findings: <c>each</c> (one message per finding, the default when null) or
    /// <c>digest</c> (listed in a digest only; answered in the inbox).
    /// </summary>
    public string? FindingDelivery { get; set; }

    /// <summary>GitHub #183 grill Q5: the person's own per-round cap; null uses <c>Asks:Findings:MaxPerPullRequestRound</c>.</summary>
    public int? FindingMaxPerRound { get; set; }

    /// <summary>GitHub #183 grill Q5: the person's own lowest severity; null uses the repository's (<c>Asks:Findings:MinSeverity</c>).</summary>
    public ReviewSeverity? FindingMinSeverity { get; set; }

    /// <summary>
    /// GitHub #183 phase 4: quiet hours as <c>HH:mm-HH:mm</c> in <see cref="TimeZone"/> (<c>22:00-07:00</c> spans midnight); low-urgency
    /// asks wait until they end and come with a digest. Null: none.
    /// </summary>
    public string? QuietHours { get; set; }

    /// <summary>The IANA (or Windows) time zone of <see cref="QuietHours"/>; null is UTC.</summary>
    public string? TimeZone { get; set; }

    /// <summary>GitHub #183 phase 4: low-urgency asks are batched into a digest at most this often (minutes); 0 sends them at once.</summary>
    public int DigestMinutes { get; set; }

    /// <summary>When the last digest went out (the next one is due <see cref="DigestMinutes"/> later).</summary>
    public DateTime? LastDigestAt { get; set; }

    /// <summary>Since when asks have been held for the person (quiet hours, a digest interval); cleared by the digest that releases them.</summary>
    public DateTime? HeldSince { get; set; }

    /// <summary>GitHub #284: the person gets the personal review chaser (the PRs they must act on); false opts out.</summary>
    public bool Chasers { get; set; } = true;

    /// <summary>GitHub #298: the personal review stats digest: true opted in, false opted out, null follows the instance (opt-in by default).</summary>
    public bool? StatsDigests { get; set; }

    public DateTime UpdatedAt { get; set; }
}

/// <summary>GitHub #183 phase 2: an inbound ask message already handled (de-duplication by provider message id), with its outcome.</summary>
public sealed class AskInboundReceipt
{
    public Guid Id { get; set; }

    public string Provider { get; set; } = "";

    public string ConversationId { get; set; } = "";

    public string ProviderMessageId { get; set; } = "";

    public string? GatewayId { get; set; }

    public string? ProviderUserId { get; set; }

    public Guid? AskId { get; set; }

    public string Outcome { get; set; } = "";

    public DateTime ReceivedAt { get; set; }
}
