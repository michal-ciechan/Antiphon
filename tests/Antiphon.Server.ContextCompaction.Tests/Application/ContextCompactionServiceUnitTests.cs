using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.Agents;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="ContextCompactionService.SweepAsync"/> over an in-memory <see cref="IContextCompactionStore"/> resolved
/// from each scope the sweep opens (CARD-1729 Phase 9): no eligible session stops after one read with the eligible-kind
/// list; a session a Check seat claims is skipped before any other read; a disabled sweep still observes a timed-out
/// compact and reads the dedup and boundary checks with the oldest send time and the lowest baseline, and stops at the
/// first one that answers. ContextCompactionSweepTests keeps the enqueue cases on PostgreSQL;
/// Phase9ContextCompactionStoreTests covers the queries.
/// </summary>
[Category("Unit")]
public sealed class ContextCompactionServiceUnitTests
{
    private static readonly DateTime Now = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task No_eligible_session_stops_after_one_read()
    {
        var store = new FakeStore();

        (await Service(store, enabled: true).SweepAsync(default)).ShouldBe(0);

        store.Calls.ShouldBe(["sessions"]);
        store.Kinds.ShouldBe(ContextCompactionService.ContextWindowEligibleKinds);
    }

    [Test]
    public async Task A_session_a_check_seat_claims_is_skipped_before_any_other_read()
    {
        var sessionId = Guid.NewGuid();
        var store = new FakeStore
        {
            Sessions = [new(sessionId, null, AgentKind.ClaudeCode)],
            Claims =
            [
                new Agent { Id = Guid.NewGuid(), Name = "check", PersistentSessionId = sessionId.ToString("D"),
                    StandingSpecialistRole = AgentTaskRole.Check },
            ],
        };

        (await Service(store, enabled: true).SweepAsync(default)).ShouldBe(0);

        store.Calls.ShouldBe(["sessions", "claims:" + sessionId.ToString("D")]);
    }

    [Test]
    public async Task A_disabled_sweep_observes_a_timed_out_compact_and_stops_at_the_first_answer()
    {
        var sessionId = Guid.NewGuid();
        SessionQueuedMessage Sent(int minutesAgo, long? baseline) => new()
        {
            Id = Guid.NewGuid(), AgentSessionId = sessionId, Origin = QueuedMessageOrigin.Supervision,
            Status = QueuedMessageStatus.Sent, SentAt = Now.AddMinutes(-minutesAgo), LastDeliveryBaselineSequence = baseline,
        };
        var oldest = Sent(30, 7);
        FakeStore Store(bool raised, bool landed) => new()
        {
            Sessions = [new(sessionId, null, AgentKind.ClaudeCode)],
            TimedOut = [oldest, Sent(20, 3)],
            Raised = raised,
            Landed = landed,
        };

        var raised = Store(raised: true, landed: false);
        await Service(raised, enabled: false).SweepAsync(default);
        raised.Calls.ShouldBe(["sessions", "claims:" + sessionId.ToString("D"), $"timed-out:{Now.AddMinutes(-10):O}",
            $"failed-since:{ContextCompactionService.AutoCompactFailedDedupKey(sessionId)}|{oldest.SentAt:O}"]);

        var landed = Store(raised: false, landed: true);
        await Service(landed, enabled: false).SweepAsync(default);
        landed.Calls.Skip(3).ShouldBe([
            $"failed-since:{ContextCompactionService.AutoCompactFailedDedupKey(sessionId)}|{oldest.SentAt:O}",
            "boundary-after:3"]);

        // Neither answers: the unclaimed session's failure is logged and, with no alert service, raises nothing.
        var silent = Store(raised: false, landed: false);
        await Service(silent, enabled: false).SweepAsync(default);
        silent.Calls.Count.ShouldBe(5);
    }

    [Test]
    public async Task A_too_recent_row_is_not_eligible_and_the_sweep_does_not_load_the_transcript()
    {
        var store = await SweepTwiceAsync(Facts(activity: Now.AddSeconds(-10)));

        store.Calls.ShouldContain("facts");
        store.Calls.ShouldNotContain("transcript-rows");
        store.Calls.ShouldNotContain("activity");
    }

    [Test]
    public async Task A_working_session_is_rejected_before_the_facts_read_when_the_hard_threshold_is_off()
    {
        var store = StoreWith(Facts(activity: Now.AddHours(-3), tokens: 270_000));
        store.Working = true;
        var service = LiveService(store, hardPercent: 0);

        (await service.SweepAsync(default)).ShouldBe(0);
        (await service.SweepAsync(default)).ShouldBe(0);

        store.Calls.ShouldContain("working");
        store.Calls.ShouldNotContain("facts");
        store.Calls.ShouldNotContain("transcript-rows");
    }

