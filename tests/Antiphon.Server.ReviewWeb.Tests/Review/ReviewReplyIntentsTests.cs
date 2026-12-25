using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #190: replies on Antiphon's finding threads are classified by a decision model through the decisions chain, with the
/// regexes as the fast path and the fallback; each classification is stored on the finding event and as a learn signal, which
/// is also on the event stream. A fake decision model; no database, no host.
/// </summary>
[Category("Unit")]
public sealed class ReviewReplyIntentsTests
{
    private const string Chain = "decisions-default";
    private static readonly DateTime Now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

    private const string Correction =
        "This is not temporary; only add this label when there is a reason, document the reason in a comment, and make sure that is in a future check.";

    [Test]
    public async Task The_example_correction_becomes_wrong_direction_plus_a_repo_standing_instruction()
    {
        var model = new FakeModel
        {
            Answer = (name, kind) => name switch
            {
                "reply_1_intent" => new DecisionAnswer(name, kind, "wrong_direction", 0.86, null, false),
                "reply_1_standing" => Yes(name, 0.92),
                "reply_1_scope" => new DecisionAnswer(name, kind, "repo", 0.8, null, false),
                _ => null,
            },
        };
        var (run, finding, thread) = Scenario(Correction);

        var (events, signals) = await SyncAsync(run, finding, thread, model);

        model.Requests.ShouldHaveSingleItem().Questions.Select(q => q.Name).ShouldBe(["reply_1_intent", "reply_1_standing", "reply_1_scope"]);
        var evt = events.ShouldHaveSingleItem();
        (evt.Action, evt.Intent, evt.StandingInstruction, evt.InstructionScope, evt.IntentSource)
            .ShouldBe((ReviewFindingAction.Reply, ReviewReplyIntent.WrongDirection, true, ReviewInstructionScope.Repo, "model"));
        evt.IntentConfidence.ShouldBe(0.86);
        evt.Instruction.ShouldBe(Correction, "with no instruction chain the reply is the instruction");
        finding.Status.ShouldBe(ReviewFindingStatus.Open, "the problem is real: a wrong direction keeps the finding open");

        var signal = signals.ShouldHaveSingleItem();
        (signal.Kind, signal.RunId, signal.FindingId, signal.FindingEventId, signal.FindingKey, signal.Repo, signal.PrNumber, signal.CheckId)
            .ShouldBe(("reply-intent", run.Id, finding.Id, (Guid?)evt.Id, "F1", "acme/widgets", (int?)42, "SEED-0001"));
        (signal.Outcome, signal.StandingInstruction, signal.Confidence, signal.Scope, signal.Instruction)
            .ShouldBe((ReviewReplyIntent.WrongDirection, true, (double?)0.86, (ReviewInstructionScope?)ReviewInstructionScope.Repo, Correction));
        (signal.Classifier, signal.Chain, signal.Provider, signal.Model, signal.SourceCommentId, signal.ActorLogin)
            .ShouldBe(("model", Chain, "cheap", "cheap-1", "801", "dana"));
        signal.SourceUrl.ShouldBe("https://github.example/acme/widgets/pull/42#discussion_r801");
    }

    [Test]
    public async Task Fixed_in_the_last_push_stays_will_fix_without_a_model_call()
    {
        var model = new FakeModel();
        var (run, finding, thread) = Scenario("Fixed in the last push");

        var (events, signals) = await SyncAsync(run, finding, thread, model);

        model.Requests.ShouldBeEmpty("an unambiguous reply is the fast path");
        events.ShouldHaveSingleItem().Action.ShouldBe(ReviewFindingAction.Fixed);
        finding.Status.ShouldBe(ReviewFindingStatus.WillFix);
        (signals.ShouldHaveSingleItem().Outcome, signals[0].Classifier, signals[0].Confidence)
            .ShouldBe((ReviewReplyIntent.Fixed, "regex", (double?)null));
    }

    [Test]
    public async Task With_the_decisions_chain_down_replies_fall_back_to_the_regexes()
    {
        var model = new FakeModel { Down = true };
        var (run, finding, thread) = Scenario("We went through this in the design review. It is intended behaviour.");

        var (events, signals) = await SyncAsync(run, finding, thread, model);

        model.Requests.ShouldHaveSingleItem("two sentences need the model; it is down");
        var evt = events.ShouldHaveSingleItem();
        (evt.Action, evt.Intent, evt.IntentSource, evt.Instruction).ShouldBe(
            (ReviewFindingAction.Dispute, ReviewReplyIntent.ByDesign, "regex-fallback", (string?)null));
        finding.Status.ShouldBe(ReviewFindingStatus.Disputed, "today's regex behaviour");
        signals.ShouldHaveSingleItem().Classifier.ShouldBe("regex-fallback");

        // A refused answer falls back the same way, per reply.
        var refusing = new FakeModel();
        var (run2, finding2, thread2) = Scenario("Can you explain why the release has to wait?");
        var (events2, _) = await SyncAsync(run2, finding2, thread2, refusing);
        (events2.ShouldHaveSingleItem().Action, events2[0].Intent, events2[0].IntentSource)
            .ShouldBe((ReviewFindingAction.Reply, ReviewReplyIntent.Other, "regex-fallback"));
    }

