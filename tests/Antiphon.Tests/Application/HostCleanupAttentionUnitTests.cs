using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="HostCleanupAttentionService"/> over an in-memory <see cref="IHostCleanupAttentionStore"/> (CARD-1729
/// Phase 9): the explicit board, the bounded reads' refusals, the per-storage summary over the latest run's count, the
/// backlog owners read from the qualifying run and the expired holds. HostCleanupPolicyTests keeps the receipt-driven
/// cases on PostgreSQL; Phase9HostCleanupAttentionStoreTests covers the four queries.
/// </summary>
[Category("Unit")]
public sealed class HostCleanupAttentionUnitTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 10, 12, 0, 0, TimeSpan.Zero);
    private const long GiB = 1024L * 1024 * 1024;
    private static readonly Guid Board = Guid.NewGuid();

    [Test]
    public async Task An_empty_board_is_refused_before_any_read()
    {
        var store = new FakeStore();

        await Should.ThrowAsync<ValidationException>(() => Service(store).ReadAsync(Guid.Empty, default));

        store.Calls.ShouldBeEmpty();
    }

    [Test]
    public async Task History_past_its_bound_is_refused_rather_than_projected_empty()
    {
        var store = new FakeStore();
        for (var i = 0; i <= IHostCleanupAttentionStore.HistoryBound; i++)
            store.History.Add(Run("storage-a", Now.UtcDateTime.AddMinutes(-i)));

        var refused = await Should.ThrowAsync<ConflictException>(() => Service(store).ReadAsync(Board, default));

        refused.Code.ShouldBe("host_cleanup_history_incomplete");
        store.Calls.ShouldBe([$"history:{Now.UtcDateTime:O}"]);
    }

    [Test]
    public async Task Each_storage_summarises_its_latest_run_count_and_expired_holds_follow()
    {
        var store = new FakeStore();
        var older = Run("storage-a", Now.UtcDateTime.AddHours(-3));
        var latest = Run("storage-a", Now.UtcDateTime.AddHours(-1));
        store.History.AddRange([older, latest]);
        store.Counts[latest.Id] = 4;
        var hold = new HostCleanupHold { Id = Guid.NewGuid(), BoardId = Board, HostId = "host-a", ExpiresAt = Now.UtcDateTime.AddHours(-2) };
        store.Holds.Add(hold);

        var items = await Service(store).ReadAsync(Board, default);

        store.Calls.ShouldBe([$"history:{Now.UtcDateTime:O}", $"count:{latest.Id}", $"holds:{Now.UtcDateTime:O}"]);
        items.Select(i => i.Kind).ShouldBe([AttentionKind.HostCleanupSummary, AttentionKind.HostCleanupHoldExpired]);
        items[0].HostCleanupRunId.ShouldBe(latest.Id);
        items[0].Headline.ShouldStartWith("worktrees eligible but not removed by this job: 4,");
        items[1].ConditionKey.ShouldBe($"host-cleanup-hold:{hold.Id:N}");
    }

    [Test]
    public async Task A_backlog_reads_owners_from_the_qualifying_run_and_too_many_owners_is_refused()
    {
        var store = new FakeStore();
        var settings = new HostCleanupSettings();
        var runs = Enumerable.Range(0, settings.BacklogDays).Select(day =>
        {
            var run = Run("storage-a", Now.UtcDateTime.AddDays(day - settings.BacklogDays));
            run.Daily = true;
            run.Complete = true;
            run.LocalDate = DateOnly.FromDateTime(run.FinishedAt!.Value);
            run.EligibleWorktreeBytes = settings.BacklogBytes;
            return run;
        }).ToList();
        store.History.AddRange(runs);
        store.Owners.Add(new HostCleanupBacklogOwner("CARD-0692", "owner_unavailable"));

        var items = await Service(store).ReadAsync(Board, default);

        store.Calls.ShouldContain($"owners:{runs[^1].Id}");
        var backlog = items.Single(i => i.Kind == AttentionKind.WorktreeCleanupBacklog);
        backlog.HostCleanupOwner.ShouldBe("CARD-0692");
        backlog.HostCleanupRefusal.ShouldBe("owner_unavailable");

        store.Owners.AddRange(Enumerable.Range(0, IHostCleanupAttentionStore.OwnerBound)
            .Select(i => new HostCleanupBacklogOwner($"owner-{i:D3}", null)));
        var refused = await Should.ThrowAsync<ConflictException>(() => Service(store).ReadAsync(Board, default));
        refused.Code.ShouldBe("host_cleanup_history_incomplete");
    }

    [Test]
    public async Task Holds_past_their_bound_are_refused()
    {
        var store = new FakeStore();
        for (var i = 0; i <= IHostCleanupAttentionStore.HoldBound; i++)
            store.Holds.Add(new HostCleanupHold { Id = Guid.NewGuid(), BoardId = Board, ExpiresAt = Now.UtcDateTime });

        var refused = await Should.ThrowAsync<ConflictException>(() => Service(store).ReadAsync(Board, default));

        refused.Code.ShouldBe("host_cleanup_history_incomplete");
    }

    private static HostCleanupAttentionService Service(FakeStore store) =>
        new(store, Options.Create(new HostCleanupSettings()), new FakeTimeProvider(Now));

    private static HostCleanupRun Run(string storage, DateTime finished) => new()
    {
        Id = Guid.NewGuid(), BoardId = Board, HostId = "host-a", StorageId = storage, Status = "complete",
        ReceiptDigest = "d", FinishedAt = finished, LocalDate = DateOnly.FromDateTime(finished), EligibleWorktreeBytes = 1 * GiB,
    };

    private sealed class FakeStore : IHostCleanupAttentionStore
    {
        public List<HostCleanupRun> History { get; } = [];
        public Dictionary<Guid, int> Counts { get; } = [];
        public List<HostCleanupBacklogOwner> Owners { get; } = [];
        public List<HostCleanupHold> Holds { get; } = [];
        public List<string> Calls { get; } = [];

        public Task<List<HostCleanupRun>> ListHistoryAsync(Guid boardId, DateTime now, CancellationToken ct)
        {
            Calls.Add($"history:{now:O}");
            return Task.FromResult(History.OrderBy(r => r.FinishedAt).ToList());
        }

        public Task<int> CountEligibleWorktreesAsync(Guid runId, CancellationToken ct)
        {
            Calls.Add($"count:{runId}");
            return Task.FromResult(Counts.GetValueOrDefault(runId));
        }

        public Task<List<HostCleanupBacklogOwner>> ListBacklogOwnersAsync(Guid runId, CancellationToken ct)
        {
            Calls.Add($"owners:{runId}");
            return Task.FromResult(Owners.ToList());
        }

        public Task<List<HostCleanupHold>> ListExpiredHoldsAsync(Guid boardId, DateTime now, CancellationToken ct)
        {
            Calls.Add($"holds:{now:O}");
            return Task.FromResult(Holds.ToList());
        }
    }
}
