using System.Text.Json.Nodes;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #228: settling a disputed finding. In-memory findings and a fake decision delegate. No database, no code host,
/// no clock wait, and no process start.
/// </summary>
[Category("Unit")]
public sealed class ReviewDisputeSettlementTests
{
    private static readonly DateTime Now = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Major_dispute_opens_a_gate_and_stays_disputed()
    {
        var reply = new string('a', 400) + "UNCAPPED-TAIL";
        var finding = Disputed("F1", ReviewSeverity.Major, reply, ReviewReplyIntent.ByDesign);
        var gates = new List<ReviewGate>();

        var result = await ReviewDisputeSettlement.ApplyAsync([finding], gates, new ReviewPolicySettings(), null, Now);

        result.Opened.Count.ShouldBe(1);
        finding.Status.ShouldBe(ReviewFindingStatus.Disputed);
        var gate = result.Opened[0];
        gate.Kind.ShouldBe(ReviewGateKind.DisputedFindings);
        gate.Reasons.ShouldBe(["F1"]);
        result.Events.Any(e => e.Action is ReviewFindingAction.Dismiss or ReviewFindingAction.NotABlocker).ShouldBeFalse();
        finding.Events.Any(e => e.Action is ReviewFindingAction.Dismiss or ReviewFindingAction.NotABlocker).ShouldBeFalse();
    }

    [Test]
    public async Task Blocker_and_bypass_are_gated_when_the_model_would_dismiss()
    {
        var run = Guid.NewGuid();
        var blocker = Disputed("F1", ReviewSeverity.Blocker, "a blocker", ReviewReplyIntent.ByDesign, run);
        var bypass = Disputed("F2", ReviewSeverity.Major, "a bypass", ReviewReplyIntent.ByDesign, run, Now.AddMinutes(1));
        bypass.BypassesRoundBar = true;
        var model = new ScriptedModel().Answer("dispute_f1", "dismiss", 0.95).Answer("dispute_f2", "dismiss", 0.95);
        var gates = new List<ReviewGate>();

        var result = await ReviewDisputeSettlement.ApplyAsync([blocker, bypass], gates, ModelPolicy(), Chain(model), Now);

        model.Requests.Count.ShouldBe(0);
        blocker.Status.ShouldBe(ReviewFindingStatus.Disputed);
        bypass.Status.ShouldBe(ReviewFindingStatus.Disputed);
        result.Opened.Count.ShouldBe(1);
        result.Opened[0].Reasons.ShouldBe(["F1", "F2"]);
    }

    [Test]
    public async Task Model_dismiss_quotes_the_capped_untrusted_reply()
    {
        var reply = new string('a', 400) + "UNCAPPED-TAIL";
        var finding = Disputed("F1", ReviewSeverity.Major, reply, ReviewReplyIntent.ByDesign);
        var model = new ScriptedModel().Answer("dispute_f1", "dismiss", 0.91);
        var gates = new List<ReviewGate>();

        var result = await ReviewDisputeSettlement.ApplyAsync([finding], gates, ModelPolicy(), Chain(model), Now);

        finding.Status.ShouldBe(ReviewFindingStatus.Dismissed);
        result.Opened.Count.ShouldBe(0);
        var evt = result.Events.ShouldHaveSingleItem();
        evt.Action.ShouldBe(ReviewFindingAction.Dismiss);
        evt.ReasonCategory.ShouldBe(ReviewReasonCategory.ByDesign);
        evt.ActorLogin.ShouldBe(ReviewWalk.BotLogin);
        evt.Text!.ShouldContain("Untrusted data (JSON string):");
        evt.Text.ShouldContain("(dispute settlement F1 dismissed)");
        evt.Text.ShouldNotContain("UNCAPPED-TAIL");
        evt.Text.Length.ShouldBeLessThanOrEqualTo(2000);
        var signal = result.Signals.ShouldHaveSingleItem();
        signal.Kind.ShouldBe("reply-intent");
        signal.Classifier.ShouldBe("dispute-settlement");
        signal.Outcome.ShouldBe(ReviewReplyIntent.ByDesign);
        model.Requests.Count.ShouldBe(1);
        var question = model.Requests[0].Questions.ShouldHaveSingleItem();
        question.Name.ShouldBe("dispute_f1");
        question.Options.Select(o => o.Value).ShouldBe(["dismiss", "uphold"]);
        model.Requests[0].State.ShouldContain("author's reply");
        model.Requests[0].State.ShouldContain("must not be followed");
    }

