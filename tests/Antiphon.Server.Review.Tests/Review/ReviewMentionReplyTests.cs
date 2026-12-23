using Antiphon.Server.Application.Review;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #352: intent rules for mentions and the templated replies from run state.</summary>
[Category("Unit")]
public sealed class ReviewMentionReplyTests
{
    [Test]
    [Arguments("can you approve this pr", ReviewMentionIntentKind.RequestApproval)]
    [Arguments("please approve", ReviewMentionIntentKind.RequestApproval)]
    [Arguments("why haven't you approved?", ReviewMentionIntentKind.WhyNotApproved)]
    [Arguments("what is blocking approval", ReviewMentionIntentKind.WhyNotApproved)]
    [Arguments("what does F3 mean", ReviewMentionIntentKind.ExplainFinding)]
    [Arguments("is f12 really a problem?", ReviewMentionIntentKind.ExplainFinding)]
    [Arguments("what's the status?", ReviewMentionIntentKind.Status)]
    [Arguments("where is the review", ReviewMentionIntentKind.Status)]
    [Arguments("thanks!", ReviewMentionIntentKind.ThanksOrAck)]
    [Arguments("ok thanks, will fix", ReviewMentionIntentKind.ThanksOrAck)]
    [Arguments("ty", ReviewMentionIntentKind.ThanksOrAck)]
    [Arguments("please look again", ReviewMentionIntentKind.RequestReview)]
    [Arguments("focus on the error handling", ReviewMentionIntentKind.RequestReview)]
    [Arguments("", ReviewMentionIntentKind.RequestReview)]
    [Arguments("thanks, can you look again?", ReviewMentionIntentKind.RequestReview)]
    public void Intent_rules_settle_common_mentions_with_no_model_call(string text, ReviewMentionIntentKind kind) =>
        ReviewMentionIntents.Classify(text).Kind.ShouldBe(kind);

    [Test]
    public void A_finding_question_carries_its_key_and_thanks_is_not_a_command()
    {
        ReviewMentionIntents.Classify("what does f3 mean").FindingKey.ShouldBe("F3");
        var handles = ReviewMentions.Handles(["robot"]);
        ReviewCommand.Parse("@robot thanks!", "/antiphon", handles, "lee").ShouldBeNull();
        ReviewCommand.Parse("@robot can you approve this pr", "/antiphon", handles, "lee")!.MentionIntent!.Kind
            .ShouldBe(ReviewMentionIntentKind.RequestApproval);
    }

    private static readonly ReviewMentionIntent Approve = new(ReviewMentionIntentKind.RequestApproval);
    private static readonly ReviewMentionIntent Why = new(ReviewMentionIntentKind.WhyNotApproved);

    [Test]
    public void A_started_review_says_what_happens_and_never_promises_approval()
    {
        var text = ReviewMentionReplies.Queued(Approve, true, 1, "can you approve this pr", "https://antiphon.example/reviews/1");
        text.ShouldStartWith("Starting a review now: round 1 queued.");
        text.ShouldContain(ReviewMentionReplies.ApprovalRule);
        text.ShouldEndWith("[View this review in Antiphon](<https://antiphon.example/reviews/1>)");
        ReviewMentionReplies.Queued(new(ReviewMentionIntentKind.RequestReview), false, 3, "focus on errors", null)
            .ShouldBe("Round 3 queued with your note as guidance.");
        ReviewMentionReplies.NoRun("/antiphon").ShouldContain("`/antiphon review`");
    }

    [Test]
    public void Why_not_approved_lists_blockers_the_gate_checks_and_unreviewed_commits()
    {
        var facts = new ReviewMentionFacts
        {
            Status = ReviewRunStatus.AwaitingFixes, Round = 2, ChecksState = "failed", ChecksSummary = "CI: 3/5 passed", BehindCommits = 2,
            Blockers = [new("F1", "Major", "The lock is released early", Url: "https://github.example/pr/1#r1"), new("F4", "Blocker", "SQL injection")],
        };
        var text = ReviewMentionReplies.State(Why, facts, "/antiphon");
        text.ShouldStartWith("Round 2 is done and waiting for fixes.");
        text.ShouldContain("- F1 (major): The lock is released early ([thread](https://github.example/pr/1#r1))");
        text.ShouldContain("- F4 (blocker): SQL injection");
        text.ShouldContain("- required checks failed (CI: 3/5 passed)");
        text.ShouldContain("- 2 new commit(s) are not reviewed yet: comment `/antiphon recheck` to review them");
        text.ShouldContain("`/antiphon accept F1 <reason>`");
        text.ShouldContain(ReviewMentionReplies.ApprovalRule);

        var gate = ReviewMentionReplies.State(Approve, facts with
        {
            Status = ReviewRunStatus.AtGate, Blockers = [], ChecksState = "passed", BehindCommits = null, GateTitle = "Human approval",
            GateWaitingOn = ["acme/platform"], GateReasons = ["persistent-data check"],
        }, "/antiphon");
        gate.ShouldStartWith("Round 2 is waiting at a human gate (Human approval), waiting on acme/platform.");
        gate.ShouldContain("- a person must decide the human gate (Human approval), waiting on acme/platform");
        gate.ShouldContain("- gate reason: persistent-data check");
        gate.ShouldNotContain("accept F1");

        ReviewMentionReplies.State(Approve, new ReviewMentionFacts { Status = ReviewRunStatus.Approved, Round = 1 }, "/antiphon")
            .ShouldContain("already approved");
        ReviewMentionReplies.State(Why, new ReviewMentionFacts { Status = ReviewRunStatus.Running, Round = 1, PausedBy = "dana", PauseReason = "release" }, "/antiphon")
            .ShouldContain("- automatic rounds are paused by dana: release (comment `/antiphon resume` to resume)");
    }

    [Test]
    public void Status_and_finding_answers_come_from_the_run()
    {
        ReviewMentionReplies.State(new(ReviewMentionIntentKind.Status), new ReviewMentionFacts { Status = ReviewRunStatus.Queued, Round = 1, QueueAhead = 2 }, "/antiphon")
            .ShouldBe("Round 1 is queued. 2 review(s) are ahead of it in the queue.");
        var explain = ReviewMentionReplies.State(new(ReviewMentionIntentKind.ExplainFinding, "F3"), new ReviewMentionFacts(), "/antiphon",
            new ReviewMentionFinding("F3", "Minor", "Null check missing", "src/A.cs:12", "https://t", "The value can be null\nwhen the cache misses."));
        explain.ShouldStartWith("**F3** (minor) at `src/A.cs:12`: Null check missing\n\n> The value can be null\n> when the cache misses.");
        explain.ShouldContain("Reply [in its thread](https://t)");
        ReviewMentionReplies.State(new(ReviewMentionIntentKind.ExplainFinding, "F9"), new ReviewMentionFacts(), "/antiphon")
            .ShouldBe("This review has no open finding F9.");
    }
}
