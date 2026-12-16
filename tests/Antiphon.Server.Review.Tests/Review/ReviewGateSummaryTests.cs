using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #135: a clean round that still needs a person says so on the PR. The round summary the gate posts, the short reasons
/// in the <c>antiphon/approval</c> description (within GitHub's 140 characters), the posted gate decision, the gate and approval
/// template slots, and the empty-body guard.
/// </summary>
[Category("Unit")]
public class ReviewGateSummaryTests
{
    private const string Url = "https://antiphon.test/reviews/00000000-0000-0000-0000-000000000135";
    private const string LargeReason = "the PR is large (size XL, LargeSizes)";
    private const string CheckReason = "check persistent-data requires a human";
    private static readonly string FixSha = new('a', 40);

    private static GateSummaryFacts Facts(IReadOnlyList<string>? open = null, IReadOnlyList<GateFixedFinding>? fixedFindings = null,
        string? team = "@acme/payments", string? url = Url, ReviewGateKind kind = ReviewGateKind.ApprovalGate) =>
        new(2, 3, kind, [LargeReason, CheckReason], team, url, open ?? [], fixedFindings ?? [new("F1", FixSha)],
            "Release the lease", "acme/widgets #135");

    [Test]
    public void The_default_round_summary_states_the_outcome_the_reasons_who_it_waits_on_and_the_gate_link()
    {
        var body = ReviewGateSummary.DefaultBody(Facts());

        body.ShouldBe(
            "**Antiphon review**, round 2 (iteration 3): no open findings (F1 fixed in `aaaaaaa`).\n\n"
            + "A human approval is still required because:\n"
            + $"- {ReviewSummaryRenderer.Literal(LargeReason)}\n"
            + $"- {ReviewSummaryRenderer.Literal(CheckReason)}\n\n"
            + $"Waiting on @acme/payments. [Open the gate in Antiphon](<{Url}>)\n");
    }

    [Test]
    public void The_outcome_names_open_findings_and_drops_a_commit_that_is_not_a_sha()
    {
        ReviewGateSummary.Outcome(Facts(open: ["F3", "F4"], fixedFindings: [])).ShouldBe("2 open findings above the bar (F3, F4)");
        ReviewGateSummary.Outcome(Facts(open: ["F3"], fixedFindings: [new("F1", "not a sha")])).ShouldBe("1 open finding above the bar (F3); F1 fixed");
        ReviewGateSummary.Outcome(Facts(fixedFindings: [])).ShouldBe("no open findings");
    }

    [Test]
    public void Without_a_team_or_a_public_url_the_summary_waits_on_the_owning_team_and_has_no_link()
    {
        var body = ReviewGateSummary.DefaultBody(Facts(team: null, url: null, kind: ReviewGateKind.ReviewGate));

        body.ShouldContain("A human review is needed because:");
        body.ShouldEndWith("Waiting on a person from the owning team.\n");
        body.ShouldNotContain("Open the gate");
    }

    [Test]
    public void Only_an_org_team_key_is_a_mention_so_a_bare_key_never_pings_a_user()
    {
        ReviewGateSummary.TeamMention("@acme/payments").ShouldBe("@acme/payments");
        ReviewGateSummary.TeamMention("acme/payments").ShouldBe("@acme/payments");
        ReviewGateSummary.TeamMention("team-x").ShouldBe("team&#45;x");
        ReviewGateSummary.TeamMention("@someone").ShouldNotStartWith("@");
        ReviewGateSummary.TeamMention(null).ShouldBeNull();
    }

    [Test]
    public void The_approval_status_description_carries_the_short_reasons()
    {
        ReviewGateSummary.StatusDescription(ReviewGateKind.ApprovalGate, [LargeReason, CheckReason])
            .ShouldBe("Human approval: XL size; persistent-data check");
        ReviewGateSummary.StatusDescription(ReviewGateKind.ReviewGate, ["4 bot-only rounds without a human (limit 3)"])
            .ShouldBe("Human review: bot-only round limit");
        ReviewGateSummary.StatusDescription(ReviewGateKind.ApprovalGate, []).ShouldBe("Waiting on human approval");
    }

