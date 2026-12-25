using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class TerminalRunnerSeatReservationPolicyTests
{
    [Test]
    public async Task Settlement_age_has_its_own_safety_margin()
    {
        foreach (var seconds in new[] { 0d, 119.999, 120, 120.001 })
        {
            await using var fixture = new ReservationFixture(seconds);
            (await fixture.RunAsync()).Decision.ShouldBe(
                seconds < 120 ? TerminalRunnerSeatDecision.SettlementTooYoung : TerminalRunnerSeatDecision.Reserved,
                $"server settlement age {seconds}; runner already qualified with an independent clock");
            fixture.Wire.ConditionalCommands.ShouldBe(0);
        }
    }

    [Test]
    public async Task Pending_delivery_prevents_release()
    {
        var inputs = new (string Kind, QueuedMessageOrigin Origin)[]
        {
            ("brief", QueuedMessageOrigin.Delegation), ("answer", QueuedMessageOrigin.Delegation),
            ("channel", QueuedMessageOrigin.Channel), ("mention", QueuedMessageOrigin.Mention),
            ("completion", QueuedMessageOrigin.Delegation), ("continuation", QueuedMessageOrigin.System),
            ("recovery", QueuedMessageOrigin.System),
        };
        foreach (var input in inputs)
        foreach (var shape in new[] { "pending", "attempted", "held" })
        {
            await using var fixture = new ReservationFixture();
            var message = new SessionQueuedMessage
            {
                Id = Guid.NewGuid(), AgentSessionId = fixture.SessionId, CreatedAt = fixture.Now,
                Body = $"{input.Kind}: complete delivery canary", Origin = input.Origin,
                Status = shape == "attempted" ? QueuedMessageStatus.Sent : QueuedMessageStatus.Pending,
                DeliveryAttempts = shape == "attempted" ? 1 : 0,
                LastDeliveryStartedAt = shape == "attempted" ? fixture.Now : null,
                HoldUntil = shape == "held" ? fixture.Now.AddHours(1) : null,
            };
            fixture.Store.Messages.Insert(message);
            (await fixture.RunAsync()).Decision.ShouldBe(TerminalRunnerSeatDecision.PendingDelivery, $"{input.Kind}/{shape}");
            fixture.Wire.ConditionalCommands.ShouldBe(0);
            fixture.Store.Releases.Any(release => release.ActionId != null).ShouldBeFalse();
            var retained = fixture.Store.Messages.Snapshot().ShouldHaveSingleItem();
            (retained.Body, retained.Status, retained.DeliveryAttempts, retained.LastDeliveryStartedAt, retained.HoldUntil)
                .ShouldBe((message.Body, message.Status, message.DeliveryAttempts, message.LastDeliveryStartedAt, message.HoldUntil));
            await fixture.Writer.DeleteAsync<SessionQueuedMessage>(row => row.Id == message.Id, default);
            (await fixture.RunAsync()).Decision.ShouldBe(TerminalRunnerSeatDecision.Reserved, "pending guard is the only veto");
        }
    }

    private sealed class ReservationFixture : IAsyncDisposable
    {
        private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 10, 5, 0, 0, 0, TimeSpan.Zero));
        private readonly Guid _taskId = Guid.NewGuid();
        private readonly ServiceProvider _provider = new ServiceCollection().BuildServiceProvider();
        private readonly HttpClient _http;
        private readonly SessionStateStore _states;
        private readonly TerminalRunnerSeatReleaseService _service;
        private readonly TerminalSeatObservationRequest _observation;

        public Guid SessionId { get; } = Guid.NewGuid();
        public DateTime Now => _clock.GetUtcNow().UtcDateTime;
        public RunnerSeatReleaseFixture.SeatWire Wire { get; } = new();
        public InMemoryTerminalSeatReservationStore Store { get; }
        public InMemorySetBasedWriter Writer { get; }

        public ReservationFixture(double settledSecondsAgo = 180)
        {
            var database = new InMemoryDatabase();
            Writer = new InMemorySetBasedWriter(database);
            Store = new InMemoryTerminalSeatReservationStore(database, Writer);
            _http = new HttpClient(Wire);
            var client = new SessionRunnerHttpClient(_http, new SeatClientFactory(Wire),
                Options.Create(new SessionRunnerSettings { BaseUrl = "http://seat.test" }));
            var directory = new RunnerSeatReleaseFixture.SeatDirectory(client);
            var started = Now.AddHours(-1);
            _observation = new(directory.StoreId, started, "binding", 10);
            Store.Tasks.Insert(new AgentTask
            {
                Id = _taskId, AgentSessionId = SessionId, RunnerId = directory.RunnerId,
                Status = AgentTaskStatus.Succeeded, CompletedAt = Now.AddSeconds(-settledSecondsAgo), Attempt = 1,
            });
            Store.Sessions.Insert(new AgentSession
            {
                Id = SessionId, RunnerId = directory.RunnerId, RunnerStoreId = directory.StoreId,
                StartedAt = started,
            });

            _states = new SessionStateStore(new IdleStateLoader(started), _clock, Options.Create(new SessionStateSettings()));
            var bus = new MockEventBus();
            // The reservation uses only the queue's recipient gate.
            var queue = new SessionMessageQueueService(_provider.GetRequiredService<IServiceScopeFactory>(),
                null!, bus, _clock, NullLogger<SessionMessageQueueService>.Instance);
            var work = database.OpenUnitOfWork();
            _service = new TerminalRunnerSeatReleaseService(Store, work, new InMemoryRowLocks(work),
                new TerminalRunnerSeatReleasePolicy(), queue, _states, directory, _clock,
                Options.Create(new TerminalRunnerSeatReleaseOptions { AutomaticEnabled = true }),
                bus, NullLogger<TerminalRunnerSeatReleaseService>.Instance, new TerminalRunnerSeatDiscoveryState());
        }

        public Task<TerminalRunnerSeatReservation> RunAsync() => _service.RegisterAndReserveAsync(_taskId, _observation, default);

        public async ValueTask DisposeAsync()
        {
            _states.Dispose();
            _http.Dispose();
            await _provider.DisposeAsync();
        }
    }

    private sealed class IdleStateLoader(DateTime generation) : ISessionStateLoader
    {
        public Task<IReadOnlyDictionary<Guid, SessionStateSnapshot>> LoadAsync(IReadOnlyCollection<Guid> sessionIds, CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<Guid, SessionStateSnapshot>>(sessionIds.ToDictionary(id => id,
                id => new SessionStateSnapshot(id) { Readiness = SessionStateReadiness.Ready, AcceptedGeneration = generation }));

        public Task<IReadOnlySet<Guid>> LoadPinnedIdsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>());
    }

    private sealed class SeatClientFactory(HttpMessageHandler wire) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(wire, disposeHandler: false);
    }
}
