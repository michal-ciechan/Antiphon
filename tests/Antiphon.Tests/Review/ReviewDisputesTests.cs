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

/// <summary>GitHub #228: disputed findings are settled (concede, hold, escalate), and the PR author's accepted-risk policy.</summary>
[Category("Unit")]
public sealed class ReviewDisputesTests
{
    private const string Chain = "decisions-default";
    private static readonly DateTime Now = new(2026, 12, 12, 10, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task C228_a_confident_concession_dismisses_a_non_blocker_and_records_a_learn_signal_on_the_dispute()
    {
        var finding = Disputed("F1", ReviewSeverity.Major);
        var model = new FakeModel { Answers = { ["dispute_1_verdict"] = ("concede", 0.9), ["dispute_1_category"] = ("accepted_risk", 0.8) } };

        var result = await Settle([finding], model);

        finding.Status.ShouldBe(ReviewFindingStatus.Dismissed);
        var evt = result.Events.ShouldHaveSingleItem();
        (evt.Action, evt.ReasonCategory, evt.ActorLogin, evt.SyncState).ShouldBe(
            (ReviewFindingAction.Dismiss, ReviewReasonCategory.AcceptedRisk, ReviewWalk.BotLogin, ReviewSyncState.Pending),
            "a bot Dismiss: finding sync replies on the thread and resolves it");
        evt.Text!.ShouldContain("Conceded: the dispute stands (the risk is knowingly accepted)");
        evt.Text.ShouldContain("p=0.90");
        var signal = result.Signals.ShouldHaveSingleItem();
        (signal.Kind, signal.Classifier, signal.Outcome).ShouldBe((ReviewDisputes.SignalKind, ReviewDisputes.Classifier, ReviewReplyIntent.ByDesign));
        signal.FindingEventId.ShouldBe(ReviewDisputes.LatestDispute(finding)!.Id, "it supersedes the reply's own signal instead of counting twice");
        result.Gate.ShouldBeNull();
        ReviewDisputes.IsPending(finding).ShouldBeFalse();
        model.Requests.ShouldHaveSingleItem().Questions.Select(q => q.Name)
            .ShouldBe(["dispute_1_verdict", "dispute_1_category", "dispute_1_hold"]);
    }

    [Test]
    public async Task C228_a_hold_reopens_the_finding_with_its_reason_and_how_to_accept_it()
    {
        var finding = Disputed("F2", ReviewSeverity.Minor);
        var model = new FakeModel { Answers = { ["dispute_1_verdict"] = ("hold", 0.85), ["dispute_1_hold"] = ("risk_not_contained", 0.7) } };

        var result = await Settle([finding], model);

        finding.Status.ShouldBe(ReviewFindingStatus.Open);
        var evt = result.Events.ShouldHaveSingleItem();
        evt.Action.ShouldBe(ReviewFindingAction.Reply);
        evt.Text!.ShouldContain("Kept open: the reply's reason does not cover every case this finding names");
        evt.Text.ShouldContain("`/antiphon accept F2 <reason>`");
        ReviewDisputes.Holds(finding).ShouldBe(1);
        result.Signals.ShouldBeEmpty();
    }

    [Test]
    [Arguments("concede", 0.6, "below the 0.80 bar")]
    [Arguments("escalate", 0.9, "the adjudicator asks a person to decide")]
    public async Task C228_a_low_confidence_or_escalate_answer_lists_the_finding_on_a_disputed_findings_gate(string verdict, double p, string why)
    {
        var finding = Disputed("F3", ReviewSeverity.Major);
        var model = new FakeModel { Answers = { ["dispute_1_verdict"] = (verdict, p) } };

        var result = await Settle([finding], model);

        finding.Status.ShouldBe(ReviewFindingStatus.Disputed, "a person decides");
        ReviewDisputes.IsPending(finding).ShouldBeFalse("escalated once, not asked again on every sync");
        var gate = result.Gate.ShouldNotBeNull();
        (gate.Kind, gate.Status, gate.TeamKey).ShouldBe((ReviewGateKind.DisputedFindings, ReviewQueueItemStatus.Unassigned, "payments"));
        var reason = ReviewGateReasons.Read(gate.ReasonDetailsJson, gate.Reasons).ShouldHaveSingleItem();
        (reason.Kind, reason.FindingKey, reason.Title, reason.Severity).ShouldBe((ReviewGateReasons.DisputedFinding, "F3", "Title of F3", "Major"));
        reason.Text.ShouldContain("disputed by dana");
        reason.Text.ShouldContain(why);
        ReviewDisputes.GateFindingKeys(gate).ShouldBe(["F3"]);
        result.Events.ShouldHaveSingleItem().Text!.ShouldContain("on the review's disputed findings gate (https://antiphon.example/review/runs/");
    }

    [Test]
    public async Task C228_a_blocker_or_a_bypass_finding_the_adjudicator_would_concede_is_escalated()
    {
        var blocker = Disputed("F1", ReviewSeverity.Blocker);
        var security = Disputed("F2", ReviewSeverity.Major);
        security.Flags = ["security"];
        var model = new FakeModel { Answers = { ["dispute_1_verdict"] = ("concede", 0.95), ["dispute_2_verdict"] = ("concede", 0.95) } };

        var result = await Settle([blocker, security], model);

        (blocker.Status, security.Status).ShouldBe((ReviewFindingStatus.Disputed, ReviewFindingStatus.Disputed));
        var reasons = ReviewGateReasons.Read(result.Gate!.ReasonDetailsJson, result.Gate.Reasons);
        reasons.Select(r => r.FindingKey).ShouldBe(["F1", "F2"]);
        reasons[0].Text.ShouldContain("a blocker is cleared by a person");
        reasons[1].Text.ShouldContain("a security finding is not conceded without a person");
        result.Signals.ShouldBeEmpty();
    }

    [Test]
    public async Task C228_a_dispute_after_the_holds_run_out_or_with_no_chain_escalates_without_a_model_call()
    {
        var held = Disputed("F1", ReviewSeverity.Minor);
        held.Events.Insert(0, new ReviewFindingEvent
        {
            Id = Guid.NewGuid(), FindingId = held.Id, Action = ReviewFindingAction.Reply, ActorLogin = ReviewWalk.BotLogin,
            Text = $"Kept open: ...\n\n{ReviewDisputes.Marker(ReviewDisputes.Held)}", CreatedAt = Now.AddHours(-2),
        });
        var model = new FakeModel();

        var result = await Settle([held], model);

        model.Requests.ShouldBeEmpty("MaxHolds 1: the second dispute goes to a person");
        ReviewGateReasons.Read(result.Gate!.ReasonDetailsJson, result.Gate.Reasons).ShouldHaveSingleItem().Text
            .ShouldContain("it was disputed again after 1 hold");

        var fresh = Disputed("F2", ReviewSeverity.Minor);
        var unconfigured = await Settle([fresh], model: null);
        unconfigured.Events.ShouldHaveSingleItem().Text!.ShouldContain("no dispute adjudicator is configured");
    }

    [Test]
    public async Task C228_a_settled_dispute_is_not_asked_again_but_a_new_dispute_is()
    {
        var finding = Disputed("F1", ReviewSeverity.Minor);
        var model = new FakeModel { Answers = { ["dispute_1_verdict"] = ("hold", 0.9) } };
        await Settle([finding], model);
        await Settle([finding], model);
        model.Requests.Count.ShouldBe(1, "the hold settled it; a second sync finds nothing pending");

        finding.Status = ReviewFindingStatus.Disputed;
        finding.Events.Add(new ReviewFindingEvent
        {
            Id = Guid.NewGuid(), FindingId = finding.Id, Action = ReviewFindingAction.Dispute, ActorLogin = "dana",
            Text = "Still by design.", Intent = ReviewReplyIntent.ByDesign, CreatedAt = Now.AddMinutes(5),
        });
        ReviewDisputes.IsPending(finding).ShouldBeTrue("a later dispute is a new one");
    }

    [Test]
    public async Task C228_disabled_settles_nothing()
    {
        var finding = Disputed("F1", ReviewSeverity.Minor);
        var result = await Settle([finding], new FakeModel(), new ReviewDisputeSettings { Enabled = false });
        (result.Events.Count, result.Gate, finding.Status).ShouldBe((0, (ReviewGate?)null, ReviewFindingStatus.Disputed));
    }

    [Test]
    [Arguments("accept", "author", ReviewSeverity.Minor, ReviewFindingStatus.Accepted, "Accepted as the author's call")]
    [Arguments("hold", "author", ReviewSeverity.Minor, ReviewFindingStatus.Disputed, "Kept as disputed")]
    [Arguments("adjudicate", "author", ReviewSeverity.Minor, ReviewFindingStatus.Disputed, null)]
    [Arguments("accept", "author", ReviewSeverity.Blocker, ReviewFindingStatus.Disputed, null)]
    [Arguments("accept", "someone-else", ReviewSeverity.Minor, ReviewFindingStatus.Disputed, null)]
    public async Task C228_the_author_accepts_risk_policy_applies_to_the_authors_own_reply_on_a_non_blocker(string mode, string who,
        ReviewSeverity severity, ReviewFindingStatus expected, string? reply)
    {
        var finding = Disputed("F1", severity, author: who == "author" ? "dana" : "erin");
        var events = new List<ReviewFindingEvent>();

        var applied = ReviewDisputes.ApplyAuthorPolicy(Run(), finding, ReviewDisputes.LatestDispute(finding)!,
            new ReviewDisputeSettings { AuthorAcceptsRisk = mode }, Now, events.Add);

        finding.Status.ShouldBe(expected);
        applied.ShouldBe(reply is not null);
        if (reply is null)
        {
            events.ShouldBeEmpty();
            return;
        }

        var evt = events.ShouldHaveSingleItem();
        evt.Text!.ShouldContain(reply);
        evt.SyncState.ShouldBe(ReviewSyncState.Pending, "replied on the thread");
        ReviewDisputes.IsPending(finding).ShouldBeFalse("settled: the adjudicator does not run on it");
        await Task.CompletedTask;
    }

    [Test]
    [Arguments("/antiphon accept F1 the producer and consumers ship together", "accept", "F1", "the producer and consumers ship together")]
    [Arguments("/antiphon wontfix f12   generated code", "wontfix", "F12", "generated code")]
    [Arguments("/antiphon wontfix F2", "wontfix", "F2", null)]
    [Arguments("/antiphon accept because it is fine", "accept", null, "because it is fine")]
    public async Task C228_finding_commands_parse_the_key_and_the_reason(string body, string verb, string? key, string? reason)
    {
        var command = ReviewCommand.Parse(body, "/antiphon").ShouldNotBeNull();
        (command.Verb, command.FindingKey, command.Steer, command.IsFindingCommand, command.IsPolicyCommand)
            .ShouldBe((verb, key, reason, true, false));
        await Task.CompletedTask;
    }

    private sealed record Settled(List<ReviewFindingEvent> Events, List<ReviewLearnSignal> Signals, ReviewGate? Gate);

    private static async Task<Settled> Settle(IReadOnlyList<ReviewFinding> findings, FakeModel? model, ReviewDisputeSettings? settings = null)
    {
        var events = new List<ReviewFindingEvent>();
        var signals = new List<ReviewLearnSignal>();
        ReviewGate? gate = null;
        await ReviewDisputes.SettleAsync(Run(), findings, settings ?? new ReviewDisputeSettings(), ChainOf(model), Now, null, g => gate = g,
            events.Add, signals.Add, "https://antiphon.example/review/runs/1", CancellationToken.None, ["security", "data-loss"]);
        return new Settled(events, signals, gate);
    }

    private static ReviewRun Run() => new()
    {
        Id = Guid.Parse("11111111-1111-1111-1111-111111111111"),
        Round = 2,
        Subject = new ReviewSubject { Repo = "acme/widgets", PrNumber = 7, Title = "Add the beta enum value", AuthorLogin = "dana", OpenedByLogin = "dana", OwnerTeams = ["payments"] },
        Iterations = [new ReviewIteration { Iteration = 1 }, new ReviewIteration { Iteration = 2 }],
    };

    private static ReviewFinding Disputed(string key, ReviewSeverity severity, string author = "dana")
    {
        var finding = new ReviewFinding
        {
            Id = Guid.NewGuid(),
            Key = key,
            CheckId = "contract-compat",
            Severity = severity,
            Status = ReviewFindingStatus.Disputed,
            FilePath = "src/Wire.cs",
            LineStart = 12,
            Anchor = "Kind.Beta => \"beta\",",
            Title = $"Title of {key}",
            Body = "A new enum string goes over the wire before every consumer can parse it.",
            ExternalCommentId = $"c-{key}",
            ExternalThreadUrl = $"https://github.com/acme/widgets/pull/7#discussion_{key}",
            CreatedAt = Now.AddHours(-3),
        };
        finding.Events.Add(new ReviewFindingEvent
        {
            Id = Guid.NewGuid(), FindingId = finding.Id, Action = ReviewFindingAction.Dispute, ActorLogin = author,
            Text = "The beta producer and its consumers ship together; no production data uses the new value.\n\n(code host comment 99)",
            Intent = ReviewReplyIntent.ByDesign, ImportedCommentId = "99", CreatedAt = Now.AddHours(-1),
        });
        return finding;
    }

    private static DecisionChain? ChainOf(FakeModel? model)
    {
        if (model is null)
            return null;
        var settings = new ReviewDecisionSettings
        {
            Providers = { ["cheap"] = new ReviewDecisionProvider { Dialect = "fake", Model = "cheap-1" } },
            Chains = { [Chain] = [new() { Provider = "cheap" }] },
        };
        return new DecisionChain([model], Options.Create(settings), TimeProvider.System, NullLogger<DecisionChain>.Instance);
    }

    /// <summary>Answers by question name; a missing answer is a refusal.</summary>
    private sealed class FakeModel : IDecisionModel
    {
        public Dictionary<string, (string Value, double Confidence)> Answers { get; } = new(StringComparer.Ordinal);
        public List<DecisionRequest> Requests { get; } = [];

        public bool Serves(string dialect) => dialect == "fake";

        public Task<DecisionResult> DecideAsync(DecisionRequest request, DecisionOptions options, CancellationToken ct)
        {
            Requests.Add(request);
            var answers = request.Questions.Where(q => Answers.ContainsKey(q.Name)).ToDictionary(q => q.Name,
                q => new DecisionAnswer(q.Name, q.Kind, Answers[q.Name].Value, Answers[q.Name].Confidence, null, false), StringComparer.Ordinal);
            return Task.FromResult(new DecisionResult(answers, new DecisionUsage(10, 2), 0.001m, "actual",
                new DecisionServedBy(options.ProviderId, "Http", options.Model ?? "m")));
        }
    }
}
