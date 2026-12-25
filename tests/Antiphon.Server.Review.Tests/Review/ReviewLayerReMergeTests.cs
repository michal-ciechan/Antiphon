using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #68 (overrides in layer bundles): the source watcher's agent re-merge of a layer whose upstream moved is drift-triggered per item
/// (a drifted-clean move only moves the lock, with no model call); a touched item goes to the agent with its three versions, the anchor map,
/// the guards and the upstream commits, through the layer's own merge chain; the gate approves without a person only with no conflict,
/// enough confidence, a small diff and no guarded part touched; the proposal is delivered as one labelled pull request per bundle per move
/// (merged when approved, reviewed with the merge check set when left for a person); and every merge is audited with its method, model,
/// confidence and hashes.
/// </summary>
[Category("Unit")]
public partial class ReviewLayerReMergeTests
{
    private const string OrgPin = "a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0";
    private const string OrgTip = "a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1";
    private const string TeamPin = "b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1";
    private const string Name = "layer-team-acme-payments-from-org";

    private const string OrgReviewer = """
        Org rules for every reviewer.
        <!-- @section: do-not-flag -->
        ## Do not flag
        - Missing XML docs.

        <!-- @section: legacy-hints -->
        ## Legacy
        Old hints.
        """;

    private const string TeamPatch = "---\npatches: reviewer\n---\n@append do-not-flag\n- Generated client code.\n";

    [Test]
    public async Task A_move_that_leaves_every_override_current_or_drifted_clean_only_moves_the_lock_without_a_model_call()
    {
        var host = Host(OrgReviewer.Replace("Old hints.", "New hints.", StringComparison.Ordinal));
        var agent = new FakeMergeAgent(new ReviewLayerMergeProposal(new Dictionary<string, string>(), 1, [], "unused"));
        var pins = new MemoryPinStore();
        using var services = Services(host, agent, pins);
        var watcher = Watcher(services, Settings());
        (await watcher.CheckAsync(CancellationToken.None)).ShouldHaveSingleItem().State.ShouldBe("moved");

        (await watcher.ReMergeMovedAsync(CancellationToken.None)).ShouldBe(1);

        agent.Requests.ShouldBeEmpty("drifted-clean items need no merge");
        var accepted = pins.Events.ShouldHaveSingleItem();
        (accepted.Actor, accepted.MergeMethod, accepted.MergeConfidence).ShouldBe((ReviewLayerReMerge.Actor, ReviewLayerReMerge.LockRefresh, 1.0));
        accepted.Draft.ShouldNotBeNull().ShouldContain("method: lock-refresh");
        accepted.OldHash.ShouldNotBeNull().ShouldNotBe(accepted.NewHash.ShouldNotBeNull(), "the new lock is part of the layer's files");
        accepted.FlaggedOutputs.ShouldBe(["sources.lock"]);
        watcher.Status.ShouldHaveSingleItem().State.ShouldBe("current");
    }

