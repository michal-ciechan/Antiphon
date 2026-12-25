using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// GitHub #188: an AlwaysOn Herdr seat whose attempt ended while the server was down does not count toward the Herdr
/// failure hold and is charged as infrastructure (so the supervisor resumes it with its prior session), and the
/// "recover AlwaysOn seats" action resumes, holds or leaves each seat and reports what it did. In-memory stores only:
/// no database, runner, session or process.
/// </summary>
[Category("Unit")]
public sealed class ServerOutageRecoveryUnitTests
{
    private static readonly DateTime Boot = new(2026, 12, 7, 9, 0, 0, DateTimeKind.Utc);

    // ---- ServerBootClock ----

    [Test]
    public void An_attempt_from_before_the_boot_ended_inside_the_window_ended_while_the_server_was_down()
    {
        var clock = new ServerBootClock(Boot, TimeSpan.FromMinutes(10));
        clock.EndedWhileServerDown(Boot.AddHours(-3), Boot.AddMinutes(1)).ShouldBeTrue();
        clock.EndedWhileServerDown(Boot.AddHours(-3), Boot.AddMinutes(11)).ShouldBeFalse("outside the catch-up window");
        clock.EndedWhileServerDown(Boot.AddMinutes(1), Boot.AddMinutes(2)).ShouldBeFalse("started under this server");
        clock.EndedWhileServerDown(Boot.AddHours(-3), Boot.AddMinutes(-1)).ShouldBeFalse("the previous server recorded the end");
        clock.EndedWhileServerDown(Boot.AddHours(-3), null).ShouldBeFalse("no recorded end");
        new ServerBootClock(Boot, TimeSpan.Zero).EndedWhileServerDown(Boot.AddHours(-3), Boot.AddMinutes(1)).ShouldBeFalse("0 turns it off");
    }

    // ---- the Herdr failure hold ----

    [Test]
    public async Task An_outage_failure_does_not_count_toward_the_herdr_hold()
    {
        var world = new HoldWorld(streak: 2, startedAt: Boot.AddHours(-2), endedAt: Boot.AddMinutes(1));
        var state = await world.Service(new ServerBootClock(Boot, TimeSpan.FromMinutes(10)))
            .ObserveAsync(world.Agent.Id, reset: false, observeRunning: true, CancellationToken.None);

        state.LastHerdrFailureKind.ShouldBe(HerdrSupervisionFailureKind.ServerUnreachable);
        state.HerdrConsecutiveFailures.ShouldBe(2, "neither counted nor reset");
        state.HerdrFailureHeldAt.ShouldBeNull();
        state.LastHerdrObservedSessionId.ShouldBe(world.Session.Id, "the attempt is consumed once");
        world.Incidents.ShouldBeEmpty();
    }

    [Test]
    public async Task The_same_failure_counts_and_holds_without_the_outage_rule_or_under_this_server()
    {
        var unarmed = new HoldWorld(streak: 2, startedAt: Boot.AddHours(-2), endedAt: Boot.AddMinutes(1));
        var held = await unarmed.Service(boot: null).ObserveAsync(unarmed.Agent.Id, false, true, CancellationToken.None);
        held.HerdrConsecutiveFailures.ShouldBe(3);
        held.HerdrFailureHeldAt.ShouldNotBeNull();
        held.LastHerdrFailureKind.ShouldBe(HerdrSupervisionFailureKind.PaneClosed);

        var current = new HoldWorld(streak: 2, startedAt: Boot.AddMinutes(1), endedAt: Boot.AddMinutes(2));
        var counted = await current.Service(new ServerBootClock(Boot, TimeSpan.FromMinutes(10)))
            .ObserveAsync(current.Agent.Id, false, true, CancellationToken.None);
        counted.HerdrFailureHeldAt.ShouldNotBeNull("an attempt that started under this server is the seat's own failure");
    }

    [Test]
    public void An_outage_end_is_charged_as_infrastructure_not_as_a_failed_resume()
    {
        var session = new AgentSession { Id = Guid.NewGuid(), StartedAt = Boot.AddHours(-1), Status = SessionStatus.Failed,
            TerminationSource = SessionTerminationSource.ProcessExit, InteractiveLaunchCompletedAt = Boot.AddHours(-1) };
        var outage = new AgentSupervisionState();
        new RestartFailurePolicy().Observe(outage, session, serverOutage: true).ShouldBeTrue();
        (outage.RestartBackoffFailures, outage.ConsecutiveFailures, outage.ContinuityResumeFailures).ShouldBe((1, 0, 0));

        var ordinary = new AgentSupervisionState();
        new RestartFailurePolicy().Observe(ordinary, session).ShouldBeTrue();
        (ordinary.RestartBackoffFailures, ordinary.ConsecutiveFailures, ordinary.ContinuityResumeFailures).ShouldBe((1, 1, 1));
    }

    // ---- recover AlwaysOn seats ----