    [Test]
    [Arguments("risk category payments (HumanRequiredCategories)", "payments risk")]
    [Arguments("blast radius: external contract 5 >= 4 (HumanRequiredExternalContractAtLeast)", "external contract")]
    [Arguments("blast radius: reversal after months 5 >= 4 (HumanRequiredReversalAtLeast)", "hard to reverse")]
    [Arguments("an earlier round needed a human approval (sticky)", "earlier round")]
    [Arguments("3 disputes conceded (HumanRequiredConcededDisputesAtLeast)", "conceded disputes")]
    [Arguments("high-severity check SEED-0004 was marked unverified (HumanRequiredWhenUnverifiedHighSeverity)", "SEED-0004 unverified")]
    [Arguments("NoHuman: required fact env is missing (RequireFacts allows dev, test)", "required facts")]
    [Arguments("the PR is large (size L, 400 counted of 1200 changed lines, LargeSizes)", "L size")]
    [Arguments("something new  (Setting)", "something new")]
    public void A_reason_reads_as_a_few_words(string reason, string expected) =>
        ReviewGateSummary.ShortReason(reason).ShouldBe(expected);

    [Test]
    public void A_long_description_is_cut_within_140_characters_on_a_whole_character()
    {
        var reasons = Enumerable.Range(1, 30).Select(i => $"check VERY-LONG-CHECK-NAME-{i:D4} requires a human").ToList();
        var description = ReviewGateSummary.StatusDescription(ReviewGateKind.ApprovalGate, reasons);

        description.Length.ShouldBeLessThanOrEqualTo(ReviewGateSummary.StatusDescriptionLimit);
        description.ShouldStartWith("Human approval: VERY-LONG-CHECK-NAME-0001 check; ");
        description.ShouldEndWith("…");

        var emoji = ReviewGateSummary.Truncate(new string('a', 138) + "\U0001F600\U0001F600", 140);
        emoji.ShouldBe(new string('a', 138) + "…", "a surrogate pair is never split");
        ReviewGateSummary.Truncate("one\nline\tonly", 140).ShouldBe("one line only");
    }

    [Test]
    public void The_gate_template_renders_its_slots_and_an_invalid_one_falls_back_with_a_warning()
    {
        const string template = """
            Round {{round}} of {{run.subject}} at the {{gate.kind}}: {{round.outcome}}.

            {{gate.reasons}}

            Waiting on {{gate.team}}. {{gate.link}} {{runLink}}
            """;
        var warnings = new List<string>();
        var body = ReviewGateSummary.Render(template, Facts(), warnings);

        warnings.ShouldBeEmpty();
        body.ShouldStartWith("Round 2 of acme&#47;widgets &#35;&#8203;135 at the approval gate: no open findings (F1 fixed in `aaaaaaa`).\n\n");
        body.ShouldContain($"- {ReviewSummaryRenderer.Literal(LargeReason)}\n- {ReviewSummaryRenderer.Literal(CheckReason)}");
        body.ShouldEndWith($"Waiting on @acme/payments. [Open the gate in Antiphon](<{Url}>) [View this review in Antiphon](<{Url}>)");

        ReviewGateSummary.Render("{{defaultBody}}", Facts(), warnings).ShouldBe(ReviewGateSummary.DefaultBody(Facts()).TrimEnd());
        warnings.ShouldBeEmpty();

        ReviewGateSummary.Render("Waiting on {{gate.team}}", Facts(), warnings).ShouldBe(ReviewGateSummary.DefaultBody(Facts()), "no coverage slot");
        warnings.ShouldHaveSingleItem().ShouldContain("gate summary template");
    }

    [Test]
    public void Each_template_kind_has_its_own_closed_slot_list()
    {
        ReviewSummaryTemplate.TryParse("{{gate.reasons}}", null, out _, ReviewSummaryTemplateKind.Gate).ShouldBeTrue();
        ReviewSummaryTemplate.TryParse("{{gate.reasons}}", null, out _).ShouldBeFalse("gate slots are not Publish slots");
        ReviewSummaryTemplate.TryParse("{{findings}}", null, out _, ReviewSummaryTemplateKind.Gate).ShouldBeFalse("findings are Publish's");
        ReviewSummaryTemplate.TryParse("{{defaultBody}}\n{{cost.total}}", null, out _, ReviewSummaryTemplateKind.Gate).ShouldBeTrue("the run's total is shared (#278)");
        ReviewSummaryTemplate.TryParse("{{defaultBody}}\n{{cost.round}}", null, out _, ReviewSummaryTemplateKind.Gate).ShouldBeFalse();
        ReviewSummaryTemplate.TryParse("{{defaultBody}}\nTeam: {{gate.reasons}}", null, out _, ReviewSummaryTemplateKind.Gate)
            .ShouldBeFalse("the reasons are a section slot");
        ReviewSummaryTemplate.TryParse("{{defaultBody}}\n\n{{approval.rationale}}", null, out _, ReviewSummaryTemplateKind.Approval).ShouldBeTrue();
        ReviewSummaryTemplate.TryParse("{{approval.rationale}}", null, out _, ReviewSummaryTemplateKind.Approval)
            .ShouldBeFalse("the approval body keeps its first line");
        ReviewSummaryTemplate.TryParse("{{defaultBody}}\n{{approval.rationale}}", null, out _).ShouldBeFalse("not a Publish slot");
    }