    [Test]
    public async Task A_touched_item_is_merged_by_the_layers_chain_from_three_versions_and_delivered_as_one_labelled_pull_request_that_is_merged()
    {
        var host = Host(OrgReviewer.Replace("- Missing XML docs.", "- Missing XML docs or comments.", StringComparison.Ordinal));
        host.RangeCommits[("acme/review-config", OrgPin, OrgTip)] = [new CodeHostCommit(OrgTip, [OrgPin], "Widen do-not-flag to comments\n\nBody.")];
        var merged = TeamPatch.Replace("- Generated client code.", "- Generated client code (also its comments).", StringComparison.Ordinal);
        var agent = new FakeMergeAgent(new ReviewLayerMergeProposal(new Dictionary<string, string> { ["prompts/append.patch.md"] = merged }, 0.95, [],
            "Upstream widened do-not-flag; the append still applies.")
        {
            Items = [new ReviewLayerMergeRationale("prompts/append.patch.md", "The team's bullet now covers comments too.", 0.95)],
        });
        var pins = new MemoryPinStore();
        var settings = Settings(layers => layers.MergeDelivery = ReviewLayerSettings.DeliverPullRequest);
        settings.Layers.Teams["acme/payments"].MergeChain = "completions-team";
        using var services = Services(host, agent, pins);
        var watcher = Watcher(services, settings);
        await watcher.CheckAsync(CancellationToken.None);

        var draft = await watcher.ReMergeAsync(Name, CancellationToken.None);

        // The agent got the touched item only, with three versions, the anchor map, the guards and the commits, on the layer's own chain.
        var request = agent.Requests.ShouldHaveSingleItem();
        request.Chain.ShouldBe("completions-team");
        var item = request.Items.ShouldHaveSingleItem();
        (item.File, item.Kind, item.State, item.Target).ShouldBe(("prompts/append.patch.md", "prompt", ReviewDriftStates.DriftedTouched, "reviewer"));
        item.Override.ShouldBe(TeamPatch);
        var part = item.Parts.ShouldHaveSingleItem();
        (part.Name, part.State).ShouldBe(("do-not-flag", ReviewLayerItemPart.Changed));
        part.LockedText.ShouldNotBeNull().ShouldContain("- Missing XML docs.");
        part.LockedText.ShouldNotContain("or comments");
        part.NewText.ShouldNotBeNull().ShouldContain("or comments");
        part.LockedHash.ShouldNotBe(part.NewHash);
        request.Commits.ShouldHaveSingleItem().ShouldBe($"{OrgTip[..12]} Widen do-not-flag to comments");
        request.Guards.ShouldContain(g => g.Contains("reviewer-brief#answer-format", StringComparison.Ordinal));

        // The gate passed: one labelled pull request to the bundle's repo, under its folder, merged by Antiphon.
        (draft.Gate, draft.MergeMethod, draft.DiffLines).ShouldBe((ReviewLayerReMerge.AutoApproved, ReviewLayerReMerge.AgentMethod, 2));
        draft.Items.ShouldNotBeNull().ShouldHaveSingleItem().Rationale.ShouldBe("The team's bullet now covers comments too.");
        var (target, pr) = host.OpenedPullRequests.ShouldHaveSingleItem();
        target.Repo.ShouldBe("acme/payments-review");
        pr.Labels.ShouldBe([ReviewLayerSettings.DefaultMergeLabel]);
        pr.Files.Keys.ShouldBe(["teams/payments/prompts/append.patch.md", "teams/payments/sources.lock"], ignoreOrder: true);
        pr.Files["teams/payments/sources.lock"].ShouldContain($"sha: {OrgTip}");
        pr.Files["teams/payments/sources.lock"].ShouldContain("method: agent, model: \"top-tier\", confidence: 0.95, approvedBy: \"auto\"");
        pr.Title.ShouldBe($"Review layer re-merge: team acme/payments onto org {OrgTip[..12]}");
        pr.Body.ShouldContain("The team's bullet now covers comments too.");
        pr.Body.ShouldContain("Evidence (optional)");
        host.Opened(9001).Merges.ShouldHaveSingleItem();
        host.Opened(9001).Labels.ShouldBe([ReviewLayerSettings.DefaultMergeLabel]);

        // GitHub #68 (owner steer 2026-12-08): the pull request body, its commits and the merge commit carry the justification, summary line first.
        var commit = host.Opened(9001).MergeCommits.ShouldHaveSingleItem();
        commit.Title.ShouldBe($"review layers: re-merge team acme/payments onto org {OrgTip[..12]} (#9001)");
        pr.Body.Split('\n')[2].ShouldStartWith($"Auto-approved (rule confident-merge): team acme/payments re-merged onto org {OrgPin[..12]} -> {OrgTip[..12]}");
        commit.Message.ShouldStartWith("Auto-approved (rule confident-merge)");
        foreach (var text in new[] { pr.Body, pr.CommitMessage, commit.Message })
        {
            text.ShouldContain($"`{OrgPin}` -> `{OrgTip}`");
            text.ShouldContain($"{OrgTip[..12]} Widen do-not-flag to comments");
            text.ShouldContain("`prompts/append.patch.md` (reviewer): drifted-touched [do-not-flag changed] - The team's bullet now covers comments too.");
            text.ShouldContain("chain `completions-team`, model `top-tier`, prompt version `layer-merge@test`");
            text.ShouldContain("- Confidence: 0.95, bar 0.80 (set by Review:Layers:MergeMinConfidence)");
            text.ShouldContain("- Changed lines: 2, limit no limit (set by Review:Layers:MergeMaxDiffLines)");
            text.ShouldContain("checked, none touched");
            text.ShouldContain("reviewer-brief#answer-format");
            text.ShouldContain("None of them is touched.");
            text.ShouldContain("auto-approved by `antiphon:agent-remerge` under rule `confident-merge`");
        }

        commit.Message.ShouldContain("- None was gathered (Review:Layers:MergeEvidence is off).");
        commit.Message.ShouldContain("- antiphon:agent-remerge: the gate auto-approved it under rule `confident-merge`");
        commit.Message.ShouldContain("- Pull request: https://github.com/acme/payments-review/pull/9001");
        (draft.ApprovalRule, draft.PromptVersion, draft.FromSha).ShouldBe((ReviewLayerReMerge.RuleConfidentMerge, "layer-merge@test", OrgPin));
        draft.MergeGate.ShouldBe(new ReviewLayerMergeGateDto(0.8, "Review:Layers:MergeMinConfidence", 0, "Review:Layers:MergeMaxDiffLines"));

        // Audited: who approved, how, with which model and confidence, the hashes and the pull request.
        var accepted = pins.Events.ShouldHaveSingleItem();
        (accepted.Actor, accepted.MergeMethod, accepted.MergeModel, accepted.MergeConfidence, accepted.PullRequestUrl)
            .ShouldBe((ReviewLayerReMerge.Actor, "agent", "top-tier", 0.95, "https://github.com/acme/payments-review/pull/9001"));
        accepted.OldHash.ShouldBe(draft.OldHash);
        accepted.NewHash.ShouldBe(draft.NewHash);
        accepted.Note.ShouldNotBeNull().ShouldContain("(rule confident-merge): confidence 0.95 >= bar 0.80 (Review:Layers:MergeMinConfidence), 2 changed line(s), "
            + "limit no limit (Review:Layers:MergeMaxDiffLines)");
        accepted.Note.ShouldContain($"prompt layer-merge@test; upstream {OrgPin} -> {OrgTip}");
        accepted.Draft.ShouldNotBeNull().ShouldContain("## Justification");
        watcher.Status.ShouldHaveSingleItem().State.ShouldBe("current");
    }