    [Test]
    public async Task Recovery_resumes_failed_seats_with_their_prior_session_and_holds_native_missing_ones()
    {
        var world = new RecoveryWorld();
        var failed = world.Seat("failed", SessionStatus.Failed, heldAt: Boot, lastKind: HerdrSupervisionFailureKind.ServerUnreachable);
        var running = world.Seat("running", SessionStatus.Running);
        var missing = world.Seat("missing", SessionStatus.Failed, restartKind: RestartFailureKind.ContinuityUnavailable);
        var alreadyHeld = world.Seat("held", SessionStatus.Failed, continuity: StandingContinuityReason.NativeSessionMissing);
        var decision = world.Seat("decision", SessionStatus.Failed, continuity: StandingContinuityReason.RepeatedResumeFailure);
        var fresh = world.Seat("never", null, prior: false);
        var suspended = world.Seat("suspended", SessionStatus.Failed, suspended: true);
        var launching = world.Seat("launching", SessionStatus.Failed);
        world.Owned.Add(launching.PriorSessionId!.Value);

        var report = await world.Service().RecoverAsync(new AlwaysOnRecoveryRequest(), CancellationToken.None);

        report.Seats.Select(s => (s.AgentName, s.Outcome)).ShouldBe(new[]
        {
            ("failed", AlwaysOnSeatRecoveryOutcomes.Resumed),
            ("running", AlwaysOnSeatRecoveryOutcomes.Running),
            ("missing", AlwaysOnSeatRecoveryOutcomes.HeldNativeSessionMissing),
            ("held", AlwaysOnSeatRecoveryOutcomes.HeldNativeSessionMissing),
            ("decision", AlwaysOnSeatRecoveryOutcomes.HeldContinuity),
            ("never", AlwaysOnSeatRecoveryOutcomes.NoPriorSession),
            ("suspended", AlwaysOnSeatRecoveryOutcomes.Suspended),
            ("launching", AlwaysOnSeatRecoveryOutcomes.Starting),
        });
        var start = world.Starts.ShouldHaveSingleItem();
        start.AgentId.ShouldBe(failed.AgentId);
        start.Request.ResumeSessionId.ShouldBe(failed.PriorSessionId);
        start.Request.ResetHerdrFailureHold.ShouldBeTrue();
        start.Request.Fresh.ShouldBeFalse();
        report.Seats[0].Detail.ShouldContain("ended while the server was down");
        report.Seats[0].Detail.ShouldContain("Herdr failure hold acknowledged");
        // Only the unheld native-missing seat is held now.
        world.Holds.ShouldHaveSingleItem().ShouldBe((missing.AgentId, missing.PriorSessionId!.Value));
        report.Seats[3].Detail.ShouldContain("native conversation history for this session is missing");
        _ = running; _ = alreadyHeld; _ = decision; _ = fresh; _ = suspended;
    }

    [Test]
    public async Task A_refused_start_is_reported_and_never_followed_by_a_fresh_start()
    {
        var world = new RecoveryWorld { Refuse = new ConflictException("quota low", "subscription_quota_low") };
        world.Seat("refused", SessionStatus.Failed);

        var report = await world.Service().RecoverAsync(new AlwaysOnRecoveryRequest(), CancellationToken.None);

        var row = report.Seats.ShouldHaveSingleItem();
        row.Outcome.ShouldBe(AlwaysOnSeatRecoveryOutcomes.Refused);
        row.Detail.ShouldBe("subscription_quota_low: quota low");
        world.Starts.ShouldHaveSingleItem().Request.Fresh.ShouldBeFalse();
        world.Discards.ShouldBe(1);
    }

    [Test]
    public async Task A_dry_run_starts_and_holds_nothing()
    {
        var world = new RecoveryWorld();
        world.Seat("failed", SessionStatus.Failed, heldAt: Boot);
        world.Seat("missing", SessionStatus.Failed, restartKind: RestartFailureKind.ContinuityUnavailable);

        var report = await world.Service().RecoverAsync(new AlwaysOnRecoveryRequest(DryRun: true), CancellationToken.None);

        report.DryRun.ShouldBeTrue();
        report.Seats.Select(s => s.Outcome).ShouldBe(new[] { AlwaysOnSeatRecoveryOutcomes.WouldResume, AlwaysOnSeatRecoveryOutcomes.HeldNativeSessionMissing });
        report.Seats[0].Detail.ShouldContain("acknowledge its Herdr failure hold");
        world.Starts.ShouldBeEmpty();
        world.Holds.ShouldBeEmpty();
    }

    [Test]
    public void The_native_missing_hold_has_a_plain_headline()
    {
        StandingContinuityText.Headline(StandingContinuityReason.NativeSessionMissing).ShouldBe("Native conversation history missing: held, not retried");
        StandingContinuityText.Headline(StandingContinuityReason.RepeatedResumeFailure).ShouldBe("Conversation recovery needs a decision: RepeatedResumeFailure");
    }

    // ---- fakes ----