    [Test]
    public async Task A_compact_inside_the_cooldown_is_not_eligible_and_the_sweep_does_not_load_the_transcript()
    {
        var store = await SweepTwiceAsync(Facts(activity: Now.AddHours(-3), cooldownAt: Now.AddHours(-2)));

        store.Calls.ShouldContain("facts");
        store.Calls.ShouldNotContain("transcript-rows");
    }

    [Test]
    public async Task Fullness_below_the_configured_percent_is_not_eligible_and_the_sweep_does_not_load_the_transcript()
    {
        var store = await SweepTwiceAsync(Facts(activity: Now.AddHours(-3), tokens: 10_000));

        store.Calls.ShouldContain("facts");
        store.Calls.ShouldNotContain("transcript-rows");
    }

    [Test]
    public async Task A_later_clear_invalidates_usage_and_the_sweep_does_not_load_the_transcript()
    {
        var store = await SweepTwiceAsync(Facts(
            activity: Now.AddHours(-3), laterKind: TranscriptKinds.UserPrompt,
            laterText: "<command-name>/clear</command-name>"));

        store.Calls.ShouldContain("facts");
        store.Calls.ShouldNotContain("transcript-rows");
    }

    [Test]
    public async Task A_later_compact_boundary_invalidates_usage_and_the_sweep_does_not_load_the_transcript()
    {
        // The boundary is a cooldown signal. Place it outside the 24h cooldown so a broken
        // invalidator cannot hide behind the cooldown reject: fullness would then stamp.
        var store = await SweepTwiceAsync(Facts(
            activity: Now.AddHours(-26), laterKind: TranscriptKinds.CompactBoundary,
            laterText: "Context compacted (manual)",
            usageAt: Now.AddHours(-30), laterAt: Now.AddHours(-26)));

        store.Calls.ShouldContain("facts");
        store.Calls.ShouldNotContain("transcript-rows");
    }

    [Test]
    public async Task Fullness_at_the_configured_percent_stamps_without_loading_the_transcript()
    {
        var store = StoreWith(Facts(activity: Now.AddHours(-3)));
        var service = LiveService(store);

        // The queue is absent, so the enqueue throws after the stamp. The stamp is the proof
        // the session passed. A second pass then stops at the attempt stamp.
        (await service.SweepAsync(default)).ShouldBe(0);
        store.Calls.ShouldContain("facts");
        store.Calls.ShouldNotContain("transcript-rows");
        store.Calls.ShouldNotContain("activity");

        store.Calls.Clear();
        (await service.SweepAsync(default)).ShouldBe(0);
        store.Calls.ShouldNotContain("facts");
        store.Calls.ShouldNotContain("transcript-rows");
    }

    [Test]
    public async Task Missing_facts_use_the_three_narrow_reads_and_not_the_transcript_list()
    {
        var sessionId = Guid.NewGuid();
        var store = new FakeStore
        {
            Sessions = [new(sessionId, null, AgentKind.ClaudeCode)],
            Activity = Now.AddHours(-3),
            Usage = new CompactionUsageRead(
                new CompactionUsageInput(1, TranscriptKinds.AssistantText, 120_000, 0, 0, 0, "m", null, null, Now.AddHours(-4)),
                null),
        };
        var service = LiveService(store);

        (await service.SweepAsync(default)).ShouldBe(0);
        store.Calls.ShouldContain("facts");
        store.Calls.ShouldContain("activity");
        store.Calls.ShouldContain("signals");
        store.Calls.ShouldContain("usage");
        store.Calls.ShouldNotContain("transcript-rows");

        store.Calls.Clear();
        (await service.SweepAsync(default)).ShouldBe(0);
        store.Calls.ShouldNotContain("facts");
        store.Calls.ShouldNotContain("activity");
        store.Calls.ShouldNotContain("transcript-rows");
    }

    // 2026-12-14: the always-busy orchestrator sat at 135% of the ceiling and was never idle, so
    // the idle sweep never compacted it. At or above HardContextPercent the working and idle
    // gates are skipped (the body is still queued WhenIdle) and the cooldown is the short floor.
    [Test]
    public async Task A_working_session_over_the_hard_threshold_stamps()
    {
        var store = StoreWith(Facts(activity: Now.AddSeconds(-10), tokens: 270_000, cooldownAt: Now.AddHours(-3)));
        store.Working = true;
        var service = LiveService(store);

        (await service.SweepAsync(default)).ShouldBe(0);
        store.Calls.ShouldContain("facts");

        // Stamped: the second pass stops at the attempt stamp before reading facts.
        store.Calls.Clear();
        (await service.SweepAsync(default)).ShouldBe(0);
        store.Calls.ShouldNotContain("facts");
    }