    /// <summary>
    /// GitHub #68 (owner steer 2026-12-08): self-learning by default (no changed-line limit), with the bar and the limit overridable per layer: a
    /// stricter limit on one bundle holds that layer's re-merge for a person while another layer, whose layer.yaml sets its own bar, is approved
    /// without one; each draft names the effective values and the layer that set them.
    /// </summary>
    [Test]
    public async Task By_default_a_re_merge_has_no_diff_limit_and_a_stricter_per_layer_limit_holds_only_that_layers_re_merge()
    {
        new ReviewLayerSettings().MergeMaxDiffLines.ShouldBe(0, "self-learning by default: no changed-line limit");

        var host = Host(OrgReviewer.Replace("- Missing XML docs.", "- Missing XML docs or comments.", StringComparison.Ordinal));
        host.FileContents[(TeamPin, "teams/payments/layer.yaml")] = "name: payments\nparent: org\nmerge:\n  minConfidence: 0.9\n";
        host.FileContents[(TeamPin, "teams/billing/layer.yaml")] = "name: billing\nparent: org\n";
        host.FileContents[(TeamPin, "teams/billing/sources.lock")] = host.FileContents[(TeamPin, "teams/payments/sources.lock")];
        host.FileContents[(TeamPin, "teams/billing/prompts/append.patch.md")] = TeamPatch;
        // A big merge: well over the old default of 40 changed lines.
        var merged = TeamPatch.Replace("- Generated client code.",
            "- Generated client code (also its comments).\n" + string.Join("\n", Enumerable.Range(1, 45).Select(i => $"- Generated file {i}.")),
            StringComparison.Ordinal);
        var agent = new FakeMergeAgent(new ReviewLayerMergeProposal(new Dictionary<string, string> { ["prompts/append.patch.md"] = merged }, 0.95, [], "ok"));
        var pins = new MemoryPinStore();
        var settings = Settings(layers => layers.Teams["acme/billing"] = new ReviewBundleSourceSettings
        {
            Repo = "acme/payments-review", Path = "teams/billing", Sha = TeamPin, MergeMaxDiffLines = 10,
        });
        using var services = Services(host, agent, pins);
        var watcher = Watcher(services, settings);
        (await watcher.CheckAsync(CancellationToken.None)).Count(s => s.State == "moved").ShouldBe(2);

        var payments = await watcher.ReMergeAsync(Name, CancellationToken.None);
        var billing = await watcher.ReMergeAsync("layer-team-acme-billing-from-org", CancellationToken.None);

        payments.DiffLines.ShouldNotBeNull().ShouldBeGreaterThan(40);
        payments.Gate.ShouldBe(ReviewLayerReMerge.AutoApproved);
        payments.MergeGate.ShouldBe(new ReviewLayerMergeGateDto(0.9, "team acme/payments layer.yaml merge.minConfidence", 0, "Review:Layers:MergeMaxDiffLines"));
        payments.Text.ShouldContain("- Confidence: 0.95, bar 0.90 (set by team acme/payments layer.yaml merge.minConfidence)");

        billing.Gate.ShouldBe(ReviewLayerReMerge.HumanGate);
        billing.MergeGate.ShouldBe(new ReviewLayerMergeGateDto(0.8, "Review:Layers:MergeMinConfidence", 10, "Review:Layers:Teams:acme/billing:MergeMaxDiffLines"));
        billing.Reasons.ShouldBe([$"the diff is {billing.DiffLines} lines, over 10 (Review:Layers:Teams:acme/billing:MergeMaxDiffLines)"]);
        billing.ApprovalRule.ShouldBeNull();
        billing.Text.ShouldContain("Held for a person (the diff is");
        billing.Text.ShouldContain("- Changed lines: 47, limit 10 (set by Review:Layers:Teams:acme/billing:MergeMaxDiffLines)");

        pins.Events.ShouldHaveSingleItem().SourceName.ShouldBe(Name);
        watcher.Status.Single(s => s.Name == "layer-team-acme-billing-from-org").State.ShouldBe("moved");
    }