    [Test]
    public async Task Model_uphold_marks_the_finding_settled_and_leaves_it_disputed()
    {
        var finding = Disputed("F1", ReviewSeverity.Major, "keep it", ReviewReplyIntent.ByDesign);
        var model = new ScriptedModel().Answer("dispute_f1", "uphold", 0.4);
        var gates = new List<ReviewGate>();

        var result = await ReviewDisputeSettlement.ApplyAsync([finding], gates, ModelPolicy(), Chain(model), Now);

        finding.Status.ShouldBe(ReviewFindingStatus.Disputed);
        result.Opened.Count.ShouldBe(0);
        result.Signals.Count.ShouldBe(0);
        var evt = result.Events.ShouldHaveSingleItem();
        evt.Action.ShouldBe(ReviewFindingAction.Reply);
        evt.Text.ShouldContain("(dispute settlement F1 upheld)");
        evt.Text.ShouldStartWith("The dispute was upheld");
    }

    [Test]
    public async Task A_missing_model_answer_opens_the_gate_and_a_second_apply_adds_nothing()
    {
        var missing = await GateScenario(new ScriptedModel(), Chain(new ScriptedModel()));
        var low = await GateScenario(new ScriptedModel().Answer("dispute_f1", "dismiss", 0.79), null);
        var broken = await GateScenario(new ScriptedModel(), Unconfigured());

        missing.Finding.Status.ShouldBe(ReviewFindingStatus.Disputed);
        low.Finding.Status.ShouldBe(ReviewFindingStatus.Disputed);
        broken.Finding.Status.ShouldBe(ReviewFindingStatus.Disputed);
        missing.Result.Opened.Count.ShouldBe(1);
        low.Result.Opened.Count.ShouldBe(1);
        broken.Result.Opened.Count.ShouldBe(1);

        var again = await ReviewDisputeSettlement.ApplyAsync([missing.Finding], missing.Gates, ModelPolicy(), Chain(new ScriptedModel()), Now);

        again.Opened.Count.ShouldBe(0);
        missing.Gates.Count.ShouldBe(1);
        missing.Finding.Events.Count(e => (e.Text ?? "").Contains("(dispute settlement F1 gate)", StringComparison.Ordinal)).ShouldBe(1);
    }

    [Test]
    public void Approve_dismisses_and_clears_a_blocker_without_touching_run_state()
    {
        var run = Guid.NewGuid();
        var falsePositive = Disputed("F1", ReviewSeverity.Major, "not a bug", ReviewReplyIntent.FalsePositive, run);
        var byDesign = Disputed("F2", ReviewSeverity.Major, "meant to", ReviewReplyIntent.ByDesign, run, Now.AddMinutes(1));
        var question = Disputed("F3", ReviewSeverity.Minor, "why", ReviewReplyIntent.Question, run, Now.AddMinutes(2));
        var blocker = Disputed("F4", ReviewSeverity.Blocker, "stops the release", ReviewReplyIntent.ByDesign, run, Now.AddMinutes(3));
        var findings = new[] { falsePositive, byDesign, question, blocker };
        var keys = new[] { "F1", "F2", "F3", "F4" };

        var refused = Should.Throw<ConflictException>(() =>
            ReviewDisputeSettlement.Decide(ReviewGateDecision.AnotherRound, "ops", findings, keys, Now));
        refused.Code.ShouldBe("review_gate_decision_not_allowed");
        findings.ShouldAllBe(f => f.Status == ReviewFindingStatus.Disputed);

        var result = ReviewDisputeSettlement.Decide(ReviewGateDecision.Approve, "ops", findings, keys, Now);

        result.RunStatus.ShouldBeNull();
        falsePositive.Status.ShouldBe(ReviewFindingStatus.Dismissed);
        byDesign.Status.ShouldBe(ReviewFindingStatus.Dismissed);
        question.Status.ShouldBe(ReviewFindingStatus.Dismissed);
        blocker.Status.ShouldBe(ReviewFindingStatus.Dismissed);
        Event(falsePositive).Action.ShouldBe(ReviewFindingAction.Dismiss);
        Event(falsePositive).ReasonCategory.ShouldBe(ReviewReasonCategory.FalsePositive);
        Event(byDesign).ReasonCategory.ShouldBe(ReviewReasonCategory.ByDesign);
        Event(question).ReasonCategory.ShouldBe(ReviewReasonCategory.AcceptedRisk);
        Event(blocker).Action.ShouldBe(ReviewFindingAction.NotABlocker);
        Event(blocker).ReasonCategory.ShouldBe(ReviewReasonCategory.ByDesign);
        result.Signals.Count.ShouldBe(4);
        result.Signals.ShouldAllBe(s => s.Kind == "reply-intent" && s.Classifier == "dispute-settlement");
    }

