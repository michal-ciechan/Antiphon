using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// <see cref="ReviewIntakeResolutionService"/> over an in-memory <see cref="IReviewIntakeResolutionStore"/> (CARD-1729
/// Phase 9): text that cannot be a change is refused before anything is read. Phase9ReviewIntakeResolutionStoreTests
/// covers the queries; ReviewIntakeResolverTests the resolution itself.
/// </summary>
[Category("Unit")]
public sealed class ReviewIntakeResolutionServiceUnitTests
{
    [Test]
    public async Task Empty_or_oversized_text_is_refused_without_a_read()
    {
        var store = new FakeStore();
        var service = new ReviewIntakeResolutionService(store, null!, Options.Create(new ReviewIntakeSettings()));

        await Should.ThrowAsync<ValidationException>(() => service.ResolveAsync(" ", default));
        await Should.ThrowAsync<ValidationException>(() =>
            service.ResolveAsync(new string('x', ReviewIntakeResolutionService.MaxTextChars + 1), default));

        store.Reads.ShouldBe(0);
    }

    [Test]
    public void The_known_repo_cap_is_the_stores()
    {
        ReviewIntakeResolutionService.MaxKnownRepos.ShouldBe(IReviewIntakeResolutionStore.MaxKnownRepos);
    }

    private sealed class FakeStore : IReviewIntakeResolutionStore
    {
        public int Reads { get; private set; }

        public Task<List<ReviewIntakeKnownRun>> RecentRunsAsync(int limit, CancellationToken ct)
        {
            Reads++;
            return Task.FromResult(new List<ReviewIntakeKnownRun>());
        }

        public Task<List<string>> KnownReposAsync(CancellationToken ct)
        {
            Reads++;
            return Task.FromResult(new List<string>());
        }

        public Task<Guid?> FindRunAsync(ReviewIntakeChange change, string repo, CancellationToken ct)
        {
            Reads++;
            return Task.FromResult<Guid?>(null);
        }
    }
}