    [Test]
    public void Per_layer_gate_values_are_validated_at_startup_and_when_a_layer_yaml_is_read()
    {
        var settings = new ReviewLayerSettings
        {
            Teams = new(StringComparer.OrdinalIgnoreCase)
            {
                ["acme/x"] = new ReviewBundleSourceSettings { Repo = "acme/x-review", Sha = TeamPin, MergeMinConfidence = 1.5, MergeMaxDiffLines = -1 },
            },
        };
        settings.Problems().ShouldBe(["Review:Layers:Teams:acme/x:MergeMinConfidence is 1.5; use a value from 0 to 1.",
            "Review:Layers:Teams:acme/x:MergeMaxDiffLines is -1; use 0 (no limit) or more."]);

        var problems = new List<string>();
        ReviewBundleLayerFile.Parse("name: x\nmerge:\n  minConfidence: 0.75\n  maxDiffLines: 12\n", "team acme/x", problems).Merge
            .ShouldBe(new ReviewLayerMergeOverrides(0.75, 12));
        problems.ShouldBeEmpty();
        ReviewBundleLayerFile.Parse("name: x\nmerge:\n  minConfidence: 2\n  maxDiffLines: -3\n", "team acme/x", problems).Merge
            .ShouldBe(ReviewLayerMergeOverrides.None);
        problems.ShouldBe(["team acme/x: layer.yaml merge.minConfidence '2' is not a number from 0 to 1; it was left out.",
            "team acme/x: layer.yaml merge.maxDiffLines '-3' is not 0 (no limit) or more; it was left out."]);
    }

    [Test]
    public async Task A_guarded_anchor_a_big_diff_or_a_resolved_copy_keeps_the_gate_with_a_person_and_the_pull_request_is_reviewed_with_the_merge_check_set()
    {
        // The org locks do-not-flag for the layers below it; the team's patch of it is a guarded part, whatever the confidence.
        var host = Host(OrgReviewer.Replace("- Missing XML docs.", "- Missing XML docs or comments.", StringComparison.Ordinal),
            orgLayer: "name: org\nguards:\n  lockAnchors: [do-not-flag]\n");
        var merged = TeamPatch.Replace("- Generated client code.", "- Generated client code (also its comments).", StringComparison.Ordinal);
        var agent = new FakeMergeAgent(new ReviewLayerMergeProposal(new Dictionary<string, string> { ["prompts/append.patch.md"] = merged }, 0.99, [], "ok"));
        var reviewer = new FakeReviewer();
        var pins = new MemoryPinStore();
        var settings = Settings(layers =>
        {
            layers.MergeDelivery = ReviewLayerSettings.DeliverPullRequest;
            layers.MergeLabels = ["review-config", "layer-merge"];
            layers.MergeReviewCheckIds = ["LAYER-0001"];
        });
        using (var services = Services(host, agent, pins, reviewer))
        {
            var watcher = Watcher(services, settings);
            await watcher.CheckAsync(CancellationToken.None);
            var draft = await watcher.ReMergeAsync(Name, CancellationToken.None);

            draft.Gate.ShouldBe(ReviewLayerReMerge.HumanGate);
            draft.GuardHits.ShouldNotBeNull().ShouldHaveSingleItem().ShouldContain("reviewer#do-not-flag");
            draft.Reasons.ShouldNotBeNull().ShouldContain("1 guarded part(s) touched");
            var (_, pr) = host.OpenedPullRequests.ShouldHaveSingleItem();
            pr.Labels.ShouldBe(["review-config", "layer-merge"]);
            pr.Files["teams/payments/sources.lock"].ShouldContain("approvedBy: \"pending\"");
            host.Opened(9001).Merges.ShouldBeEmpty("a person approves it");
            var review = reviewer.Requests.ShouldHaveSingleItem();
            (review.Repo, review.PrNumber, review.ChecksFolder).ShouldBe(("acme/payments-review", 9001, (string?)null));
            review.CheckIds.ShouldNotBeNull().ShouldBe(["LAYER-0001"]);
            draft.ReviewRunId.ShouldBe(reviewer.RunId);
            pins.Events.ShouldBeEmpty();
            watcher.Status.ShouldHaveSingleItem().State.ShouldBe("moved");
        }

        // A diff over the bar and a resolved copy of the parent's prompt (not a patch) keep it with a person too; delivered as a draft.
        var big = Host(OrgReviewer.Replace("- Missing XML docs.", "- Missing XML docs or comments.", StringComparison.Ordinal));
        var copying = new FakeMergeAgent(new ReviewLayerMergeProposal(new Dictionary<string, string>
        {
            ["prompts/append.patch.md"] = merged, ["prompts/reviewer.md"] = "Org rules, resolved by hand.\n",
        }, 0.99, [], "Copied the prompt."));
        using (var services = Services(big, copying, new MemoryPinStore()))
        {
            var watcher = Watcher(services, Settings(layers => layers.MergeMaxDiffLines = 2));
            await watcher.CheckAsync(CancellationToken.None);
            var draft = await watcher.ReMergeAsync(Name, CancellationToken.None);

            draft.Gate.ShouldBe(ReviewLayerReMerge.HumanGate);
            draft.Conflicts.ShouldNotBeNull().ShouldHaveSingleItem().ShouldContain("prompts/reviewer.md is a resolved copy of the parent's file");
            draft.Reasons.ShouldNotBeNull().ShouldContain("the diff is 3 lines, over 2 (Review:Layers:MergeMaxDiffLines)");
            big.OpenedPullRequests.ShouldBeEmpty("the default delivery keeps the proposal at the source's gate");
            draft.PullRequestNumber.ShouldBeNull();
        }
    }