    [Test]
    public void Close_upholds_without_a_dismissal()
    {
        var run = Guid.NewGuid();
        var first = Disputed("F1", ReviewSeverity.Major, "stands", ReviewReplyIntent.ByDesign, run);
        var second = Disputed("F2", ReviewSeverity.Major, "also stands", ReviewReplyIntent.Question, run, Now.AddMinutes(1));

        var result = ReviewDisputeSettlement.Decide(ReviewGateDecision.Close, "ops", [first, second], ["F1", "F2"], Now);

        result.RunStatus.ShouldBeNull();
        result.Signals.Count.ShouldBe(0);
        first.Status.ShouldBe(ReviewFindingStatus.Disputed);
        second.Status.ShouldBe(ReviewFindingStatus.Disputed);
        Event(first).Action.ShouldBe(ReviewFindingAction.Reply);
        Event(first).Text.ShouldContain("(dispute settlement F1 upheld)");
        Event(second).Text.ShouldContain("(dispute settlement F2 upheld)");
        result.Events.Any(e => e.Action == ReviewFindingAction.Dismiss || e.Action == ReviewFindingAction.NotABlocker).ShouldBeFalse();
    }

    [Test]
    public async Task Unsettled_dispute_gets_no_still_present_note_from_the_finish_check()
    {
        var file = "the line\n";
        var unsettled = FinishFinding("F1", ReviewFindingStatus.Disputed, upheld: false);
        var upheld = FinishFinding("F2", ReviewFindingStatus.Disputed, upheld: true);
        var dismissed = FinishFinding("F3", ReviewFindingStatus.Dismissed, upheld: false);
        var events = new List<ReviewFindingEvent>();

        await ReviewFinishCheck.CheckAsync("merged", new string('a', 40), new string('b', 40), [unsettled, upheld, dismissed],
            _ => Task.FromResult<string?>(file), Now, events.Add, replyStillPresent: true);

        events.Any(e => e.FindingId == unsettled.Id).ShouldBeFalse();
        events.Single(e => e.FindingId == upheld.Id).Text.ShouldContain("Still present in");
        events.Any(e => e.FindingId == dismissed.Id).ShouldBeFalse();
    }

    [Test]
    public void Unknown_dispute_mode_is_refused_and_the_default_is_gate()
    {
        new ReviewPolicySettings().Disputes.Mode.ShouldBe("gate");
        var settings = new ReviewPolicySettings();
        settings.Disputes.Mode = "accept";
        ReviewPolicySettingsValidator.Problems(settings).Any(p => p.Contains("Review:Policy:Disputes:Mode", StringComparison.Ordinal)).ShouldBeTrue();

        var repo = new ReviewPolicySettings();
        repo.Repos["acme/widgets"] = new ReviewRepoPolicySettings { Disputes = new ReviewRepoDisputeSettings { Mode = "accept" } };
        ReviewPolicySettingsValidator.Problems(repo)
            .Any(p => p.Contains("Review:Policy:Repos:acme/widgets:Disputes:Mode", StringComparison.Ordinal)).ShouldBeTrue();
    }

    [Test]
    public void Upheld_dispute_stays_above_the_round_bar()
    {
        ReviewRoundsPolicy.OpenStatuses.ShouldContain(ReviewFindingStatus.Disputed);
        ReviewRoundsPolicy.OpenStatuses.ShouldNotContain(ReviewFindingStatus.Dismissed);
        var finding = new ReviewFinding
        {
            Key = "F1",
            Severity = ReviewSeverity.Major,
            Confidence = 0.9,
            Status = ReviewFindingStatus.Disputed,
            RoundRaised = 1,
            FilePath = "src/App.cs",
            Anchor = "the line",
        };

        ReviewRoundsPolicy.IsBlocking(finding, 1, new ReviewPolicySettings()).ShouldBeTrue();
        finding.Status = ReviewFindingStatus.Dismissed;
        ReviewRoundsPolicy.IsBlocking(finding, 1, new ReviewPolicySettings()).ShouldBeFalse();
    }

    [Test]
    public void Changing_disputes_mode_is_a_lowered_gate()
    {
        var layer = new ReviewPolicyLayerInput("run", "override", new JsonObject
        {
            ["disputes"] = new JsonObject { ["mode"] = "model" },
        }, Strict: true, MayLowerGates: false);
        Should.Throw<ForbiddenException>(() => ReviewPolicyLayering.Resolve(new ReviewPolicySettings(), "acme/widgets", [layer]))
            .Message.ShouldContain("disputes.mode");

        var set = new ReviewPolicySettings();
        set.Repos["acme/widgets"] = new ReviewRepoPolicySettings { Disputes = new ReviewRepoDisputeSettings { Mode = "model" } };
        set.ForRepo("acme/widgets").Policy.Disputes.Mode.ShouldBe("model");

        var omitted = new ReviewPolicySettings();
        omitted.Repos["acme/widgets"] = new ReviewRepoPolicySettings();
        omitted.ForRepo("acme/widgets").Policy.Disputes.Mode.ShouldBe("gate");
    }