    [Test]
    public void Learn_signals_and_classified_replies_are_on_the_event_stream()
    {
        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql().Options);
        var (run, finding, thread) = Scenario("Fixed in abc1234.");
        db.Attach(finding);

        ReviewThreadSync.Apply(run, [finding], [thread], Now, f => db.ReviewFindings.Add(f), e => db.ReviewFindingEvents.Add(e),
            addSignal: s => db.ReviewLearnSignals.Add(s));
        new ReviewOutboxCapture().Capture(db);

        var events = db.ReviewOutboxEvents.Local.ToDictionary(row => row.Type);
        using var reply = JsonDocument.Parse(events["review.finding.reply_received"].Data);
        reply.RootElement.GetProperty("intent").GetString().ShouldBe("Fixed");
        reply.RootElement.GetProperty("intentSource").GetString().ShouldBe("regex");
        var row = events["review.learn.signal_recorded"];
        (row.RunId, row.Repo, row.PrNumber).ShouldBe((run.Id, "acme/widgets", (int?)42));
        using var signal = JsonDocument.Parse(row.Data);
        signal.RootElement.GetProperty("kind").GetString().ShouldBe("reply-intent");
        signal.RootElement.GetProperty("outcome").GetString().ShouldBe("Fixed");
        signal.RootElement.GetProperty("findingKey").GetString().ShouldBe("F1");
        signal.RootElement.GetProperty("classifier").GetString().ShouldBe("regex");
        signal.RootElement.GetProperty("sourceCommentId").GetString().ShouldBe("801");
    }

    [Test]
    public void GH388_both_readings_are_on_the_events_as_json()
    {
        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql().Options);
        var (run, finding, thread) = Scenario("I would call this sorted, more or less.");
        db.Attach(finding);
        var read = new ReviewReplyClassification(ReviewReplyIntent.WillFix, false, 0.9, null, null, null, "model")
        {
            OptionSet = "abc123", Option = "elsewhere",
            Judgement = new(0.8, new("fixed", ReviewReplyIntent.Fixed, 0.6, "cheap", "cheap-1"), true, new("elsewhere", ReviewReplyIntent.WillFix, 0.9, "strong", "strong-1"), "judge"),
        };

        ReviewThreadSync.Apply(run, [finding], [thread], Now, f => db.ReviewFindings.Add(f), e => db.ReviewFindingEvents.Add(e),
            classified: new Dictionary<string, ReviewReplyClassification> { ["801"] = read }, addSignal: s => db.ReviewLearnSignals.Add(s));
        new ReviewOutboxCapture().Capture(db);

        var events = db.ReviewOutboxEvents.Local.ToDictionary(row => row.Type);
        foreach (var (type, prefix, judgement) in new[] { ("review.finding.reply_received", "intentO", "intentJudgement"), ("review.learn.signal_recorded", "o", "judgement") })
        {
            using var data = JsonDocument.Parse(events[type].Data);
            data.RootElement.GetProperty($"{prefix}ptionSet").GetString().ShouldBe("abc123");
            data.RootElement.GetProperty($"{prefix}ption").GetString().ShouldBe("elsewhere");
            var both = data.RootElement.GetProperty(judgement);
            (both.GetProperty("first").GetProperty("outcome").GetString(), both.GetProperty("judge").GetProperty("model").GetString(), both.GetProperty("decidedBy").GetString())
                .ShouldBe(("fixed", "strong-1", "judge"));
        }
    }

    [Test]
    public void Fast_path_takes_only_one_short_unambiguous_sentence()
    {
        ReviewReplyIntents.FastPath("Fixed in the last push")!.Outcome.ShouldBe(ReviewReplyIntent.Fixed);
        ReviewReplyIntents.FastPath("False positive.")!.Outcome.ShouldBe(ReviewReplyIntent.FalsePositive);
        ReviewReplyIntents.FastPath("By design")!.Outcome.ShouldBe(ReviewReplyIntent.ByDesign);
        ReviewReplyIntents.FastPath("Fixed. From now on always check the release in reviews.").ShouldBeNull();
        ReviewReplyIntents.FastPath("Is this fixed?").ShouldBeNull();
        ReviewReplyIntents.FastPath(Correction).ShouldBeNull();
        ReviewReplyIntents.PathGlob("src/Leasing/Lease.cs").ShouldBe("src/Leasing/**");
        ReviewReplyIntents.InstructionText("> quoted finding\nOnly add the label with a reason.").ShouldBe("Only add the label with a reason.");
    }

    private static DecisionAnswer Yes(string name, double p) =>
        new(name, DecisionQuestionKind.Noul, p >= 0.5 ? "yes" : "no", Math.Max(p, 1 - p), new Dictionary<string, double> { ["yes"] = p, ["no"] = 1 - p }, false);

    private static async Task<(List<ReviewFindingEvent> Events, List<ReviewLearnSignal> Signals)> SyncAsync(ReviewRun run, ReviewFinding finding,
        CodeHostReviewThread thread, FakeModel model)
    {
        var settings = new ReviewDecisionSettings
        {
            Providers = { ["cheap"] = new ReviewDecisionProvider { Dialect = "fake", Model = "cheap-1" } },
            Chains = { [Chain] = [new() { Provider = "cheap" }] },
        };
        var chain = new DecisionChain([model], Options.Create(settings), TimeProvider.System, NullLogger<DecisionChain>.Instance);
        var findings = new List<ReviewFinding> { finding };
        var classified = await ReviewReplyIntents.ClassifyAsync(ReviewThreadSync.PendingReplies(findings, [thread]), new ReviewReplyIntentSettings(),
            chain, null, CancellationToken.None);
        var events = new List<ReviewFindingEvent>();
        var signals = new List<ReviewLearnSignal>();
        ReviewThreadSync.Apply(run, findings, [thread], Now, _ => { }, e => { events.Add(e); finding.Events.Add(e); }, classified: classified,
            addSignal: signals.Add);
        // A second sync records nothing again.
        (await ReviewReplyIntents.ClassifyAsync(ReviewThreadSync.PendingReplies(findings, [thread]), new ReviewReplyIntentSettings(), chain, null,
            CancellationToken.None)).ShouldBeEmpty();
        return (events, signals);
    }

    private static (ReviewRun Run, ReviewFinding Finding, CodeHostReviewThread Thread) Scenario(string reply)
    {
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(),
            Status = ReviewRunStatus.AwaitingFixes,
            Subject = new ReviewSubject { Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = "acme/widgets", PrNumber = 42 },
        };
        var finding = new ReviewFinding
        {
            Id = Guid.NewGuid(),
            RunId = run.Id,
            Key = "F1",
            CheckId = "SEED-0001",
            Severity = ReviewSeverity.Minor,
            Confidence = 0.9,
            FilePath = "deploy/labels.yaml",
            LineStart = 4,
            Anchor = "temporary: true",
            Title = "A temporary label",
            Body = "The label is marked temporary; remove it before merging.",
            Suggestion = "Remove the label.",
            Status = ReviewFindingStatus.Open,
            Posted = true,
            ExternalCommentId = "c1",
            ExternalThreadUrl = "https://github.example/acme/widgets/pull/42#discussion_r1",
            CreatedAt = Now.AddMinutes(-10),
            UpdatedAt = Now.AddMinutes(-10),
        };
        var thread = new CodeHostReviewThread("T1", IsResolved: false, IsOutdated: false, "deploy/labels.yaml", 4,
        [
            new CodeHostThreadComment("c1", "antiphon", "**F1** A temporary label", Now.AddMinutes(-9), null),
            new CodeHostThreadComment("801", "dana", reply, Now.AddMinutes(-5), "https://github.example/acme/widgets/pull/42#discussion_r801"),
        ]);
        return (run, finding, thread);
    }

    /// <summary>Answers from <see cref="Answer"/> (a missing answer is a refusal); <see cref="Down"/> fails every call as unavailable.</summary>
    private sealed class FakeModel : IDecisionModel
    {
        public Func<string, DecisionQuestionKind, DecisionAnswer?> Answer { get; init; } = (_, _) => null;
        public bool Down { get; init; }
        public List<DecisionRequest> Requests { get; } = [];

        public bool Serves(string dialect) => dialect == "fake";

        public Task<DecisionResult> DecideAsync(DecisionRequest request, DecisionOptions options, CancellationToken ct)
        {
            Requests.Add(request);
            if (Down)
                throw new DecisionProviderException(DecisionFailureKind.Unavailable, "down");
            var answers = request.Questions.Select(q => Answer(q.Name, q.Kind)).Where(a => a is not null)
                .ToDictionary(a => a!.Name, a => a!, StringComparer.Ordinal);
            return Task.FromResult(new DecisionResult(answers, new DecisionUsage(10, 2), 0.001m, "actual",
                new DecisionServedBy(options.ProviderId, "Http", options.Model ?? "m")));
        }
    }
}
