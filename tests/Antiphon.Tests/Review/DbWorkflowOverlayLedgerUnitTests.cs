using System.Data;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Domain.Entities;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// <see cref="DbWorkflowOverlayLedger"/> over an in-memory <see cref="IReviewWorkflowOverlayStore"/> and unit of work (CARD-1729
/// Phase 9): an accepted pin enqueues its outbox event before the one save and a rejected one does not; a pending pin is replaced by
/// the accepted one in one save; a stored graph hash is not added again, a new one is added through the store's add-or-forget.
/// ReviewWorkflowOverlayReMergeTests covers the re-merge over a memory ledger; Phase9ReviewWorkflowOverlayStoreTests the queries.
/// </summary>
[Category("Unit")]
public sealed class DbWorkflowOverlayLedgerUnitTests
{
    [Test]
    public async Task An_accepted_pin_enqueues_its_event_and_saves_once_and_a_rejected_pin_only_saves()
    {
        var store = new FakeStore();
        var work = new CountingWork();
        var ledger = new DbWorkflowOverlayLedger(store, work, null!);

        await ledger.AddPinAsync(Pin(ReviewSourcePins.Accepted), default);
        await ledger.AddPinAsync(Pin(ReviewSourcePins.Rejected), default);

        store.Calls.ShouldBe(["add Accepted", "enqueue Accepted", "add Rejected"]);
        work.Saves.ShouldBe(2);
    }

    [Test]
    public async Task A_pending_pin_is_replaced_by_the_accepted_one_in_one_save()
    {
        var store = new FakeStore();
        var work = new CountingWork();
        var ledger = new DbWorkflowOverlayLedger(store, work, null!);

        await ledger.ReplacePendingAsync(Pin(ReviewWorkflowOverlayReMerge.Pending), Pin(ReviewSourcePins.Accepted), default);

        store.Calls.ShouldBe(["remove Pending", "add Accepted", "enqueue Accepted"]);
        work.Saves.ShouldBe(1);
    }

    [Test]
    public async Task A_stored_hash_is_not_added_again_and_a_new_one_goes_through_add_or_forget()
    {
        var graph = ReviewWorkflowYaml.LoadDefault();
        var store = new FakeStore();
        var work = new CountingWork();
        var ledger = new DbWorkflowOverlayLedger(store, work, null!);

        await ledger.RememberAsync(graph, "pr-review", default);
        store.Revisions.ShouldHaveSingleItem().Hash.ShouldBe(graph.Hash());
        store.Calls.ShouldBe([$"id {graph.Hash()}", $"remember {graph.Hash()}"]);

        await ledger.RememberAsync(graph, "pr-review", default);
        store.Revisions.Count.ShouldBe(1);
        work.Saves.ShouldBe(0);
    }

    private static ReviewSourcePinEvent Pin(string action) => new()
    {
        Id = Guid.NewGuid(), SourceName = ReviewWorkflowOverlayReMerge.SourceName, Action = action, ConfigSha = "c", FromSha = "f", ToSha = "t",
    };

    private sealed class FakeStore : IReviewWorkflowOverlayStore
    {
        public List<string> Calls { get; } = [];
        public List<ReviewWorkflowRevision> Revisions { get; } = [];

        public Task<List<ReviewWorkflowRevisionGraphRow>> UnscopedRevisionsNamedAsync(string name, CancellationToken ct) => throw new NotSupportedException();
        public Task<ReviewSourcePinEvent?> FindPinAsync(string configSha, string fromSha, string toSha, CancellationToken ct) => throw new NotSupportedException();
        public Task<string?> UnscopedGraphJsonAsync(string hash, CancellationToken ct) => throw new NotSupportedException();

        public Task<Guid?> UnscopedRevisionIdAsync(string hash, CancellationToken ct)
        {
            Calls.Add($"id {hash}");
            return Task.FromResult(Revisions.FirstOrDefault(r => r.Hash == hash) is { } row ? (Guid?)row.Id : null);
        }

        public Task AddRevisionOrForgetAsync(ReviewWorkflowRevision revision, CancellationToken ct)
        {
            Calls.Add($"remember {revision.Hash}");
            Revisions.Add(revision);
            return Task.CompletedTask;
        }

        public void AddPin(ReviewSourcePinEvent pin) => Calls.Add($"add {pin.Action}");
        public void RemovePin(ReviewSourcePinEvent pin) => Calls.Add($"remove {pin.Action}");
        public void EnqueuePinMoved(ReviewSourcePinEvent pin) => Calls.Add($"enqueue {pin.Action}");
        public Task<ReviewSourcePinEvent?> NewestPendingAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<ReviewSourcePinEvent?> PendingForToShaAsync(string toSha, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class CountingWork : IUnitOfWork
    {
        public int Saves { get; private set; }
        public bool InTransaction => false;
        public Task<ITransactionScope> BeginAsync(CancellationToken ct, IsolationLevel? isolation = null, bool joinExisting = true) =>
            throw new InvalidOperationException("no transaction expected");
        public Task SaveAsync(CancellationToken ct) { Saves++; return Task.CompletedTask; }
        public Task<SaveOutcome> TrySaveAsync(CancellationToken ct, bool captureConcurrencyConflict = true) =>
            throw new InvalidOperationException("no TrySave expected");
        public void Discard() { }
    }
}