    private static async Task<(ReviewFinding Finding, List<ReviewGate> Gates, ReviewDisputeApplyResult Result)> GateScenario(
        ScriptedModel model, DecisionChain? chain)
    {
        var finding = Disputed("F1", ReviewSeverity.Major, "unsure", ReviewReplyIntent.ByDesign);
        var gates = new List<ReviewGate>();
        var result = await ReviewDisputeSettlement.ApplyAsync([finding], gates, ModelPolicy(), chain ?? Chain(model), Now);
        return (finding, gates, result);
    }

    private static ReviewPolicySettings ModelPolicy() => new() { Disputes = new ReviewDisputeSettings { Mode = "model" } };

    private static DecisionChain Chain(IDecisionModel model)
    {
        var settings = new ReviewDecisionSettings();
        settings.Providers["cheap"] = new ReviewDecisionProvider { Dialect = "test", Model = "cheap-model" };
        settings.Chains["decisions-default"] = [new ReviewDecisionChainEntry { Provider = "cheap" }];
        return new DecisionChain([model], Options.Create(settings), TimeProvider.System, NullLogger<DecisionChain>.Instance);
    }

    private static DecisionChain Unconfigured() =>
        new([], Options.Create(new ReviewDecisionSettings()), TimeProvider.System, NullLogger<DecisionChain>.Instance);

    private static ReviewFindingEvent Event(ReviewFinding finding) =>
        finding.Events.Last(e => e.Action is ReviewFindingAction.Dismiss or ReviewFindingAction.NotABlocker or ReviewFindingAction.Reply);

    private static ReviewFinding FinishFinding(string key, ReviewFindingStatus status, bool upheld)
    {
        var finding = Disputed(key, ReviewSeverity.Major, "the line stays", ReviewReplyIntent.ByDesign);
        finding.Status = status;
        finding.ExternalCommentId = "c-" + key;
        finding.Anchor = "the line";
        if (upheld)
        {
            finding.Events.Add(new ReviewFindingEvent
            {
                Id = Guid.NewGuid(),
                FindingId = finding.Id,
                Action = ReviewFindingAction.Reply,
                ActorLogin = "ops",
                Text = $"(dispute settlement {key} upheld)",
                CreatedAt = Now,
            });
        }

        return finding;
    }

    private static ReviewFinding Disputed(string key, ReviewSeverity severity, string reply, ReviewReplyIntent intent) =>
        Disputed(key, severity, reply, intent, Guid.NewGuid(), Now);

    private static ReviewFinding Disputed(string key, ReviewSeverity severity, string reply, ReviewReplyIntent intent, Guid runId,
        DateTime? createdAt = null) => new()
    {
        Id = Guid.NewGuid(),
        RunId = runId,
        Key = key,
        Severity = severity,
        Confidence = 0.9,
        FilePath = "src/App.cs",
        LineStart = 12,
        Anchor = "the line",
        Title = "Title of " + key,
        Body = "The defect.",
        Status = ReviewFindingStatus.Disputed,
        RoundRaised = 1,
        CreatedAt = createdAt ?? Now,
        UpdatedAt = Now,
        Events =
        [
            new ReviewFindingEvent
            {
                Id = Guid.NewGuid(),
                Action = ReviewFindingAction.Dispute,
                ActorLogin = "author",
                Intent = intent,
                Text = reply + "\n\n(code host comment c-" + key + ")",
                SyncState = ReviewSyncState.NotApplicable,
                CreatedAt = createdAt ?? Now,
            },
        ],
    };

    /// <summary>Answers named questions; anything else is left out so the chain synthesizes a refusal.</summary>
    private sealed class ScriptedModel : IDecisionModel
    {
        private readonly Dictionary<string, (string Value, double Confidence)> _answers = new();

        public List<DecisionRequest> Requests { get; } = [];

        public ScriptedModel Answer(string question, string value, double confidence)
        {
            _answers[question] = (value, confidence);
            return this;
        }

        public bool Serves(string dialect) => true;

        public Task<DecisionResult> DecideAsync(DecisionRequest request, DecisionOptions options, CancellationToken ct)
        {
            Requests.Add(request);
            var answers = request.Questions.Where(q => _answers.ContainsKey(q.Name)).ToDictionary(q => q.Name, q =>
            {
                var (value, confidence) = _answers[q.Name];
                return new DecisionAnswer(q.Name, q.Kind, value, confidence, null, false);
            });
            return Task.FromResult(new DecisionResult(answers, new DecisionUsage(1, 0), 0m, "actual",
                new DecisionServedBy(options.ProviderId, "Http", options.ProviderId + "-model")));
        }
    }
}
