using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.Agents;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2685 S2: an ordinary manual Start on a standing agent whose current conversation is held
/// NativeSessionMissing opens a new conversation on the same agent record. Never-attempted Pending
/// input moves in order; unconfirmed input stays on the old conversation untouched.
/// </summary>
[Category("Integration")]
[NotInParallel]
public class C2685NativeMissingStartTests
{
    private static readonly DateTime Stamp = new(2025, 10, 25, 4, 56, 35, DateTimeKind.Utc);

    [Test]
    [Arguments("plain")]
    [Arguments("fresh")]
    public async Task C2685_NativeMissingStart(string shape)
    {
        var fresh = shape == "fresh";
        var alerts = new RecordingAlerts();
        var c = new FakeAgentProtocolAdapter();
        var spare = new FakeAgentProtocolAdapter();
        await using var f = new StandingRecoveryFixture(s => s.AddSingleton<IAlertService>(alerts), c, spare);
        await f.SeedAsync(held: true);

        var uncertain = Row(f.B.Id, 515, "C2685 uncertain 515");
        uncertain.Origin = QueuedMessageOrigin.System; uncertain.Status = QueuedMessageStatus.Sent;
        uncertain.DeliveryAttempts = 1; uncertain.LastDeliveryBaselineSequence = 0;
        uncertain.LastDeliveryStartedAt = Stamp; uncertain.SentAt = Stamp;
        // PostgreSQL uuid order equals ordinal "D" order; the smallest id goes to the highest sequence.
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() }.OrderBy(g => g.ToString("D"), StringComparer.Ordinal).ToArray();
        var r662 = Row(f.B.Id, 662, "C2685 pending 662", ids[0]);
        var r524 = Row(f.B.Id, 524, "C2685 pending 524", ids[1]);
        var r523 = Row(f.B.Id, 523, "C2685 pending 523", ids[2]);
        var attempted = Row(f.B.Id, 600, "C2685 attempted 600");
        attempted.DeliveryAttempts = 1;
        var rules = Row(f.B.Id, 700, "C2685 rules 700");
        rules.RulesRefreshKey = "c2685-rules";
        var stays = fresh ? new[] { uncertain, attempted, rules } : new[] { uncertain };
        var snapshots = new Dictionary<Guid, string>();
        await using (var db = f.Db())
        {
            var agent = (await db.Agents.FindAsync(f.Agent.Id))!;
            agent.AlwaysOn = true; agent.Status = AgentStatus.Failed;
            var b = (await db.AgentSessions.FindAsync(f.B.Id))!;
            b.Status = SessionStatus.Failed; b.RestartFailureKind = RestartFailureKind.ContinuityUnavailable;
            db.SessionQueuedMessages.Add(uncertain);
            db.SessionQueuedMessages.AddRange(r662, r524, r523);
            if (fresh) db.SessionQueuedMessages.AddRange(attempted, rules);
            await db.SaveChangesAsync();
            foreach (var row in stays) snapshots[row.Id] = await SnapshotAsync(db, row.Id);
        }

        // 1. The Start is accepted.
        var detail = await f.StartAsync(fresh ? new(Fresh: true) : new());
        await f.IdleAsync();

        // 2. Same agent, new pointer C.
        detail.Id.ShouldBe(f.Agent.Id);
        var cId = Guid.Parse(detail.PersistentSessionId!);
        cId.ShouldNotBe(f.A.Id); cId.ShouldNotBe(f.B.Id);
        await using (var verify = f.Db())
            (await verify.Agents.CountAsync(a => a.WorkingDirectory == f.Root)).ShouldBe(1);
        c.StartedSessionId.ShouldBe(cId);
        c.StartedArgs.ShouldNotContain("--resume");

        await using var check = f.Db();
        // 3. The hold is cleared.
        var state = (await check.AgentSupervisionStates.FindAsync(f.Agent.Id))!;
        state.ContinuityHeldAt.ShouldBeNull(); state.ContinuitySessionId.ShouldBeNull(); state.ContinuityReason.ShouldBeNull();

        // 4. Left-behind rows are byte-identical on B and never typed.
        foreach (var row in stays) (await SnapshotAsync(check, row.Id)).ShouldBe(snapshots[row.Id], row.Body);
        c.Inputs.ShouldNotContain(i => i.Contains(uncertain.Body));
        spare.Inputs.ShouldNotContain(i => i.Contains(uncertain.Body));

        // 5. Moved rows keep source order on C.
        var onC = await check.SessionQueuedMessages.Where(m => m.AgentSessionId == cId && m.RulesRefreshKey == null)
            .OrderBy(m => m.Sequence).ToListAsync();
        onC.Select(m => m.Id).ShouldBe([r523.Id, r524.Id, r662.Id]);
        onC.Select(m => m.Body).ShouldBe([r523.Body, r524.Body, r662.Body]);
        var movedIds = new[] { r523.Id, r524.Id, r662.Id };
        (await check.SessionQueuedMessages.CountAsync(m => movedIds.Contains(m.Id))).ShouldBe(3);
        (await check.SessionQueuedMessages.CountAsync(m => m.AgentSessionId == f.B.Id && movedIds.Contains(m.Id))).ShouldBe(0);

