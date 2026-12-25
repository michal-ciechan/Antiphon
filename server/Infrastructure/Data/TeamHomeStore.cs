using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>GitHub #235: <see cref="ITeamHomeStore"/> over <see cref="AppDbContext"/>.</summary>
public sealed class TeamHomeStore(AppDbContext db) : ITeamHomeStore
{
    /// <summary>Placeholder address for a person whose e-mail is unknown (Users.Email is unique and required).</summary>
    public static string PlaceholderEmail(string login) => $"{login.ToLowerInvariant()}@users.antiphon.local";

    public Task<User?> FindUserAsync(string login, CancellationToken ct)
    {
        var lowered = login.ToLowerInvariant();
        return db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.UserName.ToLower() == lowered, ct);
    }

    public async Task<User> EnsureUserAsync(PersonSeen seen, CancellationToken ct)
    {
        var lowered = seen.Login.ToLowerInvariant();
        var user = await db.Users.FirstOrDefaultAsync(u => u.UserName.ToLower() == lowered, ct);
        if (user is null)
        {
            user = new User
            {
                Id = seen.Id,
                UserName = seen.Login,
                Email = PlaceholderEmail(seen.Login),
                DisplayName = seen.DisplayName,
                IdentitySource = seen.Source,
                CreatedAt = seen.Now,
                LastSeenAt = seen.Now,
            };
            db.Users.Add(user);
            try
            {
                await db.SaveChangesAsync(ct);
                return user;
            }
            catch (DbUpdateException)
            {
                // Another request inserted the same person first: read theirs.
                db.Entry(user).State = EntityState.Detached;
                return await db.Users.AsNoTracking().FirstAsync(u => u.UserName.ToLower() == lowered, ct);
            }
        }

        user.LastSeenAt = seen.Now;
        // GitHub #289: a display name the person (or an operator) chose wins over the one the sign-in reports.
        if (!user.DisplayNameEdited && !string.IsNullOrWhiteSpace(seen.DisplayName))
            user.DisplayName = seen.DisplayName;
        user.IdentitySource = seen.Source;
        await db.SaveChangesAsync(ct);
        return user;
    }

    public async Task<IReadOnlyList<User>> ListUsersAsync(CancellationToken ct) =>
        await db.Users.AsNoTracking().OrderBy(u => u.UserName).ToListAsync(ct);

    public async Task<User> SaveProfileAsync(PersonProfileChange change, CancellationToken ct)
    {
        var user = await TrackedUserAsync(change.Id, change.Login, change.Now, ct);
        user.DisplayName = change.DisplayName;
        user.DisplayNameEdited = change.DisplayName is not null;
        user.ShortAlias = change.ShortAlias;
        user.AvatarIcon = change.AvatarIcon;
        user.AvatarSource = change.AvatarSource;
        if (change.ClearUpload)
        {
            user.AvatarUploadSha = null;
            await db.UserAvatarUploads.Where(u => u.UserId == user.Id).ExecuteDeleteAsync(ct);
        }

        await db.SaveChangesAsync(ct);
        return user;
    }

    public async Task<User> GetOrAddUserAsync(Guid id, string login, DateTime now, CancellationToken ct)
    {
        var user = await TrackedUserAsync(id, login, now, ct);
        if (db.Entry(user).State == EntityState.Added)
            await db.SaveChangesAsync(ct);
        return user;
    }

    private async Task<User> TrackedUserAsync(Guid id, string login, DateTime now, CancellationToken ct)
    {
        var lowered = login.ToLowerInvariant();
        var user = await db.Users.FirstOrDefaultAsync(u => u.UserName.ToLower() == lowered, ct);
        if (user is not null)
            return user;
        user = new User { Id = id, UserName = login, Email = PlaceholderEmail(login), IdentitySource = "profile", CreatedAt = now };
        db.Users.Add(user);
        return user;
    }

    public async Task<bool> SetAvatarAsync(string login, string? icon, string source, string? uploadSha, bool conditional, string? onlyIf,
        CancellationToken ct)
    {
        var lowered = login.ToLowerInvariant();
        var rows = db.Users.Where(u => u.UserName.ToLower() == lowered);
        if (conditional)
            rows = rows.Where(u => u.AvatarSource == onlyIf);
        return await rows.ExecuteUpdateAsync(s => s
            .SetProperty(u => u.AvatarIcon, icon)
            .SetProperty(u => u.AvatarSource, source)
            .SetProperty(u => u.AvatarUploadSha, uploadSha), ct) > 0;
    }

    public async Task<IReadOnlyList<AvatarIconReservation>> ListAvatarReservationsAsync(CancellationToken ct) =>
        await db.AvatarIconReservations.AsNoTracking().OrderBy(r => r.Key).ToListAsync(ct);

    public async Task<AvatarIconReservation> ReserveAvatarIconAsync(AvatarIconReservation reservation, CancellationToken ct)
    {
        var row = await db.AvatarIconReservations.FirstOrDefaultAsync(r => r.Key == reservation.Key, ct);
        if (row is null)
            db.AvatarIconReservations.Add(row = reservation);
        else
            row.Note = reservation.Note;
        await db.SaveChangesAsync(ct);
        return row;
    }

    public async Task<bool> UnreserveAvatarIconAsync(string key, CancellationToken ct) =>
        await db.AvatarIconReservations.Where(r => r.Key == key).ExecuteDeleteAsync(ct) > 0;

    public async Task SaveAvatarUploadAsync(UserAvatarUpload upload, CancellationToken ct)
    {
        await db.UserAvatarUploads.Where(u => u.UserId == upload.UserId).ExecuteDeleteAsync(ct);
        db.UserAvatarUploads.Add(upload);
        await db.SaveChangesAsync(ct);
        db.Entry(upload).State = EntityState.Detached;
    }

    public async Task<UserAvatarUpload?> FindAvatarUploadAsync(Guid userId, CancellationToken ct) =>
        await db.UserAvatarUploads.AsNoTracking().FirstOrDefaultAsync(u => u.UserId == userId, ct);

    public async Task<IReadOnlyList<AvatarUploadRow>> ListAvatarUploadsAsync(string? status, CancellationToken ct) =>
        await (from upload in db.UserAvatarUploads.AsNoTracking()
               join user in db.Users.AsNoTracking() on upload.UserId equals user.Id
               where status == null || upload.Status == status
               orderby upload.UploadedAt
               select new AvatarUploadRow(upload.UserId, user.UserName, upload.Sha256, upload.Size, upload.Status, upload.UploadedBy,
                   upload.UploadedAt)).ToListAsync(ct);

    public async Task<bool> ApproveAvatarUploadAsync(Guid userId, string by, DateTime now, CancellationToken ct) =>
        await db.UserAvatarUploads.Where(u => u.UserId == userId).ExecuteUpdateAsync(s => s
            .SetProperty(u => u.Status, AvatarUploadStatuses.Approved)
            .SetProperty(u => u.ReviewedBy, by)
            .SetProperty(u => u.ReviewedAt, now), ct) > 0;

    public async Task DeleteAvatarUploadAsync(Guid userId, CancellationToken ct) =>
        await db.UserAvatarUploads.Where(u => u.UserId == userId).ExecuteDeleteAsync(ct);

    public async Task<bool> SetOperatorAsync(string login, bool isOperator, CancellationToken ct)
    {
        var lowered = login.ToLowerInvariant();
        var user = await db.Users.FirstOrDefaultAsync(u => u.UserName.ToLower() == lowered, ct);
        if (user is null)
            return false;
        user.IsOperator = isOperator;
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<IReadOnlyList<Team>> ListTeamsAsync(CancellationToken ct) =>
        await db.Set<Team>().AsNoTracking().OrderBy(t => t.Key).ToListAsync(ct);

    public async Task<IReadOnlyList<TeamMembership>> ListMembershipsAsync(string? teamKey, string? login, CancellationToken ct)
    {
        var query = db.Set<TeamMembership>().AsNoTracking();
        if (!string.IsNullOrWhiteSpace(teamKey))
        {
            var key = teamKey.ToLowerInvariant();
            query = query.Where(m => m.TeamKey.ToLower() == key);
        }

        if (!string.IsNullOrWhiteSpace(login))
        {
            var lowered = login.ToLowerInvariant();
            query = query.Where(m => m.Login.ToLower() == lowered);
        }

        return await query.OrderBy(m => m.TeamKey).ThenBy(m => m.Login).ToListAsync(ct);
    }

    public async Task<TeamSyncResult> ApplyOrgSyncAsync(string organization, IReadOnlyList<SyncedTeam> teams, DateTime now,
        CancellationToken ct)
    {
        var org = organization.Trim();
        var listed = teams.GroupBy(t => t.Slug, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
        var listedKeys = listed.Select(t => t.Slug.ToLowerInvariant()).ToHashSet();
        var existingTeams = await db.Set<Team>().ToListAsync(ct);
        var byKey = existingTeams.ToDictionary(t => t.Key.ToLowerInvariant());
        var added = 0;
        var removed = 0;
        var deactivated = 0;

        foreach (var synced in listed)
        {
            var key = synced.Slug.ToLowerInvariant();
            if (!byKey.TryGetValue(key, out var team))
            {
                team = new Team { Id = Guid.NewGuid(), Key = synced.Slug, CreatedAt = now };
                db.Set<Team>().Add(team);
                byKey[key] = team;
            }

            team.Name = string.IsNullOrWhiteSpace(synced.Name) ? synced.Slug : synced.Name;
            team.Organization = org;
            team.ParentKey = synced.ParentSlug;
            team.Source = Team.SourceGitHub;
            team.Active = true;
            team.SyncedAt = now;
        }

        // Teams of this organisation GitHub no longer lists stop being active; their synced memberships go below.
        foreach (var gone in existingTeams.Where(t => t.Source == Team.SourceGitHub
                     && string.Equals(t.Organization, org, StringComparison.OrdinalIgnoreCase)
                     && !listedKeys.Contains(t.Key.ToLowerInvariant()) && t.Active))
        {
            gone.Active = false;
            gone.SyncedAt = now;
            deactivated++;
        }

        var orgTeamKeys = existingTeams.Where(t => string.Equals(t.Organization, org, StringComparison.OrdinalIgnoreCase))
            .Select(t => t.Key.ToLowerInvariant()).Concat(listedKeys).ToHashSet();
        var memberships = (await db.Set<TeamMembership>().ToListAsync(ct))
            .Where(m => orgTeamKeys.Contains(m.TeamKey.ToLowerInvariant())).ToList();
        var byPair = memberships.ToDictionary(m => (m.TeamKey.ToLowerInvariant(), m.Login.ToLowerInvariant()));
        var seen = new HashSet<(string, string)>();
        foreach (var synced in listed)
        {
            var key = synced.Slug.ToLowerInvariant();
            foreach (var member in synced.Members.Where(m => !string.IsNullOrWhiteSpace(m.Login)))
            {
                var pair = (key, member.Login.Trim().ToLowerInvariant());
                if (!seen.Add(pair))
                    continue;
                if (!byPair.TryGetValue(pair, out var row))
                {
                    row = new TeamMembership
                    {
                        Id = Guid.NewGuid(), TeamKey = byKey[key].Key, Login = member.Login.Trim(), CreatedAt = now,
                    };
                    db.Set<TeamMembership>().Add(row);
                    byPair[pair] = row;
                    added++;
                }

                if (!row.Synced)
                    row.UpdatedAt = now;
                row.Synced = true;
                row.Role = string.IsNullOrWhiteSpace(member.Role) ? "member" : member.Role;
            }
        }

        foreach (var row in memberships.Where(m => m.Synced && !seen.Contains((m.TeamKey.ToLowerInvariant(), m.Login.ToLowerInvariant()))))
        {
            if (row.Override is null)
            {
                db.Set<TeamMembership>().Remove(row);
                removed++;
            }
            else
            {
                row.Synced = false;
                row.UpdatedAt = now;
            }
        }

        await db.SaveChangesAsync(ct);
        return new TeamSyncResult(listed.Count, added, removed, deactivated);
    }

    public async Task<TeamMembership> SetOverrideAsync(string teamKey, string login, string? @override, string by, string? reason,
        DateTime now, CancellationToken ct)
    {
        var key = teamKey.Trim();
        var lowered = key.ToLowerInvariant();
        var team = await db.Set<Team>().FirstOrDefaultAsync(t => t.Key.ToLower() == lowered, ct);
        if (team is null)
        {
            team = new Team { Id = Guid.NewGuid(), Key = key, Name = key, Source = Team.SourceManual, CreatedAt = now };
            db.Set<Team>().Add(team);
        }

        var who = login.Trim().TrimStart('@');
        var whoLowered = who.ToLowerInvariant();
        var row = await db.Set<TeamMembership>()
            .FirstOrDefaultAsync(m => m.TeamKey.ToLower() == lowered && m.Login.ToLower() == whoLowered, ct);
        if (row is null)
        {
            row = new TeamMembership { Id = Guid.NewGuid(), TeamKey = team.Key, Login = who, CreatedAt = now };
            db.Set<TeamMembership>().Add(row);
        }

        row.Override = @override;
        row.OverrideBy = @override is null ? null : by;
        row.OverrideReason = @override is null ? null : reason;
        row.UpdatedAt = now;
        if (row.Override is null && !row.Synced)
            db.Set<TeamMembership>().Remove(row);
        await db.SaveChangesAsync(ct);
        return row;
    }

    public async Task UpsertPushSubscriptionAsync(PushSubscription subscription, CancellationToken ct)
    {
        var existing = await db.Set<PushSubscription>().FirstOrDefaultAsync(s => s.Endpoint == subscription.Endpoint, ct);
        if (existing is null)
        {
            db.Set<PushSubscription>().Add(subscription);
        }
        else
        {
            existing.Login = subscription.Login;
            existing.P256dh = subscription.P256dh;
            existing.Auth = subscription.Auth;
            existing.UserAgent = subscription.UserAgent;
            existing.Failures = 0;
        }

        await db.SaveChangesAsync(ct);
    }

    public async Task<bool> RemovePushSubscriptionAsync(string endpoint, string login, CancellationToken ct)
    {
        var lowered = login.ToLowerInvariant();
        var existing = await db.Set<PushSubscription>()
            .FirstOrDefaultAsync(s => s.Endpoint == endpoint && s.Login.ToLower() == lowered, ct);
        if (existing is null)
            return false;
        db.Set<PushSubscription>().Remove(existing);
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<IReadOnlyList<PushSubscription>> ListPushSubscriptionsAsync(CancellationToken ct) =>
        await db.Set<PushSubscription>().AsNoTracking().ToListAsync(ct);

    public Task<bool> HasPushSubscriptionAsync(string login, CancellationToken ct)
    {
        var lowered = login.ToLowerInvariant();
        return db.Set<PushSubscription>().AsNoTracking().AnyAsync(s => s.Login.ToLower() == lowered, ct);
    }

    public Task<PersonSetting?> FindPersonSettingAsync(string login, CancellationToken ct)
    {
        var key = SettingKey(login);
        return db.Set<PersonSetting>().AsNoTracking().FirstOrDefaultAsync(s => s.Login == key, ct);
    }

    public async Task<PersonSetting> SetSetupDismissedAsync(string login, DateTime? dismissedAt, DateTime now, CancellationToken ct)
    {
        var key = SettingKey(login);
        var row = await db.Set<PersonSetting>().FirstOrDefaultAsync(s => s.Login == key, ct);
        if (row is null)
        {
            row = new PersonSetting { Login = key };
            db.Set<PersonSetting>().Add(row);
        }

        row.SetupDismissedAt = dismissedAt;
        row.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        return row;
    }

    private static string SettingKey(string login)
    {
        var lowered = login.Trim().ToLowerInvariant();
        return lowered.Length <= PersonSetting.LoginMaxLength ? lowered : lowered[..PersonSetting.LoginMaxLength];
    }

    public async Task RecordPushResultAsync(Guid id, bool ok, bool gone, DateTime now, CancellationToken ct)
    {
        var existing = await db.Set<PushSubscription>().FirstOrDefaultAsync(s => s.Id == id, ct);
        if (existing is null)
            return;
        if (gone)
            db.Set<PushSubscription>().Remove(existing);
        else if (ok)
        {
            existing.Failures = 0;
            existing.LastSentAt = now;
        }
        else
            existing.Failures++;
        await db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<OwnedRow>> TaskOwnersAsync(IReadOnlyCollection<Guid> taskIds, CancellationToken ct)
    {
        if (taskIds.Count == 0)
            return [];
        return await db.AgentTasks.AsNoTracking().Where(t => taskIds.Contains(t.Id))
            .Select(t => new OwnedRow(t.Id, t.OwnerLogin)).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<OwnedRow>> CardOwnersAsync(IReadOnlyCollection<Guid> cardIds, CancellationToken ct)
    {
        if (cardIds.Count == 0)
            return [];
        return await db.Cards.AsNoTracking().Where(c => cardIds.Contains(c.Id))
            .Select(c => new OwnedRow(c.Id, c.OwnerLogin)).ToListAsync(ct);
    }

    public async Task<Guid?> ColumnBeforeNeedsDecisionAsync(Guid cardId, CancellationToken ct)
    {
        var needsDecisionColumns = db.BoardColumns.Where(c => c.CardStatus == CardStatus.NeedsDecision).Select(c => c.Id);
        return await db.CardRevisions.AsNoTracking()
            .Where(r => r.CardId == cardId && r.Kind == CardRevisionKind.Move && r.ToColumnId != null
                && needsDecisionColumns.Contains(r.ToColumnId.Value))
            .OrderByDescending(r => r.CreatedAt)
            .Select(r => r.FromColumnId)
            .FirstOrDefaultAsync(ct);
    }
}
