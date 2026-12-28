using System.Data;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Domain.StateMachine;
using Antiphon.Tests.Agents;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="RunAttemptStallDetector"/> over an in-memory <see cref="IRunAttemptStallStore"/> (CARD-1729 Phase 9).
/// Phase9RunAttemptStallStoreTests covers the stalled-attempt read; RunAttemptStallDetectorTests keeps the end-to-end scan.
/// </summary>
[Category("Unit")]
public sealed class RunAttemptStallDetectorUnitTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 8, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task Nothing_stalled_reads_with_the_timeout_cutoff_and_does_not_save()
    {
        var store = new Store();
        var work = new CountingWork();
        var detector = Detector(store, work, new MockEventBus(), out _);

        (await detector.ScanAsync(default)).ShouldBe(0);

        store.Cutoffs.ShouldBe([Now.UtcDateTime - TimeSpan.FromSeconds(1)]);
        work.Saves.ShouldBe(0);
    }

    [Test]
    public async Task A_stalled_attempt_without_a_session_is_marked_and_saved_once_without_an_event()
    {
        var attempt = Attempt(session: null);
        var store = new Store { Attempts = { attempt } };
        var work = new CountingWork();
        var events = new MockEventBus();
        var detector = Detector(store, work, events, out _);

        (await detector.ScanAsync(default)).ShouldBe(1);

        attempt.Phase.ShouldBe(RunPhase.Stalled);
        attempt.CompletedAt.ShouldBe(Now.UtcDateTime);
        attempt.ErrorDetails.ShouldBe("No agent output was observed before the configured stall timeout.");
        work.Saves.ShouldBe(1);
        events.PublishedEvents.ShouldBeEmpty();
    }

    [Test]
    public async Task A_stalled_session_is_failed_killed_and_announced_with_a_single_save()
    {
        var session = new AgentSession { Id = Guid.NewGuid(), Status = SessionStatus.Running };
        var attempt = Attempt(session);
        var other = Attempt(session: null);
        other.Phase = RunPhase.Succeeded; // an invalid transition: logged and skipped, the scan continues
        var store = new Store { Attempts = { other, attempt } };
        var work = new CountingWork();
        var events = new MockEventBus();
        var detector = Detector(store, work, events, out var runtime);
        var adapter = new FakeAgentProtocolAdapter();
        runtime.Register(session.Id, adapter);

        (await detector.ScanAsync(default)).ShouldBe(1);

        session.Status.ShouldBe(SessionStatus.Failed);
        session.EndedAt.ShouldBe(Now.UtcDateTime);
        session.LastSeenAt.ShouldBe(Now.UtcDateTime);
        session.FailureReason.ShouldBe("Session stalled due to idle output.");
        session.TerminationSource.ShouldBe(SessionTerminationSource.SystemRequest);
        adapter.Killed.ShouldBeTrue();
        adapter.Disposed.ShouldBeTrue();
        events.PublishedEvents.Single(e => e.EventName == "RunAttemptStalled").Group
            .ShouldBe(AgentSessionGroups.Session(session.Id));
        other.Phase.ShouldBe(RunPhase.Succeeded);
        work.Saves.ShouldBe(1);
    }

    /// <summary>CARD-2785: an attempt that has left its input wait before was given other work, and its agent is not ours to end.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task C2785_A_launch_without_its_work_ends_unless_its_agent_was_given_other_work(bool otherWork)
    {
        var session = new AgentSession { Id = Guid.NewGuid(), Status = SessionStatus.Running };
        var attempt = Attempt(session);
        RunAttemptStateMachine.Transition(attempt, RunPhase.AwaitingInput, Now.UtcDateTime.AddMinutes(-4));
        if (otherWork)
        {
            RunAttemptStateMachine.Transition(attempt, RunPhase.StreamingTurn, Now.UtcDateTime.AddMinutes(-3));
            RunAttemptStateMachine.Transition(attempt, RunPhase.AwaitingInput, Now.UtcDateTime.AddMinutes(-2));
        }

        var work = new CountingWork();
        var detector = Detector(new Store { Attempts = { attempt } }, work, new MockEventBus(), out var runtime);
        var adapter = new FakeAgentProtocolAdapter();
        runtime.Register(session.Id, adapter);

        (await detector.ScanAsync(default)).ShouldBe(otherWork ? 0 : 1);

        adapter.Killed.ShouldBe(!otherWork);
        attempt.Phase.ShouldBe(otherWork ? RunPhase.AwaitingInput : RunPhase.Failed);
        session.Status.ShouldBe(otherWork ? SessionStatus.Running : SessionStatus.Failed);
        work.Saves.ShouldBe(otherWork ? 0 : 1);
    }

    /// <summary>CARD-2785: typing a prompt asks the runner and can take a minute, or time out. The stalled attempts come first.</summary>
    [Test]
    public async Task C2785_A_flush_that_times_out_neither_holds_up_nor_aborts_the_scan()
    {
        var attempt = Attempt(session: null);
        var work = new CountingWork();
        var store = new Store { Attempts = { attempt }, Awaiting = { Guid.NewGuid(), Guid.NewGuid() } };
        var scopes = new TimingOutScopes(() => work.Saves);
        var detector = Detector(store, work, new MockEventBus(), out _, scopes);

        (await detector.ScanAsync(default)).ShouldBe(1);

        attempt.Phase.ShouldBe(RunPhase.Stalled);
        scopes.SavesAtFlush.ShouldBe([1, 1], "both sessions had their turn, after the stalled attempt was saved");
    }

    private sealed class TimingOutScopes(Func<int> saves) : IServiceScopeFactory
    {
        public List<int> SavesAtFlush { get; } = [];

        public IServiceScope CreateScope()
        {
            SavesAtFlush.Add(saves());
            throw new TaskCanceledException("The runner list timed out.");
        }
    }

    private static RunAttempt Attempt(AgentSession? session) => new()
    {
        Id = Guid.NewGuid(),
        CardId = Guid.NewGuid(),
        AgentSessionId = session?.Id,
        AgentSession = session,
        Phase = RunPhase.StreamingTurn,
        CreatedAt = Now.UtcDateTime.AddMinutes(-5),
        StartedAt = Now.UtcDateTime.AddMinutes(-5),
        LastEventAt = Now.UtcDateTime.AddMinutes(-5),
        PhaseStartedAt = Now.UtcDateTime.AddMinutes(-5),
    };

    private static RunAttemptStallDetector Detector(
        Store store, CountingWork work, MockEventBus events, out AgentSessionRuntime runtime, IServiceScopeFactory? scopes = null)
    {
        var settings = Options.Create(new AgentSessionSettings { StallTimeoutMs = 1_000, KillGraceMs = 100 });
        var clock = new FakeTimeProvider(Now);
        runtime = new AgentSessionRuntime(
            events, settings, scopes ?? new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            clock, NullLogger<AgentSessionRuntime>.Instance);
        return new RunAttemptStallDetector(store, work, runtime, events, settings, clock,
            NullLogger<RunAttemptStallDetector>.Instance);
    }

    private sealed class Store : IRunAttemptStallStore
    {
        public List<RunAttempt> Attempts { get; } = [];
        public List<DateTime> Cutoffs { get; } = [];
        public List<Guid> Awaiting { get; } = [];

        public Task<List<RunAttempt>> LoadStalledAsync(DateTime cutoff, CancellationToken ct)
        {
            Cutoffs.Add(cutoff);
            return Task.FromResult(Attempts.ToList());
        }

        public Task<Dictionary<Guid, DateTime>> LockGenerationsAsync(Guid[] ids, CancellationToken ct) =>
            Task.FromResult(Attempts.Select(a => a.AgentSession).OfType<AgentSession>()
                .Where(s => ids.Contains(s.Id)).ToDictionary(s => s.Id, s => s.StartedAt));

        public Task<List<Guid>> ListSessionsAwaitingOwnPromptAsync(CancellationToken ct) => Task.FromResult(Awaiting.ToList());
    }

    private sealed class CountingWork : IUnitOfWork
    {
        public int Saves { get; private set; }
        private readonly InMemoryUnitOfWork _work = new InMemoryDatabase().OpenUnitOfWork();
        public bool InTransaction => _work.InTransaction;
        public Task<ITransactionScope> BeginAsync(CancellationToken ct, IsolationLevel? isolation = null, bool joinExisting = true) =>
            _work.BeginAsync(ct, isolation, joinExisting);
        public Task SaveAsync(CancellationToken ct)
        {
            Saves++;
            return Task.CompletedTask;
        }
        public Task<SaveOutcome> TrySaveAsync(CancellationToken ct, bool captureConcurrencyConflict = true) => throw new NotSupportedException();
        public void Discard() => throw new NotSupportedException();
    }
}
