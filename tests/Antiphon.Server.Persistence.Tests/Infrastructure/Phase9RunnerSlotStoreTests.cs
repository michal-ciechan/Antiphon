using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9RunnerSlotStoreTests
{
    private static readonly DateTime At = DateTime.UnixEpoch.AddDays(1);

    [Test]
    public async Task Intent_reads_filter_pending_markers_by_runner_session_and_local_custody()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        var direct = Intent(session.Id, "pending:server2", 0);
        var orphan = Intent(session.Id, "pending:orphan:server2", 1);
        var kill = Intent(session.Id, "pending:kill-generation:server2:42", 2);
        var local = Intent(session.Id, $"pending:custody-release:{PhoneHomeProtocol.LocalRunnerId}:1/{Guid.NewGuid():D}/2", 3);
        var other = Intent(session.Id, "pending:server3", 4);
        var settled = Intent(session.Id, "reconciled", 5);
        var notIntent = Intent(session.Id, "pending:server2", 6);
        notIntent.Kind = AgentIncidentKind.RunnerSlotForceReleased;
        await using (var seed = new AppDbContext(options))
        {
            seed.AgentSessions.Add(session);
            seed.AgentIncidents.AddRange(direct, orphan, kill, local, other, settled, notIntent);
            await seed.SaveChangesAsync();
        }

        await using var db = new AppDbContext(options);
        var store = new RunnerSlotStore(db);
        (await store.ListPendingAsync(false, default)).Select(i => i.Id).ShouldBe([direct.Id, orphan.Id, kill.Id, local.Id, other.Id]);
        (await store.ListPendingAsync(true, default)).ShouldHaveSingleItem().Id.ShouldBe(local.Id);
        var filter = new RunnerSlotPendingRunnerFilter("pending:server2", "pending:orphan:server2", "pending:kill-generation:server2:",
            "pending:custody-release:server2:");
        var page = await store.ListPendingPageAsync(filter, session.Id, null, 10, default);
        page.Select(i => i.IntentId).ShouldBe(new[] { direct.Id, orphan.Id, kill.Id }.OrderBy(id => id), ignoreOrder: false);
        var ordered = page.Select(i => i.IntentId).ToList();
        (await store.ListPendingPageAsync(filter, null, ordered[0], 1, default)).ShouldHaveSingleItem().IntentId.ShouldBe(ordered[1]);
        (await store.ListPendingPageAsync(filter, Guid.NewGuid(), null, 10, default)).ShouldBeEmpty();
        (await store.ListIntentStatesAsync([settled.Id, direct.Id], default))
            .ShouldBe([new RunnerSlotIntentState(direct.Id, session.Id, "pending:server2"), new RunnerSlotIntentState(settled.Id, session.Id, "reconciled")]);
        (await store.FindIntentAsync(settled.Id, default)).ShouldNotBeNull().FailureReason.ShouldBe("reconciled");
        (await store.FindIntentAsync(notIntent.Id, default)).ShouldBeNull("only release intents are intents");
        (await store.FindObligationAsync(session.Id, "pending:server2", null, default)).ShouldBe(direct.Id);
        (await store.FindObligationAsync(session.Id, null, $"custody-release:{PhoneHomeProtocol.LocalRunnerId}:1/", default)).ShouldBe(local.Id);
        (await store.FindObligationAsync(Guid.NewGuid(), "pending:server2", null, default)).ShouldBeNull();
        db.ChangeTracker.Entries().ShouldBeEmpty("the intent reads are untracked");
    }

    [Test]
    public async Task Marks_claims_locks_and_the_audit_reads_write_and_hold_as_the_service_expects()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        var direct = Intent(session.Id, "pending:server2", 0);
        var swept = Intent(session.Id, "pending:orphan:server2", 1);
        var lockable = Intent(session.Id, "pending:kill-generation:server2:7", 2);
        var settled = Intent(session.Id, "failed:refused", 3);
        var agent = new Agent
        {
            Id = Guid.NewGuid(), Name = "slot" + Guid.NewGuid().ToString("N")[..6], Slug = "slot" + Guid.NewGuid().ToString("N")[..6],
            PersistentSessionId = session.Id.ToString("D"),
        };
        await using (var seed = new AppDbContext(options))
        {
            seed.AgentSessions.Add(session);
            seed.Agents.Add(agent);
            seed.AgentIncidents.AddRange(direct, swept, lockable, settled);
            await seed.SaveChangesAsync();
        }

        await using var db = new AppDbContext(options);
        var store = new RunnerSlotStore(db);
        (await store.MarkPendingAsync(settled.Id, "failed:again", default)).ShouldBe(0, "a settled intent is never re-marked");
        (await store.ClaimPendingAsync(session.Id, "pending:server2", "pending:orphan:server2", default)).ShouldBe(2);
        (await store.FindPointerAgentIdAsync(session.Id.ToString("D"), default)).ShouldBe(agent.Id);
        var tracked = (await store.FindSessionAsync(session.Id, default)).ShouldNotBeNull();
        db.Entry(tracked).State.ShouldBe(EntityState.Unchanged, "the audited session is tracked");
        (await store.FindExecutionAsync(Guid.NewGuid(), session.Id, At, default)).ShouldBeNull();
        (await store.LoadDesktopAsync([session.Id], default))[session.Id].Live.ShouldBeTrue();

        var work = new EfUnitOfWork(db);
        await using (var transaction = await work.BeginAsync(default, joinExisting: false))
        {
            await store.LockObligationAsync("runner-slot-release:phase9", default);
            (await store.LockIntentAsync(lockable.Id, default)).ShouldNotBeNull().FailureReason.ShouldBe("pending:kill-generation:server2:7");
            await using (var other = new AppDbContext(options))
            await using (var otherTransaction = await new EfUnitOfWork(other).BeginAsync(default, joinExisting: false))
                (await new RunnerSlotStore(other).LockIntentAsync(lockable.Id, default)).ShouldBeNull("SKIP LOCKED passes over a held intent");
            (await store.MarkPendingAsync(lockable.Id, "reconciled", default)).ShouldBe(1);
            await transaction.CommitAsync(default);
        }

        await using var verify = new AppDbContext(options);
        (await verify.AgentIncidents.AsNoTracking().Where(i => i.SessionId == session.Id).OrderBy(i => i.CreatedAt)
                .Select(i => i.FailureReason).ToListAsync())
            .ShouldBe(["reconciled", "reconciled", "reconciled", "failed:refused"]);
    }

    private static AgentIncident Intent(Guid sessionId, string failureReason, int order) => new()
    {
        Id = Guid.NewGuid(), SessionId = sessionId, Kind = AgentIncidentKind.RunnerSlotReleaseIntent, Severity = AlertSeverity.Warning,
        Message = "phase9", FailureReason = failureReason, CreatedAt = At.AddMinutes(order),
    };
}