    private sealed class HoldWorld : IHerdrSupervisionStateStore
    {
        public HoldWorld(int streak, DateTime startedAt, DateTime endedAt)
        {
            Session = new AgentSession
            {
                Id = Guid.NewGuid(), SessionBackend = SessionBackend.Herdr, Status = SessionStatus.Failed, StartedAt = startedAt,
                EndedAt = endedAt, HerdrSupervisionFailureKind = HerdrSupervisionFailureKind.PaneClosed,
            };
            Agent = new Agent { Id = Guid.NewGuid(), Name = "seat", AlwaysOn = true, PersistentSessionId = Session.Id.ToString("D") };
            State = new AgentSupervisionState { AgentId = Agent.Id, HerdrConsecutiveFailures = streak };
        }

        public Agent Agent { get; }
        public AgentSession Session { get; }
        public AgentSupervisionState State { get; }
        public List<AgentIncident> Incidents { get; } = [];

        public HerdrSupervisionStateService Service(ServerBootClock? boot) => new(
            this, new Work(), new Locks(), Options.Create(new SupervisionSettings { HerdrFailureLimit = 3 }),
            new FakeTimeProvider(new DateTimeOffset(Boot.AddMinutes(2))), new NoLaunches(), eventBus: null, boot: boot);

        public Task<Agent?> FindAgentAsync(Guid id, CancellationToken ct) => Task.FromResult<Agent?>(id == Agent.Id ? Agent : null);
        public Task<AgentSession?> FindSessionAsync(Guid id, CancellationToken ct) => Task.FromResult<AgentSession?>(id == Session.Id ? Session : null);
        public Task<AgentSupervisionState> LoadOrAddStateAsync(Guid agentId, CancellationToken ct) => Task.FromResult(State);
        public void AddIncident(AgentIncident incident) => Incidents.Add(incident);
    }

    private sealed class RecoveryWorld : IAlwaysOnSeatRecoveryStore
    {
        private readonly List<AlwaysOnSeatSnapshot> _seats = [];

        public HashSet<Guid> Owned { get; } = [];
        public List<(Guid AgentId, StartAgentRequest Request)> Starts { get; } = [];
        public List<(Guid AgentId, Guid SessionId)> Holds { get; } = [];
        public Exception? Refuse { get; init; }
        public int Discards { get; private set; }

        public AlwaysOnSeatSnapshot Seat(string name, SessionStatus? status, bool prior = true, DateTime? heldAt = null,
            HerdrSupervisionFailureKind? lastKind = null, RestartFailureKind? restartKind = null,
            StandingContinuityReason? continuity = null, bool suspended = false)
        {
            var seat = new AlwaysOnSeatSnapshot(Guid.NewGuid(), name, prior ? Guid.NewGuid() : null, status, restartKind,
                HerdrSupervisionFailureKind.PaneClosed, suspended, heldAt, lastKind,
                continuity is null ? null : Boot, continuity);
            _seats.Add(seat);
            return seat;
        }

        public AlwaysOnSeatRecoveryService Service() => new(this, new OwnedLaunches(Owned),
            (agentId, request, ct) =>
            {
                Starts.Add((agentId, request));
                return Refuse is null ? Task.CompletedTask : Task.FromException(Refuse);
            },
            (agentId, sessionId, ct) =>
            {
                Holds.Add((agentId, sessionId));
                return Task.CompletedTask;
            },
            () => Discards++, new FakeTimeProvider(new DateTimeOffset(Boot)));

        public Task<IReadOnlyList<AlwaysOnSeatSnapshot>> ListHerdrSeatsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<AlwaysOnSeatSnapshot>>(_seats.ToList());
    }

    private sealed class Work : IUnitOfWork
    {
        public bool InTransaction => false;
        public Task<ITransactionScope> BeginAsync(CancellationToken ct, System.Data.IsolationLevel? isolation = null, bool joinExisting = true) =>
            Task.FromResult<ITransactionScope>(new Scope());
        public Task SaveAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<SaveOutcome> TrySaveAsync(CancellationToken ct, bool captureConcurrencyConflict = true) => throw new NotSupportedException();
        public void Discard() { }

        private sealed class Scope : ITransactionScope
        {
            public bool Owned => true;
            public Task CommitAsync(CancellationToken ct) => Task.CompletedTask;
            public Task RollbackAsync(CancellationToken ct) => Task.CompletedTask;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class Locks : IRowLocks
    {
        public Task<bool> LockAsync<TEntity>(object key, CancellationToken ct) where TEntity : class => Task.FromResult(true);
    }

    private sealed class NoLaunches : ILaunchOwnership
    {
        public bool Owns(Guid sessionId) => false;
        public void ResumeInterrupted(Guid sessionId, Guid agentId) => throw new NotSupportedException();
        public bool TryRegister(Guid sessionId) => throw new NotSupportedException();
        public void Unregister(Guid sessionId) => throw new NotSupportedException();
    }

    private sealed class OwnedLaunches(HashSet<Guid> owned) : ILaunchOwnership
    {
        public bool Owns(Guid sessionId) => owned.Contains(sessionId);
        public void ResumeInterrupted(Guid sessionId, Guid agentId) => throw new NotSupportedException();
        public bool TryRegister(Guid sessionId) => throw new NotSupportedException();
        public void Unregister(Guid sessionId) => throw new NotSupportedException();
    }
}