    [Test]
    public void Workflow_validation_accepts_a_gate_and_an_approval_template_and_rejects_an_invalid_one()
    {
        var graph = ReviewWorkflowYaml.LoadDefault();

        ReviewWorkflowValidator.Validate(With(graph, ("human-approve", "{{defaultBody}}\n\nOwner: {{gate.team}}"),
            ("bot-approve", "{{defaultBody}}\n\n{{approval.rationale}}"))).Valid.ShouldBeTrue();

        var invalid = ReviewWorkflowValidator.Validate(With(graph, ("human-approve", "Owner: {{gate.team}}"), ("bot-approve", "{{gate.reasons}}")));
        invalid.Valid.ShouldBeFalse();
        invalid.Diagnostics.Where(d => d.Code == "invalid-summary-template").SelectMany(d => d.NodeIds)
            .ShouldBe(["human-approve", "bot-approve"], ignoreOrder: true);

        static WorkflowDefinition With(WorkflowDefinition graph, params (string Node, string Template)[] templates) => graph with
        {
            Nodes = graph.Nodes.Select(n => templates.FirstOrDefault(x => x.Node == n.Id) is { Node: not null } found
                ? n with { Params = new Dictionary<string, object?>(n.Params) { ["summaryTemplate"] = found.Template } }
                : n).ToList(),
        };
    }

    [Test]
    public void The_approval_template_places_the_rationale_and_an_invalid_one_returns_null()
    {
        var warnings = new List<string>();
        var facts = new ApprovalSummaryFacts(1, 1, "Bump", "acme/widgets #7", "acme/widgets", 7, Url, new ReviewCompactSummary.Counts(0, 0, 0, 0), 0, null, null);
        var body = ReviewGateSummary.RenderApproval("{{defaultBody}}\n\n**Why no person:**\n\n{{approval.rationale}}\n\n{{runLink}}", facts,
            ReviewDecideSteps.ApprovalBody(1, []), "Image bump of a C app (POL-7).", warnings);

        body.ShouldBe("Approved by Antiphon: round 1 is clean and no rule needs a human.\n\n**Why no person:**\n\nImage bump of a C app (POL-7).\n\n"
            + $"[View this review in Antiphon](<{Url}>)");
        warnings.ShouldBeEmpty();

        ReviewGateSummary.RenderApproval("{{findings}}", facts, "x", null, warnings).ShouldBeNull();
        warnings.ShouldHaveSingleItem().ShouldContain("approval summary template");
    }

    [Test]
    public void The_decision_post_says_who_approved_asked_for_another_round_with_the_steer_or_closed()
    {
        ReviewGateSummary.DecisionBody(ReviewGateKind.ApprovalGate, ReviewGateDecision.Approve, "lee", "", null, 2, Url)
            .ShouldBe($"**Antiphon review** · approval gate decided: approved by lee.\n\n[View this review in Antiphon](<{Url}>)\n");
        ReviewGateSummary.DecisionBody(ReviewGateKind.ApprovalGate, ReviewGateDecision.Approve, "lee", ReviewViewer.ViaByoaSuffix, null, 2, null)
            .ShouldBe("**Antiphon review** · approval gate decided: approved by lee via BYOA.\n");

        var another = ReviewGateSummary.DecisionBody(ReviewGateKind.ApprovalGate, ReviewGateDecision.AnotherRound, "lee", "", "Check @dana's callers", 3, null);
        another.ShouldStartWith("**Antiphon review** · approval gate decided: lee asked for another round (round 3).\n\nSteer: ");
        another.ShouldContain(ReviewSummaryRenderer.Literal("Check @dana's callers"));

        ReviewGateSummary.DecisionBody(ReviewGateKind.ReviewGate, ReviewGateDecision.Close, "lee", "", null, 2, null)
            .ShouldBe("**Antiphon review** · review gate decided: closed by lee; the review is finished.\n");
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("  \n\t ")]
    public void An_empty_or_whitespace_body_is_skipped(string? body)
    {
        ReviewPostGuard.IsEmpty(body).ShouldBeTrue();
        ReviewPostGuard.SkipEmpty(body, null, Guid.NewGuid(), "test").ShouldBeTrue();
        ReviewPostGuard.SkipEmpty("Round 2: no open findings.", null, null, "test").ShouldBeFalse();
    }
}
