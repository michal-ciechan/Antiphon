using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// <see cref="ReviewFinalPromptService"/>'s change-request read over an in-memory <see cref="IReviewFinalPromptStore"/> (CARD-1729
/// Phase 9): neither a run nor a repo reads nothing; a run or a repo is passed to the store and its rows come back as DTOs in the
/// store's order. Phase9ReviewFinalPromptStoreTests covers the queries; the run view is covered by the final-prompt API tests.
/// </summary>
[Category("Unit")]
public sealed class ReviewFinalPromptServiceUnitTests
{
    [Test]
    public async Task Neither_a_run_nor_a_repo_reads_nothing()
    {
        var store = new FakeStore();

        (await Service(store).ChangesAsync(null, null, default)).ShouldBeEmpty();

        store.Calls.ShouldBeEmpty();
    }

    [Test]
    public async Task A_run_or_a_repo_is_read_through_the_store_as_dtos()
    {
        var runId = Guid.NewGuid();
        var store = new FakeStore();
        store.Rows.Add(new ReviewPromptChangeRequest { Id = Guid.NewGuid(), RunId = runId, Repo = "org/one", Request = "newer", Status = "proposed" });
        store.Rows.Add(new ReviewPromptChangeRequest { Id = Guid.NewGuid(), RunId = runId, Repo = "org/one", Request = "older", Status = "opened" });

        var byRun = await Service(store).ChangesAsync(runId, null, default);
        var byRepo = await Service(store).ChangesAsync(null, "org/one", default);

        byRun.Select(c => (c.Request, c.Status)).ShouldBe([("newer", "proposed"), ("older", "opened")]);
        byRepo.Count.ShouldBe(2);
        store.Calls.ShouldBe([$"changes {runId} ", "changes  org/one"]);
    }

    private static ReviewFinalPromptService Service(FakeStore store)
    {
        var runs = new InMemoryReviewStore();
        var reads = new ReviewReadScope(runs, Options.Create(new ReviewSettings { Auth = { Mode = ReviewAuthModes.None } }),
            new CodeHostRouter([], Options.Create(new ReviewCodeHostSettings())));
        return new ReviewFinalPromptService(store, runs, reads, new ReviewViewer("admin", null, []), null!,
            Options.Create(new ReviewAgentSettings()));
    }

    private sealed class FakeStore : IReviewFinalPromptStore
    {
        public List<ReviewPromptChangeRequest> Rows { get; } = [];
        public List<string> Calls { get; } = [];

        public Task<List<ReviewContextPack>> ContextPacksAsync(Guid runId, CancellationToken ct)
        {
            Calls.Add($"packs {runId}");
            return Task.FromResult(new List<ReviewContextPack>());
        }

        public Task<List<ReviewPromptChangeRequest>> ChangeRequestsAsync(Guid? runId, string? repo, CancellationToken ct)
        {
            Calls.Add($"changes {runId} {repo}");
            return Task.FromResult(Rows.Where(r => runId is { } id ? r.RunId == id : r.Repo == repo).ToList());
        }
    }
}
