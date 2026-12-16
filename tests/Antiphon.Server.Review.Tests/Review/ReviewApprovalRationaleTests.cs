using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #117: approval rationale templates, facts from paths, config and change tickets, and RequireFacts gating.</summary>
[Category("Unit")]
public class ReviewApprovalRationaleTests
{
    private const string TenantPattern = "tenants/<team>/<cluster>_<env>/apps/<app>/";

    [Test]
    public void A_template_fills_its_slots_and_shows_a_missing_one_visibly()
    {
        var text = ReviewRationaleTemplate.Render(
            "Simple {{env}} bump of a category {{ app.riskCategory }} app ({{old}} -> {{new}}). Policy {{policy.ref}}.",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["env"] = "prod", ["old"] = "1.2.149", ["new"] = "1.2.150" });

        text.ShouldBe("Simple prod bump of a category {{app.riskCategory?}} app (1.2.149 -> 1.2.150). Policy {{policy.ref?}}.");
    }

    [Test]
    public void A_bad_template_is_named_and_a_good_one_passes()
    {
        ReviewRationaleTemplate.Problem("Category {{app.riskCategory}} bump").ShouldBeNull();
        ReviewRationaleTemplate.Problem(null).ShouldBeNull();
        ReviewRationaleTemplate.Problem("Category {{app.riskCategory").ShouldNotBeNull().ShouldContain("does not close a slot");
        ReviewRationaleTemplate.Problem("Category {{app risk}}").ShouldNotBeNull().ShouldContain("{{app risk}}");
        ReviewRationaleTemplate.Problem("   ").ShouldNotBeNull();
        ReviewRationaleTemplate.Render("Broken {{app risk}} and {{x", new Dictionary<string, string>()).ShouldBe("Broken {{app risk}} and {{x",
            "rendering never throws, even on a template validation would refuse");
    }

    [Test]
    public void Path_patterns_capture_named_segments_and_app_is_also_app_name()
    {
        var facts = ReviewPathFacts.Extract([TenantPattern],
            ["tenants/payments/eu1_prod/apps/ledger/values.yaml", "README.md", "tenants/payments/eu1_prod/apps/ledger/Chart.yaml"]);

        facts["team"].ShouldBe(["payments"]);
        facts["cluster"].ShouldBe(["eu1"]);
        facts["env"].ShouldBe(["prod"]);
        facts["app"].ShouldBe(["ledger"]);
        facts["app.name"].ShouldBe(["ledger"]);
    }

    [Test]
    public void A_path_pattern_without_a_capture_or_with_a_stray_bracket_is_a_problem()
    {
        ReviewPathFacts.Problem(TenantPattern).ShouldBeNull();
        ReviewPathFacts.Problem("tenants/**/values.yaml").ShouldNotBeNull().ShouldContain("captures nothing");
        ReviewPathFacts.Problem("tenants/<team/apps").ShouldNotBeNull().ShouldContain("'<' or '>'");
        ReviewPathFacts.Problem("tenants/<app>/<app>/").ShouldNotBeNull().ShouldContain("more than once");
    }

    [Test]
    public void A_change_ticket_is_found_in_the_title_description_or_branch()
    {
        ReviewChangeTicket.Find(@"(?<ticket>CHG\d{4,})", "Bump ledger (CHG1234)", "See CHG1234 and CHG5678", "release/CHG9999-ledger")
            .ShouldBe(["CHG1234", "CHG5678", "CHG9999"]);
        ReviewChangeTicket.Find(@"CHG\d+", "no ticket here", null, "main").ShouldBeEmpty();
        ReviewChangeTicket.Problem("(unclosed").ShouldNotBeNull();
    }

    [Test]
    public async Task Static_facts_by_app_follow_path_facts_and_the_first_source_wins()
    {
        var settings = new ReviewFactsSettings
        {
            PathPatterns = [TenantPattern],
            Apps = new(StringComparer.OrdinalIgnoreCase) { ["ledger"] = new() { ["riskCategory"] = "C", ["owner"] = "team-ledger" } },
            ChangeTicketPattern = @"CHG\d+",
        };
        var resolver = new ReviewFactsResolver([new ReviewStaticFactsSource(), new FixedSource("catalog", "app.riskCategory", "A"),
            new FixedSource("cmdb", "app.criticality", "low")], NullLogger<ReviewFactsResolver>.Instance);

        var set = await resolver.ResolveAsync("acme/deploy", "abc", settings, ["tenants/payments/eu1_prod/apps/ledger/values.yaml"],
            new("Bump ledger CHG42", null, "bump"), CancellationToken.None);

        set.Find("app.riskCategory")!.ShouldSatisfyAllConditions(f => f.Values.ShouldBe(["C"]), f => f.Source.ShouldBe("static"));
        set.Find("app.owner")!.Text.ShouldBe("team-ledger");
        set.Find("app.criticality")!.Source.ShouldBe("cmdb");
        set.Find("env")!.Source.ShouldBe("path");
        set.Find(ReviewChangeTicket.FactKey)!.ShouldSatisfyAllConditions(f => f.Text.ShouldBe("CHG42"), f => f.Source.ShouldBe("change-ticket"));
    }

    [Test]
    public async Task A_failing_source_is_noted_and_its_required_fact_fails_closed()
    {
        var resolver = new ReviewFactsResolver([new ThrowingSource()], NullLogger<ReviewFactsResolver>.Instance);
        var set = await resolver.ResolveAsync("acme/deploy", "abc", null, [], null, CancellationToken.None);

        set.Notes.ShouldBe(["facts source catalog failed: catalog is down"]);
        ReviewApprovalRationale.Gate(new Dictionary<string, List<string>> { ["app.riskCategory"] = ["C"] }, set, "simple-change release-image-bump")
            .ShouldBe(["simple-change release-image-bump: required fact app.riskCategory is missing (RequireFacts allows C)"]);
    }

    [Test]
    public void RequireFacts_refuses_any_value_outside_its_list_and_names_it()
    {
        var set = new ReviewFactSet("abc", [new("app.riskCategory", ["C", "A"], "static"), new("env", ["dev"], "path")], []);
        var required = new Dictionary<string, List<string>> { ["app.riskCategory"] = ["C"], ["env"] = ["dev", "test"] };

        ReviewApprovalRationale.Gate(required, set, "NoHuman").ShouldBe(
            ["NoHuman: fact app.riskCategory is A (from static), not one RequireFacts allows (C)"]);
        ReviewApprovalRationale.Gate(required, set with { Facts = [new("app.riskCategory", ["c"], "static"), new("env", ["test"], "path")] }, "NoHuman")
            .ShouldBeEmpty("values compare without regard to case");
        ReviewApprovalRationale.Gate(null, set, "NoHuman").ShouldBeEmpty();
    }

    [Test]
    public void Compose_renders_each_matched_rules_template_and_falls_back_to_the_policy()
    {
        var policy = new ReviewPolicySettings
        {
            SimpleChange =
            [
                new() { Id = "release-image-bump", Rationale = "Simple {{env}} image bump of a risk category {{app.riskCategory}} application ({{app.name}} {{old}} -> {{new}}). Policy {{policy.ref}}: rule {{rule.id}}.", PolicyRef = "CP-7 3.2" },
                new() { Id = "resources-only" },
            ],
            NoHuman = new() { Rationale = "Clean review of {{repo}}; policy {{policy.ref}}.", PolicyRef = "CP-1" },
        };
        var facts = new ReviewFactSet("abc", [new("env", ["production"], "path"), new("app.riskCategory", ["C"], "static"), new("app.name", ["ledger"], "path")], []);
        SimpleChangeFile[] files = [new("tenants/x/values.yaml", "release-image-bump", ["image.tag"]) { Values = [new("image.tag", "1.2.149", "1.2.150")] }];

        ReviewApprovalRationale.Compose(policy, "acme/deploy", true, ["release-image-bump"], files, facts).ShouldBe(
            "Simple production image bump of a risk category C application (ledger 1.2.149 -> 1.2.150). Policy CP-7 3.2: rule release-image-bump.");
        ReviewApprovalRationale.Compose(policy, "acme/deploy", true, ["resources-only"], [], facts)
            .ShouldBe("Clean review of acme/deploy; policy CP-1.", "a rule without its own template takes NoHuman:Rationale");
        ReviewApprovalRationale.Compose(policy, "acme/deploy", false, [], [], facts).ShouldBe("Clean review of acme/deploy; policy CP-1.");
        ReviewApprovalRationale.Compose(new ReviewPolicySettings(), "acme/deploy", false, [], [], facts).ShouldBeNull("nothing configured");
        ReviewApprovalRationale.TemplateSlots("why")[ReviewApprovalRationale.SlotName].ShouldBe("why");
    }

    [Test]
    public void The_approval_body_keeps_todays_text_without_a_rationale_and_adds_it_when_set()
    {
        ReviewDecideSteps.ApprovalBody(3, []).ShouldBe("Approved by Antiphon: round 3 is clean and no rule needs a human.");
        ReviewDecideSteps.ApprovalBody(3, [], null).ShouldBe("Approved by Antiphon: round 3 is clean and no rule needs a human.");
        ReviewDecideSteps.ApprovalBody(3, [], "Category C release bump: no approval needed (CP-7).")
            .ShouldBe("Approved by Antiphon: round 3 is clean and no rule needs a human.\n\nCategory C release bump: no approval needed (CP-7).");
    }

    [Test]
    public void The_simple_change_verdict_records_old_and_new_values()
    {
        var rule = new ReviewSimpleChangeRule { Id = "bump", Files = ["**/values.yaml"], AllowedKeys = ["**.image.tag"] };
        var verdict = ReviewSimpleChange.Evaluate([new("a/values.yaml", true, "image:\n  tag: 1.0.0\n", "image:\n  tag: 1.0.1\n")], [rule]);

        verdict.Simple.ShouldBeTrue();
        verdict.Files[0].Values.ShouldBe([new SimpleChangeValue("image.tag", "1.0.0", "1.0.1")]);
    }

    [Test]
    public void Startup_validation_names_each_bad_template_pattern_and_RequireFacts_entry_by_key()
    {
        var options = new ReviewPolicySettings
        {
            SimpleChange = [new() { Id = "bump", Rationale = "Category {{app.riskCategory", RequireFacts = new() { ["app.riskCategory"] = [] } }],
            Facts = new() { PathPatterns = ["tenants/**/values.yaml"], ChangeTicketPattern = "(CHG" },
            Repos = new(StringComparer.OrdinalIgnoreCase) { ["acme/deploy"] = new() { NoHuman = new() { Rationale = "{{bad slot}}" } } },
        };

        var problems = ReviewPolicySettingsValidator.Problems(options);

        problems.Count.ShouldBe(5);
        problems.ShouldContain(p => p.StartsWith("Review:Policy:SimpleChange:0:Rationale (rule 'bump')", StringComparison.Ordinal));
        problems.ShouldContain(p => p.StartsWith("Review:Policy:SimpleChange:0:RequireFacts:app.riskCategory lists no allowed value", StringComparison.Ordinal));
        problems.ShouldContain(p => p.StartsWith("Review:Policy:Facts:PathPatterns:0", StringComparison.Ordinal));
        problems.ShouldContain(p => p.StartsWith("Review:Policy:Facts:ChangeTicketPattern", StringComparison.Ordinal));
        problems.ShouldContain(p => p.StartsWith("Review:Policy:Repos:acme/deploy:NoHuman:Rationale", StringComparison.Ordinal));
        new ReviewPolicySettingsValidator().Validate(null, new ReviewPolicySettings()).Succeeded.ShouldBeTrue();
    }

    private sealed class FixedSource(string name, string key, string value) : IReviewFactsSource
    {
        public string Name => name;

        public Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> GetFactsAsync(ReviewFactsRequest request, CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<string>>>(new Dictionary<string, IReadOnlyList<string>> { [key] = [value] });
    }

    private sealed class ThrowingSource : IReviewFactsSource
    {
        public string Name => "catalog";

        public Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> GetFactsAsync(ReviewFactsRequest request, CancellationToken ct) =>
            throw new InvalidOperationException("catalog is down");
    }
}
