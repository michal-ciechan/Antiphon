using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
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
        var pending = ReviewThreadSync.PendingReplies([finding], [thread]);
        var classified = pending.ToDictionary(p => p.Comment.CommentId, p => ReviewReplyIntents.FastPath(p.Comment.Body, p.Finding.Key)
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