    [Test]
    public async Task A_working_session_under_the_hard_threshold_is_not_eligible()
    {
        var store = StoreWith(Facts(activity: Now.AddHours(-3), tokens: 190_000));
        store.Working = true;
        var service = LiveService(store);

        (await service.SweepAsync(default)).ShouldBe(0);
        store.Calls.Clear();
        (await service.SweepAsync(default)).ShouldBe(0);
        store.Calls.ShouldContain("facts");
    }

    [Test]
    public async Task A_busy_but_not_idle_session_under_the_hard_threshold_is_not_eligible()
    {
        await SweepTwiceAsync(Facts(activity: Now.AddSeconds(-10), tokens: 190_000));
    }

    [Test]
    public async Task Over_the_hard_threshold_the_short_cooldown_floor_still_holds()
    {
        var store = StoreWith(Facts(activity: Now.AddSeconds(-10), tokens: 270_000, cooldownAt: Now.AddMinutes(-30)));
        store.Working = true;
        var service = LiveService(store);

        (await service.SweepAsync(default)).ShouldBe(0);
        store.Calls.Clear();
        (await service.SweepAsync(default)).ShouldBe(0);
        store.Calls.ShouldContain("facts");
    }

    [Test]
    public async Task Under_the_hard_threshold_the_full_cooldown_still_holds()
    {
        // 190k of 200k is under the hard threshold; a compact 3 h ago is inside the 24 h cooldown.
        await SweepTwiceAsync(Facts(activity: Now.AddHours(-3), tokens: 190_000, cooldownAt: Now.AddHours(-3).AddMinutes(30)));
    }

    private static async Task<FakeStore> SweepTwiceAsync(SessionCompactionFacts facts)
    {
        var store = StoreWith(facts);
        var service = LiveService(store);
        (await service.SweepAsync(default)).ShouldBe(0);
        store.Calls.Clear();
        (await service.SweepAsync(default)).ShouldBe(0);
        // Still reading facts: the first pass did not stamp an attempt.
        store.Calls.ShouldContain("facts");
        return store;
    }

    private static FakeStore StoreWith(SessionCompactionFacts facts) => new()
    {
        Sessions = [new(facts.AgentSessionId, null, AgentKind.ClaudeCode)],
        Facts = facts,
    };

    private static SessionCompactionFacts Facts(
        DateTime activity, int tokens = 120_000, DateTime? cooldownAt = null, string? laterKind = null, string? laterText = null,
        DateTime? usageAt = null, DateTime? laterAt = null)
    {
        var facts = new SessionCompactionFacts { AgentSessionId = Guid.NewGuid() };
        var usage = usageAt ?? Now.AddHours(-4);
        var later = laterAt ?? Now.AddHours(-3);
        var queueRead = false;
        SessionCompactionTracker.Apply(facts, new SessionCompactionTracker.Ingest(
            1, TranscriptKinds.AssistantText, usage, usage, tokens, 0, 0, 0, "m", readText: () => "usage"));
        SessionCompactionTracker.Apply(facts, new SessionCompactionTracker.Ingest(
            2, TranscriptKinds.TurnEnd, usage, usage, readText: () => null));
        SessionCompactionTracker.Apply(facts, new SessionCompactionTracker.Ingest(
            3, TranscriptKinds.QueueEnqueue, activity, activity, inputTokens: 9_999_999,
            readText: () => { queueRead = true; return "queue secret"; }));
        queueRead.ShouldBeFalse();
        if (cooldownAt is DateTime cool)
        {
            SessionCompactionTracker.Apply(facts, new SessionCompactionTracker.Ingest(
                4, TranscriptKinds.UserPrompt, cool, cool, readText: () => "/compact Focus the summary"));
        }
        if (laterKind is not null)
        {
            SessionCompactionTracker.Apply(facts, new SessionCompactionTracker.Ingest(
                5, laterKind, later, later, readText: () => laterText));
        }
        return facts;
    }