        // 6. The notice names what happened and what stayed.
        var notice = Notice(detail);
        notice.ShouldNotBeNull();
        notice.ShouldContain(cId.ToString("D")); notice.ShouldContain(f.B.Id.ToString("D"));
        notice.ShouldContain("NativeSessionMissing"); notice.ShouldContain("Moved 3");
        notice.ShouldContain(uncertain.Id.ToString("D"));
        if (fresh) notice.ShouldContain(attempted.Id.ToString("D"));

        // 7. One StandingFreshSelected incident carries the notice.
        var incident = await check.AgentIncidents.SingleAsync(i => i.AgentId == f.Agent.Id && i.Kind == AgentIncidentKind.StandingFreshSelected);
        incident.SessionId.ShouldBe(cId);
        incident.Message.ShouldStartWith($"Accepted explicit fresh conversation: {f.B.Id:D} -> {cId:D}; launch queued.");
        incident.Message.ShouldContain(notice);
        incident.Severity.ShouldBe(AlertSeverity.Info);

        // 8. Exactly one owner alert.
        var raised = alerts.Raised.Where(a => a.Source == "agent-control").ToList();
        raised.Count.ShouldBe(1);
        raised[0].Severity.ShouldBe(AlertSeverity.Warning);
        raised[0].Title.ShouldBe("StandingNativeMissingNewConversation");
        raised[0].DedupKey.ShouldBe($"agent-control:native-missing:{f.Agent.Id:N}:{incident.Id:N}");
        raised[0].Detail.ShouldBe(notice);
        raised[0].AgentId.ShouldBe(f.Agent.Id);
        raised[0].SessionId.ShouldBe(cId);