    /// <summary>
    /// GitHub #165 follow-up: with <c>Review:Layers:MergeEvidence</c>, the re-merge pull request gets the layer at its head (branch and commit)
    /// replayed against the current pin on the golden set; an approved re-merge waits for it, the table is posted on the pull request, and it is
    /// merged and accepted only when nothing regressed, else it goes to a person with the regression.
    /// </summary>
    [Test]
    public async Task With_merge_evidence_an_approved_re_merge_waits_for_its_layer_at_the_branch_against_the_current_pin_then_merges_or_goes_to_a_person()
    {
        var merged = TeamPatch.Replace("- Generated client code.", "- Generated client code (also its comments).", StringComparison.Ordinal);
        var proposal = new ReviewLayerMergeProposal(new Dictionary<string, string> { ["prompts/append.patch.md"] = merged }, 0.95, [], "ok");
        var settings = Settings(layers =>
        {
            layers.MergeDelivery = ReviewLayerSettings.DeliverPullRequest;
            layers.MergeEvidence = true;
        });
        var head = new string('9', 40);

        var host = Host(OrgReviewer.Replace("- Missing XML docs.", "- Missing XML docs or comments.", StringComparison.Ordinal));
        var evidence = new FakeEvidence();
        var pins = new MemoryPinStore();
        using (var services = Services(host, new FakeMergeAgent(proposal), pins, evidence: evidence))
        {
            var watcher = Watcher(services, settings);
            await watcher.CheckAsync(CancellationToken.None);
            var draft = await watcher.ReMergeAsync(Name, CancellationToken.None);

            draft.Gate.ShouldBe(ReviewLayerReMerge.AutoApproved);
            var start = evidence.Started.ShouldHaveSingleItem();
            (start.Layer, start.Name, start.Ref, start.Sha, start.Suite)
                .ShouldBe(("team", "acme/payments", $"antiphon/layer-merge-team-acme-payments-{OrgTip[..12]}", head, "golden"));
            var running = draft.Evidence.ShouldNotBeNull();
            (running.State, running.HoldsMerge, running.BaselineEvalId, running.CandidateEvalId, running.Variant)
                .ShouldBe((ReviewLayerMergeEvidenceDto.Running, true, "pin00001", "cand0001", "layer-team-acme-payments-999999999999"));
            host.OpenedPullRequests.ShouldHaveSingleItem().Draft.Body.ShouldContain("Evidence: Antiphon replays the suite `golden`");
            host.Opened(9001).Merges.ShouldBeEmpty("the merge waits for the evidence");
            pins.Events.ShouldBeEmpty();
            watcher.Status.ShouldHaveSingleItem().State.ShouldBe("moved");

            (await watcher.AdvanceEvidenceAsync(CancellationToken.None)).ShouldBe(0, "a case run is still pending");

            evidence.Result = new ReviewLayerEvidenceResult(0, ReviewLayerCandidateEvals.NoRegression, [], "No regression on suite golden.", "### Eval evidence\ntable");
            (await watcher.AdvanceEvidenceAsync(CancellationToken.None)).ShouldBe(1);
            evidence.Read.ShouldHaveSingleItem().ShouldBe(("pin00001", "cand0001"), "read once more, now scored");
            host.Opened(9001).ConversationReplies.ShouldHaveSingleItem().ShouldStartWith("### Eval evidence\ntable\n\n<!-- antiphon-layer-evidence:");
            host.Opened(9001).Merges.ShouldHaveSingleItem().HeadSha.ShouldBe(head);
            host.Opened(9001).MergeCommits.ShouldHaveSingleItem().Message
                .ShouldContain("the gate auto-approved it under rule `confident-merge` and the eval evidence (no-regression)");
            host.Opened(9001).MergeCommits.Single().Message.ShouldContain("- Suite `golden`: no-regression (current pin eval pin00001, candidate eval cand0001)");
            pins.Events.ShouldHaveSingleItem().Note.ShouldNotBeNull().ShouldContain("eval evidence on suite golden: no-regression; merged https://github.com/acme/payments-review/pull/9001.");
            watcher.Status.ShouldHaveSingleItem().State.ShouldBe("current");
            var attached = watcher.DraftFor(Name, OrgTip).ShouldNotBeNull().Evidence.ShouldNotBeNull();
            (attached.State, attached.Decision, attached.Posted, attached.HoldsMerge)
                .ShouldBe((ReviewLayerMergeEvidenceDto.Attached, ReviewLayerCandidateEvals.NoRegression, true, false));
            (await watcher.AdvanceEvidenceAsync(CancellationToken.None)).ShouldBe(0, "attached evidence is not read again");
        }

        // A regression keeps the pull request open for a person, with the table on it and the regression as the reason.
        var regressing = Host(OrgReviewer.Replace("- Missing XML docs.", "- Missing XML docs or comments.", StringComparison.Ordinal));
        var regressed = new FakeEvidence
        {
            Result = new ReviewLayerEvidenceResult(0, ReviewLayerCandidateEvals.Regressed,
                ["The case lease regresses: must find src/Lease.cs held at the current pin and fails with the candidate."], "Regressed.", "### Eval evidence\nregressed"),
        };
        var noPins = new MemoryPinStore();
        using (var services = Services(regressing, new FakeMergeAgent(proposal), noPins, evidence: regressed))
        {
            var watcher = Watcher(services, settings);
            await watcher.CheckAsync(CancellationToken.None);
            await watcher.ReMergeAsync(Name, CancellationToken.None);
            (await watcher.AdvanceEvidenceAsync(CancellationToken.None)).ShouldBe(1);

            var draft = watcher.DraftFor(Name, OrgTip).ShouldNotBeNull();
            draft.Gate.ShouldBe(ReviewLayerReMerge.HumanGate);
            draft.Reasons.ShouldNotBeNull().ShouldContain("the eval evidence regresses: The case lease regresses: must find src/Lease.cs held at the current pin and fails with the candidate.");
            draft.Evidence.ShouldNotBeNull().Decision.ShouldBe(ReviewLayerCandidateEvals.Regressed);
            regressing.Opened(9001).ConversationReplies.ShouldHaveSingleItem().ShouldStartWith("### Eval evidence\nregressed\n\n<!-- antiphon-layer-evidence:");
            regressing.Opened(9001).Merges.ShouldBeEmpty();
            noPins.Events.ShouldBeEmpty();
            watcher.Status.ShouldHaveSingleItem().State.ShouldBe("moved");
        }
    }

