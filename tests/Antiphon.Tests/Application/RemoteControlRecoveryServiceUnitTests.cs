using System.Data;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="RemoteControlRecoveryService"/>'s persistence paths over an in-memory
/// <see cref="IRemoteControlRecoveryStore"/> (CARD-1729 Phase 9). The arm and dismissal runner paths stay in the
/// harness and pty classes; Phase9RemoteControlRecoveryStoreTests covers the reads and the race inserts.
/// </summary>
[Category("Unit")]
public sealed class RemoteControlRecoveryServiceUnitTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 8, 0, 0, TimeSpan.Zero);
    private static readonly DateTime Generation = new(2026, 12, 6, 7, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Reserve_refuses_after_an_unconfirmed_arm_and_reuses_an_active_slot()
    {
        var world = new World();
        world.Store.UnconfirmedArm = true;
        (await world.Service.ReserveAutomaticArmUnderLockAsync(world.SessionId, Generation, QueuedMessageOrigin.System, default))
            .ShouldBeNull();

        world.Store.UnconfirmedArm = false;
        var slot = new SessionQueuedMessage { Id = Guid.NewGuid(), AgentSessionId = world.SessionId, MaintenanceSlotActive = true };
        world.Store.ActiveSlot = slot;
        (await world.Service.ReserveAutomaticArmUnderLockAsync(world.SessionId, Generation, QueuedMessageOrigin.System, default))
            .ShouldBe(slot.Id);
        world.Store.Reservations.ShouldBeEmpty();
    }

    [Test]
    public async Task Reserve_adds_the_next_sequence_and_a_lost_race_answers_the_winners_slot()
    {
        var world = new World();
        world.Store.MaxSequence = 41;
        var id = await world.Service.ReserveAutomaticArmUnderLockAsync(world.SessionId, Generation, QueuedMessageOrigin.Supervision, default);

        var row = world.Store.Reservations.ShouldHaveSingleItem();
        id.ShouldBe(row.Id);
        row.Sequence.ShouldBe(42);
        row.Body.ShouldBe("/remote-control");
        row.Origin.ShouldBe(QueuedMessageOrigin.Supervision);
        row.MaintenanceKind.ShouldBe(RemoteControlMaintenanceKind.AutomaticArm);
        row.MaintenanceAcceptedStartedAt.ShouldBe(SessionGeneration.Normalize(Generation));
        row.MaintenanceResult.ShouldBe(RemoteControlArmResult.Requested);
        row.MaintenanceSlotActive.ShouldBeTrue();

        var raced = Guid.NewGuid();
        world.Store.RefuseReservation = true;
        world.Store.MaxSequence = null;
        world.Store.ActiveSlotId = raced;
        (await world.Service.ReserveAutomaticArmUnderLockAsync(world.SessionId, Generation, QueuedMessageOrigin.System, default))
            .ShouldBe(raced);
        world.Store.Reservations[^1].Sequence.ShouldBe(1);
        world.Store.ActiveSlotId = Guid.Empty;
        (await world.Service.ReserveAutomaticArmUnderLockAsync(world.SessionId, Generation, QueuedMessageOrigin.System, default))
            .ShouldBeNull();
    }

    [Test]
    public async Task Generation_end_resolves_every_open_episode_in_one_save_and_none_saves_nothing()
    {
        var world = new World();
        await world.Service.CloseGenerationEndedAsync(world.SessionId, Generation, default);
        world.Work.Saves.ShouldBe(0);

        var episodes = new[] { Episode(world.SessionId), Episode(world.SessionId) };
        world.Store.OpenEpisodes.AddRange(episodes);
        await world.Service.CloseGenerationEndedAsync(world.SessionId, Generation, default);

        world.Work.Saves.ShouldBe(1);
        episodes.ShouldAllBe(e => e.ResolvedAt == Now.UtcDateTime
            && e.Resolution == RemoteControlEpisodeResolution.GenerationEnded
            && e.LastTransition == nameof(RemoteControlEpisodeResolution.GenerationEnded));
        world.Store.Calls.ShouldContain($"open-list:{SessionGeneration.Normalize(Generation):O}");
    }

    [Test]
    public async Task Legacy_reconcile_classifies_only_exact_tokens_and_saves_only_on_a_change()
    {
        var world = new World();
        var other = new SessionQueuedMessage { Id = Guid.NewGuid(), Body = "/remote-controlled please" };
        world.Store.Unclassified.Add(other);
        await world.Service.ReconcileLegacyRemoteControlRowsAsync(default);
        world.Work.Saves.ShouldBe(0);

        var token = new SessionQueuedMessage { Id = Guid.NewGuid(), Body = "  /remote-control name  " };
        world.Store.Unclassified.Add(token);
        await world.Service.ReconcileLegacyRemoteControlRowsAsync(default);

        world.Work.Saves.ShouldBe(1);
        token.MaintenanceKind.ShouldBe(RemoteControlMaintenanceKind.LegacyUnclassified);
        token.MaintenanceEvidence.ShouldBe("legacy-unclassified");
        token.MaintenanceResultAt.ShouldBe(Now.UtcDateTime);
        other.MaintenanceKind.ShouldBe(RemoteControlMaintenanceKind.None);
    }

    [Test]
    public async Task Detection_records_a_channel_bound_episode_and_its_incident_and_refreshes_an_open_one()
    {
        var world = new World();
        var agentId = Guid.NewGuid();
        world.Store.Session = new AgentSession { Id = world.SessionId };
        world.Store.ChannelBound = true;
        world.Store.AgentId = agentId;
        var present = Observation(new(true, false), sequence: 7);

        var episode = await world.Service.DetectAsync(world.SessionId, Generation, present, relatedQueueId: null, default);

        episode.ShouldNotBeNull();
        world.Store.OpenEpisodes.ShouldHaveSingleItem().ShouldBeSameAs(episode);
        episode.ChannelBound.ShouldBeTrue();
        episode.BeforeOutputSequence.ShouldBe(7);
        episode.LastIncidentAt.ShouldBe(Now.UtcDateTime);
        var incident = world.Store.Incidents.ShouldHaveSingleItem();
        incident.Kind.ShouldBe(AgentIncidentKind.RemoteControlModalDetected);
        incident.Severity.ShouldBe(AlertSeverity.Critical);
        incident.AgentId.ShouldBe(agentId);
        incident.FailureReason.ShouldBe(RemoteControlRecoveryService.EpisodeReason(episode.Id));
        world.Work.Saves.ShouldBe(2);
        world.Events.PublishedEvents.ShouldContain(e => e.EventName == "AgentChanged");

        var related = Guid.NewGuid();
        var again = await world.Service.DetectAsync(world.SessionId, Generation, Observation(new(false, true), sequence: 9), related, default);
        again.ShouldBeSameAs(episode);
        episode.AfterOutputSequence.ShouldBe(9);
        episode.RelatedMaintenanceQueueId.ShouldBe(related);
        world.Work.Saves.ShouldBe(3);
    }

    [Test]
    public async Task Detection_ignores_an_unproven_generation_and_a_lost_insert_race_returns_the_winner()
    {
        var world = new World();
        (await world.Service.DetectAsync(world.SessionId, Generation,
            Observation(new(true, false), sequence: 1) with { GenerationProven = false }, null, default)).ShouldBeNull();
        world.Store.Calls.ShouldBeEmpty();

        var winner = Episode(world.SessionId);
        world.Store.RefuseEpisode = winner;
        (await world.Service.DetectAsync(world.SessionId, Generation, Observation(new(true, false), sequence: 1), null, default))
            .ShouldBeSameAs(winner);
        world.Store.Incidents.ShouldBeEmpty();
        world.Work.Saves.ShouldBe(0);
    }

    private static RemoteControlScreenObservation Observation(RemoteControlMenuScreen.Classification menu, long sequence) =>
        new(menu, Generation, true, sequence, null);

    private static RemoteControlModalEpisode Episode(Guid sessionId) => new()
    {
        Id = Guid.NewGuid(), SessionId = sessionId, AcceptedStartedAt = SessionGeneration.Normalize(Generation),
    };

    private sealed class World
    {
        public Guid SessionId { get; } = Guid.NewGuid();
        public Store Store { get; } = new();
        public CountingWork Work { get; } = new();
        public MockEventBus Events { get; } = new();
        public RemoteControlRecoveryService Service { get; }

        public World()
        {
            var services = new ServiceCollection();
            services.AddScoped<IRemoteControlRecoveryStore>(_ => Store);
            services.AddScoped<IUnitOfWork>(_ => Work);
            var scopes = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
            var clock = new FakeTimeProvider(Now);
            var runtime = new AgentSessionRuntime(Events, Options.Create(new AgentSessionSettings()), scopes, clock,
                NullLogger<AgentSessionRuntime>.Instance);
            Service = new RemoteControlRecoveryService(scopes, null!, null!, runtime, null!, Events, clock,
                Options.Create(new SupervisionSettings()), NullLogger<RemoteControlRecoveryService>.Instance);
        }
    }

    private sealed class Store : IRemoteControlRecoveryStore
    {
        public List<string> Calls { get; } = [];
        public List<RemoteControlModalEpisode> OpenEpisodes { get; } = [];
        public List<SessionQueuedMessage> Unclassified { get; } = [];
        public List<SessionQueuedMessage> Reservations { get; } = [];
        public List<AgentIncident> Incidents { get; } = [];
        public bool UnconfirmedArm { get; set; }
        public SessionQueuedMessage? ActiveSlot { get; set; }
        public Guid ActiveSlotId { get; set; }
        public long? MaxSequence { get; set; }
        public bool RefuseReservation { get; set; }
        public RemoteControlModalEpisode? RefuseEpisode { get; set; }
        public AgentSession? Session { get; set; }
        public bool ChannelBound { get; set; }
        public Guid? AgentId { get; set; }

        public Task<bool> HasOpenEpisodeAsync(Guid sessionId, DateTime normalizedGeneration, CancellationToken ct) =>
            Task.FromResult(OpenEpisodes.Count > 0);

        public Task<List<RemoteControlModalEpisode>> ListOpenEpisodesAsync(Guid sessionId, DateTime normalizedGeneration, CancellationToken ct)
        {
            Calls.Add($"open-list:{normalizedGeneration:O}");
            return Task.FromResult(OpenEpisodes.ToList());
        }

        public Task<RemoteControlModalEpisode?> FindOpenEpisodeAsync(Guid sessionId, DateTime normalizedGeneration, CancellationToken ct)
        {
            Calls.Add("open-find");
            return Task.FromResult(OpenEpisodes.FirstOrDefault() ?? (RefuseEpisode is { } winner && Calls.Contains("add-episode") ? winner : null));
        }

        public Task<RemoteControlModalEpisode?> FindEpisodeAsync(Guid episodeId, CancellationToken ct) =>
            Task.FromResult(OpenEpisodes.FirstOrDefault(e => e.Id == episodeId));

        public Task<bool> TryAddEpisodeAsync(RemoteControlModalEpisode episode, CancellationToken ct)
        {
            Calls.Add("add-episode");
            if (RefuseEpisode is not null)
                return Task.FromResult(false);
            OpenEpisodes.Add(episode);
            return Task.FromResult(true);
        }

        public Task<List<SessionQueuedMessage>> ListUnclassifiedOpenMessagesAsync(CancellationToken ct) =>
            Task.FromResult(Unclassified.ToList());

        public Task<bool> HasUnconfirmedArmAsync(Guid sessionId, DateTime normalizedGeneration, CancellationToken ct) =>
            Task.FromResult(UnconfirmedArm);

        public Task<SessionQueuedMessage?> FindActiveSlotAsync(Guid sessionId, CancellationToken ct) => Task.FromResult(ActiveSlot);

        public Task<Guid> FindActiveSlotIdAsync(Guid sessionId, CancellationToken ct) => Task.FromResult(ActiveSlotId);

        public Task<long?> ReadMaxQueueSequenceAsync(Guid sessionId, CancellationToken ct) => Task.FromResult(MaxSequence);

        public Task<bool> TryAddReservationAsync(SessionQueuedMessage row, CancellationToken ct)
        {
            Reservations.Add(row);
            return Task.FromResult(!RefuseReservation);
        }

        public Task<SessionQueuedMessage?> FindQueuedMessageAsync(Guid messageId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<AgentSession?> ReadSessionAsync(Guid sessionId, CancellationToken ct) => Task.FromResult(Session);

        public Task<bool> IsWorkingAsync(Guid sessionId, string caller, CancellationToken ct) => throw new NotSupportedException();

        public Task<Guid?> FindPersistentAgentIdAsync(Guid sessionId, CancellationToken ct) => Task.FromResult(AgentId);

        public Task<bool> IsChannelBoundAsync(Guid sessionId, CancellationToken ct) => Task.FromResult(ChannelBound);

        public void AddIncident(AgentIncident incident) => Incidents.Add(incident);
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
        public void Discard() => throw new NotSupportedException();
    }
}
