using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Migrations.Tests;

/// <summary>
/// The host-load poll reads only pending events, so the migration must leave pending exactly the load events without an
/// observed row, and an insert from a build that does not know the column must be pending too.
/// </summary>
[Category("Integration")]
[MigrationTarget(Target, needsPredecessor: true)]
public sealed class HostLoadPendingEventsMigrationTests
{
    private const string Target = "20261226000438_HostLoadPendingEvents";
    private static readonly DateTime At = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Up_keeps_only_unobserved_load_events_pending(CancellationToken ct)
    {
        await using var schema = await MigrationDatabase.ClonePredecessorAsync(Target, ct);
        await using var db = MigrationDatabase.Open(schema.ConnectionString);
        var taskId = Guid.NewGuid();
        AgentTaskEvent Event(int? attempt) => new()
        {
            Id = Guid.NewGuid(), AgentTaskId = taskId, Type = AgentTaskEventType.Warning, Detail = "x", At = At, LoadAttempt = attempt,
        };
        var observed = Event(1);
        var open = Event(2);
        var historical = Event(null);
        await MigrationDatabase.InsertAsync(db, ct,
            new AgentTask { Id = taskId, RootTaskId = taskId, Title = "t", Goal = "g", CreatedAt = At },
            observed, open, historical, new HostLoadObservedEvent { EventId = observed.Id, ObservedAt = At });

        await db.Database.MigrateAsync(Target, ct);

        var added = Event(1);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "AgentTaskEvents" ("Id", "AgentTaskId", "Type", "Detail", "At", "IsLandTerminal", "LoadAttempt")
            VALUES ({added.Id}, {taskId}, {(int)added.Type}, 'x', {At}, FALSE, 1)
            """, ct);
        await using var read = MigrationDatabase.Open(schema.ConnectionString);
        var pending = await read.AgentTaskEvents.AsNoTracking().ToDictionaryAsync(e => e.Id, e => e.LoadObservationPending, ct);
        pending.ShouldBe(new Dictionary<Guid, bool>
        {
            [observed.Id] = false, [open.Id] = true, [historical.Id] = false, [added.Id] = true,
        }, ignoreOrder: true);
    }
}
