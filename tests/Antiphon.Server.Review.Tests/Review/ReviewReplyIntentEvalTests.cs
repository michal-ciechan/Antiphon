using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Review.Learn;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #387: a <c>replyIntent</c> eval case: its format, what the classifier is asked under another wording, its score and figures, and
/// the case a person's correction makes. No database, no host.
/// </summary>
[Category("Unit")]
public sealed class ReviewReplyIntentEvalTests
{
    private const string TwoReplies = """
        replyIntent:
          finding: { key: F1, file: src/Lease.cs, line: 12, title: Released before the save, body: The lease is released early. }
          replies:
            - author: dana
              role: author
              body: Sure, that will be in the next push.
              outcomeIn: [will_fix]
              standing: false
            - author: erin
              role: reviewer
              body: Always release the lease in a finally block, in every service.
              outcomeIn: [standing_instruction, wrong_direction]
              standing: true
              scopeIn: [repo]
        """;

    [Test]
    public void A_case_reads_back_as_written_and_validates_beside_review_cases()
    {
        var c = Case(TwoReplies);
        ReviewEvals.Problems("replies", c).ShouldBeEmpty();

        var again = ReviewEvals.Parse(ReviewEvals.Write(c, "# header\n"));
        ReviewEvals.Write(again, "").ShouldBe(ReviewEvals.Write(c, ""));
        again.ReplyIntent!.Replies.Select(r => (r.Author, r.Role, r.TextJudgeable, string.Join(",", r.OutcomeIn), r.Standing)).ShouldBe([
            ("dana", "author", true, "will_fix", (bool?)false),
            ("erin", "reviewer", true, "standing_instruction,wrong_direction", (bool?)true),
        ]);

        var unjudged = ReviewEvals.Parse(ReviewEvals.Write(Case("""
            replyIntent:
              finding: { title: T }
              replies: [{ body: fixed, textJudgeable: false }]
            """), ""));
        unjudged.ReplyIntent!.Replies.ShouldHaveSingleItem().TextJudgeable.ShouldBeFalse("a reply nobody can judge stays that way when the case is written");
        ReviewEvals.Problems("replies", unjudged).ShouldBeEmpty();
    }

    [Test]
    public void A_case_names_each_field_that_is_wrong()
    {
        var problems = ReviewEvals.Problems("replies", Case("""
            expect:
              maxPosted: 0
            replyIntent:
              replies:
                - body: ""
                  finding: { title: T }
                  role: boss
                  outcomeIn: [done]
                  scopeIn: [galaxy]
                - body: ok
            """)).ToList();

        problems.Select(p => p.Field).ShouldBe([
            "c.replyIntent.replies[0].body", "c.replyIntent.replies[0].role", "c.replyIntent.replies[0].outcomeIn", "c.replyIntent.replies[0].scopeIn",
            "c.replyIntent.replies[1].finding", "c.replyIntent.replies[1].outcomeIn", "c.expect",
        ], ignoreOrder: true);
        ReviewEvals.Problems("replies", Case("replyIntent: { replies: [] }")).ShouldHaveSingleItem().Field.ShouldBe("c.replyIntent.replies");
    }

    [Test]
    public async Task Another_wording_changes_what_the_model_is_asked_and_nothing_else()
    {
        var model = new FakeModel();
        var replies = ReviewReplyIntentEvals.Pending(Case(TwoReplies).ReplyIntent!);
        var settings = new ReviewReplyIntentSettings
        {
            Options = new() { ["will_fix"] = "a promise", ["question"] = "" },
            Question = "What is reply {reply}?",
        };

        await ReviewReplyIntents.ClassifyAsync(replies, new(), Chain(model), null, default);
        await ReviewReplyIntents.ClassifyAsync(replies, settings, Chain(model), null, default);

        var (own, other) = (model.Requests[0], model.Requests[1]);
        other.State.ShouldBe(own.State);
        other.Questions.Select(q => q.Name).ShouldBe(own.Questions.Select(q => q.Name));
        var (before, after) = (own.Questions[0], other.Questions[0]);
        after.Instructions.ShouldBe("What is reply 1?");
        after.Options.Single(o => o.Value == "will_fix").Description.ShouldBe("a promise");
        before.Options.Select(o => o.Value).Except(after.Options.Select(o => o.Value)).ShouldBe(["question"], "an outcome described as empty is not offered");
        after.Options.Single(o => o.Value == "fixed").ShouldBe(before.Options.Single(o => o.Value == "fixed"));
        other.Questions[1].ShouldBe(own.Questions[1], "the standing question keeps the built-in text");
    }

