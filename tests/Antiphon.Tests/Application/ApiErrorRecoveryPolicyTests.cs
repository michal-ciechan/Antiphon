using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class ApiErrorRecoveryPolicyTests
{
    [Test]
    public async Task A_stub_adopts_once_and_a_resweep_does_not_double_insert()
    {
        await using var world = new World();
        world.SeedStub();
        await world.SweepAsync();
        await world.SweepAsync();

        var row = world.Recoveries.Snapshot().ShouldHaveSingleItem();
        row.StubSequence.ShouldBe(1);
        row.Classification.ShouldBe(ApiErrorClassification.Transient);
        row.AttemptCount.ShouldBe(0);
        row.NextAttemptAt.ShouldNotBeNull();
        row.ResolvedAt.ShouldBeNull();
    }

    [Test]
    public async Task A_benign_is_api_error_false_synthetic_is_never_adopted()
    {
        await using var world = new World();
        world.SeedStub(isApiError: false);
        await world.SweepAsync();
        world.Recoveries.Snapshot().ShouldBeEmpty();
    }

    [Test]
    public async Task A_stub_older_than_the_window_is_not_adopted()
    {
        await using var world = new World(new ApiErrorRecoverySettings { AdoptWindowMinutes = 60 });
        world.SeedStub(age: TimeSpan.FromHours(6));
        await world.SweepAsync();
        world.Recoveries.Snapshot().ShouldBeEmpty();
    }

    [Test]
    public async Task NeedsHuman_never_schedules()
    {
        await using var world = new World();
        world.SeedStub(apiErrorClass: "authentication_failed", status: null, text: "Login expired. Please run /login");
        await world.SweepAsync();

        var row = world.Recoveries.Snapshot().ShouldHaveSingleItem();
        row.Classification.ShouldBe(ApiErrorClassification.NeedsHuman);
        row.NextAttemptAt.ShouldBeNull();
        row.ResolvedReason.ShouldBe(ApiErrorRecoveryReasons.NeedsHuman);
        row.ResolvedAt.ShouldNotBeNull();
    }

    [Test]
    public async Task A_non_running_session_is_skipped()
    {
        await using var world = new World();
        world.SeedStub();
        await world.SweepAsync();
        world.Sessions.Edit(world.SessionId, row => row.Status = SessionStatus.Stopped);

        world.Clock.Advance(TimeSpan.FromMinutes(1));
        (await world.SweepAsync()).ShouldBe(0);

        world.Deliveries.ShouldBeEmpty();
        var row = world.Recoveries.Snapshot().ShouldHaveSingleItem();
        row.ResolvedAt.ShouldBeNull("SessionRestartBoundary owns relaunches");
        row.AttemptCount.ShouldBe(0);
    }

    [Test]
    public Task The_resume_prompt_carries_the_open_tasks_marker() => AssertResumePromptAsync(hasTask: true);

    [Test]
    public Task A_taskless_session_gets_the_bare_resume_prompt() => AssertResumePromptAsync(hasTask: false);

    private static async Task AssertResumePromptAsync(bool hasTask)
    {
        await using var world = new World();
        var taskId = Guid.NewGuid();
        if (hasTask)
            world.Tasks.Insert(new AgentTask { Id = taskId, AgentSessionId = world.SessionId, Status = AgentTaskStatus.Working });
        world.SeedStub();

        (await world.SweepAsync()).ShouldBe(0);
        world.Deliveries.ShouldBeEmpty();
        world.Clock.Advance(TimeSpan.FromMinutes(1));
        (await world.SweepAsync()).ShouldBe(1);

        var expected = new ApiErrorRecoverySettings().TransientPrompt;
        if (hasTask)
            expected = $"{DelegationReportFormatter.TaskMarker(taskId)} {expected}";
        world.Deliveries.ShouldHaveSingleItem().ShouldBe(
            new Delivery(world.SessionId, expected, MessageSendMode.WhenIdle, QueuedMessageOrigin.Supervision));
        world.Recoveries.Snapshot().ShouldHaveSingleItem().AttemptCount.ShouldBe(1);
    }

    // CARD-0373 S4: a provider outage that kills every resume must not be given up overnight;
    // a day without one healthy turn is the limit. Each resumed turn dies again here, so every
    // death is a new stub and a fresh row whose own ladder restarts at one minute.
    [Test]
    public async Task Transient_deaths_without_a_healthy_turn_give_up_after_a_day_and_not_before()
    {
        await using var world = new World();
        world.SeedStub();
        var start = world.Clock.GetUtcNow();

        await world.RunOutageAsync(until: start + TimeSpan.FromHours(23));
        world.Recoveries.Snapshot().ShouldNotContain(row => row.ResolvedReason == ApiErrorRecoveryReasons.TransientParked);
        world.Recoveries.Snapshot().ShouldContain(row => row.ResolvedAt == null && row.NextAttemptAt != null);
        var resumedOvernight = world.Deliveries.Count;
        resumedOvernight.ShouldBeGreaterThan(50, "the early ladder steps stay as they are");

        await world.RunOutageAsync(until: start + TimeSpan.FromHours(25));
        var parked = world.Recoveries.Snapshot()
            .Where(row => row.ResolvedReason == ApiErrorRecoveryReasons.TransientParked).ShouldHaveSingleItem();
        parked.NextAttemptAt.ShouldBeNull();
        world.Recoveries.Snapshot().ShouldNotContain(row => row.ResolvedAt == null);

        var delivered = world.Deliveries.Count;
        await world.SweepHourlyAsync(hours: 6);
        world.Deliveries.Count.ShouldBe(delivered, "a given-up session is not resumed again");
    }

    [Test]
    public async Task A_healthy_turn_starts_the_day_again()
    {
        await using var world = new World();
        world.SeedStub();
        var start = world.Clock.GetUtcNow();
        await world.RunOutageAsync(until: start + TimeSpan.FromHours(20));

        world.SeedHealthyTurnEnd();
        world.SeedStub();
        await world.RunOutageAsync(until: start + TimeSpan.FromHours(43));
        world.Recoveries.Snapshot().ShouldNotContain(row => row.ResolvedReason == ApiErrorRecoveryReasons.TransientParked,
            "the count runs from the healthy answer at hour 20, not from the session's first death");

        await world.RunOutageAsync(until: start + TimeSpan.FromHours(45));
        world.Recoveries.Snapshot().ShouldContain(row => row.ResolvedReason == ApiErrorRecoveryReasons.TransientParked);
    }

    [Test]
    public async Task A_manual_start_after_giving_up_begins_again_at_zero()
    {
        await using var world = new World();
        world.SeedStub();
        await world.SweepAsync();
        await world.SweepHourlyAsync(hours: 25);
        world.Recoveries.Snapshot().ShouldHaveSingleItem().ResolvedReason.ShouldBe(ApiErrorRecoveryReasons.TransientParked);
        var delivered = world.Deliveries.Count;

        // An operator prompt whose turn dies on the same passing error.
        world.SeedStub();
        await world.SweepAsync();
        world.Clock.Advance(TimeSpan.FromMinutes(1));
        (await world.SweepAsync()).ShouldBe(1);

        world.Deliveries.Count.ShouldBe(delivered + 1);
        var fresh = world.Recoveries.Snapshot().Single(row => row.ResolvedAt == null);
        fresh.AttemptCount.ShouldBe(1);
    }

    private sealed record Delivery(Guid SessionId, string Prompt, MessageSendMode Mode, QueuedMessageOrigin Origin);

    private sealed class World : IAsyncDisposable, ApiErrorRecoveryService.IRecoveryDelivery, IApiErrorRecoveryPromptReader
    {
        private readonly ServiceProvider _provider;
        private readonly ApiErrorRecoveryService _recovery;
        private readonly RecordingLogger<ApiErrorRecoveryService> _logger = new();
        private readonly InMemoryRows<TranscriptEntry> _transcript;

        public World(ApiErrorRecoverySettings? settings = null)
        {
            var database = new InMemoryDatabase();
            Recoveries = database.Table(new InMemoryRows<ApiErrorRecovery>(row => row.Id), row => row.Id);
            _transcript = database.Table(new InMemoryRows<TranscriptEntry>(row => row.Id), row => row.Id);
            Sessions = database.Table(new InMemoryRows<AgentSession>(row => row.Id), row => row.Id);
            Tasks = database.Table(new InMemoryRows<AgentTask>(row => row.Id), row => row.Id);
            Sessions.Insert(new AgentSession { Id = SessionId, Status = SessionStatus.Running });

            _provider = new ServiceCollection()
                .AddSingleton(database)
                .AddScoped(_ => database.OpenUnitOfWork())
                .AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<InMemoryUnitOfWork>())
                .AddScoped<IApiErrorRecoveryStore, InMemoryApiErrorRecoveryStore>()
                .AddScoped<ISetBasedWriter, InMemorySetBasedWriter>()
                .AddSingleton<IApiErrorRecoveryPromptReader>(this)
                .BuildServiceProvider();
            _recovery = new ApiErrorRecoveryService(_provider.GetRequiredService<IServiceScopeFactory>(), this,
                Options.Create(new SupervisionSettings { ApiErrorRecovery = settings ?? new ApiErrorRecoverySettings() }),
                Clock, _logger);
        }

        public Guid SessionId { get; } = Guid.NewGuid();
        public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
        public InMemoryRows<ApiErrorRecovery> Recoveries { get; }
        public InMemoryRows<AgentSession> Sessions { get; }
        public InMemoryRows<AgentTask> Tasks { get; }
        public List<Delivery> Deliveries { get; } = [];

        private long _sequence;

        public void SeedStub(bool isApiError = true, TimeSpan age = default, string apiErrorClass = "server_error",
            int? status = 529, string text = "API Error: 529 Overloaded.")
        {
            _transcript.Insert(new TranscriptEntry
            {
                Id = Guid.NewGuid(), AgentSessionId = SessionId, Sequence = ++_sequence,
                Kind = TranscriptKinds.TurnEnd, IsApiError = isApiError, ApiErrorClass = apiErrorClass,
                ApiErrorStatus = status, Text = text, CreatedAt = Clock.GetUtcNow().UtcDateTime - age,
            });
        }

        public void SeedHealthyTurnEnd() =>
            _transcript.Insert(new TranscriptEntry
            {
                Id = Guid.NewGuid(), AgentSessionId = SessionId, Sequence = ++_sequence,
                Kind = TranscriptKinds.TurnEnd, StopReason = "end_turn", CreatedAt = Clock.GetUtcNow().UtcDateTime,
            });

        /// <summary>Sweep every ten minutes; every resume that is delivered dies again on a new stub.</summary>
        public async Task RunOutageAsync(DateTimeOffset until)
        {
            while (Clock.GetUtcNow() < until)
            {
                Clock.Advance(TimeSpan.FromMinutes(10));
                var before = Deliveries.Count;
                await SweepAsync();
                if (Deliveries.Count > before)
                    SeedStub();
            }
        }

        public async Task SweepHourlyAsync(int hours)
        {
            for (var i = 0; i < hours; i++)
            {
                Clock.Advance(TimeSpan.FromHours(1));
                await SweepAsync();
            }
        }

        public async Task<int> SweepAsync()
        {
            var result = await _recovery.SweepAsync(default);
            _logger.Entries.Where(entry => entry.Exception is not null).ShouldBeEmpty();
            return result;
        }

        public bool IsLive(Guid sessionId) => sessionId == SessionId;

        public Task CatchUpTranscriptAsync(Guid sessionId, CancellationToken ct) => Task.CompletedTask;

        public Task EnqueueAsync(Guid sessionId, string prompt, MessageSendMode mode, QueuedMessageOrigin origin, CancellationToken ct)
        {
            Deliveries.Add(new Delivery(sessionId, prompt, mode, origin));
            return Task.CompletedTask;
        }

        public Task<bool> HasTurnPromptAfterAsync(Guid sessionId, long sequence, CancellationToken ct) => Task.FromResult(false);

        public ValueTask DisposeAsync() => _provider.DisposeAsync();
    }
}
