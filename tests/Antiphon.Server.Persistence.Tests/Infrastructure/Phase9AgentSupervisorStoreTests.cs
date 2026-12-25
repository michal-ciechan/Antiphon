using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-1729 Phase 9, round (d) batch g01: the supervisor store's order, reload, savepoint and prune SQL.
/// </summary>
[Category("Integration")]
public sealed class Phase9AgentSupervisorStoreTests
{
    [Test]
    public async Task Always_on_order_reload_savepoint_and_prune_keep_the_service_sql()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var at = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        var older = Agent("older", at, alwaysOn: true);
        var newer = Agent("newer", at.AddMinutes(1), alwaysOn: true);
        var quiet = Agent("quiet", at.AddMinutes(-1), alwaysOn: false);
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Failed, at);
        older.PersistentSessionId = session.Id.ToString("D");
        db.AddRange(older, newer, quiet, session);
        var state = new AgentSupervisionState { AgentId = older.Id, ConsecutiveFailures = 1, UpdatedAt = at };
        db.AgentSupervisionStates.Add(state);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var store = new AgentSupervisorStore(db);
        var listed = await store.ListAlwaysOnAsync(default);
        listed.Select(a => a.Id).ShouldBe([older.Id, newer.Id]);

        await using (var other = new AppDbContext(options))
        {
            await other.AgentSupervisionStates.Where(s => s.AgentId == older.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(row => row.ConsecutiveFailures, 4));
        }

        (await store.GetOrCreateStateAsync(older.Id, at, default)).ConsecutiveFailures.ShouldBe(4);
        (await store.FindSessionAsync(session.Id, [SessionStatus.Failed], default))!.Id.ShouldBe(session.Id);
        (await store.FindSessionAsync(session.Id, [SessionStatus.Running], default)).ShouldBeNull();

        var tracked = await store.RequireStateAsync(older.Id, default);
        await using (var tx = await new EfUnitOfWork(db).BeginAsync(default))
        {
            store.CurrentTransactionSupportsSavepoints.ShouldBeTrue();
            await store.CreateSavepointAsync("c510_fresh_alert", default);
            tracked.ConsecutiveFailures = 9;
            store.AddIncident(Incident(older.Id, session.Id, AgentIncidentKind.Crash, null, at));
            await db.SaveChangesAsync();
            await store.RollbackToSavepointAsync("c510_fresh_alert", default);
            store.DetachAddedIncidents();
            await store.ReloadStateIfTrackedAsync(tracked, default);
            tracked.ConsecutiveFailures.ShouldBe(4);
            (await db.AgentIncidents.CountAsync(i => i.AgentId == older.Id)).ShouldBe(0);
            await tx.RollbackAsync(default);
        }

        var recent = new[]
        {
            Incident(older.Id, session.Id, AgentIncidentKind.Crash, null, at.AddHours(3)),
            Incident(older.Id, session.Id, AgentIncidentKind.Crash, null, at.AddHours(2)),
            Incident(older.Id, session.Id, AgentIncidentKind.Crash, null, at.AddHours(1)),
        };
        var stale = Incident(older.Id, session.Id, AgentIncidentKind.Crash, null, at.AddDays(-2));
        var standing = Incident(older.Id, session.Id, AgentIncidentKind.LivenessProbeFailed,
            StandingBootReceiptKey.Prefix + "g=1;", at.AddDays(-2));
        var pending = Incident(older.Id, session.Id, AgentIncidentKind.RunnerSlotReleaseIntent,
            RunnerSlotIntentMarkers.Pending + "runner", at.AddDays(-2));
        db.AgentIncidents.AddRange(recent[0], recent[1], recent[2], stale, standing, pending);
        await db.SaveChangesAsync();

        var removed = await store.PruneIncidentsAsync(retainAllStanding: true, protectedKeys: [], at, capPerAgent: 2, default);
        removed.ShouldBe(2);
        var left = await db.AgentIncidents.AsNoTracking().Where(i => i.AgentId == older.Id).Select(i => i.Id).ToListAsync();
        left.ShouldBe([recent[0].Id, recent[1].Id, standing.Id, pending.Id], ignoreOrder: true);
    }

    private static Agent Agent(string name, DateTime created, bool alwaysOn) => new()
    {
        Id = Guid.NewGuid(),
        Name = name + Guid.NewGuid().ToString("N")[..6],
        Slug = name + Guid.NewGuid().ToString("N")[..6],
        AlwaysOn = alwaysOn,
        CreatedAt = created,
    };

    private static AgentIncident Incident(Guid agentId, Guid sessionId, AgentIncidentKind kind, string? reason, DateTime at) => new()
    {
        Id = Guid.NewGuid(),
        AgentId = agentId,
        SessionId = sessionId,
        Kind = kind,
        Severity = AlertSeverity.Warning,
        Message = kind.ToString(),
        FailureReason = reason,
        CreatedAt = at,
    };
}
