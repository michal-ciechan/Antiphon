using System.Text.Json.Serialization;

namespace Antiphon.Server.Application.Dtos;

/// <summary>GitHub #235: what kind of attention an item needs (docs/features/017-team-home/design.md).</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum NeedsMeKind
{
    Architecture,
    UI,
    Code,
    Decision,
    Question,
    Promote,
    Rollback,

    /// <summary>GitHub #239 (D13): my change reached production (a notice: "Got it" clears it).</summary>
    Shipped,

    /// <summary>GitHub #239 (D13): a dev/beta check (or deploy) failed on my merged change: send an agent to fix it.</summary>
    Failure,

    /// <summary>GitHub #257: a scheduled command reported a change (a notice: "Got it" clears it).</summary>
    JobReport,

    /// <summary>GitHub #257: a scheduled command failed: it exited non-zero, timed out, reported failed, or was refused.</summary>
    JobFailed,
}

/// <summary>
/// GitHub #235: an inline action. <see cref="Method"/> + <see cref="Url"/> is the existing endpoint the client calls with
/// <see cref="Body"/> merged with the person's input (<c>text</c> into <see cref="TextField"/>, a choice into
/// <see cref="ChoiceField"/>); a null method is a link.
/// </summary>
public sealed record NeedsMeActionDto(
    string Kind,
    string Label,
    string? Method,
    string Url,
    bool NeedsText = false,
    IReadOnlyDictionary<string, object?>? Body = null,
    string? TextField = null,
    string? ChoiceField = null,
    IReadOnlyList<NeedsMeChoiceDto>? Choices = null);

public sealed record NeedsMeChoiceDto(string Id, string Label, bool NeedsText = false);

/// <summary>
/// GitHub #235: one thing waiting on a person. <see cref="Audience"/> says why it is listed: <c>me</c> (assigned, asked or
/// owned), <c>team</c> (one of my teams), <c>unowned</c> (nobody owns it; listed for operators) or <c>everyone</c>.
/// <see cref="Question"/> is what was asked, in full, when it is more than the one line in <see cref="Detail"/>.
/// </summary>
public sealed record NeedsMeItemDto(
    string Id,
    string Source,
    NeedsMeKind Kind,
    string Title,
    string? Detail,
    string Link,
    DateTime Since,
    string? SlaState,
    string? Repo,
    string? Team,
    string? Owner,
    string Audience,
    NeedsMeActionDto PrimaryAction,
    IReadOnlyList<NeedsMeActionDto> Actions,
    string? Question = null);

/// <summary>
/// GitHub #235: <c>GET /api/needs-me</c>. <see cref="Fleet"/> (Attention's items, with its inline actions) is present only
/// for operators; <see cref="Count"/> is always the person's own count (the Me lens).
/// </summary>
public sealed record NeedsMeDto(
    string Login,
    string? DisplayName,
    bool IsOperator,
    IReadOnlyList<string> Teams,
    string Lens,
    IReadOnlyList<NeedsMeItemDto> Items,
    IReadOnlyList<AttentionItemDto>? Fleet,
    int Count,
    DateTime GeneratedAt);

/// <summary>GitHub #235: <c>GET /api/needs-me/count</c>: the header badge and the push check.</summary>
public sealed record NeedsMeCountDto(int Count, int FleetCount, IReadOnlyList<string> Ids, IReadOnlyList<NeedsMeHeadlineDto> Newest);

public sealed record NeedsMeHeadlineDto(string Id, string Title, string Link, DateTime Since);

/// <summary>GitHub #235: <c>POST /api/needs-me/cards/{id}/decide</c>: the answer; the card returns to where it was (or the named column).</summary>
public sealed record DecideCardRequest(string Answer, Guid? BoardColumnId = null);

/// <summary>GitHub #235: a browser's Web Push subscription (the PushSubscription JSON's endpoint and keys).</summary>
public sealed record PushSubscribeRequest(string Endpoint, string P256dh, string Auth);

public sealed record PushUnsubscribeRequest(string Endpoint);

public sealed record PushConfigDto(bool Enabled, string? PublicKey);

/// <summary>GitHub #235: a team and its members as the team admin page shows them.</summary>
public sealed record TeamDto(string Key, string Name, string? Organization, string? ParentKey, string Source, bool Active,
    DateTime? SyncedAt, IReadOnlyList<TeamMemberDto> Members);

public sealed record TeamMemberDto(string Login, string Role, bool Synced, string? Override, string? OverrideBy, string? OverrideReason,
    bool Effective);

public sealed record TeamsDto(IReadOnlyList<TeamDto> Teams, string? Organization, DateTime? LastSyncAt, string? LastError,
    DateTime? NextSyncAt);

/// <summary>GitHub #235: <c>PUT /api/teams/{key}/members/{login}</c>: <c>Include</c>, <c>Exclude</c> or null (follow GitHub).</summary>
public sealed record TeamOverrideRequest(string? Override, string? Reason);

/// <param name="ShortAlias">GitHub #289: the avatar's alias, chosen or else initials (<see cref="Services.PersonAvatars.DefaultAlias"/>).</param>
/// <param name="AvatarIcon">GitHub #289: the stored icon's key, or null.</param>
/// <param name="Avatar">GitHub #290: what the avatar shows (an icon, the alias, or the approved picture).</param>
public sealed record PersonDto(string Login, string? DisplayName, bool IsOperator, string? IdentitySource, DateTime? LastSeenAt,
    string? ShortAlias = null, string? AvatarIcon = null, PersonAvatarDto? Avatar = null);

/// <summary>
/// GitHub #290: what a person's avatar shows. <c>Kind</c> is <c>icon</c> (<c>Icon</c> is the key: stored, or the hash fallback),
/// <c>alias</c> (the person chose to show their alias) or <c>upload</c> (<c>Url</c> is their approved picture). <c>Source</c> is how it was
/// set (auto, chosen, admin, alias, upload; null: never).
/// </summary>
public sealed record PersonAvatarDto(string Kind, string? Icon, string? Url, string? Source);

public sealed record SetOperatorRequest(bool IsOperator);

/// <summary>GitHub #235: <c>GET /api/me</c>: the person this request acts for.</summary>
public sealed record MeDto(string Login, string? DisplayName, bool IsOperator, IReadOnlyList<string> Teams, bool IsBootstrapAdmin);
