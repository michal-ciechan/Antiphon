using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// The pair-weighted overlap policy (CARD-0063 §2.3). The severity of two tasks sharing an area is
/// mostly a property of the two WORKSPACES and only secondarily of the area: two worktrees collide
/// at merge and cost a rebase, two shared checkouts collide immediately and area-independently.
/// </summary>
[Category("Unit")]
public class ScopeOverlapPolicyTests
{
    [Test]
    public void shared_against_shared_serialises()
    {
        ScopeResolver.PolicyFor(WorkspaceMode.Shared, WorkspaceMode.Shared, allAllow: false)
            .ShouldBe(ScopeOverlapPolicy.Serialise);
    }

    [Test]
    public void a_worktree_on_either_side_only_warns()
    {
        // Blocking a worktree dispatch throws away the parallelism worktrees exist to give, and in
        // 623 live tasks the hold never once protected anything.
        ScopeResolver.PolicyFor(WorkspaceMode.Worktree, WorkspaceMode.Shared, allAllow: false)
            .ShouldBe(ScopeOverlapPolicy.Warn);
        ScopeResolver.PolicyFor(WorkspaceMode.Shared, WorkspaceMode.Worktree, allAllow: false)
            .ShouldBe(ScopeOverlapPolicy.Warn);
        ScopeResolver.PolicyFor(WorkspaceMode.Worktree, WorkspaceMode.Worktree, allAllow: false)
            .ShouldBe(ScopeOverlapPolicy.Warn);
    }

    [Test]
    public void read_only_on_either_side_allows()
    {
        ScopeResolver.PolicyFor(WorkspaceMode.ReadOnly, WorkspaceMode.Shared, allAllow: false)
            .ShouldBe(ScopeOverlapPolicy.Allow);
        ScopeResolver.PolicyFor(WorkspaceMode.Shared, WorkspaceMode.ReadOnly, allAllow: false)
            .ShouldBe(ScopeOverlapPolicy.Allow);
    }

    [Test]
    public void an_all_allow_intersection_allows_even_the_shared_pair()
    {
        ScopeResolver.PolicyFor(WorkspaceMode.Shared, WorkspaceMode.Shared, allAllow: true)
            .ShouldBe(ScopeOverlapPolicy.Allow, "two docs tasks cost a bullet-order rebase");
    }

    [Test]
    public void the_weight_is_a_downgrade_and_never_an_upgrade()
    {
        // There is no allAllow value that can turn a Warn pair into a Serialise one.
        foreach (var allAllow in new[] { true, false })
        {
            ((int)ScopeResolver.PolicyFor(WorkspaceMode.Worktree, WorkspaceMode.Worktree, allAllow))
                .ShouldBeLessThanOrEqualTo((int)ScopeOverlapPolicy.Warn);
        }
    }

    [Test]
    public void serialise_defaults_on()
    {
        new DelegationSettings().SerialiseSharedWriters.ShouldBeTrue();
    }

    [Test]
    public void a_pair_reads_as_a_sentence()
    {
        ScopeResolver.DescribePair(WorkspaceMode.Shared, WorkspaceMode.Worktree)
            .ShouldBe("Shared ↔ Worktree");
    }
}
