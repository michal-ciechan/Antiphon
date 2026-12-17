using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Deck;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #318: the deck's small display problems: a category the change kind names is not a second chip, the engine's own review
/// is not a reviewer chip, node labels are asked to be short, a parameterised test is one row and a browser spec is integration,
/// Read first opens a new file at its declaration, and a summary point naming its identifiers in backticks can stay verified.
/// </summary>
[Category("Unit")]
public sealed class ReviewDeckDisplayTests
{
    private const string Head = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C2562_flow_nodes_keep_the_full_step_name_and_fall_back_to_the_id_for_blank_labels(bool linked)
    {
        const string label = "Test builds block leg records of one booking, each with a drop copy sent to the matching trader";
        var draft = ReviewDeckBuilder.Prepare(Inputs(new("feature", 2, 1, 1, 1, 1, 1, []), new([], [])), ReviewFileClassifier.Default);
        const string answer = $$$"""
            {"summary":{"headline":"Booking","why":"Send copies","risk":{"level":"low"}},
             "flows":[{"title":"Copies","nodes":[
               {"id":"send","state":"changed","repo":"acme/widgets","label":"  {{{label}}}  "},
               {"id":"done","state":"same","label":" "}],"edges":[]}],
             "questions":[],"rollout":[]}
            """;
        var result = linked
            ? await ReviewDeckMulti.AssembleAsync(ReviewDeckMulti.Prepare(ReviewDeckKinds.Linked, "GitHub", "acme/widgets", null, null,
                [new("acme/widgets", 7, "Legs", null, Head, draft.Inputs.BaseSha, null, draft, null)]), answer, CancellationToken.None)
            : await ReviewDeckBuilder.AssembleAsync(draft, answer, (_, _) => throw new InvalidOperationException(), CancellationToken.None);

        var flow = result.Story.Slides.SelectMany(s => s.Columns.SelectMany(c => c)).OfType<DeckFlowBlock>().Single();
        flow.Nodes.Select(n => n.Label).ShouldBe([linked ? $"widgets: {label}" : label, "done"]);
    }

    [Test]
    public void C318_chips_name_each_category_once_and_leave_out_the_engines_own_review()
    {
        var signals = new CodeHostPullRequestSignals([],
            [new("dana", "APPROVED"), new("antiphon-review[bot]", "COMMENTED"), new("lee", "CHANGES_REQUESTED")]);
        var inputs = Inputs(new CategorisationOutcome("feature", 2, 1, 1, 1, 1, 1, ["feature", "Data", "data", "API"]),
            ReviewDeckSteps.WithoutOwnReviews(signals, "Antiphon-Review[bot]"));

        var chips = ReviewDeckBuilder.PrBlock(inputs, null).Chips.Select(c => c.Label).ToList();

        chips.ShouldBe(["feature", "Data", "API", "no verified findings", "dana: approved", "lee: changes requested"]);
        ReviewDeckSteps.WithoutOwnReviews(signals, null).Reviews.Count.ShouldBe(3, "an unknown own login keeps every review");
    }

    [Test]
    public void C318_a_parameterised_test_is_one_row_and_browser_specs_and_component_tests_say_what_they_are()
    {
        const string diff = """
            diff --git a/tests/OrdersTests.cs b/tests/OrdersTests.cs
            --- a/tests/OrdersTests.cs
            +++ b/tests/OrdersTests.cs
            @@ -1,2 +1,12 @@
             public sealed class OrdersTests
             {
            +    [Test]
            +    [Arguments(Role.Trader)]
            +    [Arguments(Role.Support)]
            +    [Arguments(Role.Tech)]
            +    public async Task Roles_see_their_orders(Role role)
            +    {
            +    }
            +
            +    [Test]
            +    public void Cancel_needs_a_reason() { }
            @@ -40,2 +50,4 @@ public sealed class OrdersTests
                 [Test]
            +    [Arguments(7)]
            +    [Arguments(9)]
                 public void Existing_case_grows(int n) { }
            diff --git a/client/tests/orders.spec.ts b/client/tests/orders.spec.ts
            new file mode 100644
            --- /dev/null
            +++ b/client/tests/orders.spec.ts
            @@ -0,0 +1,4 @@
            +import { test, expect } from '@playwright/test'
            +test('shows the orders', async ({ page }) => {
            +  await page.goto('/orders')
            +})
            diff --git a/client/src/OrderList.test.tsx b/client/src/OrderList.test.tsx
            new file mode 100644
            --- /dev/null
            +++ b/client/src/OrderList.test.tsx
            @@ -0,0 +1,3 @@
            +import { render } from '@testing-library/react'
            +it('lists the orders', () => {
            +})
            """;
        var hunks = ReviewDeckHunksBuilder.Build(diff, [
            new("tests/OrdersTests.cs", CodeHostFileStatus.Modified, 12, 0),
            new("client/tests/orders.spec.ts", CodeHostFileStatus.Added, 4, 0),
            new("client/src/OrderList.test.tsx", CodeHostFileStatus.Added, 3, 0),
        ], ReviewFileClassifier.Default, Head);

        var rows = ReviewDeckTestPlan.Build(hunks, null).Where(r => r.Status == ReviewDeckTestPlan.InPr)
            .Select(r => (r.Layer, r.Name, r.Detail)).ToList();

        rows.ShouldBe([
            ("unit", "Roles_see_their_orders", "test method, 3 cases"),
            ("unit", "Cancel_needs_a_reason", "test method"),
            ("unit", "2 new cases", "cases added to an existing test method"),
            ("unit", "lists the orders", "component test"),
            ("integration", "shows the orders", "browser end-to-end test"),
        ], ignoreOrder: true);
    }