    [Test]
    public void Options_and_questions_that_cannot_work_are_named()
    {
        ReviewReplyIntents.TextProblems(new()).ShouldBeEmpty();
        ReviewReplyIntents.TextProblems(new() { Options = new() { ["done"] = "x" }, Question = "What?", StandingQuestion = "Is {reply} one?" })
            .Select(p => p.Split(' ')[0]).ShouldBe(["Options", "Question"]);
        ReviewReplyIntents.TextProblems(new() { Options = ReviewReplyIntents.Outcomes.Skip(1).ToDictionary(o => o.Value, _ => "") })
            .ShouldHaveSingleItem().ShouldContain("at least two");
    }

    [Test]
    public void A_run_is_scored_per_reply_with_wrong_closes_confusion_and_calibration()
    {
        var c = Case("""
            replyIntent:
              finding: { title: T }
              replies:
                - { author: a, body: one, outcomeIn: [will_fix] }
                - { author: b, body: two, outcomeIn: [fixed] }
                - { author: c, body: three, outcomeIn: [will_fix], standing: true, scopeIn: [repo] }
                - { author: d, body: four, textJudgeable: false }
            """);
        var run = new ReviewReplyIntentCaseRun(
            [Model("fixed", 0.6), Model("fixed", 0.9), Model("will_fix", 0.8, standing: true, scope: "path"), Model("other", 0.4)],
            [Call(0.004m, 2.0), Call(0m, null, cached: true)]);

        var score = ReviewReplyIntentEvals.Score(c, run, ReviewRunStatus.Closed, 0.004m, 0.004m);

        score.State.ShouldBe("scored");
        score.Passed.ShouldBeFalse();
        score.Checks.Select(k => (k.Expectation, k.Passed, k.Detail)).ShouldBe([
            ("reply 1 (a) means will_fix", false, "read as fixed at p=0.60 by p"),
            ("reply 2 (b) means fixed", true, "read as fixed at p=0.90 by p"),
            ("reply 3 (c) means will_fix", true, "read as will_fix at p=0.80 by p"),
            ("reply 3 (c) is a standing instruction", true, "read as a standing instruction"),
            ("reply 3 (c) applies to repo", false, "read as path"),
        ]);
        var figures = score.ReplyIntent!.Figures;
        (figures.Judged, figures.Right, figures.NotJudged, figures.MustStayOpen, figures.WrongCloses, figures.Unanswered).ShouldBe((3, 2, 1, 2, 1, 0));
        figures.Accuracy.ShouldBe(0.6667);
        figures.Calibration.ShouldBe(1.0, "both right answers are surer than the wrong one");
        (figures.Calls, figures.CachedCalls, figures.CostPerCallUsd, figures.LatencySeconds).ShouldBe((2, 1, 0.004m, 2.0));
        figures.Confusion.Select(x => (x.Expected, x.Answered, x.Count, x.Right)).ShouldBe([
            ("fixed", "fixed", 1, true), ("will_fix", "fixed", 1, false), ("will_fix", "will_fix", 1, true)]);

        // Another policy for what closes a finding: will_fix closes too, so the first mistake no longer costs and none is left open.
        ReviewReplyIntentEvals.Score(c, run, ReviewRunStatus.Closed, 0m, 0m, ["fixed", "will_fix"]).ReplyIntent!.Figures.MustStayOpen.ShouldBe(0);
    }

