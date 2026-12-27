using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

public partial class DelegationDispatchRecoveryBoundaryTests
{
    // The durable rows left by RemoveEphemeralAgentAsync when the session is still listed.
    private static async Task<(CurrentBrief Seed, BriefRunner Wire, FakeTimeProvider Clock)> TerminalSeatAsync(
        AppDbContext db, string connection, AgentTaskStatus status)
    {
        var seed = await SeedCurrentAsync(connection, "Return an unused seat.");
        var wire = new BriefRunner(connection);
        await wire.BindAsync(db, seed);
        var task = await db.AgentTasks.SingleAsync();
        task.Status = status;
        task.CompletedAt = seed.DispatchedAt.AddMinutes(11);
        PoolDelegateRelease.MarkIdleForJanitor(await db.Agents.SingleAsync(), task.CompletedAt.Value);
        await db.SaveChangesAsync();
        return (seed, wire, new FakeTimeProvider(task.CompletedAt.Value.AddMinutes(3)));
    }

    [Test]
    public async Task C2767_Unconfirmed_remote_stop_is_reconciled_after_restart(CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var (seed, wire, clock) = await TerminalSeatAsync(db, schema.ConnectionString, AgentTaskStatus.Failed);
        db.SessionQueuedMessages.Add(HealthyRow(seed, seed.Goal));
        await db.SaveChangesAsync(ct);
        wire.Runner.StopGeneration = (id, generation) =>
        {
            wire.Stops.Add((id, generation));
            if (wire.Stops.Count == 1)
                return new(id, false, KillGenerationOutcomes.ExitUnconfirmed, generation);
            wire.Runner.Sessions[0] = wire.Runner.Sessions[0] with { Status = "Exited", ExitCode = 0 };
            return new(id, true, KillGenerationOutcomes.Killed, generation);
        };
        await using (var host = wire.Open(clock))
            await host.ReleasePoolAsync();
        wire.Stops.ShouldBe([(seed.SessionId, seed.StartedAt)]);
        (await db.AgentSessions.AsNoTracking().SingleAsync()).Status.ShouldBe(SessionStatus.Stopping);
        await using var restarted = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var store = new RunnerSlotStore(restarted);
        var work = new EfUnitOfWork(restarted);
        async Task Reconcile() =>
            await RunnerSlotService.ReconcilePendingReleasesAsync(wire, store, work, ct, clock);
        await Reconcile();
        wire.Stops.Count.ShouldBe(1);
        clock.Advance(TimeSpan.FromMinutes(2));
        await Reconcile();
        await Reconcile();
        wire.Stops.ShouldBe([(seed.SessionId, seed.StartedAt), (seed.SessionId, seed.StartedAt)]);
        (await store.ListPendingAsync(false, ct)).ShouldBeEmpty();
        await using var next = wire.Open(clock);
        await wire.ReconcileAsync(next);
        (await db.AgentSessions.AsNoTracking().SingleAsync(ct)).Status.ShouldBe(SessionStatus.Stopped);
        wire.Runner.Kills.ShouldBe(0);
    }

    [Test]
    [Arguments(AgentTaskStatus.Failed)]
    [Arguments(AgentTaskStatus.Canceled)]
    public async Task C2767_Refused_stop_before_intent_is_retried_by_pool_sweep(AgentTaskStatus status, CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var (seed, wire, clock) = await TerminalSeatAsync(db, schema.ConnectionString, status);
        wire.Runner.Sessions[0] = wire.Runner.Sessions[0] with { TranscriptBound = true, TranscriptUnboundReason = null };
        wire.Runner.ReadTranscript = id => Task.FromResult(new SessionRunnerTranscriptDto(id, [], 0,
            AcceptedStartedAt: seed.StartedAt, Readiness: new("Ready", "binding", 0, 0)));
        wire.RefuseStop = true;
        await using (var host = wire.Open(clock))
            await host.ReleasePoolAsync();
        wire.Stops.ShouldBe([(seed.SessionId, seed.StartedAt)]);
        (await db.AgentSessions.AsNoTracking().SingleAsync(ct)).Status.ShouldBe(SessionStatus.Running);
        wire.RefuseStop = false;
        clock.Advance(TimeSpan.FromMinutes(1));
        await using var restarted = wire.Open(clock);
        await restarted.ReleasePoolAsync();
        await restarted.ReleasePoolAsync();
        wire.Stops.ShouldBe([(seed.SessionId, seed.StartedAt), (seed.SessionId, seed.StartedAt)]);
        (await db.AgentSessions.AsNoTracking().SingleAsync()).Status.ShouldBe(SessionStatus.Stopped);
        wire.Launches.ShouldBeEmpty();
    }

