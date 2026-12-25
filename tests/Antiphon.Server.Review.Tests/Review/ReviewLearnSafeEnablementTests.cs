using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Review.Learn;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #204: the pure parts of safe learn-loop enablement. A repo's target layer and bundle come from <c>Review:Learn:TargetLayer</c>,
/// <c>TargetBundle</c> and the most specific <c>RepoTargets</c> entry; a proposal written above its signals' layer records their scope in
/// its file, and a run reads a scoped file only in that scope; auto-merge (on by default since 2026-12-08) never applies to a proposal that touches a
/// locked or <c>requiresHuman</c> check, directly or indirectly; a proposal not yet in a pull request can be A/B tested in place; and the
/// backfill reads an imported reply's comment id and body back from its event text.
/// </summary>
[Category("Unit")]
public class ReviewLearnSafeEnablementTests
{
    private static ReviewCheck Check(string id, bool requiresHuman = false, string prompt = "Flag a deploy config that adds the label without a reason.") =>
        ReviewCheckParser.Parse($$"""
            ---
            id: {{id}}
            title: Deploy labels have a reason
            severity: major
            status: active
            requiresHuman: {{(requiresHuman ? "true" : "false")}}
            triggers: {}
            ---
            # @model: Prompt
            {{prompt}}
            """, $".antiphon/review/checks/deploy/{id}.md", "deploy").Check!;

    [Test]
    public void The_target_layer_and_bundle_default_to_narrowest_and_a_repo_entry_overrides_them()
    {
        new ReviewLearnSettings().TargetFor("acme/widgets").ShouldBe(new ReviewLearnTarget("narrowest", null));
        // GitHub #204 (owner steer 2026-12-08): self-learning by default, which reverses this issue's first "auto-merge off by default".
        new ReviewLearnSettings().Eval.AutoMerge.ShouldBeTrue("auto-merge is on by default since the owner steer of 2026-12-08");
        new ReviewLearnSettings().Eval.BeforePullRequest.ShouldBeTrue();

        var bundle = new ReviewLearnTargetBundleSettings { Repo = "acme/review-config", Path = "teams/{team}", Branch = "learn" };
        var learn = new ReviewLearnSettings
        {
            TargetLayer = "Team",
            RepoTargets =
            [
                new ReviewLearnRepoTargetSettings { Repos = ["acme/*"], TargetBundle = bundle },
                new ReviewLearnRepoTargetSettings { Repos = ["acme/legacy"], TargetLayer = "narrowest" },
            ],
        };
        learn.TargetFor("other/app").ShouldBe(new ReviewLearnTarget("team", null));
        var acme = learn.TargetFor("acme/widgets");
        (acme.Layer, acme.Bundle).ShouldBe(("org", bundle), "a bundle without a layer under a narrowest entry is read as the org layer");
        learn.TargetFor("acme/legacy").IsNarrowest.ShouldBeTrue("the most specific entry wins");
        bundle.Layer = "team";
        learn.TargetFor("acme/widgets").Layer.ShouldBe("team");
        learn.Problems().ShouldBeEmpty();

        var bad = new ReviewLearnSettings
        {
            TargetLayer = "repo",
            TargetBundle = new ReviewLearnTargetBundleSettings { Layer = "facet" },
            RepoTargets = [new ReviewLearnRepoTargetSettings()],
        };
        bad.Problems().ShouldBe([
            "Review:Learn:TargetLayer is 'repo'; use narrowest, team, org.",
            "Review:Learn:TargetBundle needs a Repo (owner/name).",
            "Review:Learn:TargetBundle:Layer is 'facet'; use team or org.",
            "Review:Learn:RepoTargets:0 needs at least one entry in Repos (owner/name, owner/* or *).",
        ]);
        new ReviewSettings { Learn = bad }.SourceProblems().ShouldContain("Review:Learn:TargetLayer is 'repo'; use narrowest, team, org.");
    }