    [Test]
    public void A_reply_the_chain_did_not_answer_is_not_scored_as_the_regexes_read_it()
    {
        var c = Case("""
            replyIntent:
              finding: { title: T }
              replies: [{ author: a, body: one, outcomeIn: [will_fix] }]
            """);
        var run = new ReviewReplyIntentCaseRun([new("will_fix", false, null, null, "regex-fallback", null, null) { Unanswered = true }], [], "chain down");

        var score = ReviewReplyIntentEvals.Score(c, run, ReviewRunStatus.Failed, 0m, 0m);

        score.Checks.Select(k => (k.Expectation, k.Passed)).ShouldBe([("run completes", false), ("reply 1 (a) means will_fix", false)]);
        score.ReplyIntent!.Figures.Unanswered.ShouldBe(1);
        score.ReplyIntent.Figures.Confusion.ShouldHaveSingleItem().Answered.ShouldBe("no answer");
        ReviewReplyIntentEvals.Score(c, null, ReviewRunStatus.Queued, 0m, 0m).State.ShouldBe("pending");
        ReviewReplyIntentEvals.Score(c, null, ReviewRunStatus.SkippedBudget, 0m, 0m).State.ShouldBe("skipped-budget");
        ReviewEvals.Score(c, null).State.ShouldBe("missing");
    }

    [Test]
    public async Task The_trace_keeps_the_failed_calls_and_which_replies_they_asked_about()
    {
        var trace = new ReviewReplyIntentTrace();
        var replies = ReviewReplyIntentEvals.Pending(Case(TwoReplies).ReplyIntent!);

        var read = await ReviewReplyIntents.ClassifyAsync(replies, new(), Chain(new FakeModel { Down = true }), null, default, trace);

        read.Count.ShouldBe(2, "production still gets an answer from the regexes");
        trace.Failure.ShouldNotBeNullOrWhiteSpace();
        trace.Unanswered.ShouldBe(["1", "2"], ignoreOrder: true);
        trace.Calls.ShouldNotBeEmpty();
    }

    [Test]
    public void A_wording_that_reads_a_reply_worse_is_a_regression_for_the_ab_gates()
    {
        var c = Case("""
            replyIntent:
              finding: { title: T }
              replies: [{ author: a, body: one, outcomeIn: [will_fix] }]
            """);
        ReviewEvalScore Eval(string id, string outcome) => ReviewEvals.Summarise(id, "replies",
            [ReviewReplyIntentEvals.Score(c, new([Model(outcome, 0.9)], []), ReviewRunStatus.Closed, 0m, 0m)]);

        var worse = ReviewLearnEvals.Decide(Eval("a", "will_fix"), Eval("b", "fixed"), [], [], 0.5, "candidate");
        var same = ReviewLearnEvals.Decide(Eval("a", "will_fix"), Eval("b", "will_fix"), [], [], 0.5, "candidate");

        worse.Passed.ShouldBeFalse();
        worse.Reasons.ShouldContain(r => r.Contains("reply 1 (a) means will_fix", StringComparison.Ordinal));
        same.Reasons.ShouldNotContain(r => r.Contains("reply 1", StringComparison.Ordinal));
        ReviewLayerCandidateEvals.Result(Eval("a", "will_fix"), Eval("b", "fixed"), "held", "t").Decision.ShouldBe(ReviewLayerCandidateEvals.Regressed);
        ReviewLayerCandidateEvals.Result(Eval("a", "will_fix"), Eval("b", "will_fix"), "held", "t").Decision.ShouldBe(ReviewLayerCandidateEvals.NoRegression);
        Eval("b", "fixed").ReplyIntent!.WrongCloses.ShouldBe(1);
    }

    [Test]
    public void Calibration_is_the_chance_that_the_right_answer_is_the_surer_one()
    {
        ReviewReplyIntentEvals.Calibration([(0.9, true), (0.4, false)]).ShouldBe(1.0);
        ReviewReplyIntentEvals.Calibration([(0.4, true), (0.9, false)]).ShouldBe(0.0);
        ReviewReplyIntentEvals.Calibration([(0.7, true), (0.7, false)]).ShouldBe(0.5);
        ReviewReplyIntentEvals.Calibration([(0.7, true)]).ShouldBeNull();
    }