    [Test]
    public void The_agent_answer_carries_a_rationale_per_item_and_a_decision_row_records_the_merge_it_took()
    {
        var parsed = CompletionReviewLayerMergeAgent.Parse(
            "{\"files\": {}, \"confidence\": 0.7, \"conflicts\": [], \"summary\": \"s\", \"items\": [{\"file\": \"workflow.yaml\", \"rationale\": \"kept the skip\", \"confidence\": 2}, {\"rationale\": \"no file\"}]}");
        parsed.Items.ShouldHaveSingleItem().ShouldBe(new ReviewLayerMergeRationale("workflow.yaml", "kept the skip", 1.0));

        var draft = new ReviewSourceDraftDto(OrgTip, "text", "completions-deep", "top-tier", 0, DateTime.UtcNow, ReviewLayerReMerge.Method, 0.9)
        {
            MergeMethod = ReviewLayerReMerge.AgentMethod, OldHash = "old", NewHash = "new", PullRequestUrl = "https://github.com/acme/x/pull/1",
        };
        var row = new ReviewSourcePinEvent { Actor = "octocat" }.WithMerge(draft);
        (row.MergeMethod, row.MergeModel, row.MergeConfidence, row.OldHash, row.NewHash, row.PullRequestUrl)
            .ShouldBe(("agent", "top-tier", 0.9, "old", "new", "https://github.com/acme/x/pull/1"));
        new ReviewSourcePinEvent().WithMerge(draft with { Method = null }).MergeMethod.ShouldBeNull("a conversion draft is not a merge");

        new ReviewLayerSettings { MergeDelivery = "email", MergeMaxDiffLines = -1 }.Problems()
            .ShouldBe(["Review:Layers:MergeMaxDiffLines is -1; use 0 (no limit) or more.",
                "Review:Layers:MergeDelivery is 'email'; use draft or pull-request."]);
    }

