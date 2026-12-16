using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Dtos;

/// <summary>
/// GitHub #183: one action an ask offers (design 2). <see cref="Command"/> is its command form (<c>/accept</c>,
/// <c>/reject &lt;reason&gt;</c>); a channel shows it as a button where it can. <see cref="Answers"/> is false for the actions that
/// do not answer the ask (<c>/explain</c>, <c>/defer</c>, <c>/help</c>). <see cref="UiOnly"/> marks an action phase 2's chat
/// channels must not apply (a merge gate's accept): they reply with a link to confirm in Antiphon.
/// </summary>
public sealed record AskActionDto(
    string Id,
    string Label,
    string Command,
    string Style = "default",
    bool NeedsReason = false,
    bool Confirm = false,
    bool Answers = true,
    bool UiOnly = false,
    string? Description = null);

public sealed record AskSubjectDto(string Kind, string Id, string? Link);

public sealed record AskRecipientDto(string Login, string Reason);

public sealed record AskThreadEntryDto(int Seq, DateTime At, string Author, string Channel, string Kind, string Text, string? ActionId, bool Pending);

/// <summary>GitHub #183: an ask as the inbox, the API and the CLI show it.</summary>
public sealed record AskDto(
    Guid Id,
    int Version,
    string Kind,
    AskSubjectDto Subject,
    string Title,
    string Body,
    IReadOnlyList<AskActionDto> Actions,
    bool AllowsPrompt,
    IReadOnlyList<AskRecipientDto> Recipients,
    AskState State,
    string? AnsweredBy,
    DateTime? AnsweredAt,
    string? AnswerActionId,
    string? AnswerText,
    DateTime? ExpiresAt,
    string Escalation,
    DateTime? DeferredUntil,
    string? ClosedReason,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    bool CanAct,
    IReadOnlyList<AskThreadEntryDto> Thread);

/// <summary>
/// <c>POST /api/asks/{id}/act</c>: a command as typed (<c>/accept</c>, <c>/reject too risky</c>, free text for a prompt), or a
/// button's <see cref="ActionId"/> with its <see cref="Reason"/>. <see cref="Version"/> is the version the person saw: an action
/// no longer offered on the newer version is refused.
/// </summary>
public sealed record AskActRequest(string? Text = null, string? ActionId = null, string? Reason = null, int? Version = null, string? Channel = null);

/// <summary>What an action did: the reply to show the person (a result, help, "asked the agent") and the ask as it is now.</summary>
public sealed record AskActResultDto(bool Applied, string Reply, AskDto Ask);

/// <summary><c>POST /api/asks/{id}/reply</c>: an agent's answer to a prompt, posted into the ask's thread.</summary>
public sealed record AskReplyRequest(string Text);

/// <summary>
/// <c>POST /api/asks</c>: an agent (or any caller) asks people a question. Each option becomes an action <c>/&lt;id&gt;</c>; the
/// answer, and any prompt, is delivered to <see cref="ReplySessionId"/> (the asking agent's session) when given.
/// </summary>
public sealed record CreateAskRequest(
    string Title,
    IReadOnlyList<string> Recipients,
    string? Body = null,
    IReadOnlyList<CreateAskOption>? Options = null,
    bool AllowsPrompt = true,
    Guid? ReplySessionId = null,
    int? ExpiresInMinutes = null,
    string? Link = null);

public sealed record CreateAskOption(string Id, string Label);

/// <summary>
/// GitHub #183 phase 2: <c>POST /api/asks/links/code</c>: a one-time code the person sends as <c>/link &lt;code&gt;</c> from the chat
/// account to link. Shown once; single use; expires at <see cref="ExpiresAt"/>.
/// </summary>
public sealed record ChatLinkCodeDto(string Code, DateTime ExpiresAt, string Instructions);

/// <summary>GitHub #183 phase 2: a linked chat account. <see cref="Enabled"/> is whether asks are delivered to it.</summary>
public sealed record ChatLinkDto(
    Guid Id,
    string Provider,
    string Workspace,
    string ProviderUserId,
    string? DisplayName,
    string ConversationId,
    bool Enabled,
    DateTime CreatedAt,
    DateTime? RevokedAt,
    string? RevokedBy);

/// <summary>
/// GitHub #225: <c>POST /api/asks/links</c> (instance administrators only): links a chat account to <see cref="Login"/> without
/// <c>/link</c>, for a host where a person cannot message the bot (the chat app may not read direct messages). <see cref="ConversationId"/>
/// is where the account's asks go; <see cref="GatewayId"/> must be a trusted gateway (<c>Asks:Chat:Gateways</c>).
/// </summary>
public sealed record CreateChatLinkRequest(
    string Provider,
    string? Workspace,
    string ProviderUserId,
    string ConversationId,
    string GatewayId,
    string Login,
    string? DisplayName = null);