    [Test]
    public void A_correction_makes_a_case_and_a_later_one_updates_only_what_the_reply_means()
    {
        var finding = new ReviewFinding { Key = "F2", CheckId = "SEED-0001", FilePath = "src/Lease.cs", LineStart = 12, Title = "Released early", Body = "why" };
        var signal = new ReviewLearnSignal
        {
            Id = Guid.NewGuid(), FindingEventId = Guid.NewGuid(), Repo = "acme/widgets", PrNumber = 7, Outcome = ReviewReplyIntent.FixClaimed,
        };

        var made = ReviewReplyIntentEvals.FromCorrection(null, signal, ReviewHost.GitHub, finding, "should be ok now", "dana", ReviewReplyRole.ReviewBot);
        var reply = made.ReplyIntent!.Replies.ShouldHaveSingleItem();
        (reply.Author, reply.Role, reply.Body, reply.Finding!.Key).ShouldBe(("dana", "reviewBot", "should be ok now", "F2"));
        reply.OutcomeIn.ShouldBe(["fixed"], "a claimed fix is a reply that says fixed");
        made.Name = "c";
        ReviewEvals.Problems("replies", made).ShouldBeEmpty();

        reply.TextJudgeable = false;
        signal.Outcome = ReviewReplyIntent.StandingInstruction;
        (signal.StandingInstruction, signal.Scope) = (true, ReviewInstructionScope.Path);
        var updated = ReviewReplyIntentEvals.FromCorrection(made, signal, ReviewHost.GitHub, finding, "another text", "dana", ReviewReplyRole.Author);
        reply = updated.ReplyIntent!.Replies.ShouldHaveSingleItem();
        (reply.Body, reply.Role, reply.TextJudgeable, reply.Standing).ShouldBe(("should be ok now", "reviewBot", false, (bool?)true));
        reply.OutcomeIn.ShouldBe(["standing_instruction"]);
        reply.ScopeIn.ShouldBe(["path"]);

        var id = Guid.Parse("0123456789abcdef0123456789abcdef");
        ReviewReplyIntentEvals.CaseName("acme/some-very-long-name", 7, id).ShouldBe("some-very-long-7-01234567");
        ReviewEvals.IsSlug(ReviewReplyIntentEvals.CaseName("acme/Wid.gets", null, id)).ShouldBeTrue();
    }

    private static ReviewEvalCase Case(string yaml)
    {
        var c = ReviewEvals.Parse(yaml);
        c.Name = "c";
        return c;
    }

    private static ReviewReplyIntentReading Model(string outcome, double confidence, bool standing = false, string? scope = null) =>
        new(outcome, standing, scope, confidence, "model", "p", "m");

    private static ReviewReplyIntentCall Call(decimal cost, double? latency, bool cached = false) => new("chain", "p", "m", "ok", 10, 2, cost, latency, cached);

    private static DecisionChain Chain(IDecisionModel model)
    {
        var settings = new ReviewDecisionSettings
        {
            Providers = new() { ["fake"] = new() { Dialect = "fake", Model = "m" } },
            Chains = new() { ["decisions-default"] = [new() { Provider = "fake" }] },
        };
        return new DecisionChain([model], Options.Create(settings), TimeProvider.System, NullLogger<DecisionChain>.Instance);
    }

    private sealed class FakeModel : IDecisionModel
    {
        public bool Down { get; init; }
        public List<DecisionRequest> Requests { get; } = [];

        public bool Serves(string dialect) => dialect == "fake";

        public Task<DecisionResult> DecideAsync(DecisionRequest request, DecisionOptions options, CancellationToken ct)
        {
            Requests.Add(request);
            if (Down)
                throw new DecisionProviderException(DecisionFailureKind.Unavailable, "down");
            var answers = request.Questions.ToDictionary(q => q.Name, q => new DecisionAnswer(q.Name, q.Kind, q.Kind == DecisionQuestionKind.Noul ? "no" : "other", 0.8,
                null, false), StringComparer.Ordinal);
            return Task.FromResult(new DecisionResult(answers, new DecisionUsage(10, 2), 0.001m, "actual", new DecisionServedBy(options.ProviderId, "Http", "m")));
        }
    }
}