    private static ReviewSettings Settings(Action<ReviewLayerSettings>? configure = null)
    {
        var layers = new ReviewLayerSettings
        {
            Teams = new(StringComparer.OrdinalIgnoreCase)
            {
                ["acme/payments"] = new ReviewBundleSourceSettings { Repo = "acme/payments-review", Path = "teams/payments", Sha = TeamPin },
            },
        };
        configure?.Invoke(layers);
        return new ReviewSettings { Layers = layers };
    }

    /// <summary>The team bundle (one append patch of the org's reviewer prompt, locked to <see cref="OrgPin"/>) and the org at both commits.</summary>
    private static ScriptedCodeHost Host(string orgReviewerAtTip, string? orgLayer = null)
    {
        var host = new ScriptedCodeHost();
        host.Capabilities = host.Capabilities with { CanReadFiles = true, CanOpenPullRequests = true };
        host.FileContents[(TeamPin, "teams/payments/layer.yaml")] = "name: payments\nparent: org\n";
        host.FileContents[(TeamPin, "teams/payments/sources.lock")] =
            "parents:\n  org: { repo: acme/review-config, path: company, ref: main, sha: " + OrgPin + " }\n";
        host.FileContents[(TeamPin, "teams/payments/prompts/append.patch.md")] = TeamPatch;
        host.FileContents[(OrgPin, "company/prompts/reviewer.md")] = OrgReviewer;
        host.FileContents[(OrgTip, "company/prompts/reviewer.md")] = orgReviewerAtTip;
        if (orgLayer is not null)
            host.FileContents[(OrgTip, "company/layer.yaml")] = orgLayer;
        host.RefComparisons[("acme/review-config", OrgPin, "main")] = new CodeHostComparison(OrgPin, OrgTip, OrgPin, 1, 0,
            [new("company/prompts/reviewer.md", CodeHostFileStatus.Modified, 1, 1)]);
        host.RefComparisons[("acme/review-config", OrgTip, "main")] = new CodeHostComparison(OrgTip, OrgTip, OrgTip, 0, 0, []);
        host.RangeDiffs[("acme/review-config", OrgPin, OrgTip)] = "diff --git a/company/prompts/reviewer.md b/company/prompts/reviewer.md\n";
        return host;
    }

    private static ReviewSourceWatcher Watcher(ServiceProvider services, ReviewSettings settings) =>
        new(services.GetRequiredService<IServiceScopeFactory>(), Options.Create(settings), TimeProvider.System, NullLogger<ReviewSourceWatcher>.Instance);

    private static ServiceProvider Services(ScriptedCodeHost host, IReviewLayerMergeAgent agent, IReviewSourcePinStore pins, IReviewLayerMergeReviewer? reviewer = null,
        IReviewLayerEvidenceEvals? evidence = null, MemoryEvidenceStore? evidenceStore = null)
    {
        var services = new ServiceCollection()
            .AddSingleton<ICodeHost>(host)
            .AddSingleton(Options.Create(new ReviewCodeHostSettings
            {
                Hosts = new(StringComparer.OrdinalIgnoreCase) { [ReviewCodeHostSettings.DefaultGitHubHostId] = new ReviewCodeHost() },
            }))
            .AddScoped<CodeHostRouter>()
            .AddSingleton(agent)
            .AddSingleton(pins);
        if (reviewer is not null)
            services.AddSingleton(reviewer);
        if (evidence is not null)
            services.AddSingleton(evidence);
        if (evidence is not null || evidenceStore is not null)
            services.AddSingleton<IReviewLayerEvidenceStore>(evidenceStore ?? new MemoryEvidenceStore((MemoryPinStore)pins));
        return services.BuildServiceProvider();
    }

    /// <summary>GitHub #165 follow-up: the layer evidence evals, started and read without a database or a model.</summary>
    internal sealed class FakeEvidence : IReviewLayerEvidenceEvals
    {
        public List<ReviewLayerEvidenceRequest> Started { get; } = [];

        public List<(string Baseline, string Candidate)> Read { get; } = [];

        public ReviewLayerEvidenceResult Result { get; set; } = new(1, null, [], null, null);
        public Exception? StartFailure { get; set; }

        public Task<ReviewLayerEvidenceStarted> StartAsync(ReviewLayerEvidenceRequest request, CancellationToken ct)
        {
            Started.Add(request);
            if (StartFailure is not null)
                throw StartFailure;
            var name = ReviewLayerCandidateEvals.VariantName(new ReviewBundleOverride { Layer = request.Layer, Name = request.Name, Ref = request.Ref, Sha = request.Sha });
            return Task.FromResult(new ReviewLayerEvidenceStarted(name, request.Suite, "pin00001", "cand0001"));
        }

