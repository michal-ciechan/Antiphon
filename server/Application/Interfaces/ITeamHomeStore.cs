using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>GitHub #235: a person seen on a request (upserted into <c>Users</c>).</summary>
public sealed record PersonSeen(Guid Id, string Login, string? DisplayName, string Source, DateTime Now);

/// <summary>
/// GitHub #289: a profile edit; a null display name or alias clears it (the display name refills from the next sign-in). GitHub #290:
/// the avatar icon and its source (<c>AvatarSources</c>) replace the stored ones; <paramref name="ClearUpload"/> drops the uploaded picture.
/// </summary>
public sealed record PersonProfileChange(Guid Id, string Login, string? DisplayName, string? ShortAlias, string? AvatarIcon, string AvatarSource,
    bool ClearUpload, DateTime Now);

/// <summary>GitHub #290: an uploaded avatar picture without its bytes, for the operators' list.</summary>
public sealed record AvatarUploadRow(Guid UserId, string Login, string Sha256, int Size, string Status, string UploadedBy, DateTime UploadedAt);

/// <summary>GitHub #235: one GitHub team as listed by the code host, with its members.</summary>
public sealed record SyncedTeam(string Slug, string Name, string? ParentSlug, IReadOnlyList<SyncedMember> Members);

public sealed record SyncedMember(string Login, string Role);

public sealed record TeamSyncResult(int Teams, int MembershipsAdded, int MembershipsRemoved, int TeamsDeactivated);

/// <summary>GitHub #235: the owner of a card or agent task, and (for a card) where it sat before Needs decision.</summary>
public sealed record OwnedRow(Guid Id, string? OwnerLogin);

/// <summary>GitHub #235: asks the GitHub team sync to run soon (a membership, team or organization webhook arrived).</summary>
public interface ITeamSyncTrigger
{
    void RequestSync();
}

/// <summary>
/// GitHub #235: persistence for the team home: people (<c>Users</c>), teams and memberships synced from GitHub with manual
/// overrides, Web Push subscriptions, and the owner lookups Needs me filters by.
/// </summary>
public interface ITeamHomeStore
{
    Task<User?> FindUserAsync(string login, CancellationToken ct);

    /// <summary>Insert the person if new (keyed by login), else refresh display name, source and last-seen. Returns the row.</summary>
    Task<User> EnsureUserAsync(PersonSeen seen, CancellationToken ct);

    Task<IReadOnlyList<User>> ListUsersAsync(CancellationToken ct);

    /// <summary>GitHub #289: sets the person's display name, short alias and avatar icon, adding the person when unknown (a bot, say).</summary>
    Task<User> SaveProfileAsync(PersonProfileChange change, CancellationToken ct);

    /// <summary>GitHub #290: the person (keyed by login), added with a placeholder email when unknown.</summary>
    Task<User> GetOrAddUserAsync(Guid id, string login, DateTime now, CancellationToken ct);

    /// <summary>
    /// GitHub #290: sets the avatar icon and source (and the shown upload's hash). With <paramref name="onlyIf"/> the row changes only while its
    /// source is still that value (null: never assigned), so a random pick never overwrites a choice made meanwhile. False when nothing changed.
    /// </summary>
    Task<bool> SetAvatarAsync(string login, string? icon, string source, string? uploadSha, bool conditional, string? onlyIf, CancellationToken ct);

    Task<IReadOnlyList<AvatarIconReservation>> ListAvatarReservationsAsync(CancellationToken ct);

    /// <summary>GitHub #290: reserves the icon (or updates the note of an existing reservation).</summary>
    Task<AvatarIconReservation> ReserveAvatarIconAsync(AvatarIconReservation reservation, CancellationToken ct);

    /// <summary>False when the icon was not reserved.</summary>
    Task<bool> UnreserveAvatarIconAsync(string key, CancellationToken ct);

    /// <summary>GitHub #290: stores the person's uploaded picture, replacing an earlier one.</summary>
    Task SaveAvatarUploadAsync(UserAvatarUpload upload, CancellationToken ct);

    Task<UserAvatarUpload?> FindAvatarUploadAsync(Guid userId, CancellationToken ct);

    Task<IReadOnlyList<AvatarUploadRow>> ListAvatarUploadsAsync(string? status, CancellationToken ct);

    /// <summary>GitHub #290: marks the upload approved (who, when). False when there is none.</summary>
    Task<bool> ApproveAvatarUploadAsync(Guid userId, string by, DateTime now, CancellationToken ct);

    Task DeleteAvatarUploadAsync(Guid userId, CancellationToken ct);

    /// <summary>False when no such person exists.</summary>
    Task<bool> SetOperatorAsync(string login, bool isOperator, CancellationToken ct);

    Task<IReadOnlyList<Team>> ListTeamsAsync(CancellationToken ct);

    Task<IReadOnlyList<TeamMembership>> ListMembershipsAsync(string? teamKey, string? login, CancellationToken ct);

    /// <summary>
    /// Reconcile one organisation's teams and memberships with what GitHub listed. Synced flags follow GitHub; manual
    /// overrides are never touched; a synced-only membership GitHub no longer lists is deleted.
    /// </summary>
    Task<TeamSyncResult> ApplyOrgSyncAsync(string organization, IReadOnlyList<SyncedTeam> teams, DateTime now, CancellationToken ct);

    /// <summary>Set (Include/Exclude) or clear (null) a manual override; creates a manual team or membership row as needed.</summary>
    Task<TeamMembership> SetOverrideAsync(string teamKey, string login, string? @override, string by, string? reason, DateTime now,
        CancellationToken ct);

    Task UpsertPushSubscriptionAsync(PushSubscription subscription, CancellationToken ct);

    Task<bool> RemovePushSubscriptionAsync(string endpoint, string login, CancellationToken ct);

    Task<IReadOnlyList<PushSubscription>> ListPushSubscriptionsAsync(CancellationToken ct);

    /// <summary>GitHub #244: whether the login (any case) has at least one browser push subscription.</summary>
    Task<bool> HasPushSubscriptionAsync(string login, CancellationToken ct);

    /// <summary>GitHub #244: the person's own settings, or null before their first write.</summary>
    Task<PersonSetting?> FindPersonSettingAsync(string login, CancellationToken ct);

    /// <summary>GitHub #244: record (a time) or clear (null) the dismissal of the home page's Set up checklist.</summary>
    Task<PersonSetting> SetSetupDismissedAsync(string login, DateTime? dismissedAt, DateTime now, CancellationToken ct);

    /// <summary>Record a send: a success resets failures; <paramref name="gone"/> (404/410) deletes the subscription.</summary>
    Task RecordPushResultAsync(Guid id, bool ok, bool gone, DateTime now, CancellationToken ct);

    Task<IReadOnlyList<OwnedRow>> TaskOwnersAsync(IReadOnlyCollection<Guid> taskIds, CancellationToken ct);

    Task<IReadOnlyList<OwnedRow>> CardOwnersAsync(IReadOnlyCollection<Guid> cardIds, CancellationToken ct);

    /// <summary>The column the card was in before its latest move into Needs decision, if recorded.</summary>
    Task<Guid?> ColumnBeforeNeedsDecisionAsync(Guid cardId, CancellationToken ct);
}