        // 9. A replayed Start writes and raises nothing.
        var sessions = await check.AgentSessions.CountAsync(s => s.StandingAgentId == f.Agent.Id);
        var incidents = await check.AgentIncidents.CountAsync(i => i.AgentId == f.Agent.Id);
        var replay = await f.StartAsync(new());
        await f.IdleAsync();
        Notice(replay).ShouldBeNull();
        await using var after = f.Db();
        (await after.AgentSessions.CountAsync(s => s.StandingAgentId == f.Agent.Id)).ShouldBe(sessions);
        (await after.AgentIncidents.CountAsync(i => i.AgentId == f.Agent.Id)).ShouldBe(incidents);
        alerts.Raised.Count(a => a.Source == "agent-control").ShouldBe(1);
        spare.Started.ShouldBeFalse();
    }

    [Test]
    public async Task C2685_OnlyNativeMissingLifts()
    {
        var cases = new (int Case, bool Held, Func<StandingRecoveryFixture, AppDbContext, Task>? Mutate, bool Fresh, bool Automatic, string Code)[]
        {
            (1, false, null, true, false, "standing_resume_delivery_pending"),
            (2, true, async (f, db) => (await db.AgentSupervisionStates.FindAsync(f.Agent.Id))!.ContinuitySessionId = f.A.Id, true, false, "standing_resume_delivery_pending"),
            (3, true, async (f, db) => (await db.AgentSupervisionStates.FindAsync(f.Agent.Id))!.ContinuitySessionId = f.A.Id, false, false, StandingContinuityState.HeldCode),
            (4, true, async (f, db) => (await db.AgentSupervisionStates.FindAsync(f.Agent.Id))!.ContinuityReason = StandingContinuityReason.RepeatedResumeFailure, true, false, "standing_resume_delivery_pending"),
            (5, true, null, false, true, StandingContinuityState.HeldCode),
        };
        foreach (var item in cases)
        {
            var alerts = new RecordingAlerts();
            var adapter = new FakeAgentProtocolAdapter();
            await using var f = new StandingRecoveryFixture(s => s.AddSingleton<IAlertService>(alerts), adapter);
            await f.SeedAsync(held: item.Held);
            var uncertain = Row(f.B.Id, 515, $"C2685 case {item.Case} uncertain");
            uncertain.Origin = QueuedMessageOrigin.System; uncertain.Status = QueuedMessageStatus.Sent;
            uncertain.DeliveryAttempts = 1; uncertain.LastDeliveryBaselineSequence = 0;
            uncertain.LastDeliveryStartedAt = Stamp; uncertain.SentAt = Stamp;
            string before;
            (DateTime? At, Guid? Session, StandingContinuityReason? Reason) hold;
            await using (var db = f.Db())
            {
                db.SessionQueuedMessages.Add(uncertain);
                if (item.Mutate is not null) await item.Mutate(f, db);
                await db.SaveChangesAsync();
                before = await SnapshotAsync(db, uncertain.Id);
                hold = await HoldAsync(db, f.Agent.Id);
            }

            var error = await Should.ThrowAsync<ConflictException>(
                () => f.StartAsync(item.Fresh ? new(Fresh: true) : new(), item.Automatic), $"case {item.Case}");
            error.Code.ShouldBe(item.Code, $"case {item.Case}");

            await using var verify = f.Db();
            (await verify.AgentSessions.CountAsync(s => s.StandingAgentId == f.Agent.Id)).ShouldBe(2, $"case {item.Case}");
            (await verify.Agents.FindAsync(f.Agent.Id))!.PersistentSessionId.ShouldBe(f.B.Id.ToString("D"), $"case {item.Case}");
            (await HoldAsync(verify, f.Agent.Id)).ShouldBe(hold, $"case {item.Case}");
            (await SnapshotAsync(verify, uncertain.Id)).ShouldBe(before, $"case {item.Case}");
            alerts.Raised.Count(a => a.Source == "agent-control").ShouldBe(0, $"case {item.Case}");
            adapter.Started.ShouldBeFalse($"case {item.Case}");
        }
    }

    [Test]
    public async Task C2685_NativeMissingCardRefuses()
    {
        var alerts = new RecordingAlerts();
        var adapter = new FakeAgentProtocolAdapter();
        await using var f = new StandingRecoveryFixture(s => s.AddSingleton<IAlertService>(alerts), adapter);
        await f.SeedAsync(held: true);
        var (cardId, readyColumnId) = await SeedQueuedCardAsync(f);

        Exception? error = null;
        try { await f.StartAsync(new()); }
        catch (Exception ex) { error = ex; }

        await using var verify = f.Db();
        // 1. Spawn was never entered.
        var spawnEntries = (await verify.Cards.FindAsync(cardId))!.BoardColumnId == readyColumnId ? 0 : 1;
        spawnEntries.ShouldBe(0);
        // 2. Card work settles first.
        error.ShouldBeOfType<ConflictException>().Code.ShouldBe("standing_resume_card_work_pending");
        // 3. The hold is unchanged.
        var hold = await HoldAsync(verify, f.Agent.Id);
        hold.At.ShouldNotBeNull(); hold.Session.ShouldBe(f.B.Id); hold.Reason.ShouldBe(StandingContinuityReason.NativeSessionMissing);
        // 4. Nothing was created, launched or raised.
        (await verify.AgentSessions.CountAsync(s => s.StandingAgentId == f.Agent.Id)).ShouldBe(2);
        (await verify.Agents.FindAsync(f.Agent.Id))!.PersistentSessionId.ShouldBe(f.B.Id.ToString("D"));
        adapter.Started.ShouldBeFalse();
        alerts.Raised.Count(a => a.Source == "agent-control").ShouldBe(0);
    }

    private static SessionQueuedMessage Row(Guid session, long sequence, string body, Guid? id = null) => new()
    {
        Id = id ?? Guid.NewGuid(), AgentSessionId = session, Sequence = sequence, Body = body, CreatedAt = DateTime.UtcNow,
    };

    private static async Task<string> SnapshotAsync(AppDbContext db, Guid id)
    {
        var row = await db.SessionQueuedMessages.SingleAsync(m => m.Id == id);
        await db.Entry(row).ReloadAsync();
        return JsonSerializer.Serialize(db.Entry(row).CurrentValues.Properties
            .ToDictionary(p => p.Name, p => db.Entry(row).CurrentValues[p]));
    }

    private static async Task<(DateTime? At, Guid? Session, StandingContinuityReason? Reason)> HoldAsync(AppDbContext db, Guid agentId)
    {
        var state = await db.AgentSupervisionStates.AsNoTracking().SingleOrDefaultAsync(s => s.AgentId == agentId);
        return (state?.ContinuityHeldAt, state?.ContinuitySessionId, state?.ContinuityReason);
    }

    private static string? Notice(AgentDetailDto detail) =>
        JsonSerializer.SerializeToElement(detail).TryGetProperty("StartNotice", out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static async Task<(Guid CardId, Guid ReadyColumnId)> SeedQueuedCardAsync(StandingRecoveryFixture f)
    {
        await using var db = f.Db();
        var card = StandingSessionSelectionTests.SeedCard(db, f.Root);
        db.BoardColumns.Add(new BoardColumn { Id = Guid.NewGuid(), BoardId = card.BoardId, Name = "Doing", IsActive = true,
            ColumnOrder = 1, StateKey = "in-progress", CreatedAt = DateTime.UtcNow });
        card.AssignedAgentId = f.Agent.Id; card.AgentQueuePosition = 1;
        await db.SaveChangesAsync();
        return (card.Id, card.BoardColumnId);
    }

    private sealed class RecordingAlerts : IAlertService
    {
        private readonly List<AlertRaise> _raised = [];
        public IReadOnlyList<AlertRaise> Raised { get { lock (_raised) return _raised.ToList(); } }
        public Task RaiseAsync(AlertRaise alert, CancellationToken ct)
        {
            lock (_raised) _raised.Add(alert);
            return Task.CompletedTask;
        }
    }
}
