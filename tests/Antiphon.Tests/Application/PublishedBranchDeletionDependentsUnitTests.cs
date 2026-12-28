using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="PublishedBranchDeletionDependents.FindAsync"/> over an in-memory
/// <see cref="IPublishedBranchDeletionDependentsStore"/> (CARD-1729 Phase 9): the terms are asked in order, the first
/// hit names its term, and every spelling of the branch is passed. C0824PublishedBranchDeletionTests keeps the
/// per-term rows on PostgreSQL; Phase9PublishedBranchDeletionDependentsStoreTests covers the queries.
/// </summary>
[Category("Unit")]
public sealed class PublishedBranchDeletionDependentsUnitTests
{
    private static readonly string[] Terms =
    [
        "owner_open", "worktree_base_branch", "worktree_base_task", "requested_worktree_base_task",
        "repair_source_open", "same_branch_open", "open_links", "pending_land_request", "card_not_done",
    ];

    [Test]
    public async Task No_dependent_asks_every_term_in_order_with_every_branch_spelling()
    {
        var store = new FakeStore();
        var op = new AgentTaskLanding { TaskId = Guid.NewGuid(), SourceFullRef = "refs/heads/feat/x" };

        (await PublishedBranchDeletionDependents.FindAsync(store, op, default)).ShouldBeNull();

        store.Asked.Select(a => a.Term).ShouldBe(Terms);
        store.Asked.ShouldAllBe(a => a.Owner == op.TaskId);
        store.Asked.Where(a => a.Names is not null).ShouldAllBe(a =>
            a.Names!.SequenceEqual(new[] { "feat/x", "refs/heads/feat/x", "origin/feat/x", "refs/remotes/origin/feat/x" }));
        store.Asked.Count(a => a.Names is not null).ShouldBe(4);
    }

    [Test]
    [Arguments(0)]
    [Arguments(3)]
    [Arguments(8)]
    public async Task The_first_hit_names_its_term_and_stops(int index)
    {
        var hit = Guid.NewGuid();
        var store = new FakeStore { HitTerm = Terms[index], Hit = hit };
        var op = new AgentTaskLanding { TaskId = Guid.NewGuid(), SourceFullRef = "feat/x" };

        (await PublishedBranchDeletionDependents.FindAsync(store, op, default)).ShouldBe(new BranchDependent(hit, Terms[index]));
        store.Asked.Count.ShouldBe(index + 1);
    }

    [Test]
    public async Task Of_several_links_the_same_one_is_named_every_time()
    {
        var owner = Guid.NewGuid();
        var low = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var high = Guid.Parse("00000000-0000-0000-0000-000000000002");
        OpenTaskBranchLinks Link(Guid id, string? target, Guid? review) => new(id, null, null, review, null, target, null, null, null);
        var op = new AgentTaskLanding { TaskId = owner, SourceFullRef = "refs/heads/feat/x" };
        List<OpenTaskBranchLinks> links = [Link(high, "feat/x", null), Link(Guid.NewGuid(), "master", owner), Link(low, "origin/feat/x", null)];

        (await PublishedBranchDeletionDependents.FindAsync(new FakeStore { Links = links }, op, default))
            .ShouldBe(new BranchDependent(low, "merge_target_open"));
        links.Reverse();
        (await PublishedBranchDeletionDependents.FindAsync(new FakeStore { Links = links }, op, default))
            .ShouldBe(new BranchDependent(low, "merge_target_open"));
    }

    private sealed class FakeStore : IPublishedBranchDeletionDependentsStore
    {
        public string? HitTerm { get; init; }
        public Guid Hit { get; init; }
        public List<OpenTaskBranchLinks> Links { get; init; } = [];
        public List<(string Term, Guid Owner, string[]? Names)> Asked { get; } = [];

        private Task<Guid?> Ask(string term, Guid owner, string[]? names = null)
        {
            Asked.Add((term, owner, names));
            return Task.FromResult(term == HitTerm ? (Guid?)Hit : null);
        }

        public Task<Guid?> FindOpenOwnerAsync(Guid owner, CancellationToken ct) => Ask("owner_open", owner);
        public Task<Guid?> FindOpenOnBaseBranchAsync(Guid owner, string[] names, CancellationToken ct) => Ask("worktree_base_branch", owner, names);
        public Task<Guid?> FindOpenOnBaseTaskAsync(Guid owner, CancellationToken ct) => Ask("worktree_base_task", owner);
        public Task<Guid?> FindOpenRequestingBaseTaskAsync(Guid owner, CancellationToken ct) => Ask("requested_worktree_base_task", owner);
        public Task<Guid?> FindOpenRepairAsync(Guid owner, CancellationToken ct) => Ask("repair_source_open", owner);
        public Task<Guid?> FindOpenOnSameBranchAsync(Guid owner, string[] names, CancellationToken ct) => Ask("same_branch_open", owner, names);
        public Task<List<OpenTaskBranchLinks>> ListOpenLinksAsync(Guid owner, CancellationToken ct)
        {
            Asked.Add(("open_links", owner, null));
            return Task.FromResult(Links);
        }

        public Task<Guid?> FindPendingLandRequestAsync(Guid owner, string[] names, CancellationToken ct) => Ask("pending_land_request", owner, names);
        public Task<Guid?> FindCardNotDoneAsync(Guid owner, string[] names, CancellationToken ct) => Ask("card_not_done", owner, names);
    }
}
