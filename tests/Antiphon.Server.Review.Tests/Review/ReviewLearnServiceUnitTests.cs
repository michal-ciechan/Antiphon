using System.Data;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Learn;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// <see cref="ReviewLearnService"/> over an in-memory <see cref="IReviewLearnStore"/> (CARD-1729 Phase 9): the list passes its repo, status
/// and learn run to the store and maps each proposal; a missing proposal or finding is not found and nothing is saved.
/// Phase9ReviewLearnStoreTests covers the queries; the learn pass itself is covered by the learn API tests.
/// </summary>
[Category("Unit")]
public sealed class ReviewLearnServiceUnitTests
{
    [Test]
    public async Task The_list_passes_its_filters_to_the_store_and_maps_each_proposal()
    {
        var proposal = Proposal();
        var store = new FakeStore(proposal);
        var work = new CountingWork();
        var learnRun = Guid.NewGuid();

        var listed = await Service(store, work).ListAsync(null, "proposed", learnRun, default);

        listed.ShouldHaveSingleItem().Id.ShouldBe(proposal.Id);
        store.Calls.ShouldBe([$"list - proposed {learnRun}"]);
        work.Saves.ShouldBe(0);
    }

    [Test]
    public async Task A_missing_proposal_or_finding_is_not_found_without_a_save()
    {
        var proposal = Proposal();
        var store = new FakeStore(proposal);
        var work = new CountingWork();
        var missing = Guid.NewGuid();

        (await Service(store, work).GetAsync(proposal.Id, default)).Repo.ShouldBe("org/one");
        await Should.ThrowAsync<NotFoundException>(() => Service(store, work).GetAsync(missing, default));
        await Should.ThrowAsync<NotFoundException>(() => Service(store, work).RunAsync(new ReviewLearnRunRequest(FindingId: missing), default));

        store.Calls.ShouldBe([$"find {proposal.Id}", $"find {missing}", $"finding {missing}"]);
        store.Added.ShouldBeEmpty();
        work.Saves.ShouldBe(0);
    }

    private static ReviewLearnProposal Proposal() => new()
    {
        Id = Guid.NewGuid(), LearnRunId = Guid.NewGuid(), Trigger = ReviewLearnService.OnDemand, Status = ReviewLearnStatuses.Proposed,
        Kind = ReviewLearnKinds.DoNotFlag, Host = ReviewHost.GitHub, Repo = "org/one", LayerKind = "repo",
    };

    private static ReviewLearnService Service(FakeStore store, CountingWork work)
    {
        var runs = new InMemoryReviewStore();
        var settings = Options.Create(new ReviewSettings { Auth = { Mode = ReviewAuthModes.None } });
        var router = new CodeHostRouter([], Options.Create(new ReviewCodeHostSettings()));
        var reads = new ReviewReadScope(runs, settings, router);
        return new ReviewLearnService(store, work, runs, reads, new ReviewViewer("admin", null, []), null!, router, settings, null!, TimeProvider.System);
    }

    private sealed class FakeStore(params ReviewLearnProposal[] rows) : IReviewLearnStore
    {
        public List<string> Calls { get; } = [];
        public List<object> Added { get; } = [];

        public Task<Guid?> FindingRunIdAsync(Guid findingId, CancellationToken ct)
        {
            Calls.Add($"finding {findingId}");
            return Task.FromResult<Guid?>(null);
        }

        public Task<List<ReviewLearnProposal>> ListProposalsAsync(string? name, string? status, Guid? learnRunId, CancellationToken ct)
        {
            Calls.Add($"list {name ?? "-"} {status ?? "-"} {learnRunId}");
            return Task.FromResult(rows.ToList());
        }

        public Task<ReviewLearnProposal?> FindProposalAsync(Guid id, CancellationToken ct)
        {
            Calls.Add($"find {id}");
            return Task.FromResult(rows.FirstOrDefault(r => r.Id == id));
        }

        public Task<List<ReviewLearnSignal>> RecentSignalsAsync(DateTime since, Guid? findingId, string? repo, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<List<Guid>>> ProposalSignalIdsAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<Dictionary<Guid, ReviewFinding>> FindingsByIdAsync(List<Guid> findingIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<Dictionary<Guid, string?>> EventTextsAsync(List<Guid> eventIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<ReviewLearnProposal>> TrackedPoolAsync(List<string> poolStates, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<ReviewLearnSignal>> SignalsByIdAsync(List<Guid> signalIds, CancellationToken ct) => throw new NotSupportedException();
        public void AddProposal(ReviewLearnProposal proposal) => Added.Add(proposal);
        public void AddGate(ReviewGate gate) => Added.Add(gate);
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