    [Test]
    public async Task C2767_Unsubmitted_terminal_text_prevents_unused_seat_release(CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var (seed, wire, clock) = await TerminalSeatAsync(db, schema.ConnectionString, AgentTaskStatus.Failed);
        await using var host = wire.Open(clock);
        await host.Runtime.SendInteractiveInputAsync(seed.SessionId, "draft", ct);
        host.Runtime.HasPendingTerminalInput(seed.SessionId).ShouldBeTrue();

        await host.ReleasePoolAsync();
        wire.Stops.ShouldBeEmpty();
        (await db.AgentSessions.AsNoTracking().SingleAsync(ct)).Status.ShouldBe(SessionStatus.Running);
    }

    [Test]
    public async Task C2767_Canceled_working_session_keeps_its_pool_warning(CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var (seed, wire, clock) = await TerminalSeatAsync(db, schema.ConnectionString, AgentTaskStatus.Canceled);
        db.TranscriptEntries.Add(Prompt(seed, "A turn still in progress", 1));
        await db.SaveChangesAsync(ct);
        clock.Advance(TimeSpan.FromHours(2));
        await using var host = wire.Open(clock);
        await host.ReleasePoolAsync();
        wire.Stops.ShouldBeEmpty();
        (await db.AgentIncidents.CountAsync(i => i.SessionId == seed.SessionId
            && i.Kind == AgentIncidentKind.PooledSessionWorkingPastTtl, ct)).ShouldBe(1);
    }

    [Test]
    [Arguments("standing")]
    [Arguments("listed generation changed")]
    [Arguments("unbound")]
    [Arguments("other open task")]
    [Arguments("prompt from runner")]
    [Arguments("queued prompt")]
    [Arguments("sent twice")]
    public async Task C2767_Release_requires_positive_absence_of_input(string scenario, CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var (seed, wire, clock) = await TerminalSeatAsync(db, schema.ConnectionString, AgentTaskStatus.Failed);
        var listing = wire.Runner.Sessions[0];
        switch (scenario)
        {
            case "standing": (await db.AgentSessions.SingleAsync()).StandingAgentId = seed.AgentId; break;
            case "listed generation changed":
                wire.Runner.Sessions[0] = listing with { AcceptedStartedAt = seed.StartedAt.AddSeconds(1) };
                break;
            case "unbound": wire.Runner.Sessions[0] = listing with { TranscriptUnboundReason = "refused" }; break;
            case "other open task":
                var other = await db.AgentTasks.AsNoTracking().SingleAsync();
                other.Id = Guid.NewGuid();
                other.AgentId = null;
                other.Status = AgentTaskStatus.Working;
                other.CompletedAt = null;
                db.AgentTasks.Add(other);
                break;
            case "prompt from runner":
                wire.Runner.ReadTranscript = id => Task.FromResult(new SessionRunnerTranscriptDto(id,
                    [new(id, 1, TranscriptKinds.UserPrompt, "prompt", null, seed.StartedAt, "user", "Other work", null, null, null, null, null),
                     new(id, 2, TranscriptKinds.TurnEnd, "end", null, seed.StartedAt, null, null, null, null, null, null, "end_turn")],
                    2, AcceptedStartedAt: seed.StartedAt, Readiness: new("Ready", "binding", 20, 20)));
                break;
            case "queued prompt":
                var prompt = Prompt(seed, "Queued work", 1);
                prompt.Kind = TranscriptKinds.QueuedUserPrompt;
                db.TranscriptEntries.Add(prompt);
                break;
            case "sent twice":
                var brief = HealthyRow(seed, seed.Goal);
                brief.Status = QueuedMessageStatus.Sent;
                brief.DeliveryAttempts = 2;
                brief.LastDeliveryGeneration = seed.StartedAt;
                brief.LastDeliveryStartedAt = seed.StartedAt;
                db.SessionQueuedMessages.Add(brief);
                break;
        }
        await db.SaveChangesAsync(ct);
        clock.Advance(TimeSpan.FromHours(2));
        await using var host = wire.Open(clock);
        await host.ReleasePoolAsync();
        wire.Stops.ShouldBeEmpty();
        wire.Launches.ShouldBeEmpty();
        (await db.AgentSessions.AsNoTracking().SingleAsync()).Status.ShouldBe(SessionStatus.Running);
    }
}