    private static ContextCompactionService LiveService(FakeStore store, int hardPercent = 100)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped<IContextCompactionStore>(_ => store);
        services.AddSingleton<IEventBus>(new MockEventBus());
        services.AddSingleton(Options.Create(new AgentSessionSettings()));
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<AgentSessionRuntime>();
        var provider = services.BuildServiceProvider();
        var runtime = provider.GetRequiredService<AgentSessionRuntime>();
        runtime.Register(store.Sessions[0].Id, new FakeAgentProtocolAdapter());
        return new ContextCompactionService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            null!,
            runtime,
            Options.Create(new ContextCompactionSettings
            {
                Enabled = true,
                IdleMinutes = 1,
                ContextPercent = 50,
                CooldownHours = 24,
                BoundaryTimeoutMinutes = 10,
                HardContextPercent = hardPercent,
                HardCooldownMinutes = 120,
            }),
            Options.Create(new ContextWindowSettings()),
            new FakeTimeProvider(new DateTimeOffset(Now)),
            NullLogger<ContextCompactionService>.Instance);
    }

    private static ContextCompactionService Service(FakeStore store, bool enabled)
    {
        var services = new ServiceCollection();
        services.AddScoped<IContextCompactionStore>(_ => store);
        return new ContextCompactionService(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), null!, null!,
            Options.Create(new ContextCompactionSettings { Enabled = enabled, BoundaryTimeoutMinutes = 10 }),
            Options.Create(new ContextWindowSettings()), new FakeTimeProvider(new DateTimeOffset(Now)),
            NullLogger<ContextCompactionService>.Instance);
    }

    private sealed class FakeStore : IContextCompactionStore
    {
        public List<ContextCompactionSessionRow> Sessions { get; init; } = [];
        public List<Agent> Claims { get; init; } = [];
        public List<SessionQueuedMessage> TimedOut { get; init; } = [];
        public bool Raised { get; init; }
        public bool Landed { get; init; }
        public AgentKind[]? Kinds { get; private set; }
        public List<string> Calls { get; } = [];

        public Task<List<ContextCompactionSessionRow>> ListRunningSessionsAsync(AgentKind[] kinds, CancellationToken ct)
        {
            Calls.Add("sessions");
            Kinds = kinds;
            return Task.FromResult(Sessions.ToList());
        }

        public Task<List<Agent>> ListClaimingAgentsAsync(List<string> sessionIdTexts, CancellationToken ct)
        {
            Calls.Add("claims:" + string.Join(",", sessionIdTexts));
            return Task.FromResult(Claims.ToList());
        }

        public bool Running { get; set; } = true;
        public bool OpenCompact { get; set; }

        public Task<bool> IsRunningAsync(Guid sessionId, CancellationToken ct)
        {
            Calls.Add("running");
            return Task.FromResult(Running);
        }

        public Task<bool> HasOpenSupervisionMessageAsync(Guid sessionId, DateTime sentCutoff, CancellationToken ct)
        {
            Calls.Add("open-compact");
            return Task.FromResult(OpenCompact);
        }

        public SessionCompactionFacts? Facts { get; set; }
        public DateTime? Activity { get; set; }
        public List<CompactionSignalRow> Signals { get; set; } = [];
        public CompactionUsageRead Usage { get; set; } = new(null, null);
        public bool Working { get; set; }

        public Task<List<ContextCompactionTranscriptRow>> ListTranscriptRowsAsync(Guid sessionId, CancellationToken ct)
        {
            Calls.Add("transcript-rows");
            throw new NotSupportedException();
        }

        public Task<SessionCompactionFacts?> ReadFactsAsync(Guid sessionId, CancellationToken ct)
        {
            Calls.Add("facts");
            return Task.FromResult(Facts);
        }

        public Task<DateTime?> ReadNewestActivityAsync(Guid sessionId, CancellationToken ct)
        {
            Calls.Add("activity");
            return Task.FromResult(Activity);
        }

        public Task<List<CompactionSignalRow>> ReadCompactSignalsAsync(Guid sessionId, CancellationToken ct)
        {
            Calls.Add("signals");
            return Task.FromResult(Signals.ToList());
        }

        public Task<CompactionUsageRead> ReadUsageInputsAsync(Guid sessionId, CancellationToken ct)
        {
            Calls.Add("usage");
            return Task.FromResult(Usage);
        }

        public Task<bool> IsWorkingAsync(Guid sessionId, string caller, CancellationToken ct)
        {
            Calls.Add("working");
            return Task.FromResult(Working);
        }

        public Task<List<SessionQueuedMessage>> ListTimedOutSupervisionMessagesAsync(Guid sessionId, DateTime cutoff,
            CancellationToken ct)
        {
            Calls.Add($"timed-out:{cutoff:O}");
            return Task.FromResult(TimedOut.ToList());
        }

        public Task<bool> HasAutoCompactFailedSinceAsync(Guid sessionId, string dedupKey, DateTime sinceUtc, CancellationToken ct)
        {
            Calls.Add($"failed-since:{dedupKey}|{sinceUtc:O}");
            return Task.FromResult(Raised);
        }

        public Task<bool> HasManualCompactBoundaryAfterAsync(Guid sessionId, long floor, CancellationToken ct)
        {
            Calls.Add("boundary-after:" + floor);
            return Task.FromResult(Landed);
        }
    }
}
