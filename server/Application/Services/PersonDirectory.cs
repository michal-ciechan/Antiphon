using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>GitHub #235: a resolved person: their <c>Users</c> row id, login, display name and operator flag.</summary>
public sealed record PersonRecord(Guid Id, string Login, string? DisplayName, bool IsOperator);

/// <summary>
/// GitHub #235: people and their teams, cached for the request path. <see cref="ResolveAsync"/> keeps one <c>Users</c> row per
/// login (written at most every few minutes); <see cref="TeamsOfAsync"/> is a person's effective team keys from the synced
/// memberships and manual overrides (both the bare slug and <c>org/slug</c>, the two spellings gates and owners use).
/// The seeded admin is never written: it stays the bootstrap/break-glass account.
/// </summary>
public sealed class PersonDirectory(
    IServiceScopeFactory scopes,
    IOptionsMonitor<TeamHomeSettings> settings,
    TimeProvider time,
    ILogger<PersonDirectory> logger)
{
    public const string AdminLogin = "admin";
    public static readonly Guid AdminId = new("a0000000-0000-0000-0000-000000000001");

    private static readonly TimeSpan PersonTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan TeamTtl = TimeSpan.FromMinutes(2);
    private readonly ConcurrentDictionary<string, (PersonRecord Person, DateTime At)> _people = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (IReadOnlyList<string> Teams, DateTime At)> _teams = new(StringComparer.OrdinalIgnoreCase);

    public static PersonRecord Admin { get; } = new(AdminId, AdminLogin, null, true);

    public static bool IsAdmin(string login) => string.Equals(login, AdminLogin, StringComparison.OrdinalIgnoreCase);

    /// <summary>A stable id for a login, used for a new row (and when the database cannot be reached).</summary>
    public static Guid IdFor(string login)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("antiphon-person:" + login.Trim().ToLowerInvariant()));
        var bytes = hash.AsSpan(0, 16).ToArray();
        bytes[7] = (byte)((bytes[7] & 0x0F) | 0x50); // version 5 style
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80); // RFC 4122 variant
        return new Guid(bytes);
    }

    public bool IsConfiguredOperator(string login) =>
        IsAdmin(login) || settings.CurrentValue.Operators.Any(o => string.Equals(o?.Trim().TrimStart('@'), login, StringComparison.OrdinalIgnoreCase));

    public async Task<PersonRecord> ResolveAsync(string login, string? displayName, string source, CancellationToken ct)
    {
        var trimmed = login.Trim();
        if (IsAdmin(trimmed))
            return Admin;
        var now = time.GetUtcNow().UtcDateTime;
        var known = _people.TryGetValue(trimmed, out var cached);
        if (known && now - cached.At < PersonTtl)
            return cached.Person;

        PersonRecord person;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<ITeamHomeStore>();
            var user = await store.EnsureUserAsync(new PersonSeen(IdFor(trimmed), trimmed, Blank(displayName), source, now), ct);
            // GitHub #290: a person seen for the first time (or before avatars were assigned) gets their icon now.
            if (user.AvatarSource is null)
                await scope.ServiceProvider.GetRequiredService<AvatarAssigner>().AssignIfUnsetAsync(user, ct);
            person = new PersonRecord(user.Id, user.UserName, user.DisplayName ?? Blank(displayName),
                user.IsOperator || IsConfiguredOperator(trimmed));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // CARD-2933 review: a failed write is not an answer. The last good record stays (its operator flag included) and the
            // next request writes again; with none, this request acts with a derived id that is never cached.
            if (known)
            {
                logger.LogWarning(ex, "Could not record person {Login}; keeping the last good record", trimmed);
                return cached.Person;
            }

            logger.LogWarning(ex, "Could not record person {Login}; acting with a derived id for this request", trimmed);
            return new PersonRecord(IdFor(trimmed), trimmed, Blank(displayName), IsConfiguredOperator(trimmed));
        }

        _people[trimmed] = (person, now);
        return person;
    }

    /// <summary>Whether the login is an operator (seeded admin, <c>TeamHome:Operators</c>, or the person's flag). Never writes.</summary>
    public async Task<bool> IsOperatorAsync(string login, CancellationToken ct)
    {
        var trimmed = login.Trim();
        if (IsConfiguredOperator(trimmed))
            return true;
        var known = _people.TryGetValue(trimmed, out var cached);
        if (known && time.GetUtcNow().UtcDateTime - cached.At < PersonTtl)
            return cached.Person.IsOperator;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            return (await scope.ServiceProvider.GetRequiredService<ITeamHomeStore>().FindUserAsync(trimmed, ct))?.IsOperator == true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException && known)
        {
            // CARD-2933 review: a failed read keeps the last good flag; with none it fails, never "not an operator".
            logger.LogWarning(ex, "Could not read whether {Login} is an operator; keeping the last good flag", trimmed);
            return cached.Person.IsOperator;
        }
    }

    public async Task<IReadOnlyList<string>> TeamsOfAsync(string login, CancellationToken ct)
    {
        var trimmed = login.Trim();
        var now = time.GetUtcNow().UtcDateTime;
        var known = _teams.TryGetValue(trimmed, out var cached);
        if (known && now - cached.At < TeamTtl)
            return cached.Teams;

        IReadOnlyList<string> teams;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<ITeamHomeStore>();
            teams = EffectiveTeamKeys(await store.ListTeamsAsync(ct), await store.ListMembershipsAsync(null, trimmed, ct));
        }
        catch (Exception ex) when (ex is not OperationCanceledException && known)
        {
            // CARD-2933 review: a failed read is not "no teams" (the header count fell, and the gates came back as new). The last
            // good teams stay and the next call reads again; with none the read fails, so the count fails and the page keeps its
            // last good number.
            logger.LogWarning(ex, "Could not read the teams of {Login}; keeping the last good teams", trimmed);
            return cached.Teams;
        }

        _teams[trimmed] = (teams, now);
        return teams;
    }

    /// <summary>Effective memberships as team keys, each also as <c>org/key</c> for a synced team.</summary>
    public static IReadOnlyList<string> EffectiveTeamKeys(IReadOnlyList<Team> teams, IReadOnlyList<TeamMembership> memberships)
    {
        var byKey = teams.ToDictionary(t => t.Key, StringComparer.OrdinalIgnoreCase);
        var keys = new List<string>();
        foreach (var membership in memberships.Where(m => m.IsEffective))
        {
            if (byKey.TryGetValue(membership.TeamKey, out var team) && !team.Active && membership.Override is null)
                continue;
            keys.Add(membership.TeamKey);
            if (team?.Organization is { Length: > 0 } org)
                keys.Add($"{org}/{membership.TeamKey}");
        }

        return keys.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Drop cached people and teams (after a sync, an override or an operator change).</summary>
    public void Invalidate()
    {
        _people.Clear();
        _teams.Clear();
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
