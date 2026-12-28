using System.Data;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="QueuedInputWatchdogService"/> over an in-memory <see cref="IQueuedInputWatchdogStore"/> (CARD-1729 Phase 9).
/// The dedupe, escalation, channel-bound and disabled cases moved here from QueuedInputWatchdogTests, which keeps the
/// end-to-end raise, closure and working cases; Phase9QueuedInputWatchdogStoreTests covers the reads.
/// </summary>
[Category("Unit")]
public sealed class QueuedInputWatchdogUnitTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 8, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task Episode_dedupe_does_not_re_raise_the_same_warning()
    {
        var world = new World();
        var session = world.StuckEnqueue(minutesAgo: 4);

        (await world.Watchdog().SweepAsync(default)).ShouldBe(1);
        (await world.Watchdog().SweepAsync(default)).ShouldBe(0);
        var incident = world.Store.Incidents.ShouldHaveSingleItem();
        incident.SessionId.ShouldBe(session);
        incident.Kind.ShouldBe(AgentIncidentKind.QueuedInputNeverConverted);
        incident.Severity.ShouldBe(AlertSeverity.Warning);
        incident.FailureReason.ShouldBe(QueuedInputWatchdogService.EpisodeKey(1));
        incident.AgentId.ShouldBe(world.Owners.Owner);
        incident.Message.ShouldContain("enqueue seq 1: \"Hi\"");
        world.Work.Saves.ShouldBe(1);
    }

    [Test]
    public async Task Error_escalation_then_holds()
    {
        var world = new World();
        world.StuckEnqueue(minutesAgo: 20);

        await world.Watchdog().SweepAsync(default);
        world.Store.Incidents.ShouldHaveSingleItem().Severity.ShouldBe(AlertSeverity.Warning);

        await world.Watchdog().SweepAsync(default);
        world.Store.Incidents.Select(i => i.Severity).ShouldBe([AlertSeverity.Warning, AlertSeverity.Error]);

        (await world.Watchdog().SweepAsync(default)).ShouldBe(0);
        world.Store.Incidents.Count.ShouldBe(2, "already at Error — no third row");
    }

    [Test]
    public async Task Channel_bound_is_Critical_at_the_Error_step_only()
    {
        var world = new World();
        var session = world.StuckEnqueue(minutesAgo: 20);
        world.Store.ChannelBound.Add(session);

        await world.Watchdog().SweepAsync(default);
        world.Store.Incidents.ShouldHaveSingleItem().Severity.ShouldBe(AlertSeverity.Warning);

        await world.Watchdog().SweepAsync(default);
        world.Store.Incidents.Count.ShouldBe(2);
        world.Store.Incidents[^1].Severity.ShouldBe(AlertSeverity.Critical);
    }

    [Test]
    public async Task Disabled_means_silent()
    {
        var world = new World();
        world.StuckEnqueue(minutesAgo: 10);

        (await world.Watchdog(s => s.QueuedInputWatch.Enabled = false).SweepAsync(default)).ShouldBe(0);
        world.Store.Calls.ShouldBeEmpty();
        world.Store.Incidents.ShouldBeEmpty();
    }

    [Test]
    public async Task A_young_or_vanished_enqueue_raises_nothing_and_a_null_stamp_falls_back_to_ingestion_time()
    {
        var world = new World();
        var young = world.StuckEnqueue(minutesAgo: 1);
        var vanished = world.StuckEnqueue(minutesAgo: 10);
        world.Store.Enqueues.Remove((vanished, 1));
        var ingested = world.StuckEnqueue(minutesAgo: 10);
        world.Store.Enqueues[(ingested, 1)] = new QueuedInputEnqueue(null, Now.UtcDateTime.AddMinutes(-10), "");

        (await world.Watchdog().SweepAsync(default)).ShouldBe(1);
        var incident = world.Store.Incidents.ShouldHaveSingleItem();
        incident.SessionId.ShouldBe(ingested);
        incident.Message.ShouldContain("\"(empty)\"");
        world.Store.Calls.ShouldContain($"working:{ingested}:queuedinputwatchdogs.evaluatesessionasync");
        world.Store.Calls.ShouldNotContain(c => c.StartsWith($"working:{young}", StringComparison.Ordinal));
    }

    [Test]
    public async Task A_failing_session_is_logged_and_the_sweep_continues()
    {
        var world = new World();
        var failing = world.StuckEnqueue(minutesAgo: 10);
        var healthy = world.StuckEnqueue(minutesAgo: 10);
        world.Store.FailClosureFor = failing;

        (await world.Watchdog().SweepAsync(default)).ShouldBe(1);
        world.Store.Incidents.ShouldHaveSingleItem().SessionId.ShouldBe(healthy);
        world.Work.Discards.ShouldBe(1, "the failed session leaves nothing for the healthy one to save");
    }

    private sealed class World
    {
        public Store Store { get; } = new();
        public Owners Owners { get; } = new();
        public CountingWork Work { get; } = new();

        public Guid StuckEnqueue(int minutesAgo)
        {
            var session = Guid.NewGuid();
            Store.Live.Add(session);
            Store.Enqueues[(session, 1)] = new QueuedInputEnqueue(Now.UtcDateTime.AddMinutes(-minutesAgo), Now.UtcDateTime, "Hi");
            return session;
        }

        public QueuedInputWatchdogService Watchdog(Action<SupervisionSettings>? configure = null)
        {
            var settings = new SupervisionSettings();
            configure?.Invoke(settings);
            var services = new ServiceCollection();
            services.AddScoped<IQueuedInputWatchdogStore>(_ => Store);
            services.AddScoped<ISessionOwnerLookupStore>(_ => Owners);
            services.AddScoped<IUnitOfWork>(_ => Work);
            return new QueuedInputWatchdogService(
                services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
                Options.Create(settings), new FakeTimeProvider(Now), NullLogger<QueuedInputWatchdogService>.Instance);
        }
    }

    private sealed class Store : IQueuedInputWatchdogStore
    {
        public List<Guid> Live { get; } = [];
        public Dictionary<(Guid Session, long Sequence), QueuedInputEnqueue> Enqueues { get; } = [];
        public HashSet<Guid> ChannelBound { get; } = [];
        public List<AgentIncident> Incidents { get; } = [];
        public List<string> Calls { get; } = [];
        public Guid? FailClosureFor { get; set; }

        public Task<List<SilentPrompt>> ListSilentPromptsAsync(
            DateTime cutoff, bool notified, Guid? sessionId, CancellationToken ct) =>
            Task.FromResult(new List<SilentPrompt>());

        public Task<List<Guid>> ListLiveSessionIdsAsync(CancellationToken ct)
        {
            Calls.Add("live");
            return Task.FromResult(Live.ToList());
        }

        public Task<List<QueuedInputEnqueueHead>> ListLatestEnqueuesAsync(List<Guid> sessionIds, CancellationToken ct) =>
            Task.FromResult(sessionIds.Where(id => Enqueues.Keys.Any(k => k.Session == id) || Live.Contains(id))
                .Select(id => new QueuedInputEnqueueHead(id, 1)).ToList());

        public Task<bool> IsEpisodeClosedAsync(Guid sessionId, long enqueueSequence, CancellationToken ct) =>
            sessionId == FailClosureFor
                ? throw new InvalidOperationException("boom")
                : Task.FromResult(false);

        public Task<QueuedInputEnqueue?> ReadEnqueueAsync(Guid sessionId, long enqueueSequence, CancellationToken ct) =>
            Task.FromResult(Enqueues.GetValueOrDefault((sessionId, enqueueSequence)));

        public Task<bool> IsWorkingAsync(Guid sessionId, string caller, CancellationToken ct)
        {
            Calls.Add($"working:{sessionId}:{caller}");
            return Task.FromResult(false);
        }

        public Task<AlertSeverity?> ReadLatestEpisodeSeverityAsync(Guid sessionId, string episodeKey, CancellationToken ct) =>
            Task.FromResult(Incidents.LastOrDefault(i => i.SessionId == sessionId && i.FailureReason == episodeKey)
                is { } latest ? (AlertSeverity?)latest.Severity : null);

        public Task<bool> IsChannelBoundAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(ChannelBound.Contains(sessionId));

        public void AddIncident(AgentIncident incident) => Incidents.Add(incident);
    }

    private sealed class Owners : ISessionOwnerLookupStore
    {
        public Guid Owner { get; } = Guid.NewGuid();

        public Task<Guid?> FindStandingOwnerAsync(Guid sessionId, CancellationToken ct) => Task.FromResult<Guid?>(Owner);

        public Task<Guid?> FindNewestExistingTaskAgentAsync(Guid sessionId, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private sealed class CountingWork : IUnitOfWork
    {
        public int Saves { get; private set; }
        public bool InTransaction => false;
        public Task<ITransactionScope> BeginAsync(CancellationToken ct, IsolationLevel? isolation = null, bool joinExisting = true) =>
            throw new NotSupportedException();
        public Task SaveAsync(CancellationToken ct)
        {
            Saves++;
            return Task.CompletedTask;
        }
        public Task<SaveOutcome> TrySaveAsync(CancellationToken ct, bool captureConcurrencyConflict = true) => throw new NotSupportedException();
        public int Discards { get; private set; }
        public void Discard() => Discards++;
    }
}