/// <summary><c>PUT /api/asks/links/{id}</c>: turn delivery to that account on or off.</summary>
public sealed record UpdateChatLinkRequest(bool Enabled);

/// <summary>
/// GitHub #183 phase 3: <c>GET /api/asks/preferences</c>: the viewer's ask preferences. <see cref="FindingAsks"/>: posted findings on
/// their pull requests (at or above <see cref="FindingMinSeverity"/>, at most <see cref="FindingMaxPerRound"/> per pull request and
/// round) reach them as asks; on unless they opted out.
/// </summary>
public sealed record AskPreferencesDto(bool FindingAsks, ReviewSeverity FindingMinSeverity, int FindingMaxPerRound)
{
    /// <summary>GitHub #183 phase 4: quiet hours (<c>22:00-07:00</c>) in <see cref="TimeZone"/>; null for none.</summary>
    public string? QuietHours { get; init; }

    public string? TimeZone { get; init; }

    /// <summary>Low-urgency asks come in a digest at most this often (minutes); 0 sends them at once.</summary>
    public int DigestMinutes { get; init; }

    public DateTime? LastDigestAt { get; init; }

    /// <summary>The kinds that are always sent at once (<c>Asks:Digest:ImmediateKinds</c>); every other kind waits for quiet hours and digests.</summary>
    public IReadOnlyList<string> ImmediateKinds { get; init; } = [];

    /// <summary>GitHub #183 grill Q5: <c>each</c> (one message per finding) or <c>digest</c> (listed in a digest only).</summary>
    public string FindingDelivery { get; init; } = "each";

    /// <summary>The person's own minimum severity and cap (null: the defaults below apply).</summary>
    public ReviewSeverity? OwnFindingMinSeverity { get; init; }

    public int? OwnFindingMaxPerRound { get; init; }

    /// <summary>The defaults (<c>Asks:Findings:MinSeverity</c>, <c>Asks:Findings:MaxPerPullRequestRound</c>).</summary>
    public ReviewSeverity DefaultFindingMinSeverity { get; init; }

    public int DefaultFindingMaxPerRound { get; init; }

    /// <summary>GitHub #284: the person gets the personal review chaser; false opted out.</summary>
    public bool Chasers { get; init; } = true;

    /// <summary>GitHub #298: the personal review stats digest: true opted in, false opted out, null follows the instance.</summary>
    public bool? StatsDigests { get; init; }
}

/// <summary>
/// <c>PUT /api/asks/preferences</c>: change the fields given; null keeps the stored value. Phase 4: an empty <see cref="QuietHours"/>
/// clears the quiet hours; <see cref="DigestMinutes"/> 0 turns digests off. The grill's Q5: <see cref="FindingDelivery"/> is
/// <c>each</c> or <c>digest</c>; <see cref="FindingMaxPerRound"/> 1 to 50 (0 back to the default); <see cref="FindingMinSeverity"/>
/// <c>Nit</c>, <c>Minor</c>, <c>Major</c> or <c>Blocker</c> (empty back to the default).
/// </summary>
public sealed record UpdateAskPreferencesRequest(
    bool? FindingAsks = null,
    string? QuietHours = null,
    string? TimeZone = null,
    int? DigestMinutes = null,
    string? FindingDelivery = null,
    int? FindingMaxPerRound = null,
    string? FindingMinSeverity = null,
    bool? Chasers = null,
    bool? StatsDigests = null);

/// <summary>
/// GitHub #183 grill Q8: <c>POST /api/asks/smoke-test</c>: a test ask to the viewer's linked chat accounts through the configured
/// gateway, waiting up to <see cref="WaitSeconds"/> (default 20, at most 120) for the gateway's delivery receipt.
/// </summary>
public sealed record AskSmokeTestRequest(int? WaitSeconds = null);

/// <summary>One hop of the smoke test: its name, whether it passed, and what was seen (or what to fix).</summary>
public sealed record AskSmokeHopDto(string Name, bool Ok, string Detail);

/// <summary>The smoke test's result: every hop in order; <see cref="Ok"/> when they all passed.</summary>
public sealed record AskSmokeTestDto(bool Ok, Guid? AskId, IReadOnlyList<AskSmokeHopDto> Hops);
