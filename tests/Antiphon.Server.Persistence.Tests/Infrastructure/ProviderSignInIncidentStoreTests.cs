using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-1729 Phase 9: the EF <see cref="ProviderSignInIncidentStore"/> against Postgres: the newest episode incident,
/// the registry-Grok closing query, and a staged incident that only the caller's save commits.
/// </summary>
[Category("Integration")]
public sealed class ProviderSignInIncidentStoreTests
{
    [Test]
    public async Task Episode_reads_and_staged_incident_round_trip_through_Postgres()
    {
        // The closing query is global over sessions, so the test owns an isolated clone.
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        var at = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        await using (var db = new AppDbContext(options))
        {
            var store = new ProviderSignInIncidentStore(db);
            (await store.LatestEpisodeIncidentAtAsync("grok-home:x", CancellationToken.None)).ShouldBeNull();
            store.AddPending(Incident("grok-home:x", at.AddMinutes(-10)));
            store.AddPending(Incident("grok-home:x", at));
            store.AddPending(Incident("grok-home:other", at.AddMinutes(5)));
            (await store.LatestEpisodeIncidentAtAsync("grok-home:x", CancellationToken.None))
                .ShouldBeNull("a staged incident is not visible until the caller saves");
            await db.SaveChangesAsync();
        }

        await using (var db = new AppDbContext(options))
        {
            var store = new ProviderSignInIncidentStore(db);
            (await store.LatestEpisodeIncidentAtAsync("grok-home:x", CancellationToken.None)).ShouldBe(at);
            (await store.LatestEpisodeIncidentAtAsync("GROK-HOME:X", CancellationToken.None)).ShouldBeNull("ordinal key");

            db.AgentSessions.AddRange(
                Phase9Rows.Session(AgentKind.Grok, SessionStatus.Running, at.AddMinutes(-1)),
                Phase9Rows.Session(AgentKind.Grok, SessionStatus.Failed, at.AddMinutes(1)),
                Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, at.AddMinutes(1)));
            await db.SaveChangesAsync();
            (await store.RegistryGrokRunningSinceAsync(at, CancellationToken.None))
                .ShouldBeFalse("earlier, failed or non-Grok sessions do not close the episode");
            db.AgentSessions.Add(Phase9Rows.Session(AgentKind.Grok, SessionStatus.Running, at.AddMinutes(1)));
            await db.SaveChangesAsync();
            (await store.RegistryGrokRunningSinceAsync(at, CancellationToken.None)).ShouldBeTrue();
            (await db.AgentIncidents.CountAsync()).ShouldBe(3);
        }
    }

    private static AgentIncident Incident(string key, DateTime created) => new()
    {
        Id = Guid.NewGuid(),
        Kind = AgentIncidentKind.ProviderSignInRequired,
        Severity = AlertSeverity.Critical,
        Message = "sign in",
        FailureReason = key,
        CreatedAt = created,
    };
}
