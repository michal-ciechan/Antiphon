using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9StandingBootAttentionStoreTests
{
    private const string Prefix = StandingBootReceiptKey.Prefix;

    [Test]
    public async Task Bulk_reads_keep_the_standing_pointer_live_open_task_and_receipt_filters()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var at = DateTime.UnixEpoch.AddDays(1);
        var live = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, at);
        var stopped = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Stopped, at);
        var other = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, at);
        var standing = Agent("standing", alwaysOn: true, live.Id);
        var sharer = Agent("sharer", alwaysOn: false, live.Id);
        var lone = Agent("lone", alwaysOn: false, other.Id);
        db.AgentSessions.AddRange(live, stopped, other);
        db.Agents.AddRange(standing, sharer, lone);
        db.AgentTasks.AddRange(
            Phase9Rows.Task(at, live.Id, status: AgentTaskStatus.Working),
            Phase9Rows.Task(at, live.Id, status: AgentTaskStatus.Queued),
            Phase9Rows.Task(at, other.Id, status: AgentTaskStatus.Succeeded));
        var receipt = Incident(standing.Id, live.Id, AgentIncidentKind.LivenessProbeFailed, Prefix + "g=1;", at);
        db.AgentIncidents.AddRange(
            receipt,
            Incident(standing.Id, live.Id, AgentIncidentKind.LivenessProbeFailed, "bootSeq=3", at),
            Incident(standing.Id, live.Id, AgentIncidentKind.Crash, Prefix + "g=2;", at),
            Incident(standing.Id, stopped.Id, AgentIncidentKind.LivenessProbeFailed, Prefix + "g=3;", at));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var store = new StandingBootAttentionStore(db);
        (await store.ListStandingPointersAsync(default)).Select(p => p.Id)
            .ShouldBe([standing.Id, sharer.Id], ignoreOrder: true, "agents sharing an AlwaysOn pointer only");
        (await store.ListLiveSessionsAsync([live.Id, stopped.Id], default)).ShouldHaveSingleItem().Id.ShouldBe(live.Id);
        (await store.ListOpenTaskSessionIdsAsync([live.Id, other.Id], default)).ShouldBe([live.Id], "distinct, open only");
        (await store.ListReceiptsAsync([live.Id], default)).ShouldHaveSingleItem()
            .ShouldBe(new(receipt.Id, live.Id, receipt.FailureReason!), "prefixed LivenessProbeFailed rows only");
        (await store.ListReceiptsAsync([live.Id, stopped.Id], default)).Count
            .ShouldBe(2, "the caller names the sessions; liveness is not refiltered");
        (await store.ListLiveSessionsWithReceiptsAsync(default)).ShouldHaveSingleItem().Id.ShouldBe(live.Id);
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }

    private static Agent Agent(string name, bool alwaysOn, Guid sessionId) => new()
    {
        Id = Guid.NewGuid(), Name = name + Guid.NewGuid().ToString("N")[..6], Slug = name + Guid.NewGuid().ToString("N")[..6],
        AlwaysOn = alwaysOn, PersistentSessionId = sessionId.ToString("D"),
    };

    private static AgentIncident Incident(Guid agentId, Guid sessionId, AgentIncidentKind kind, string reason, DateTime at) => new()
    {
        Id = Guid.NewGuid(), AgentId = agentId, SessionId = sessionId, Kind = kind, Severity = AlertSeverity.Warning,
        Message = kind.ToString(), FailureReason = reason, CreatedAt = at,
    };
}