        public Task<ReviewLayerEvidenceResult> ResultAsync(string baselineEvalId, string candidateEvalId, string title,
            ReviewLayerEvidenceRequest expected, CancellationToken ct)
        {
            if (Result.Pending == 0)
                Read.Add((baselineEvalId, candidateEvalId));
            return Task.FromResult(Result);
        }
    }

    private sealed class FakeMergeAgent(ReviewLayerMergeProposal proposal) : IReviewLayerMergeAgent
    {
        public List<ReviewLayerMergeRequest> Requests { get; } = [];

        public Task<ReviewLayerMergeProposal> MergeAsync(ReviewLayerMergeRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(proposal with { Model = "top-tier", PromptVersion = "layer-merge@test" });
        }
    }

    private sealed class FakeReviewer : IReviewLayerMergeReviewer
    {
        public Guid RunId { get; } = Guid.NewGuid();

        public List<ReviewLayerMergeReviewRequest> Requests { get; } = [];

        public Task<Guid> ReviewAsync(ReviewLayerMergeReviewRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(RunId);
        }
    }

    internal sealed class MemoryPinStore : IReviewSourcePinStore
    {
        public List<ReviewSourcePinEvent> Events { get; } = [];

        public Task<IReadOnlyList<ReviewSourcePinEvent>> EventsForAsync(IReadOnlyCollection<string> sourceNames, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ReviewSourcePinEvent>>(Events.Where(e => sourceNames.Contains(e.SourceName)).ToList());

        public Task<IReadOnlyList<ReviewSourcePinEvent>> HistoryAsync(string sourceName, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ReviewSourcePinEvent>>(Events.Where(e => e.SourceName == sourceName).OrderByDescending(e => e.At).ToList());

        public Task AddAsync(ReviewSourcePinEvent pinEvent, CancellationToken ct)
        {
            Events.Add(pinEvent);
            return Task.CompletedTask;
        }
    }

    [Test]
    public async Task C2338_Restart_polls_the_original_pair_and_merges_the_evaluated_head()
    {
        var ct = CancellationToken.None;
        var head = new string('9', 40);
        var settings = Settings(layers =>
        {
            layers.MergeDelivery = ReviewLayerSettings.DeliverPullRequest;
            layers.MergeEvidence = true;
        });
        var host = Host(OrgReviewer.Replace("- Missing XML docs.", "- Missing XML docs or comments.", StringComparison.Ordinal));
        var agent = new FakeMergeAgent(new ReviewLayerMergeProposal(new Dictionary<string, string>
        {
            ["prompts/append.patch.md"] = TeamPatch.Replace("- Generated client code.", "- Generated client code (also its comments).", StringComparison.Ordinal),
        }, 0.95, [], "ok"));
        var evidence = new FakeEvidence();
        var pins = new MemoryPinStore();
        var store = new MemoryEvidenceStore(pins);

        await using (var before = Services(host, agent, pins, evidence: evidence, evidenceStore: store))
        {
            var watcher = Watcher(before, settings);
            await watcher.CheckAsync(ct);
            var draft = await watcher.ReMergeAsync(Name, ct);
            draft.Evidence.ShouldNotBeNull().State.ShouldBe(ReviewLayerMergeEvidenceDto.Running);
            evidence.Started.ShouldHaveSingleItem().Sha.ShouldBe(head);
            host.Opened(9001).Merges.ShouldBeEmpty();
            pins.Events.ShouldBeEmpty();
        }

        evidence.Result = new ReviewLayerEvidenceResult(0, ReviewLayerCandidateEvals.NoRegression, [], "No regression.", "### Eval evidence\ntable");
        await using var after = Services(host, agent, pins, evidence: evidence, evidenceStore: store);
        var recovered = Watcher(after, settings);
        await recovered.CheckAsync(ct);
        await recovered.AdvanceEvidenceAsync(ct);

        evidence.Read.ShouldBe([("pin00001", "cand0001")], "the first post-restart score read uses both original eval IDs");
        await recovered.AdvanceEvidenceAsync(ct);
        evidence.Started.ShouldHaveSingleItem();
        host.OpenedPullRequests.ShouldHaveSingleItem();
        host.Opened(9001).ConversationReplies.ShouldHaveSingleItem().ShouldContain("### Eval evidence\ntable");
        host.Opened(9001).Merges.ShouldHaveSingleItem().HeadSha.ShouldBe(head);
        var accepted = pins.Events.ShouldHaveSingleItem();
        (accepted.SourceName, accepted.Action, accepted.FromSha, accepted.ToSha).ShouldBe((Name, ReviewSourcePins.Accepted, OrgPin, OrgTip));
    }
}
