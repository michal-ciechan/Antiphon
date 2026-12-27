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
        var start = world.Clock.GetUtcNow();
        await world.RunOutageAsync(until: start + TimeSpan.FromHours(25));
        world.Recoveries.Snapshot().ShouldContain(row => row.ResolvedReason == ApiErrorRecoveryReasons.TransientParked);
        var delivered = world.Deliveries.Count;

        // An operator prompt whose turn dies on the same passing error.
        world.SeedOperatorPrompt("Carry on.");
        world.SeedStub();
        await world.SweepAsync();
        world.Clock.Advance(TimeSpan.FromMinutes(1));
        (await world.SweepAsync()).ShouldBe(1);

        world.Deliveries.Count.ShouldBe(delivered + 1);
        var fresh = world.Recoveries.Snapshot().Single(row => row.ResolvedAt == null);
        fresh.AttemptCount.ShouldBe(1);
    }

    // CARD-0373 S4 review D-1: only a run of passing deaths in which one of our own resumes has
    // died counts towards the day. Each case below was given up on its first due resume.
    [Test]
    public async Task A_wall_resumed_after_a_day_is_not_given_up_on_its_first_passing_error()
    {
        await using var world = new World();
        world.SeedStub(apiErrorClass: "rate_limit", status: 429, age: TimeSpan.FromHours(30),
            text: "You've hit your weekly limit. Your limit will reset at 9am (UTC).");
        world.Recoveries.Insert(new ApiErrorRecovery
        {
            Id = Guid.NewGuid(), AgentSessionId = world.SessionId, StubSequence = 1,
            Classification = ApiErrorClassification.Wall, DetectedAt = world.Clock.GetUtcNow().UtcDateTime.AddHours(-30),
            AttemptCount = 1, ResolvedAt = world.Clock.GetUtcNow().UtcDateTime, ResolvedReason = ApiErrorRecoveryReasons.Superseded,
        });
        world.SeedOperatorPrompt(new ApiErrorRecoverySettings().WallPrompt);
        await AssertFirstResumeIsSentAsync(world);
    }

    [Test]
    public async Task An_operator_prompt_days_after_a_sign_in_error_starts_at_zero()
    {
        await using var world = new World();
        world.SeedStub(apiErrorClass: "authentication_failed", status: 401, text: "Login expired. Please run /login");
        await world.SweepAsync();
        world.Clock.Advance(TimeSpan.FromDays(2));

        world.SeedOperatorPrompt("Signed in again; carry on.");
        await AssertFirstResumeIsSentAsync(world);
    }

    [Test]
    public async Task A_server_that_was_down_for_a_day_resumes_before_it_gives_up()
    {
        await using var world = new World();
        world.SeedStub();
        await world.SweepAsync();

        world.Clock.Advance(TimeSpan.FromHours(25));
        (await world.SweepAsync()).ShouldBe(1, "no resume has died yet, so the outage is not dead time");
        world.Recoveries.Snapshot().ShouldNotContain(row => row.ResolvedReason == ApiErrorRecoveryReasons.TransientParked);
    }

    // CARD-0373 S4 review 2 D-1: a keep-six reminder every 15 minutes whose turn dies too must not
    // keep a broken session alive for ever.
    [Test]
    public async Task Deaths_with_a_reminder_every_15_minutes_are_given_up_after_a_day()
    {
        await using var world = new World();
        world.SeedStub();
        var start = world.Clock.GetUtcNow();

        await world.RunOutageAsync(until: start + TimeSpan.FromHours(23), step: TimeSpan.FromMinutes(5),
            reminderEvery: TimeSpan.FromMinutes(15));
        world.Recoveries.Snapshot().ShouldNotContain(row => row.ResolvedReason == ApiErrorRecoveryReasons.TransientParked);

        await world.RunOutageAsync(until: start + TimeSpan.FromHours(25), step: TimeSpan.FromMinutes(5),
            reminderEvery: TimeSpan.FromMinutes(15));
        world.Recoveries.Snapshot().ShouldContain(row => row.ResolvedReason == ApiErrorRecoveryReasons.TransientParked);
    }

    // CARD-0373 S4 review 2 D-2: more than three hours without a death starts a new run, so a
    // session stopped after its resumes died and prompted a day later gets its first resume.
    [Test]
    public async Task A_prompt_a_day_after_the_last_death_starts_a_new_run()
    {
        await using var world = new World();
        world.SeedStub();
        var start = world.Clock.GetUtcNow();
        await world.RunOutageAsync(until: start + TimeSpan.FromHours(2));
        world.Deliveries.Count.ShouldBeGreaterThan(1, "resumes died before the session was stopped");

        world.Sessions.Edit(world.SessionId, row => row.Status = SessionStatus.Stopped);
        world.Clock.Advance(TimeSpan.FromHours(30));
        world.Sessions.Edit(world.SessionId, row => row.Status = SessionStatus.Running);
        world.SeedOperatorPrompt("Back again; carry on.");
        await AssertFirstResumeIsSentAsync(world);
    }

    // CARD-0373 S4 decision B: the three-hour rule applies to the present too, so a server that
    // was down after resumes had died gives the session a fresh try before any give-up.
    [Test]
    public async Task Two_hours_of_deaths_then_a_day_of_silence_get_a_resume_first()
    {
        await using var world = new World();
        world.SeedStub();
        var start = world.Clock.GetUtcNow();
        await world.RunOutageAsync(until: start + TimeSpan.FromHours(2));
        await world.SweepAsync();
        world.Deliveries.Count.ShouldBeGreaterThan(1, "resumes died before the server went down");

        world.Clock.Advance(TimeSpan.FromHours(25));
        (await world.SweepAsync()).ShouldBe(1, "the first due resume after the silence is sent");
        world.Recoveries.Snapshot().ShouldNotContain(row => row.ResolvedReason == ApiErrorRecoveryReasons.TransientParked);
    }

    // The last resume sent counts as activity: a row whose hourly resumes never reach the transcript
    // is not a silence and is still given up after a day.
    [Test]
    public async Task A_row_whose_resumes_never_reach_the_transcript_is_still_given_up()
    {
        await using var world = new World();
        world.SeedStub();
        var start = world.Clock.GetUtcNow();
        await world.RunOutageAsync(until: start + TimeSpan.FromHours(2));
        await world.SweepAsync();

        world.ResumesReachTranscript = false;
        var before = world.Deliveries.Count;
        await world.SweepHourlyAsync(hours: 20);
        world.Deliveries.Count.ShouldBeGreaterThan(before + 10, "the row keeps sending resumes that never show up");
        world.Recoveries.Snapshot().ShouldNotContain(row => row.ResolvedReason == ApiErrorRecoveryReasons.TransientParked);

        await world.SweepHourlyAsync(hours: 3);
        world.Recoveries.Snapshot().ShouldContain(row => row.ResolvedReason == ApiErrorRecoveryReasons.TransientParked);
    }

    private static async Task AssertFirstResumeIsSentAsync(World world)
    {
        world.SeedStub();
        await world.SweepAsync();
        world.Clock.Advance(TimeSpan.FromMinutes(1));
        (await world.SweepAsync()).ShouldBe(1, "the first passing error after the prompt gets its resume");
        world.Recoveries.Snapshot().ShouldNotContain(row => row.ResolvedReason == ApiErrorRecoveryReasons.TransientParked);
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
        private readonly List<long> _prompts = [];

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

        private DateTimeOffset _lastReminder;

        /// <summary>
        /// Sweep every <paramref name="step"/> (ten minutes by default); every resume that is delivered
        /// dies again on a new stub. With <paramref name="reminderEvery"/>, an automatic note arrives
        /// that often and its turn dies too.
        /// </summary>
        public async Task RunOutageAsync(DateTimeOffset until, TimeSpan? step = null, TimeSpan? reminderEvery = null)
        {
            while (Clock.GetUtcNow() < until)
            {
                Clock.Advance(step ?? TimeSpan.FromMinutes(10));
                if (reminderEvery is { } every && Clock.GetUtcNow() - _lastReminder >= every)
                {
                    _lastReminder = Clock.GetUtcNow();
                    SeedOperatorPrompt("Keep-six reminder: 2 of 6 seats are idle.");
                    SeedStub();
                }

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

        /// <summary>When false, a sent resume never shows up in the transcript.</summary>
        public bool ResumesReachTranscript { get; set; } = true;

        /// <summary>A delivered resume lands in the transcript as a prompt, the way production records it.</summary>
        public Task EnqueueAsync(Guid sessionId, string prompt, MessageSendMode mode, QueuedMessageOrigin origin, CancellationToken ct)
        {
            Deliveries.Add(new Delivery(sessionId, prompt, mode, origin));
            if (ResumesReachTranscript)
                _prompts.Add(++_sequence);
            return Task.CompletedTask;
        }

        public void SeedOperatorPrompt(string text) => _prompts.Add(++_sequence);

        public Task<bool> HasTurnPromptAfterAsync(Guid sessionId, long sequence, CancellationToken ct) =>
            Task.FromResult(_prompts.Any(prompt => prompt > sequence));

        public ValueTask DisposeAsync() => _provider.DisposeAsync();
    }
}
