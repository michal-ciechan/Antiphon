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

        public Task<bool> IsRunningAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> HasOpenSupervisionMessageAsync(Guid sessionId, DateTime sentCutoff, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<List<ContextCompactionTranscriptRow>> ListTranscriptRowsAsync(Guid sessionId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<bool> IsWorkingAsync(Guid sessionId, string caller, CancellationToken ct) => throw new NotSupportedException();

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
