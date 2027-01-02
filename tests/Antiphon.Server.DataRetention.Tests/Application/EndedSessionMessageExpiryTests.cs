using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2941: rows Antiphon wrote for a session that ended long ago and that nothing open can bring back. The rule is off
/// unless its own setting is above zero; the sweep's dry run reports the rows either way.
/// </summary>
[Category("Integration")]
[NotInParallel]
public sealed class EndedSessionMessageExpiryTests
{
    private static readonly TimeSpan Aged = TimeSpan.FromDays(8);

    /// <summary>
    /// Each case is a session of its own, so one that is spared cannot spare another. mutation: drop any one condition of
    /// <c>AgedQueueRowQueries.OfEndedSessions</c> or <c>MayCancelOfEndedSession</c>. red: that case is canceled.
    /// </summary>
    [Test]
    [Timeout(180_000)]
    [Arguments(0)]
    [Arguments(1)]
    public async Task Only_rows_nothing_can_deliver_any_more_are_canceled_and_only_when_the_rule_is_on(int days, CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var scans = new C0747QueueRowExpiryTests.ScanCounter();
        await using var h = await C0747QueueRowExpiryTests.CreateHarnessAsync(schema.ConnectionString, scans,
            v => v.EndedSessionMessageExpiryDays = days);
        var cohort = await SeedCohortAsync(h, ct);

        await C0747QueueRowExpiryTests.RunHostedPassAsync(h, scans);

        foreach (var (name, id) in cohort)
            (await StatusAsync(h, id, ct)).ShouldBe(
                days > 0 && Canceled.Contains(name) ? QueuedMessageStatus.Canceled : QueuedMessageStatus.Pending, name);
        h.Adapter.Inputs.ShouldBeEmpty("expiry never types");
    }

    /// <summary>mutation: leave the listed rows out of the scan, or cancel on a dry run. red: the counts differ or a row changes.</summary>
    [Test]
    [Timeout(180_000)]
    public async Task The_dry_run_reports_what_would_go_and_what_stays_for_a_person(CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var h = await C0747QueueRowExpiryTests.CreateHarnessAsync(schema.ConnectionString, new C0747QueueRowExpiryTests.ScanCounter());
        var cohort = await SeedCohortAsync(h, ct);

        var report = await C0747QueueRowExpiryTests.NewSweep(h).SweepAsync(apply: false, olderThanDays: null, ct, endedSessions: true);

        report.EndedSessionRows.Outcomes.ShouldBe(new Dictionary<string, int>
        {
            ["WouldCancel"] = Canceled.Length, ["ListedOnly"] = Listed.Length, ["TypedPending"] = 1,
        }, ignoreOrder: true);
        foreach (var (name, id) in cohort)
            (await StatusAsync(h, id, ct)).ShouldBe(QueuedMessageStatus.Pending, name);
    }