    [Test]
    public void C318_read_first_opens_a_new_file_at_its_declaration_or_the_findings_method()
    {
        var lines = new List<string>
        {
            "using System;", "using System.Linq;", "", "namespace Acme.Orders;", "",
            "/// <summary>Builds the legs of one booking.</summary>", "public sealed class LegBuilder(IClock clock)", "{",
            "    private readonly List<string> _legs = [];", "    private const int Max = 4;", "",
            "    /// <summary>The first leg.</summary>", "    [Pure]", "    public Leg First(Booking booking)", "    {",
            "        return Build(booking, 0);", "    }", "",
            "    private Leg Build(Booking booking, int index)", "    {",
        };
        for (var i = 0; i < 14; i++)
            lines.Add($"        var step{i} = booking.Steps[index + {i}];");
        lines.AddRange(["        return new Leg(index);", "    }", "}"]);
        var diff = $"diff --git a/src/LegBuilder.cs b/src/LegBuilder.cs\nnew file mode 100644\n--- /dev/null\n+++ b/src/LegBuilder.cs\n@@ -0,0 +1,{lines.Count} @@\n"
            + string.Join("\n", lines.Select(l => "+" + l)) + "\n";
        var hunks = ReviewDeckHunksBuilder.Build(diff, [new("src/LegBuilder.cs", CodeHostFileStatus.Added, lines.Count, 0)],
            ReviewFileClassifier.Default, Head);
        var hunk = hunks.Hunks.ShouldHaveSingleItem();

        // No finding: the first method-like declaration (the primary constructor's class line), with its doc comment.
        ReviewDeckReadFirst.StartOf(hunk, []).ShouldBe(6);

        // A finding inside Build: its enclosing method.
        var stepLine = lines.IndexOf("        var step5 = booking.Steps[index + 5];") + 1;
        ReviewDeckReadFirst.StartOf(hunk, [Finding("src/LegBuilder.cs", stepLine)]).ShouldBe(19);

        // A finding in First: back over its attribute and doc comment.
        ReviewDeckReadFirst.StartOf(hunk, [Finding("src/LegBuilder.cs", 16)]).ShouldBe(12);

        // A hunk lower in the file, or a short one, opens where it starts.
        ReviewDeckReadFirst.StartOf(hunk with { NewStart = 40 }, []).ShouldBeNull();
        ReviewDeckReadFirst.StartOf(hunk with { Lines = hunk.Lines.Take(10).ToList() }, []).ShouldBeNull();
    }

    [Test]
    public void C318_a_summary_point_stays_verified_only_when_its_backticked_identifiers_are_in_the_diff()
    {
        const string diffText = "public Leg First(Booking booking)\nreturn Build(booking, 0);";
        ReviewDeckBuilder.IdentifiersInDiff("`First` now calls `Build` with index 0.", diffText).ShouldBeTrue();
        ReviewDeckBuilder.IdentifiersInDiff("`First` now calls `Rebuild`.", diffText).ShouldBeFalse("one identifier is not in the diff");
        ReviewDeckBuilder.IdentifiersInDiff("First now builds the legs.", diffText).ShouldBeFalse("no identifier named");
        ReviewDeckBuilder.Text("`First` calls `Build`.", "verified", ReviewDeckBuilder.IdentifiersInDiff("`First` calls `Build`.", diffText))
            .Label.ShouldBe("verified");
        ReviewDeckBuilder.Text("First calls Build.", "verified", ReviewDeckBuilder.IdentifiersInDiff("First calls Build.", diffText))
            .Label.ShouldBe("inferred");
    }

    [Test]
    public void C318_the_built_in_prompt_asks_for_short_node_labels_and_backticked_summary_identifiers()
    {
        ReviewDeckBuilder.Rules.ShouldContain("names the step in at most five words");
        ReviewDeckBuilder.Rules.ShouldContain("names its identifiers in backticks");
    }

    private static FindingCandidate Finding(string file, int line) =>
        new("c1", "g", "check", ReviewSeverity.Major, 0.9, file, line, null, true, "", "Leg index", "body", null, [], null);

    private static ReviewDeckInputs Inputs(CategorisationOutcome categorisation, CodeHostPullRequestSignals signals) =>
        new("GitHub", "acme/widgets", 7, "Legs", new string('a', 40), Head, "dana", null, null, null, [], categorisation, null, [], null,
            signals, null);
}
