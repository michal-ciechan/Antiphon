using System.Data;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// <see cref="ReviewPromptChangeService"/> over an in-memory <see cref="IReviewPromptChangeStore"/> and unit of work (CARD-1729
/// Phase 9): a request is read untracked and returned as its DTO, a missing one is not found; a confirm reads the tracked row and
/// refuses a change that is not proposed without saving. Phase9ReviewPromptChangeStoreTests covers the queries; the proposal and
/// the pull request are covered by the final-prompt API tests.
/// </summary>
[Category("Unit")]
public sealed class ReviewPromptChangeServiceUnitTests
{
    [Test]
    public async Task A_request_is_read_untracked_and_a_missing_one_is_not_found()
    {
        var record = Record("proposed");
        var store = new FakeStore(record);
        var work = new CountingWork();

        (await Service(store, work).GetAsync(record.Id, default)).Request.ShouldBe("shorter");
        var missing = Guid.NewGuid();
        await Should.ThrowAsync<NotFoundException>(() => Service(store, work).GetAsync(missing, default));

        store.Calls.ShouldBe([$"find {record.Id}", $"find {missing}"]);
        work.Saves.ShouldBe(0);
    }

    [Test]
    public async Task A_confirm_reads_the_tracked_row_and_refuses_a_change_that_is_not_proposed_without_saving()
    {
        var record = Record("opened");
        var store = new FakeStore(record);
        var work = new CountingWork();

        await Should.ThrowAsync<ConflictException>(() => Service(store, work).ConfirmAsync(record.Id, new ReviewPromptChangeConfirmRequest(), default));
        await Should.ThrowAsync<NotFoundException>(() => Service(store, work).ConfirmAsync(Guid.NewGuid(), new ReviewPromptChangeConfirmRequest(), default));

        store.Calls[0].ShouldBe($"tracked {record.Id}");
        store.Added.ShouldBeEmpty();
        work.Saves.ShouldBe(0);
    }

    private static ReviewPromptChangeRequest Record(string status) => new()
    {
        Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = "org/one", Target = "reviewer-brief", Request = "shorter", RequestedBy = "octocat",
        Status = status,
    };

    private static ReviewPromptChangeService Service(FakeStore store, CountingWork work)
    {
        var runs = new InMemoryReviewStore();
        var settings = Options.Create(new ReviewSettings { Auth = { Mode = ReviewAuthModes.None } });
        var router = new CodeHostRouter([], Options.Create(new ReviewCodeHostSettings()));
        var reads = new ReviewReadScope(runs, settings, router);
        return new ReviewPromptChangeService(store, work, runs, reads, new ReviewViewer("admin", null, []), null!, router, settings, null!,
            TimeProvider.System);
    }

    private sealed class FakeStore(params ReviewPromptChangeRequest[] rows) : IReviewPromptChangeStore
    {
        public List<string> Calls { get; } = [];
        public List<ReviewPromptChangeRequest> Added { get; } = [];

        public Task<ReviewPromptChangeRequest?> FindAsync(Guid id, CancellationToken ct)
        {
            Calls.Add($"find {id}");
            return Task.FromResult(rows.FirstOrDefault(r => r.Id == id));
        }

        public Task<ReviewPromptChangeRequest?> FindTrackedAsync(Guid id, CancellationToken ct)
        {
            Calls.Add($"tracked {id}");
            return Task.FromResult(rows.FirstOrDefault(r => r.Id == id));
        }

        public void Add(ReviewPromptChangeRequest request) => Added.Add(request);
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