    [Test]
    public void A_proposal_written_above_its_layer_records_its_scope_and_only_runs_in_that_scope_read_it()
    {
        var proposal = new ReviewLearnProposal
        {
            Id = Guid.NewGuid(), LearnRunId = Guid.NewGuid(), Repo = "acme/widgets", Repos = ["acme/widgets"], LayerKind = ReviewLayerKinds.Repo,
            Team = "acme/platform", PathGlob = "src/Leasing/**",
        };
        ReviewLearnProposals.ScopeOf(proposal, ReviewLayerKinds.Repo).ShouldBe(ReviewFileScope.None, "written on its own layer: no scope");
        var scope = ReviewLearnProposals.ScopeOf(proposal, ReviewLayerKinds.Team);
        scope.Describe().ShouldBe("repos acme/widgets; paths src/Leasing/**");
        ReviewLearnProposals.ScopeOf(new ReviewLearnProposal { LayerKind = ReviewLayerKinds.Team, Team = "acme/platform" }, ReviewLayerKinds.Org).Teams
            .ShouldBe(["acme/platform"]);

        var patch = ReviewLearnProposals.PatchText("check:DEPLOY-1", "prompt", "Context: In `src/Leasing/**`: say which firewall.",
            ReviewLearnProposals.Provenance(proposal, []), scope);
        patch.ShouldStartWith("---\npatches: check:DEPLOY-1\nscope:\n  repos: [\"acme/widgets\"]\n  paths: [\"src/Leasing/**\"]\nprovenance:\n");
        ReviewPromptPatchFile.Parse(patch, "team acme/platform@aaaaaaaaaaaa", 1, "prompts/learn-1.patch.md").Problem.ShouldBeNull(patch);
        ReviewFileScope.Read(patch).Describe().ShouldBe(scope.Describe());
        scope.Applies("acme/widgets", "acme/platform").ShouldBeTrue();
        scope.Applies("acme/billing", "acme/platform").ShouldBeFalse();
        scope.Applies(null, null).ShouldBeTrue("a bundle read outside a run sees every file");
        new ReviewFileScope([], ["acme/platform"], []).Applies("acme/widgets", "platform").ShouldBeTrue("a team slug matches org/team");
        new ReviewFileScope([], ["acme/platform"], []).Applies("acme/widgets", null).ShouldBeFalse("a run with no team is not in a team scope");

        var newCheck = ReviewLearnProposals.NewCheckText("DEPLOY-FW", "Firewall labels", ReviewSeverity.Minor, "Flag it.", null, "why",
            ReviewLearnProposals.Provenance(proposal, []), scope);
        ReviewCheckParser.Parse(newCheck, "checks/learn/DEPLOY-FW.md", "learn").Errors.ShouldBeEmpty();

        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["prompts/learn-1.patch.md"] = patch,
            ["prompts/team.patch.md"] = "---\npatches: reviewer-brief\n---\n@append do-not-flag\n- Team rule.\n",
            ["checks/learn/DEPLOY-FW.md"] = newCheck,
        };
        var bundle = new ReviewBundle(ReviewLayerKinds.Team, "acme/platform", ReviewHost.GitHub, "acme/review-config", "", "abc", true, null, files, []);
        bundle.PatchFiles.Count().ShouldBe(2, "outside a run every file is read");
        var widgets = bundle.For("acme/widgets", "acme/platform");
        (widgets.PatchFiles.Count(), widgets.CheckFiles.Count()).ShouldBe((2, 1));
        var billing = bundle.For("acme/billing", "acme/platform");
        billing.PatchFiles.Select(p => p.Relative).ShouldBe(["prompts/team.patch.md"]);
        billing.CheckFiles.ShouldBeEmpty();
        billing.Hash.ShouldBe(bundle.Hash, "the scope changes what a run reads, not what the bundle holds");
    }

    [Test]
    public void Auto_merge_never_applies_to_a_proposal_that_touches_a_locked_or_requiresHuman_check_even_indirectly()
    {
        var guards = ReviewGuardSet.From(new ReviewLayerSettings { Guards = new ReviewLayerGuardSettings { LockChecks = ["SEC-*"] } }, []);
        var plain = Check("DEPLOY-1");
        var gated = Check("DEPLOY-2", requiresHuman: true);
        var locked = Check("SEC-0001");
        IReadOnlyList<ReviewCheck> before = [plain, gated, locked];

        ReviewLearnProposals.AutoMergeBlock(guards, before, before, "DEPLOY-1", "check:DEPLOY-1").ShouldBeNull("it touches no guarded check");
        ReviewLearnProposals.AutoMergeBlock(guards, before, before, "DEPLOY-2", "check:DEPLOY-2").ShouldBe("it changes check DEPLOY-2, which is requiresHuman.");
        ReviewLearnProposals.AutoMergeBlock(guards, before, before, "SEC-0001", "check:SEC-0001")!.ShouldStartWith("it changes check SEC-0001, which is locked (lockChecks SEC-*");
        ReviewLearnProposals.AutoMergeBlock(guards, before, before, null, "reviewer-brief")!
            .ShouldStartWith("it changes reviewer-brief, which every check reads, including DEPLOY-2 (requiresHuman), SEC-0001 (locked");
        ReviewLearnProposals.AutoMergeBlock(guards, [plain], [plain], null, "reviewer-brief").ShouldBeNull("no guarded check reads the brief");
        // Indirect: the change targets another check, but once merged the requiresHuman check reads differently.
        IReadOnlyList<ReviewCheck> after = [plain, Check("DEPLOY-2", requiresHuman: true, prompt: "Changed by a patch."), locked];
        ReviewLearnProposals.AutoMergeBlock(guards, before, after, "DEPLOY-1", "check:DEPLOY-1").ShouldBe("once merged, check DEPLOY-2 (requiresHuman) reads differently.");

        var proposal = new ReviewLearnProposal { AutoMergeBlock = "Auto-merge never applies: it changes check DEPLOY-2, which is requiresHuman." };
        var off = new ReviewLearnSettings { Eval = new ReviewLearnEvalSettings { AutoMerge = false } }.For("acme/widgets", "repo", null, null);
        var on = new ReviewLearnSettings().For("acme/widgets", "repo", null, null);
        ReviewLearnMerges.AutoMergeRefusal(off, new ReviewLearnProposal())!.ShouldContain("auto-merge is off (Review:Learn:Eval:AutoMerge)");
        ReviewLearnMerges.AutoMergeRefusal(on, proposal).ShouldBe(proposal.AutoMergeBlock);
        ReviewLearnMerges.AutoMergeRefusal(on, new ReviewLearnProposal()).ShouldBeNull();
    }

    [Test]
    public void A_proposal_not_yet_in_a_pull_request_is_ab_tested_in_place_and_the_backfill_reads_imported_replies()
    {
        ReviewLearnProposal P(string status, int? pr = null, string? file = "prompts/learn-1.patch.md") =>
            new() { Status = status, PullRequestNumber = pr, FilePath = file, PatchText = file is null ? null : "---\npatches: reviewer\n---\n" };
        ReviewLearnEvalService.Testable(P(ReviewLearnStatuses.Proposed)).ShouldBeTrue();
        ReviewLearnEvalService.Testable(P(ReviewLearnStatuses.Proposed, pr: 9001)).ShouldBeFalse("in a pull request it waits as awaiting-eval");
        ReviewLearnEvalService.Testable(P(ReviewLearnStatuses.Proposed, file: null)).ShouldBeFalse();
        ReviewLearnEvalService.Testable(P(ReviewLearnStatuses.AwaitingEval, pr: 9001)).ShouldBeTrue();
        ReviewLearnEvalService.Testable(P(ReviewLearnStatuses.Failed)).ShouldBeFalse();
        ReviewLearnPullRequests.WrittenLayer(new ReviewLearnProposal { LayerKind = "repo", TargetLayer = "team" }).ShouldBe("team");
        ReviewLearnPullRequests.WrittenLayer(new ReviewLearnProposal { LayerKind = "repo" }).ShouldBe("repo");

        var text = $"Not a bug: label X needs a reason.\n\n{ReviewThreadSync.Marker("7001")}";
        ReviewThreadSync.CommentIdOf(text).ShouldBe("7001");
        ReviewThreadSync.ReplyBody(text, "7001").ShouldBe("Not a bug: label X needs a reason.");
        ReviewThreadSync.CommentIdOf("A response typed in Antiphon.").ShouldBeNull();
        ReviewThreadSync.CommentIdOf("The thread was resolved. (code host thread T1 resolved)").ShouldBeNull();
    }
}
