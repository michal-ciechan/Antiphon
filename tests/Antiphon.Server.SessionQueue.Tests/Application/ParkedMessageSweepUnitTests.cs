using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="ParkedMessageSweepService"/> over an in-memory <see cref="IParkedMessageSweepStore"/> (CARD-1729 Phase 9):
/// the read arguments, the task-input key filter and per-row failure isolation, in dry-run (which never reaches the
/// queue's cancel). ParkedMessageSweepServiceTests keeps the cancels on PostgreSQL; Phase9ParkedMessageSweepStoreTests
/// covers the queries.
/// </summary>
[Category("Unit")]
public sealed class ParkedMessageSweepUnitTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task A_disabled_sweep_reads_nothing()
    {
        var store = new FakeStore();
        (await Service(store, enabled: false).ScanAsync(default)).ShouldBe(0);
        store.CandidateReads.ShouldBeEmpty();
    }

    [Test]
    public async Task The_candidate_read_takes_the_delivery_cap_and_the_parked_floor()
    {
        var store = new FakeStore();
        await Service(store, maxAttempts: 0, minParkedMinutes: 10).ScanAsync(default);
        await Service(store, maxAttempts: 4, minParkedMinutes: -5).ScanAsync(default);

        store.CandidateReads.ShouldBe([(1, Now.UtcDateTime.AddMinutes(-10)), (4, Now.UtcDateTime)]);
    }

    [Test]
    public async Task Only_unkeyed_rows_and_well_formed_task_input_keys_reach_the_owner_read()
    {
        var store = new FakeStore();
        var plain = store.Add(null);
        var keyed = store.Add(AgentTaskInputService.ConversationKey(Guid.NewGuid(), Guid.NewGuid()));
        store.Add("task-input:not-a-key");
        store.Add(AgentTaskInputService.ConversationKey(Guid.NewGuid(), Guid.NewGuid()).ToUpperInvariant());

        (await Service(store).ScanAsync(default)).ShouldBe(0, "a dry run discards nothing");

        store.OwnerReads.ShouldBe([(plain.SessionId, plain.CreatedAt), (keyed.SessionId, keyed.CreatedAt)]);
    }

    [Test]
    public async Task A_failed_row_is_logged_and_the_sweep_continues()
    {
        var store = new FakeStore();
        var broken = store.Add(null);
        var next = store.Add(null);
        store.FailFor.Add(broken.SessionId);

        (await Service(store).ScanAsync(default)).ShouldBe(0);

        store.OwnerReads.Select(r => r.SessionId).ShouldBe([broken.SessionId, next.SessionId]);
    }

    // A dry run never reaches the queue, so the unit has no queue to build.
    private static ParkedMessageSweepService Service(
        FakeStore store, bool enabled = true, int maxAttempts = 3, int minParkedMinutes = 10) => new(
        store, null!,
        Options.Create(new ParkedMessageSweepSettings { Enabled = enabled, DryRun = true, MinParkedMinutes = minParkedMinutes }),
        Options.Create(new SupervisionSettings
        {
            DeliveryVerification = new DeliveryVerificationSettings { MaxDeliveryAttempts = maxAttempts },
        }),
        new FakeTimeProvider(Now),
        NullLogger<ParkedMessageSweepService>.Instance);

    private sealed class FakeStore : IParkedMessageSweepStore
    {
        private readonly List<ParkedMessageCandidate> _candidates = [];

        public List<(int MaxAttempts, DateTime Floor)> CandidateReads { get; } = [];
        public List<(Guid SessionId, DateTime CreatedAt)> OwnerReads { get; } = [];
        public HashSet<Guid> FailFor { get; } = [];

        public ParkedMessageCandidate Add(string? conversationKey)
        {
            var row = new ParkedMessageCandidate(Guid.NewGuid(), Guid.NewGuid(), QueuedMessageOrigin.Delegation, 3,
                Now.UtcDateTime.AddHours(-1).AddSeconds(_candidates.Count), null, conversationKey, "head");
            _candidates.Add(row);
            return row;
        }

        public Task<List<ParkedMessageCandidate>> ListCandidatesAsync(int maxAttempts, DateTime floor, CancellationToken ct)
        {
            CandidateReads.Add((maxAttempts, floor));
            return Task.FromResult(_candidates.ToList());
        }

        public Task<ParkedMessageOwner?> ReadOwnerAsync(Guid sessionId, DateTime messageCreatedAt, CancellationToken ct)
        {
            OwnerReads.Add((sessionId, messageCreatedAt));
            if (FailFor.Contains(sessionId))
                throw new InvalidOperationException("read failed");
            return Task.FromResult<ParkedMessageOwner?>(new ParkedMessageOwner(Guid.NewGuid(), AgentTaskStatus.Succeeded));
        }
    }
}
