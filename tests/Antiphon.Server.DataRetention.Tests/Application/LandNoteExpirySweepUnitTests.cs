using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="LandNoteExpirySweepService"/> over an in-memory <see cref="ILandNoteExpirySweepStore"/> and a recording
/// <see cref="IAgedQueueRowExpiryRunner"/> (CARD-1729 Phase 9): the minimum age, the cutoff, the keyset paging, the
/// per-note failure count and the one queue-row pass. C0747LandReceiptReplayTests and C0747QueueRowExpiryTests keep the
/// settle cases on PostgreSQL; Phase9LandNoteExpirySweepStoreTests covers the page query.
/// </summary>
[Category("Unit")]
public sealed class LandNoteExpirySweepUnitTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task Fewer_than_the_minimum_days_is_refused_before_any_read()
    {
        var world = new World();

        var refused = await Should.ThrowAsync<ValidationException>(() => world.Sweep.SweepAsync(apply: true, olderThanDays: 6, default));

        refused.Errors.ShouldContainKey("olderThanDays");
        world.Store.Pages.ShouldBeEmpty();
        world.Runner.Calls.ShouldBeEmpty();
    }

    [Test]
    public async Task Full_pages_continue_from_the_last_id_and_every_note_is_visited()
    {
        var world = new World();
        var ids = Enumerable.Range(0, ILandNoteExpirySweepStore.PageSize + 3).Select(_ => Guid.NewGuid()).Order().ToList();
        world.Store.Ids.AddRange(ids);

        // No AgentTaskLandNotificationService is registered, so every note fails in its own scope and is counted.
        var result = await world.Sweep.SweepAsync(apply: false, olderThanDays: null, default);

        var cutoff = Now.UtcDateTime.AddDays(-LandNoteExpirySweepService.MinimumDays);
        world.Store.Pages.ShouldBe([(cutoff, (Guid?)null), (cutoff, ids[ILandNoteExpirySweepStore.PageSize - 1])]);
        result.Apply.ShouldBeFalse();
        result.OlderThanDays.ShouldBe(LandNoteExpirySweepService.MinimumDays);
        result.Cutoff.ShouldBe(cutoff);
        result.Scanned.ShouldBe(ids.Count);
        result.Failures.ShouldBe(ids.Count);
        result.Outcomes.ShouldBeEmpty();
        result.QueueRows.ShouldBeSameAs(world.Runner.Result);
        world.Runner.Calls.ShouldBe([(cutoff, false, (TimeSpan?)null)]);
    }

    [Test]
    public async Task A_short_first_page_reads_once_and_the_queue_rows_use_the_same_cutoff()
    {
        var world = new World();
        world.Store.Ids.Add(Guid.NewGuid());

        var result = await world.Sweep.SweepAsync(apply: true, olderThanDays: 30, default);

        var cutoff = Now.UtcDateTime.AddDays(-30);
        world.Store.Pages.ShouldBe([(cutoff, (Guid?)null)]);
        result.Scanned.ShouldBe(1);
        world.Runner.Calls.ShouldBe([(cutoff, true, (TimeSpan?)null)]);
    }

    /// <summary>CARD-2941. mutation: pass <c>apply</c> through. red: an apply cancels rows of ended sessions while that rule is off.</summary>
    [Test]
    [Arguments(false, false, false)]
    [Arguments(true, false, false)]
    [Arguments(false, true, false)]
    [Arguments(true, true, true)]
    public async Task Rows_of_ended_sessions_are_only_reported_unless_their_own_rule_is_on(bool apply, bool on, bool writes)
    {
        var world = new World();

        await world.Sweep.SweepAsync(apply, olderThanDays: null, default, endedSessions: on);

        world.Runner.EndedCalls.Single().Apply.ShouldBe(writes);
        world.Runner.Calls.Single().Apply.ShouldBe(apply);
    }

    private sealed class World
    {
        public FakeStore Store { get; } = new();
        public RecordingRunner Runner { get; } = new();
        public LandNoteExpirySweepService Sweep { get; }

        public World()
        {
            var scopes = new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
            Sweep = new LandNoteExpirySweepService(Store, Runner, scopes, new FakeTimeProvider(Now));
        }
    }

    private sealed class FakeStore : ILandNoteExpirySweepStore
    {
        public List<Guid> Ids { get; } = [];
        public List<(DateTime Cutoff, Guid? After)> Pages { get; } = [];

        public Task<List<Guid>> ListOpenAgedNoteIdsAsync(DateTime cutoff, Guid? after, CancellationToken ct)
        {
            Pages.Add((cutoff, after));
            return Task.FromResult(Ids.Order().Where(id => after is not Guid a || id.CompareTo(a) > 0)
                .Take(ILandNoteExpirySweepStore.PageSize).ToList());
        }
    }

    private sealed class RecordingRunner : IAgedQueueRowExpiryRunner
    {
        public AgedQueueRowExpiryDto Result { get; } = new(0, new Dictionary<string, int>(), new Dictionary<string, int>(), null, null, 0);
        public List<(DateTime Cutoff, bool Apply, TimeSpan? LockWait)> Calls { get; } = [];
        public List<(DateTime Cutoff, bool Apply, TimeSpan? LockWait)> EndedCalls { get; } = [];

        public Task<AgedQueueRowExpiryDto> ExpireAsync(IServiceProvider queueServices, DateTime cutoff, bool apply,
            TimeSpan? lockWait, CancellationToken ct, AgedQueueRowRule rule = AgedQueueRowRule.SourceTaskEnded)
        {
            (rule == AgedQueueRowRule.SessionEnded ? EndedCalls : Calls).Add((cutoff, apply, lockWait));
            return Task.FromResult(Result);
        }
    }
}
