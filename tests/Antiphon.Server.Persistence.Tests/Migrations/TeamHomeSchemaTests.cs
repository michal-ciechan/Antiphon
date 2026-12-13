using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

/// <summary>
/// GitHub #235: the team home schema (people's operator/display/last-seen columns, card and task owners, Teams,
/// TeamMemberships, PushSubscriptions) is applied, the seeded admin is an operator, and <see cref="TeamHomeStore"/> round-trips
/// people, a GitHub org sync (a manual override wins and survives the sync) and push subscriptions. <c>Down</c> is read, not run.
/// GitHub #244: PersonSettings keeps one person's dismissal of the home page's Set up checklist, by lowercased login.
/// </summary>
[Category("Integration")]
public sealed class TeamHomeSchemaTests
{
    private static readonly DateTime Now = DateTime.Parse("2026-12-12T10:00:00Z").ToUniversalTime();

    [Test]
    public async Task Team_home_schema_round_trips_people_teams_overrides_and_push()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString));
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain(id => id.EndsWith("_AddTeamHomeIdentity", StringComparison.Ordinal));

        var columns = await db.Database.SqlQueryRaw<string>("""
            SELECT table_name || ':' || column_name || ':' || data_type || ':' || is_nullable AS "Value"
            FROM information_schema.columns
            WHERE table_schema = current_schema()
              AND table_name IN ('Users', 'Cards', 'AgentTasks', 'Teams', 'TeamMemberships', 'PushSubscriptions')
            """).ToListAsync();
        columns.ShouldContain("Users:IsOperator:boolean:NO");
        columns.ShouldContain("Users:DisplayName:character varying:YES");
        columns.ShouldContain("Users:IdentitySource:character varying:YES");
        columns.ShouldContain("Users:LastSeenAt:timestamp with time zone:YES");
        columns.ShouldContain("Cards:OwnerLogin:character varying:YES");
        columns.ShouldContain("Cards:CreatedByLogin:character varying:YES");
        columns.ShouldContain("AgentTasks:OwnerLogin:character varying:YES");
        columns.ShouldContain("Teams:Key:character varying:NO");
        columns.ShouldContain("TeamMemberships:Override:character varying:YES");
        columns.ShouldContain("TeamMemberships:Synced:boolean:NO");
        columns.ShouldContain("PushSubscriptions:Endpoint:character varying:NO");

        (await db.Users.AsNoTracking().SingleAsync(u => u.UserName == "admin")).IsOperator.ShouldBeTrue();

        var store = new TeamHomeStore(db);
        var alice = await store.EnsureUserAsync(new PersonSeen(Guid.NewGuid(), "Alice", "Alice Smith", "code-host sign-in", Now), default);
        var again = await store.EnsureUserAsync(new PersonSeen(Guid.NewGuid(), "alice", null, "proxy header", Now.AddMinutes(10)), default);
        again.Id.ShouldBe(alice.Id);
        again.DisplayName.ShouldBe("Alice Smith");
        again.IdentitySource.ShouldBe("proxy header");
        again.Email.ShouldBe("alice@users.antiphon.local");
        (await store.SetOperatorAsync("ALICE", true, default)).ShouldBeTrue();
        (await store.FindUserAsync("alice", default))!.IsOperator.ShouldBeTrue();

        // A manual exclude of bob from payments-core, made before the sync, wins over GitHub listing him.
        await store.SetOverrideAsync("payments-core", "bob", TeamMembership.OverrideExclude, "alice", "on leave", Now, default);
        var first = await store.ApplyOrgSyncAsync("lumen", [
            new SyncedTeam("payments-core", "Payments core", null, [new SyncedMember("alice", "maintainer"), new SyncedMember("bob", "member")]),
            new SyncedTeam("platform-sre", "Platform SRE", null, [new SyncedMember("carol", "member")]),
        ], Now, default);
        first.Teams.ShouldBe(2);
        var payments = await store.ListMembershipsAsync("payments-core", null, default);
        payments.Single(m => m.Login == "alice").IsEffective.ShouldBeTrue();
        payments.Single(m => m.Login == "alice").Role.ShouldBe("maintainer");
        var bob = payments.Single(m => m.Login == "bob");
        (bob.Synced, bob.Override, bob.IsEffective).ShouldBe((true, TeamMembership.OverrideExclude, false));

        // GitHub drops carol and platform-sre; alice is removed from payments-core but a manual include keeps her.
        await store.SetOverrideAsync("payments-core", "alice", TeamMembership.OverrideInclude, "admin", null, Now, default);
        var second = await store.ApplyOrgSyncAsync("lumen", [new SyncedTeam("payments-core", "Payments core", null, [])], Now.AddDays(1), default);
        second.TeamsDeactivated.ShouldBe(1);
        (await store.ListMembershipsAsync("platform-sre", null, default)).ShouldBeEmpty();
        var aliceRow = (await store.ListMembershipsAsync(null, "alice", default)).Single();
        (aliceRow.Synced, aliceRow.IsEffective).ShouldBe((false, true));
        (await store.ListTeamsAsync(default)).Single(t => t.Key == "platform-sre").Active.ShouldBeFalse();

        // Clearing an override on a row GitHub no longer lists removes the row.
        await store.SetOverrideAsync("payments-core", "alice", null, "admin", null, Now, default);
        (await store.ListMembershipsAsync(null, "alice", default)).ShouldBeEmpty();

        var subscription = new PushSubscription
        {
            Id = Guid.NewGuid(), Login = "alice", Endpoint = "https://push.example/abc", P256dh = "p", Auth = "a", CreatedAt = Now,
        };
        await store.UpsertPushSubscriptionAsync(subscription, default);
        await store.UpsertPushSubscriptionAsync(new PushSubscription
        {
            Id = Guid.NewGuid(), Login = "alice", Endpoint = "https://push.example/abc", P256dh = "p2", Auth = "a2", CreatedAt = Now,
        }, default);
        var listed = (await store.ListPushSubscriptionsAsync(default)).Single();
        (listed.Id, listed.P256dh).ShouldBe((subscription.Id, "p2"));
        await store.RecordPushResultAsync(listed.Id, ok: false, gone: false, Now, default);
        (await store.ListPushSubscriptionsAsync(default)).Single().Failures.ShouldBe(1);
        await store.RecordPushResultAsync(listed.Id, ok: false, gone: true, Now, default);
        (await store.ListPushSubscriptionsAsync(default)).ShouldBeEmpty();

        var assembly = db.GetService<IMigrationsAssembly>();
        var id = assembly.Migrations.Keys.Single(key => key.EndsWith("_AddTeamHomeIdentity", StringComparison.Ordinal));
        var down = assembly.CreateMigration(assembly.Migrations[id], db.Database.ProviderName!).DownOperations;
        down.OfType<DropTableOperation>().Select(o => o.Name).Order().ShouldBe(["PushSubscriptions", "TeamMemberships", "Teams"]);
        down.OfType<DropColumnOperation>().Select(o => $"{o.Table}.{o.Name}").Order().ShouldBe([
            "AgentTasks.OwnerLogin", "Cards.CreatedByLogin", "Cards.OwnerLogin", "Users.DisplayName", "Users.IdentitySource",
            "Users.IsOperator", "Users.LastSeenAt",
        ]);
    }

    [Test]
    public async Task Person_settings_keep_the_setup_dismissal_per_person_and_push_is_found_in_any_case()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString));
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain(id => id.EndsWith("_TeamHomeSetupChecklist", StringComparison.Ordinal));

        var columns = await db.Database.SqlQueryRaw<string>("""
            SELECT column_name || ':' || data_type || ':' || is_nullable AS "Value"
            FROM information_schema.columns
            WHERE table_schema = current_schema() AND table_name = 'PersonSettings'
            """).ToListAsync();
        columns.Order().ShouldBe([
            "Login:character varying:NO", "SetupDismissedAt:timestamp with time zone:YES", "UpdatedAt:timestamp with time zone:NO",
        ]);

        var store = new TeamHomeStore(db);
        (await store.FindPersonSettingAsync("Dana", default)).ShouldBeNull();
        var dismissed = await store.SetSetupDismissedAsync("Dana", Now, Now, default);
        dismissed.Login.ShouldBe("dana");
        dismissed.SetupDismissedAt.ShouldBe(Now);
        (await store.FindPersonSettingAsync("DANA", default))!.SetupDismissedAt.ShouldBe(Now);
        (await store.FindPersonSettingAsync("erin", default)).ShouldBeNull();
        await store.SetSetupDismissedAsync("dana", null, Now.AddHours(1), default);
        var shown = await store.FindPersonSettingAsync("dana", default);
        shown!.SetupDismissedAt.ShouldBeNull();
        shown.UpdatedAt.ShouldBe(Now.AddHours(1));
        (await db.Set<PersonSetting>().CountAsync()).ShouldBe(1);

        (await store.HasPushSubscriptionAsync("dana", default)).ShouldBeFalse();
        await store.UpsertPushSubscriptionAsync(new PushSubscription
        {
            Id = Guid.NewGuid(), Login = "Dana", Endpoint = "https://push.example/dana", P256dh = "p", Auth = "a", CreatedAt = Now,
        }, default);
        (await store.HasPushSubscriptionAsync("DANA", default)).ShouldBeTrue();
        (await store.HasPushSubscriptionAsync("erin", default)).ShouldBeFalse();

        var assembly = db.GetService<IMigrationsAssembly>();
        var id = assembly.Migrations.Keys.Single(key => key.EndsWith("_TeamHomeSetupChecklist", StringComparison.Ordinal));
        var down = assembly.CreateMigration(assembly.Migrations[id], db.Database.ProviderName!).DownOperations;
        down.OfType<DropTableOperation>().Select(o => o.Name).ShouldBe(["PersonSettings"]);
    }
}
