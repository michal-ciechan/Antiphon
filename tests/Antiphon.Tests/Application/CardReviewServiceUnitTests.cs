using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="CardReviewService"/> over an in-memory <see cref="ICardReviewStore"/> (CARD-1729 Phase 9): the diff runs
/// against the worktree's base ref, falling back to the project's base branch; a missing card is NotFound and a card
/// without a current worktree is a conflict, before git is touched. Phase9CardReviewStoreTests covers the read on
/// PostgreSQL; CardReviewServiceIntegrationTests covers the git and session paths.
/// </summary>
[Category("Unit")]
public sealed class CardReviewServiceUnitTests
{
    [Test]
    public async Task Diff_uses_the_worktree_base_ref_or_the_project_base_branch()
    {
        var withBase = Card("feature/base");
        var withoutBase = Card(null);
        var git = new MockGitService();
        var service = Service(new FakeStore(withBase, withoutBase), git);

        (await service.GetDiffAsync(withBase.Id, default)).BaseBranch.ShouldBe("feature/base");
        (await service.GetDiffAsync(withoutBase.Id, default)).BaseBranch.ShouldBe("main");

        git.Operations.Select(o => (o.Method, o.Detail, o.RepoPath)).ShouldBe([
            ("GetWorktreeDiff", "feature/base", withBase.CurrentWorktree!.Path),
            ("GetWorktreeDiff", "main", withoutBase.CurrentWorktree!.Path)]);
    }

    [Test]
    public async Task Missing_card_is_not_found_and_a_card_without_a_worktree_is_a_conflict()
    {
        var bare = Card(null);
        bare.CurrentWorktree = null;
        var git = new MockGitService();
        var store = new FakeStore(bare);
        var service = Service(store, git);

        await Should.ThrowAsync<NotFoundException>(() => service.GetDiffAsync(Guid.NewGuid(), default));
        await Should.ThrowAsync<ConflictException>(() => service.GetDiffAsync(bare.Id, default));

        store.Reads.ShouldBe(2);
        git.Operations.ShouldBeEmpty();
    }

    private static CardReviewService Service(ICardReviewStore store, MockGitService git) =>
        new(store, git, gitHubService: null!, agentChannelService: null!, Options.Create(new GithubSettings()),
            NullLogger<CardReviewService>.Instance);

    private static Card Card(string? baseRef)
    {
        var project = new Project { Id = Guid.NewGuid(), Name = "p", BaseBranch = "main" };
        var card = new Card
        {
            Id = Guid.NewGuid(), Identifier = "CARD-0001", Title = "card",
            Board = new Board { Id = Guid.NewGuid(), Project = project, ProjectId = project.Id },
        };
        card.CurrentWorktree = new Worktree
        {
            Id = Guid.NewGuid(), Path = Path.Combine(Path.GetTempPath(), card.Id.ToString("N")),
            Branch = "feat/card", BaseRef = baseRef ?? string.Empty,
        };
        return card;
    }

    private sealed class FakeStore(params Card[] cards) : ICardReviewStore
    {
        public int Reads { get; private set; }

        public Task<Card?> FindCardForReviewAsync(Guid cardId, CancellationToken ct)
        {
            Reads++;
            return Task.FromResult(cards.FirstOrDefault(c => c.Id == cardId));
        }
    }
}
