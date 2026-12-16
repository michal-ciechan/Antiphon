using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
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
/// GitHub #191: the learn workflow's pure parts. Learn signals keep their latest reading and group by check, path and repo (a standing
/// instruction alone, or enough dismissals); each change is written as a file on its layer (an anchored check patch with its provenance, a
/// <c>checks.patch.yaml</c> change that keeps the file, a new shadow check); a change that would weaken a locked or <c>requiresHuman</c>
/// check is refused; the same normalised change in two repos of a team (two teams) is promoted; and the pull request body links the
/// evidence threads and waits for the eval gate.
/// </summary>
[Category("Unit")]
public class ReviewLearnProposalTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

    private static ReviewLearnSignal Signal(string repo, string? check, ReviewReplyIntent outcome, bool standing = false,
        ReviewInstructionScope? scope = null, string? path = null, int minutes = 0, Guid? eventId = null, string? instruction = null) => new()
    {
        Id = Guid.NewGuid(), Kind = "reply-intent", RunId = Guid.NewGuid(), FindingId = Guid.NewGuid(), FindingEventId = eventId ?? Guid.NewGuid(),
        FindingKey = "F1", Repo = repo, CheckId = check, Outcome = outcome, StandingInstruction = standing, Scope = scope, ScopePath = path,
        Instruction = instruction, SourceUrl = $"https://github.com/{repo}/pull/7#discussion_r{minutes + 100}", ActorLogin = "dana",
        Classifier = "model", Chain = "decisions-default", Model = "jev-1", Confidence = 0.9, CreatedAt = Now.AddMinutes(minutes),
    };

    private static ReviewCheck Check(string id, bool requiresHuman = false) => ReviewCheckParser.Parse($$"""
        ---
        id: {{id}}
        title: Deploy labels have a reason
        severity: major
        status: active
        requiresHuman: {{(requiresHuman ? "true" : "false")}}
        triggers: {}
        ---
        # @model: Prompt
        Flag a deploy config that adds the label without a reason.
        # @model: Examples
        Bad: a label with no reason.
        """, $".antiphon/review/checks/deploy/{id}.md", "deploy").Check!;

    [Test]
    public void Signals_keep_their_latest_reading_and_group_by_check_path_and_repo()
    {
        var corrected = Guid.NewGuid();
        var signals = new List<ReviewLearnSignal>
        {
            // A standing instruction for the repo: proposed on its own.
            Signal("acme/deploy", "DEPLOY-1", ReviewReplyIntent.WrongDirection, standing: true, scope: ReviewInstructionScope.Repo,
                instruction: "Only add the label when a firewall needs a fixed IP, and say which."),
            // Two false positives on one check: enough dismissals.
            Signal("acme/deploy", "SEED-0002", ReviewReplyIntent.FalsePositive, minutes: 1),
            Signal("acme/deploy", "SEED-0002", ReviewReplyIntent.ByDesign, minutes: 2),
            // One false positive on another check: not enough.
            Signal("acme/deploy", "SEED-0003", ReviewReplyIntent.FalsePositive, minutes: 3),
            // A team-scoped instruction: the team layer.
            Signal("acme/deploy", "SEED-0004", ReviewReplyIntent.StandingInstruction, standing: true, scope: ReviewInstructionScope.Team, minutes: 4),
            // A path-scoped instruction groups by its path.
            Signal("acme/deploy", "SEED-0004", ReviewReplyIntent.StandingInstruction, standing: true, scope: ReviewInstructionScope.Path,
                path: "deploy/**", minutes: 5),
            // A pull-request-only instruction and a fix teach nothing.
            Signal("acme/deploy", "SEED-0005", ReviewReplyIntent.StandingInstruction, standing: true, scope: ReviewInstructionScope.PullRequest, minutes: 6),
            Signal("acme/deploy", "SEED-0005", ReviewReplyIntent.FixedOrWillFix, minutes: 7),
            // The classifier read a false positive; a person corrected it to a fix: the correction wins.
            Signal("acme/deploy", "SEED-0006", ReviewReplyIntent.FalsePositive, minutes: 8, eventId: corrected),
            Signal("acme/deploy", "SEED-0006", ReviewReplyIntent.FalsePositive, minutes: 8, eventId: Guid.NewGuid()),
            Signal("acme/deploy", "SEED-0006", ReviewReplyIntent.FixedOrWillFix, minutes: 9, eventId: corrected),
        };

        var effective = ReviewLearnProposals.Effective(signals);
        effective.ShouldNotContain(s => s.CheckId == "SEED-0005");
        effective.Count(s => s.CheckId == "SEED-0006").ShouldBe(1, "the corrected reading is a fix and drops out");
        var groups = ReviewLearnProposals.Group(effective, minDismissals: 2);
        groups.Select(g => (g.CheckId, g.PathGlob, g.LayerKind, g.Signals.Count)).ShouldBe([
            ("DEPLOY-1", null, ReviewLayerKinds.Repo, 1),
            ("SEED-0002", null, ReviewLayerKinds.Repo, 2),
            ("SEED-0004", null, ReviewLayerKinds.Team, 1),
            ("SEED-0004", "deploy/**", ReviewLayerKinds.Repo, 1),
        ]);
    }

    [Test]
    public void A_check_change_is_an_anchored_patch_carrying_its_provenance()
    {
        var check = Check("DEPLOY-1");
        var anchors = ReviewLearnProposals.CheckAnchors(check.Text ?? ReviewCheckFile());
        anchors.ShouldContain("prompt");
        anchors.ShouldContain("examples");
        var (target, anchor, text) = ReviewLearnProposals.PromptChange(ReviewLearnKinds.ContextNote, "DEPLOY-1", anchors, null,
            "Only add the label when a firewall needs a fixed IP, and say which.");
        (target, anchor).ShouldBe(("check:DEPLOY-1", "prompt"));
        ReviewLearnProposals.PromptChange(ReviewLearnKinds.Example, "DEPLOY-1", anchors, "deploy/**", "Bad: x. Good: y.").Anchor.ShouldBe("examples");
        ReviewLearnProposals.PromptChange(ReviewLearnKinds.DoNotFlag, null, [], null, "generated code").ShouldBe(
            ("reviewer-brief", "do-not-flag", "- generated code"));

        var signal = Signal("acme/deploy", "DEPLOY-1", ReviewReplyIntent.WrongDirection, standing: true, scope: ReviewInstructionScope.Repo);
        var proposal = new ReviewLearnProposal
        {
            Id = Guid.NewGuid(), LearnRunId = Guid.NewGuid(), SignalIds = [signal.Id], SourceThreads = [signal.SourceUrl!], Model = "deep-1",
            Chain = "completions-deep", PromptVersion = CompletionReviewLearnAgent.Version, Repos = ["acme/deploy"],
        };
        var patch = ReviewLearnProposals.PatchText(target, anchor, text, ReviewLearnProposals.Provenance(proposal, [signal]));
        var parsed = ReviewPromptPatchFile.Parse(patch, "repo@aaaaaaaaaaaa", 3, "prompts/learn-1.patch.md");
        parsed.Problem.ShouldBeNull(patch);
        parsed.Target.ShouldBe("check:DEPLOY-1");
        parsed.Ops.ShouldHaveSingleItem().ShouldBe(new ReviewPromptPatchOp("append", "prompt", text));
        patch.ShouldContain(signal.SourceUrl!);
        patch.ShouldContain("F1 by dana: wrong_direction, standing, scope repo (model jev-1 via decisions-default, p=0.90)");
        patch.ShouldContain($"promptVersion: \"{CompletionReviewLearnAgent.Version}\"");
        patch.ShouldContain("eval: \"awaiting (GitHub #192)\"");

        static string ReviewCheckFile() => "# @model: Prompt\nx\n# @model: Examples\ny\n";
    }

    [Test]
    public void A_severity_change_keeps_the_layers_checks_patch_and_a_new_check_reads_as_a_shadow_check()
    {
        var provenance = new Dictionary<string, object?> { ["learnProposal"] = "p1", ["threads"] = new List<string> { "https://t/1" } };
        var text = ReviewLearnProposals.ChecksPatchText("# team patches\ndisable: [ SEED-0004 ]\nchange:\n  SEED-0001: { requiresHuman: true }\n",
            "seed-0001", ReviewSeverity.Minor, provenance, out var problem);
        problem.ShouldBeNull();
        text.ShouldStartWith("# team patches\n# GitHub #191 learn proposal p1");
        var problems = new List<string>();
        var parsed = ReviewChecksPatch.Parse(text, "team", problems).ShouldNotBeNull(string.Join("; ", problems));
        parsed.Disable.ShouldBe(["SEED-0004"]);
        (parsed.Change["SEED-0001"].Severity, parsed.Change["SEED-0001"].RequiresHuman).ShouldBe((ReviewSeverity.Minor, (bool?)true));

        var fresh = ReviewLearnProposals.ChecksPatchText(null, "SEED-0002", ReviewSeverity.Blocker, provenance, out _);
        ReviewChecksPatch.Parse(fresh, "repo", problems)!.Change["SEED-0002"].Severity.ShouldBe(ReviewSeverity.Blocker);

        var check = ReviewCheckParser.Parse(ReviewLearnProposals.NewCheckText("DEPLOY-FW-IP", "Firewall labels name the firewall", ReviewSeverity.Minor,
            "Flag label X added to a deploy config unless a firewall needs a fixed IP, and ask which.", "deploy/**", "From a standing instruction.",
            provenance), "checks/learn/DEPLOY-FW-IP.md", "learn");
        check.Errors.ShouldBeEmpty();
        (check.Check!.Id, check.Check.Status, check.Check.Severity).ShouldBe(("DEPLOY-FW-IP", "shadow", ReviewSeverity.Minor));
        check.Check.Triggers.Globs.ShouldBe(["deploy/**"]);
        ReviewLearnProposals.IsCheckId("DEPLOY-FW-IP").ShouldBeTrue();
        ReviewLearnProposals.IsCheckId("../x").ShouldBeFalse();
    }

    [Test]
    public void A_change_that_would_weaken_a_locked_or_requiresHuman_check_is_refused()
    {
        var guards = ReviewGuardSet.From(new ReviewLayerSettings { Guards = new ReviewLayerGuardSettings { LockChecks = ["SEC-*"] } }, []);
        var locked = Check("SEC-0001");
        ReviewLearnProposals.Refusal(guards, locked, ReviewLearnKinds.DoNotFlag, null).ShouldNotBeNull().Guard.ShouldBe("lockChecks SEC-* (set by instance)");
        ReviewLearnProposals.Refusal(guards, locked, ReviewLearnKinds.Severity, ReviewSeverity.Minor).ShouldNotBeNull();
        ReviewLearnProposals.Refusal(guards, locked, ReviewLearnKinds.Severity, ReviewSeverity.Blocker).ShouldBeNull("raising a locked check's severity weakens nothing");
        ReviewLearnProposals.Refusal(guards, locked, ReviewLearnKinds.NewCheck, null).ShouldBeNull("a new check weakens nothing");

        var gated = Check("DEPLOY-2", requiresHuman: true);
        ReviewLearnProposals.Refusal(guards, gated, ReviewLearnKinds.Example, null).ShouldNotBeNull().Why.ShouldContain("requiresHuman");
        ReviewLearnProposals.Refusal(guards, Check("DEPLOY-3"), ReviewLearnKinds.DoNotFlag, null).ShouldBeNull();
    }

    [Test]
    public void The_same_change_in_two_repos_of_a_team_is_promoted_and_in_two_teams_goes_to_the_org()
    {
        var key = ReviewLearnProposals.NormalizedKey(ReviewLearnKinds.ContextNote, "deploy-1", "Label X only for a fixed-IP firewall!", "ignored");
        key.ShouldBe("context-note|DEPLOY-1|label x only for a fixed ip firewall");
        ReviewLearnProposal Repo(string repo, string team, string status = ReviewLearnStatuses.Proposed, string layer = ReviewLayerKinds.Repo) => new()
        {
            Id = Guid.NewGuid(), Repo = repo, Repos = [repo], Team = team, NormalizedKey = key, Status = status, LayerKind = layer, CreatedAt = Now,
        };

        var proposals = new List<ReviewLearnProposal>
        {
            Repo("acme/deploy", "acme/platform"), Repo("acme/infra", "acme/platform", ReviewLearnStatuses.AwaitingEval),
            Repo("acme/web", "acme/frontend"), Repo("acme/other", "acme/frontend", ReviewLearnStatuses.Failed),
        };
        var promotion = ReviewLearnProposals.Promotions(proposals, ReviewLayerKinds.Repo, 2).ShouldHaveSingleItem();
        (promotion.Team, promotion.ToLayer, promotion.From.Count).ShouldBe(("acme/platform", ReviewLayerKinds.Team, 2));

        // Once the team proposal exists, the repos are not promoted again.
        proposals.Add(Repo("acme/deploy", "acme/platform", layer: ReviewLayerKinds.Team));
        ReviewLearnProposals.Promotions(proposals, ReviewLayerKinds.Repo, 2).ShouldBeEmpty();
        ReviewLearnProposals.Promotions(proposals, ReviewLayerKinds.Team, 2).ShouldBeEmpty("one team only");

        proposals.Add(Repo("acme/web", "acme/frontend", layer: ReviewLayerKinds.Team));
        var org = ReviewLearnProposals.Promotions(proposals, ReviewLayerKinds.Team, 2).ShouldHaveSingleItem();
        org.ToLayer.ShouldBe(ReviewLayerKinds.Org);
        org.From.Select(p => p.Team!).ShouldBe(["acme/platform", "acme/frontend"], ignoreOrder: true);
    }

    [Test]
    public void One_pull_request_per_layer_links_the_threads_and_waits_for_the_eval_gate()
    {
        var signal = Signal("acme/deploy", "DEPLOY-1", ReviewReplyIntent.StandingInstruction, standing: true, scope: ReviewInstructionScope.Repo);
        ReviewLearnProposal Severity(string check, string severity) => new()
        {
            Id = Guid.NewGuid(), Kind = ReviewLearnKinds.Severity, CheckId = check, Change = severity, FilePath = ".antiphon/review/checks.patch.yaml",
            Target = $"check:{check}", SourceThreads = [signal.SourceUrl!], Summary = $"{check} is {severity}", Why = "people said so",
            ProvenanceJson = ReviewLearnProposals.ProvenanceJson(new() { ["classifier"] = new List<string> { ReviewLearnProposals.ClassifierAnswer(signal) } }),
            PatchText = ReviewLearnProposals.ChecksPatchText(null, check, Enum.Parse<ReviewSeverity>(severity, true), new() { ["learnProposal"] = check }, out _),
        };

        var list = new List<ReviewLearnProposal> { Severity("SEED-0001", "minor"), Severity("SEED-0002", "blocker") };
        var files = ReviewLearnProposals.PullRequestFiles(list);
        var merged = ReviewChecksPatch.Parse(files.ShouldHaveSingleItem().Value, "repo", [])!;
        (merged.Change["SEED-0001"].Severity, merged.Change["SEED-0002"].Severity).ShouldBe(((ReviewSeverity?)ReviewSeverity.Minor, (ReviewSeverity?)ReviewSeverity.Blocker));

        var body = ReviewLearnProposals.PullRequestBody(ReviewLayerKinds.Repo, "repo@aaaaaaaaaaaa", list);
        body.ShouldContain(signal.SourceUrl!);
        body.ShouldContain("F1 by dana: standing_instruction");
        body.ShouldContain("### A/B result");
        body.ShouldContain(ReviewLearnProposals.AwaitingEvalText);
    }

    [Test]
    public void The_learn_agents_answer_is_read_or_carries_a_problem()
    {
        var answer = CompletionReviewLearnAgent.Parse("""Here: {"kind":"Context-Note","text":"Only add label X for a fixed-IP firewall.","summary":"label X rule","why":"standing instruction","normalized":"label x fixed ip"}""");
        (answer.Kind, answer.Text, answer.Problem).ShouldBe(("context-note", "Only add label X for a fixed-IP firewall.", (string?)null));
        CompletionReviewLearnAgent.Parse("""{"kind":"none","why":"a one-off"}""").Problem.ShouldNotBeNull().ShouldContain("a one-off");
        CompletionReviewLearnAgent.Parse("no json").Problem.ShouldNotBeNull();
        JsonDocument.Parse(ReviewLearnProposals.ProvenanceJson(new() { ["eval"] = null })).RootElement.ValueKind.ShouldBe(JsonValueKind.Object);
    }
}
