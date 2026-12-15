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
    IReadOnlyList<NeedsMeActionDto> Actions);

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

/// <summary>
/// GitHub #235: a person in <c>GET /api/people</c>. GitHub #289 (CARD-2517) adds the avatar's short alias (null: initials) and
/// whether the login is a service account (a robot icon).
/// </summary>
public sealed record PersonDto(string Login, string? DisplayName, bool IsOperator, string? IdentitySource, DateTime? LastSeenAt,
    string? ShortAlias = null, bool IsService = false);

/// <summary>
/// GitHub #289 (CARD-2517): <c>GET /api/people/{login}</c>, for the profile page and the avatar hover card. <c>Email</c> is null
/// for a person with no known address; <c>CanEdit</c> says whether the viewer may change the alias and display name.
/// </summary>
public sealed record PersonProfileDto(string Login, string? DisplayName, string? ShortAlias, string? Email, bool IsOperator,
    bool IsAdmin, bool IsService, string? IdentitySource, DateTime CreatedAt, DateTime? LastSeenAt, IReadOnlyList<string> Teams,
    bool CanEdit);

/// <summary>
/// GitHub #289 (CARD-2517): <c>PUT /api/people/{login}/profile</c>. Both fields are written. A blank alias falls back to initials;
/// a blank display name follows the code host's name again from the next sign-in.
/// </summary>
public sealed record UpdatePersonProfileRequest(string? DisplayName, string? ShortAlias);

public sealed record SetOperatorRequest(bool IsOperator);

/// <summary>GitHub #235: <c>GET /api/me</c>: the person this request acts for.</summary>
public sealed record MeDto(string Login, string? DisplayName, bool IsOperator, IReadOnlyList<string> Teams, bool IsBootstrapAdmin);
