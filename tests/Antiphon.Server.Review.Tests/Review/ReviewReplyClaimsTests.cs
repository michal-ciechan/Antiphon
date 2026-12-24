using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #382: what a classified reply is recorded as. The classifier's "fixed" is the reply's word; only a commit of the pull request
/// that changes the finding's file backs it. The replies are the paraphrased ones of the issue's audit.
/// </summary>
[Category("Unit")]
public sealed partial class ReviewReplyClaimsTests
{
    private const string Base = "ba5e000000000000000000000000000000000000";
    private const string FixSha = "f1a5e11000000000000000000000000000000000";
    private const string OtherSha = "07e3a11000000000000000000000000000000000";
    private const string File = "src/Lease.cs";
    private static readonly DateTime Now = new(2026, 12, 24, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task A_fix_naming_a_commit_of_the_pr_that_changes_the_file_is_fixed()
    {
        var (evt, finding, signal) = await ReplyAsync("Good catch. Fixed in f1a5e11, and I added a test.", "fixed", 0.30);

        (evt.Action, evt.Intent, evt.IntentPick).ShouldBe((ReviewFindingAction.Fixed, ReviewReplyIntent.Fixed, (ReviewReplyIntent?)null));
        evt.IntentNote.ShouldBe("`f1a5e11` is in this pull request and changes `src/Lease.cs`.");
        finding.Status.ShouldBe(ReviewFindingStatus.WillFix);
        (signal.Outcome, signal.ModelOutcome).ShouldBe((ReviewReplyIntent.Fixed, (ReviewReplyIntent?)null));
    }

    [Test]
    [Arguments("Fixed in 07e3a11 for the two new files. I left this one as it is on purpose.", 0.51, "does not change `src/Lease.cs`")]
    [Arguments("Thanks for this one. Addressed in the owning branch and carried through the restack.", 0.45, "names no commit")]
    [Arguments("Agreed, this is a real bug. The plan is to hold the lease until the flush ends.", 0.82, "names no commit")]
    [Arguments("Thanks for this one. Addressed in deadbee, on another branch.", 0.97, "is not a commit of this pull request")]
    [Arguments("> Fixed in f1a5e11\nYes, done.", 0.95, "names no commit")]
    public async Task A_model_fixed_without_evidence_is_a_claim_at_any_confidence(string reply, double confidence, string why)
    {
        var (evt, finding, signal) = await ReplyAsync(reply, "fixed", confidence);

        (evt.Action, evt.Intent, evt.IntentPick, evt.IntentConfidence)
            .ShouldBe((ReviewFindingAction.Reply, ReviewReplyIntent.FixClaimed, (ReviewReplyIntent?)ReviewReplyIntent.Fixed, (double?)confidence));
        evt.IntentNote!.ShouldContain(why);
        finding.Status.ShouldBe(ReviewFindingStatus.WillFix, "the next fix check verifies it");
        (signal.Outcome, signal.ModelOutcome).ShouldBe((ReviewReplyIntent.FixClaimed, (ReviewReplyIntent?)ReviewReplyIntent.Fixed));
    }

    [Test]
    [Arguments("will_fix", "Planned fix: hold the lease until the flush ends.", ReviewFindingAction.WillFix, ReviewReplyIntent.WillFix, ReviewFindingStatus.WillFix)]
    [Arguments("by_design", "Left as it is on purpose.", ReviewFindingAction.Dispute, ReviewReplyIntent.ByDesign, ReviewFindingStatus.Disputed)]
    [Arguments("deferred", "I am fine with the file having it; leave it for now and revisit.", ReviewFindingAction.Defer, ReviewReplyIntent.Deferred, ReviewFindingStatus.Deferred)]
    [Arguments("requested", "Could someone change this before the merge?", ReviewFindingAction.Reply, ReviewReplyIntent.Requested, ReviewFindingStatus.Open)]
    public async Task A_promise_a_decision_and_a_request_are_not_fixes(string answer, string reply, ReviewFindingAction action, ReviewReplyIntent intent,
        ReviewFindingStatus status)
    {
        var (evt, finding, _) = await ReplyAsync(reply, answer, 0.8);

        (evt.Action, evt.Intent, finding.Status).ShouldBe((action, intent, status));
    }

    [Test]
    public void The_question_keeps_a_fix_a_promise_and_a_request_apart()
    {
        var options = ReviewReplyIntents.Outcomes.ToDictionary(o => o.Value, o => o.Description!);

        options["fixed"].ShouldContain("already fixed in this pull request");
        options["fixed"].ShouldNotContain("will fix");
        options.Keys.ShouldContain("will_fix");
        options.Keys.ShouldContain("requested");
        options.Keys.Select(k => ReviewReplyIntents.OutcomeName(ReviewReplyIntents.ParseOutcome(k)!.Value)).ShouldBe(options.Keys);
        ReviewReplyIntents.OutcomeName(ReviewReplyIntent.FixClaimed).ShouldBe("FixClaimed", "the classifier never answers it");
    }

    [Test]
    [Arguments("F3: fixed in f1a5e11.")]
    [Arguments("Re F3 - fixed in f1a5e11.")]
    public async Task A_reply_that_answers_another_finding_is_not_read_for_this_one(string reply)
    {
        var fast = ReviewReplyIntents.FastPath(reply, "F1");
        fast.ShouldNotBeNull("no model call");
        (fast.Outcome, fast.Note).ShouldBe((ReviewReplyIntent.Other, "The reply answers F3, not F1."));

        var (evt, finding, _) = await ReplyAsync(reply, "fixed", 0.94);
        (evt.Action, evt.Intent, finding.Status).ShouldBe((ReviewFindingAction.Reply, ReviewReplyIntent.Other, ReviewFindingStatus.Open));
        ReviewReplyIntents.FixClaimWithSha(reply, "F1").ShouldBeNull("nor is it a fix claim of this finding for the fix check");
        ReviewReplyIntents.FixClaimWithSha("F1: fixed in f1a5e11.", "F1").ShouldNotBeNull();
        ReviewReplyIntents.AnswersOther("F3: fixed in f1a5e11, which fixes F1 too.", "F1").ShouldBeNull();
    }

    [Test]
    public async Task An_optional_bar_records_a_low_unbacked_fixed_as_other_and_keeps_the_answer()
    {
        var settings = new ReviewReplyIntentSettings { FixedMinConfidence = 0.9 };

        var (low, finding, _) = await ReplyAsync("All sorted on our side now, thanks for the pointer.", "fixed", 0.61, settings);
        (low.Intent, low.IntentPick, finding.Status).ShouldBe((ReviewReplyIntent.Other, (ReviewReplyIntent?)ReviewReplyIntent.Fixed, ReviewFindingStatus.Open));
        low.IntentNote!.ShouldContain("p=0.61");

        (await ReplyAsync("All sorted on our side now, thanks for the pointer.", "fixed", 0.95, settings)).Event.Intent.ShouldBe(ReviewReplyIntent.FixClaimed);
        (await ReplyAsync("Sorted, see f1a5e11 for it.", "fixed", 0.30, settings)).Event.Intent.ShouldBe(ReviewReplyIntent.Fixed, "a commit is better evidence than a score");

        new ReviewPolicySettingsValidator().Validate(null, new ReviewPolicySettings { ReplyIntent = new() { FixedMinConfidence = 1.5 } })
            .FailureMessage!.ShouldContain("ReplyIntent:FixedMinConfidence");
    }

    [Test]
    public async Task A_host_that_cannot_list_commits_backs_nothing()
    {
        var (evt, finding, _) = await ReplyAsync("Fixed in f1a5e11.", "fixed", 0.9, host: h => h.ListCommitsFailure = _ => new CodeHostException(CodeHostFailureKind.Unavailable, "down"));

        (evt.Intent, finding.Status).ShouldBe((ReviewReplyIntent.FixClaimed, ReviewFindingStatus.WillFix));
        evt.IntentNote!.ShouldContain("could not be checked");
    }

    [Test]
    [Arguments("@agentbot fix this")]
    [Arguments("@agentbot make that change")]
    [Arguments("@agentbot add the cluster ACL")]
    [Arguments("@agentbot could you please update the names to lowercase?")]
    [Arguments("@agentbot the linter agrees with this finding, so it needs your attention", "requested")]
    [Arguments("@agentbot the docs still show the old name, get this fixed", "fixed")]
    public async Task GH383_a_request_to_another_account_is_never_a_fix(string reply, string? answer = null)
    {
        var (evt, finding, signal) = await ReplyAsync(reply, answer ?? "other", 0.95);

        (evt.Action, evt.Intent, evt.RequestedFrom).ShouldBe((ReviewFindingAction.Reply, ReviewReplyIntent.Requested, "agentbot"));
        evt.IntentPick.ShouldBe(answer == "fixed" ? ReviewReplyIntent.Fixed : null);
        finding.Status.ShouldBe(ReviewFindingStatus.Open);
        signal.Outcome.ShouldBe(ReviewReplyIntent.Requested);
        ReviewFindingSync.Resolves(evt, trustAuthor: true).ShouldBeFalse("TrustAuthorFixed resolves on a fix, not on a request for one");
        finding.Events.Add(evt);
        ReviewReplyClaims.PendingRequest(finding).ShouldBe(evt);
    }

    [Test]
    [Arguments("I am working on this request. Follow the progress here: https://agent.example/s/1", "agentbot[bot]", null)]
    [Arguments("I am working on this request. Follow the progress here: https://agent.example/s/1", "helper-agent", "helper-*")]
    [Arguments("Recommendation: pin the version. I have not changed the CI files.", "agentbot[bot]", null)]
    public async Task GH383_an_agents_progress_note_is_not_a_fix(string reply, string author, string? agents)
    {
        var settings = new ReviewReplyIntentSettings { AgentAccounts = agents is null ? null : [agents] };

        var (evt, finding, _) = await ReplyAsync(reply, "fixed", 0.95, settings, author: author, association: "MEMBER");

        (evt.Action, evt.Intent, evt.RequestedFrom, finding.Status)
            .ShouldBe((ReviewFindingAction.Reply, ReviewReplyIntent.Requested, author, ReviewFindingStatus.Open));
    }

    [Test]
    [Arguments("@hugo Fixed in f1a5e11.", ReviewReplyIntent.Fixed)]
    [Arguments("@hugo good catch, addressed in f1a5e11. Thanks!", ReviewReplyIntent.Fixed)]
    [Arguments("@hugo fix pushed in f1a5e11, thanks for the pointer.", ReviewReplyIntent.Requested)]
    public async Task GH383_a_claim_that_greets_the_reviewer_is_still_a_claim(string reply, ReviewReplyIntent intent) =>
        (await ReplyAsync(reply, "fixed", 0.9)).Event.Intent.ShouldBe(intent);

    [Test]
    public void GH383_a_request_is_pending_until_a_later_reply_or_a_fix_settles_it()
    {
        var finding = new ReviewFinding { Status = ReviewFindingStatus.Open };
        ReviewFindingEvent Said(ReviewReplyIntent intent, int minute) => new() { Intent = intent, CreatedAt = Now.AddMinutes(minute), ActorLogin = "dana" };
        ReviewReplyClaims.PendingRequest(finding).ShouldBeNull();
        finding.Events.AddRange([Said(ReviewReplyIntent.Requested, 1), Said(ReviewReplyIntent.Question, 2)]);
        ReviewReplyClaims.PendingRequest(finding)!.CreatedAt.ShouldBe(Now.AddMinutes(1), "a question does not answer it");
        var working = Said(ReviewReplyIntent.Requested, 3);
        (working.ActorLogin, working.RequestedFrom) = ("agentbot[bot]", "agentbot[bot]");
        finding.Events.Add(working);
        ReviewReplyClaims.PendingRequest(finding)!.ActorLogin.ShouldBe("dana", "the agent's progress note did not ask");
        finding.Status = ReviewFindingStatus.Fixed;
        ReviewReplyClaims.PendingRequest(finding).ShouldBeNull();
        finding.Status = ReviewFindingStatus.WillFix;
        finding.Events.Add(Said(ReviewReplyIntent.FixClaimed, 4));
        ReviewReplyClaims.PendingRequest(finding).ShouldBeNull();
    }

    [Test]
    [Arguments("I agree this should block automatic rebooking until the flush ends. Could we fix this before the merge?", ReviewReplyIntent.Requested)]
    [Arguments("I agree this remains a correctness issue: the processors run concurrently.", ReviewReplyIntent.Accepted)]
    [Arguments("Fixed in f1a5e11, I checked it.", ReviewReplyIntent.Other)]
    public async Task GH385_a_reviewers_reply_read_as_fixed_is_not_a_fix_claim(string reply, ReviewReplyIntent intent)
    {
        var (evt, finding, _) = await ReplyAsync(reply, "fixed", 0.61, author: "hugo", association: "MEMBER");

        (evt.Action, evt.Intent, evt.IntentPick, finding.Status)
            .ShouldBe((ReviewFindingAction.Reply, intent, (ReviewReplyIntent?)ReviewReplyIntent.Fixed, ReviewFindingStatus.Open));
        evt.IntentNote!.ShouldStartWith("@hugo is not the author and has no commit in this pull request");
    }

    private const string StatusTable = "| Status | Thread | Assessment |\n|---|---|---|\n| Resolved | F1 | Looks addressed |\n| Open | F2 | Still there |\n\nThe code was not checked again.";

    [Test]
    [Arguments("review-bot[bot]", null)]
    [Arguments("review-bot-2", "review-bot*")]
    public async Task GH385_another_review_bots_status_table_is_a_pointer(string author, string? ignored)
    {
        var settings = new ReviewReplyIntentSettings { IgnoreAccounts = ignored is null ? null : [ignored] };

        var (evt, finding, signal) = await ReplyAsync(StatusTable, "fixed", 0.99, settings, author: author, association: "MEMBER");

        (evt.Action, evt.Intent, evt.IntentSource, finding.Status)
            .ShouldBe((ReviewFindingAction.Reply, ReviewReplyIntent.Other, "regex", ReviewFindingStatus.Open), "no model call");
        signal.Outcome.ShouldBe(ReviewReplyIntent.Other);
    }

    [Test]
    [Arguments("dana", null, null, "the author")]
    [Arguments("agentbot[bot]", "agentbot", null, "the agent acting for them")]
    [Arguments("lee", null, "MEMBER", "a teammate with a commit in the pull request")]
    public async Task GH385_the_authors_side_claims_a_fix_as_before(string author, string? agents, string? association, string who)
    {
        var settings = new ReviewReplyIntentSettings { AgentAccounts = agents is null ? null : [agents] };

        var (evt, finding, _) = await ReplyAsync("Fixed in f1a5e11.", "fixed", 0.9, settings, author: author, association: association,
            host: h => h.Pr(42).Commits[0] = h.Pr(42).Commits[0] with { Author = new("Lee", null, "lee") });

        (evt.Action, evt.Intent, finding.Status).ShouldBe((ReviewFindingAction.Fixed, ReviewReplyIntent.Fixed, ReviewFindingStatus.WillFix), who);
    }

    [Test]
    public async Task GH385_the_classifier_is_told_who_wrote_the_reply()
    {
        ReviewReplyRole Role(string login) => ReviewReplyClaims.RoleOf(login, new() { AgentAccounts = ["agentbot"], IgnoreAccounts = ["tables-*"] }, l => l == "dana");
        new[] { "dana", "agentbot[bot]", "tables-1", "lint[bot]", "hugo" }.Select(Role).ShouldBe(
            [ReviewReplyRole.Author, ReviewReplyRole.Agent, ReviewReplyRole.ReviewBot, ReviewReplyRole.ReviewBot, ReviewReplyRole.Reviewer]);

        var asked = new List<string>();
        var finding = new ReviewFinding { Key = "F1", FilePath = File };
        await ReviewReplyIntents.ClassifyAsync(
            [new(finding, new CodeHostThreadComment("1", "hugo", "I agree. Could we change it, and soon?", Now, null)) { Role = ReviewReplyRole.Reviewer }],
            new(), Asking(asked), null, CancellationToken.None);
        asked.ShouldHaveSingleItem().ShouldContain("### Reply 1 by hugo (a reviewer, not the author) on finding F1");
    }

    /// <summary>GitHub #386: the issue's case: the commit relaxes the rule for these files, and the flagged file is as it was.</summary>
    [Test]
    [Arguments(".editorconfig", "@@ -1,2 +1,3 @@\n root = true\n [*.cs]\n+insert_final_newline = false\n", "**/*.cs")]
    [Arguments("src/.editorconfig", "@@ -1,2 +1,3 @@\n [Lease.{cs,sql}]\n+insert_final_newline = unset\n", "src/**/Lease.{cs,sql}")]
    [Arguments(".editorconfig", "@@ -7,1 +7,2 @@\n indent_size = 4\n+insert_final_newline = false\n", "src/**")]
    [Arguments("eslint.config.mjs", "@@ -1,1 +1,2 @@\n rules\n+ignores: ['src/**']\n", "src/**")]
    public async Task GH386_a_commit_that_only_changes_the_rules_configuration_is_an_exemption(string config, string hunk, string glob)
    {
        var (evt, finding, signal) = await ReplyAsync("Fixed in 07e3a11.", "fixed", 0.66, host: h => h.Pr(42).Ranges[(Base, OtherSha)] = ([], Section(config, hunk)));

        (evt.Action, evt.Intent, evt.IntentPick, finding.Status)
            .ShouldBe((ReviewFindingAction.Dispute, ReviewReplyIntent.ByDesign, (ReviewReplyIntent?)ReviewReplyIntent.Fixed, ReviewFindingStatus.Disputed));
        evt.IntentNote.ShouldBe($"`07e3a11` changes only rule configuration (`{config}`), not `src/Lease.cs`: an exemption, not a fix.");
        (signal.Outcome, signal.StandingInstruction, signal.Scope, signal.ScopePath)
            .ShouldBe((ReviewReplyIntent.ByDesign, true, (ReviewInstructionScope?)ReviewInstructionScope.Path, glob));
        signal.Instruction.ShouldBe($"Do not raise \"The lease is released before the flush\" on these files: they are exempted by `{config}` in `07e3a11`.");
        ReviewFindingSync.Resolves(evt, trustAuthor: true).ShouldBeFalse();
    }

    [Test]
    [Arguments("Fixed in 07e3a11.", ".editorconfig", "@@ -1,2 +1,3 @@\n [*.sql]\n+insert_final_newline = false\n", ReviewReplyIntent.FixClaimed, "the section does not cover the file")]
    [Arguments("Fixed in 07e3a11.", "tests/.editorconfig", "@@ -1,2 +1,3 @@\n [*]\n+insert_final_newline = false\n", ReviewReplyIntent.FixClaimed, "another folder")]
    [Arguments("Fixed in 07e3a11.", "src/biome.ts", "@@ -1,1 +1,2 @@\n a\n+b\n", ReviewReplyIntent.FixClaimed, "code, not configuration")]
    [Arguments("Fixed in 07e3a11 and f1a5e11.", ".editorconfig", "@@ -1,2 +1,3 @@\n [*.cs]\n+insert_final_newline = false\n", ReviewReplyIntent.Fixed, "the other commit changes the file")]
    public async Task GH386_other_commits_are_read_as_before(string reply, string path, string hunk, ReviewReplyIntent intent, string why)
    {
        var (evt, _, signal) = await ReplyAsync(reply, "fixed", 0.66, host: h => h.Pr(42).Ranges[(Base, OtherSha)] = ([], Section(path, hunk)));

        evt.Intent.ShouldBe(intent, why);
        signal.StandingInstruction.ShouldBeFalse();
    }

    /// <summary>GitHub #384: a reply that fixes part of the finding keeps it open, with what it says is left.</summary>
    [Test]
    [Arguments("Partly fixed: a bad amount is now flagged; the comparison still treats the row as matched.", "partly_fixed", 0.9, "the comparison still treats the row as matched.")]
    [Arguments("Partly fixed: a bad amount is now flagged; the comparison still treats the row as matched.", "fixed", 0.55, "the comparison still treats the row as matched.")]
    [Arguments("Fixed for the two new files in f1a5e11. The typed model was not added.", "partly_fixed", 0.8, "The typed model was not added.")]
    [Arguments("Partially addressed in f1a5e11.", "fixed", 0.9, null)]
    public async Task GH384_a_partial_fix_stays_open_with_what_is_left(string reply, string answer, double confidence, string? left)
    {
        var (evt, finding, signal) = await ReplyAsync(reply, answer, confidence);

        (evt.Action, evt.Intent, signal.Outcome).ShouldBe((ReviewFindingAction.Reply, ReviewReplyIntent.PartlyFixed, ReviewReplyIntent.PartlyFixed));
        (finding.Status, finding.PartlyFixed, finding.Remaining).ShouldBe((ReviewFindingStatus.Open, true, left));
        evt.IntentNote.ShouldBe(left is null ? "The reply does not say what is left; the finding stays open." : $"Left open: {left}");
        ReviewFindingSync.Resolves(evt, trustAuthor: true).ShouldBeFalse();
        var dto = ReviewService.ToDto(finding);
        (dto.PartlyFixed, dto.Remaining).ShouldBe((true, left));
        finding.Status = ReviewFindingStatus.Fixed;
        ReviewService.ToDto(finding).PartlyFixed.ShouldBeFalse("nothing is left of a fixed finding");
    }

    private static string Section(string path, string hunk) => $"diff --git a/{path} b/{path}\n--- a/{path}\n+++ b/{path}\n{hunk}";

    private static DecisionChain Asking(List<string> asked)
    {
        var settings = new ReviewDecisionSettings
        {
            Providers = { ["cheap"] = new ReviewDecisionProvider { Dialect = "fake", Model = "cheap-1" } },
            Chains = { ["decisions-default"] = [new() { Provider = "cheap" }] },
        };
        return new([new Recorder(asked)], Options.Create(settings), TimeProvider.System, NullLogger<DecisionChain>.Instance);
    }

    private sealed class Recorder(List<string> asked) : IDecisionModel
    {
        public bool Serves(string dialect) => dialect == "fake";

        public Task<DecisionResult> DecideAsync(DecisionRequest request, DecisionOptions options, CancellationToken ct)
        {
            asked.Add(request.State);
            return Task.FromResult(new DecisionResult(new Dictionary<string, DecisionAnswer>(), new DecisionUsage(1, 1), 0m, "actual",
                new DecisionServedBy(options.ProviderId, "Http", options.Model ?? "m")));
        }
    }

    /// <summary>One reply on F1's thread: read by the rules or, when they pass, as <paramref name="answer"/>; settled against the PR and applied.</summary>
    private static async Task<(ReviewFindingEvent Event, ReviewFinding Finding, ReviewLearnSignal Signal)> ReplyAsync(string reply, string answer, double confidence,
        ReviewReplyIntentSettings? settings = null, Action<ScriptedCodeHost>? host = null, string author = "dana", string? association = null)
    {
        var scripted = new ScriptedCodeHost();
        var pr = scripted.Open(42, "Release the lease after the save", "dana", Base, FixSha, [], "");
        pr.Commits.Add(new CodeHostCommit(OtherSha, [Base], "Tidy the new files") { Author = new("Dana", null, "dana") });
        pr.Commits.Add(new CodeHostCommit(FixSha, [OtherSha], "Hold the lease") { Author = new("Dana", null, "dana") });
        pr.Ranges[(Base, OtherSha)] = ([], Change("src/NewOne.cs"));
        pr.Ranges[(OtherSha, FixSha)] = ([], Change(File));
        host?.Invoke(scripted);
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(),
            Status = ReviewRunStatus.AwaitingFixes,
            Subject = new ReviewSubject { Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = "acme/widgets", PrNumber = 42, AuthorLogin = "dana" },
        };
        var finding = new ReviewFinding
        {
            Id = Guid.NewGuid(), RunId = run.Id, Key = "F1", Severity = ReviewSeverity.Major, FilePath = File, LineStart = 12, Anchor = "lease.Release();",
            Title = "The lease is released before the flush", Status = ReviewFindingStatus.Open, ExternalCommentId = "c1", CreatedAt = Now.AddMinutes(-10),
        };
        var thread = new CodeHostReviewThread("T1", IsResolved: false, IsOutdated: false, File, 12,
        [
            new CodeHostThreadComment("c1", "antiphon", "**F1**", Now.AddMinutes(-9), null),
            new CodeHostThreadComment("801", author, reply, Now.AddMinutes(-5), null, association),
        ]);
        var pending = ReviewThreadSync.PendingReplies([finding], [thread])
            .Select(p => p with { Role = ReviewReplyClaims.RoleOf(p.Comment.AuthorLogin, settings ?? new(), login => ReviewDisputes.IsAuthor(run, login)) }).ToList();
        var classified = pending.ToDictionary(p => p.Comment.CommentId, p => ReviewReplyClaims.PointerPath(p, settings ?? new()) ?? ReviewReplyClaims.RequestPath(p.Comment, settings ?? new())
            ?? ReviewReplyIntents.FastPath(p.Comment.Body, p.Finding.Key)
            ?? new ReviewReplyClassification(ReviewReplyIntents.ParseOutcome(answer)!.Value, false, confidence, null, null, null, ReviewReplyIntents.ModelClassifier));
        var settled = await ReviewReplyClaims.SettleAsync(pending, classified, settings ?? new(),
            new ReviewPullRequestCommits(scripted, new CodeHostTarget("github", ReviewHost.GitHub, "acme/widgets", 42)), CancellationToken.None);
        var events = new List<ReviewFindingEvent>();
        var signals = new List<ReviewLearnSignal>();
        ReviewThreadSync.Apply(run, [finding], [thread], Now, _ => { }, events.Add, classified: settled, addSignal: signals.Add);
        return (events.First(e => e.ActorLogin == author), finding, signals.ShouldHaveSingleItem());
    }

    private static string Change(string path) =>
        $"diff --git a/{path} b/{path}\n--- a/{path}\n+++ b/{path}\n@@ -12,1 +12,1 @@\n-lease.Release();\n+await lease.ReleaseAfterFlushAsync();\n";
}