    /// <summary>mutation: cancel the selected ids without running the rule again. red: a session that came back loses its row.</summary>
    [Test]
    [Timeout(180_000)]
    [Arguments("resumed")]
    [Arguments("given-work")]
    public async Task A_session_that_comes_back_while_the_lock_is_waited_for_keeps_its_row(string arm, CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var h = await C0747QueueRowExpiryTests.CreateHarnessAsync(schema.ConnectionString, new C0747QueueRowExpiryTests.ScanCounter());
        var session = await EndedSessionAsync(h, ct);
        var row = await RowAsync(h, session, ct);
        h.Queue.BeforeAgedExpiryRecheck = async (_, token) =>
        {
            await using var race = h.CreateObserverContext();
            if (arm == "resumed")
                await race.AgentSessions.Where(s => s.Id == session)
                    .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SessionStatus.Running).SetProperty(s => s.EndedAt, (DateTime?)null), token);
            else
                await AddTaskAsync(race, AgentTaskStatus.Queued, t => t.AgentSessionId = session, token);
        };

        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(h.ConnectionString));
        var result = await new AgedQueueRowExpiry(new AgedQueueRowExpiryStore(db), h.Queue, AgedQueueRowRule.SessionEnded)
            .ExpireAsync(DateTime.UtcNow.AddDays(-7), apply: true, lockWait: null, ct);

        result.Outcomes.ShouldBe(new Dictionary<string, int> { ["Changed"] = 1 }, ignoreOrder: true);
        (await StatusAsync(h, row, ct)).ShouldBe(QueuedMessageStatus.Pending);
    }

    private static readonly string[] Canceled =
        ["delegation", "check", "system", "supervision", "failed-session", "ended-task", "closed-note"];

    private static readonly string[] Listed = ["person", "channel", "schedule", "mention", "rules-read"];

    private static async Task<Dictionary<string, Guid>> SeedCohortAsync(BridgeQueueHarness h, CancellationToken ct)
    {
        var cohort = new Dictionary<string, Guid>();
        foreach (var (name, origin) in new[]
                 {
                     ("delegation", QueuedMessageOrigin.Delegation), ("check", QueuedMessageOrigin.Check),
                     ("system", QueuedMessageOrigin.System), ("supervision", QueuedMessageOrigin.Supervision),
                     ("person", QueuedMessageOrigin.Ui), ("channel", QueuedMessageOrigin.Channel),
                     ("schedule", QueuedMessageOrigin.Scheduled), ("mention", QueuedMessageOrigin.Mention),
                 })
            await AddAsync(name, row: r => r.Origin = origin);
        await AddAsync("rules-read", row: r => r.RulesRefreshKey = Guid.NewGuid().ToString("N"));
        await AddAsync("failed-session", s => s.Status = SessionStatus.Failed);
        await AddAsync("typed", row: r => r.DeliveryAttempts = 1);
        await AddAsync("young-row", row: r => r.CreatedAt = DateTime.UtcNow.AddDays(-6));
        await AddAsync("capacity-wait", row: r => r.CapacityWaitId = Guid.NewGuid());
        await AddAsync("running-session", s => { s.Status = SessionStatus.Running; s.EndedAt = null; });
        await AddAsync("lately-ended", s => s.EndedAt = DateTime.UtcNow.AddDays(-6));
        await AddAsync("unknown-end", s => s.EndedAt = null);

        var persistent = await EndedSessionAsync(h, ct);
        cohort["persistent-session"] = await RowAsync(h, persistent, ct);
        var standing = await EndedSessionAsync(h, ct);
        cohort["standing-agent"] = await RowAsync(h, standing, ct);
        await using (var db = h.CreateObserverContext())
        {
            var agent = new Agent { Id = Guid.NewGuid(), Name = "ended-session-agent", PersistentSessionId = persistent.ToString("D") };
            db.Agents.Add(agent);
            await db.SaveChangesAsync(ct);
            await db.AgentSessions.Where(s => s.Id == standing)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.StandingAgentId, (Guid?)agent.Id), ct);

            foreach (var status in new[] { AgentTaskStatus.Queued, AgentTaskStatus.Dispatched, AgentTaskStatus.Working, AgentTaskStatus.Blocked })
            {
                var worker = await EndedSessionAsync(h, ct);
                await AddTaskAsync(db, status, t => t.AgentSessionId = worker, ct);
                cohort[$"runs-{status}"] = await RowAsync(h, worker, ct);
            }

            var parent = await EndedSessionAsync(h, ct);
            await AddTaskAsync(db, AgentTaskStatus.Blocked, t => t.ParentSessionId = parent, ct);
            cohort["parent-of-blocked"] = await RowAsync(h, parent, ct);
            var open = await AddTaskAsync(db, AgentTaskStatus.Working, _ => { }, ct);
            await AddAsync("open-source-task", row: r => r.SourceTaskId = open);
            await AddAsync("open-execution-task", row: r => r.ExecutionTaskId = open);
            var ended = await AddTaskAsync(db, AgentTaskStatus.Succeeded, _ => { }, ct);
            await AddAsync("ended-task", row: r => r.SourceTaskId = ended);
        }

        await AddWithNoteAsync("open-note", n => n.State = LandNotificationState.AwaitingReceipt);
        await AddWithNoteAsync("provider-wait-note", n =>
        {
            n.Kind = LandNotificationKind.ProviderInputWait;
            n.State = LandNotificationState.NotRequired;
        });
        await AddWithNoteAsync("closed-note", n => n.State = LandNotificationState.LegacyUnverified);
        return cohort;

        async Task AddAsync(string name, Action<AgentSession>? session = null, Action<SessionQueuedMessage>? row = null) =>
            cohort[name] = await RowAsync(h, await EndedSessionAsync(h, ct, session), ct, row);

        async Task AddWithNoteAsync(string name, Action<AgentTaskLandNotification> shape)
        {
            var session = await EndedSessionAsync(h, ct);
            var id = await RowAsync(h, session, ct);
            await using var db = h.CreateObserverContext();
            var note = await LandReceiptFixture.SeedAsync(db, session);
            await db.AgentTasks.Where(t => t.Id == note.TaskId)
                .ExecuteUpdateAsync(u => u.SetProperty(t => t.Status, AgentTaskStatus.Succeeded), ct);
            note.QueueMessageId = id;
            shape(note);
            await db.SaveChangesAsync(ct);
            cohort[name] = id;
        }
    }

    private static async Task<Guid> EndedSessionAsync(BridgeQueueHarness h, CancellationToken ct, Action<AgentSession>? shape = null)
    {
        var id = await C0747QueueRowExpiryTests.AddStoppedCallerAsync(h, ct);
        await using var db = h.CreateObserverContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == id, ct);
        session.EndedAt = DateTime.UtcNow - Aged;
        session.StandingAgentId = null;
        shape?.Invoke(session);
        await db.SaveChangesAsync(ct);
        return id;
    }

    private static async Task<Guid> RowAsync(BridgeQueueHarness h, Guid session, CancellationToken ct, Action<SessionQueuedMessage>? shape = null) =>
        (await C0747QueueRowExpiryTests.SeedRowAsync(h, session, QueuedMessageOrigin.System, null, Aged, ct, shape)).Id;

    private static async Task<Guid> AddTaskAsync(AppDbContext db, AgentTaskStatus status, Action<AgentTask> shape, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        var task = new AgentTask
        {
            Id = id, RootTaskId = id, Title = "Ended session", Goal = "ended session fixture", WorkingDirectory = Path.GetTempPath(),
            Status = status, ReplyTo = AgentTaskReplyTo.Session, CreatedAt = DateTime.UtcNow - Aged,
        };
        shape(task);
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync(ct);
        return id;
    }

    private static async Task<QueuedMessageStatus> StatusAsync(BridgeQueueHarness h, Guid id, CancellationToken ct)
    {
        await using var db = h.CreateObserverContext();
        return await db.SessionQueuedMessages.Where(m => m.Id == id).Select(m => m.Status).SingleAsync(ct);
    }
}
