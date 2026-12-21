using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #278 (CARD-2487): <c>Review:Policy:SummaryShape</c> <c>compact</c> folds the review summary, the bot approval and the gate round
/// summary into one <c>&lt;details&gt;</c> block: a server-written line (verdict emoji, an HTML link to the run, the round, the verdict, the
/// open counts and, with ShowCost, the cost), the whole default body inside and the GitHub #233 cost details nested last. Off (unset or
/// <c>default</c>) every body is byte for byte what it was. The walk's services hold only settings: no model call, no store.
/// </summary>
[Category("Unit")]
public class ReviewCompactSummaryTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
    private const string PublicBaseUrl = "https://antiphon.test";
    private static readonly Guid RunId = Guid.Parse("00000000-0000-0000-0000-000000002487");
    private const string GateUrl = "https://antiphon.test/reviews/00000000-0000-0000-0000-000000000278";

    [Test]
    public void Off_leaves_the_summary_the_approval_and_the_gate_bodies_byte_for_byte()
    {
        var nl = Environment.NewLine;
        foreach (var shape in new string?[] { null, "default", " Default " })
        {
            var plain = new ReviewPolicySettings { ShowCost = "footer" };
            var policy = new ReviewPolicySettings { ShowCost = "footer", SummaryShape = shape };
            Bytes(Render(Walk(policy), [Finding("F1", ReviewSeverity.Major)])).ShouldBe(Bytes(Render(Walk(plain), [Finding("F1", ReviewSeverity.Major)])),
                $"SummaryShape '{shape}'");
            Render(Walk(policy), [Finding("F1", ReviewSeverity.Major)]).ShouldStartWith($"**Antiphon review**, round 2 (iteration 3){nl}{nl}Findings:");

            var walk = Walk(policy);
            var footer = ReviewRunUsage.FooterFor(walk, policy, "approval");
            Bytes(ReviewDecideSteps.ApprovalBodyFor(walk, policy, [Finding("F2", ReviewSeverity.Minor)], "No person needed.", null, null, null, false))
                .ShouldBe(Bytes(ReviewDecideSteps.ApprovalBody(2, [Finding("F2", ReviewSeverity.Minor)], "No person needed.", footer)));
        }

        var facts = Gate();
        Bytes(ReviewGateSummary.Render(null, facts, new List<string>())).ShouldBe(Bytes(ReviewGateSummary.DefaultBody(facts)));
    }

    [Test]
    public void Compact_summary_is_one_details_block_with_a_server_line_the_whole_body_inside_and_the_cost_details_nested_last()
    {
        var policy = new ReviewPolicySettings { ShowCost = "footer", SummaryShape = "compact" };
        var walk = Walk(policy);
        var url = ReviewRunUrl.Create(PublicBaseUrl, walk.Run.Id);
        var nl = Environment.NewLine;
        var footer = ReviewRunUsage.FooterFor(walk, policy, "publish", nl).ShouldNotBeNull();
        footer.ShouldContain("<details><summary>Cost and cache details</summary>");

        var body = Render(walk, [Finding("F1", ReviewSeverity.Major)]);

        body.ShouldBe(
            $"<details><summary>⚠️ <a href=\"{url}\">Antiphon review</a> · round 2 · majors · 1 open (1 major) · &#36;0.44</summary>{nl}{nl}"
            + $"**Antiphon review**, round 2 (iteration 3){nl}{nl}Findings:{nl}- **F1** major · `path`: kept{nl}{nl}"
            + $"{footer}{nl}{nl}</details>{nl}");
        var line = body[..body.IndexOf("</summary>", StringComparison.Ordinal)];
        line.ShouldNotContain("](", Case.Sensitive, "GitHub renders no Markdown link inside <summary>");
        line.ShouldNotContain("kept", Case.Sensitive, "nothing model-written is on the line");
    }

    [Test]
    public void The_verdict_emoji_follows_blocker_then_human_then_major_then_minor_or_nit_then_clean()
    {
        var policy = new ReviewPolicySettings { SummaryShape = "compact" };
        string Line(IReadOnlyList<ReviewFinding> findings, IReadOnlyList<ReviewCarriedFinding>? carried = null, string? fixCheck = null)
        {
            var body = Render(Walk(policy), findings, carried, fixCheck);
            body.ShouldStartWith("<details><summary>");
            return body["<details><summary>".Length..body.IndexOf("</summary>", StringComparison.Ordinal)];
        }

        Is(Line([Finding("F1", ReviewSeverity.Major), Finding("F2", ReviewSeverity.Blocker), Finding("F3", ReviewSeverity.Nit)]), "❌ ", " · round 2 · blockers · 3 open (1 blocker, 1 major, 1 nit)");
        Is(Line([Finding("F1", ReviewSeverity.Minor), Finding("F2", ReviewSeverity.Major)]), "⚠️ ", " · majors · 2 open (1 major, 1 minor)");
        Is(Line([Finding("F1", ReviewSeverity.Minor), Finding("F2", ReviewSeverity.Nit)]), "💬 ", " · minors only · 2 open (1 minor, 1 nit)");
        Is(Line([], fixCheck: "**Fix check** · F1 fixed"), "✅ ", " · no open findings · 0 open", "the cost is left out while ShowCost is off");
        Is(Line([], [new ReviewCarriedFinding("F9", 1, ReviewSeverity.Major, true, null, null, null)], "**Fix check** · F1 not fixed"), "⚠️ ", " · majors · 1 open (1 major)", "a finding still open from an earlier round counts");

        // A person is needed after any blocker and before any major: the gate's line.
        string GateLine(ReviewGateKind kind, params ReviewSeverity[] open)
        {
            var body = ReviewGateSummary.Render(null, Gate(kind, open, compact: true), new List<string>());
            return body["<details><summary>".Length..body.IndexOf("</summary>", StringComparison.Ordinal)];
        }

        GateLine(ReviewGateKind.ApprovalGate, ReviewSeverity.Major).ShouldBe(
            $"👤 <a href=\"{GateUrl}\">Antiphon review</a> · round 2 · human approval required · 1 open (1 major)");
        Is(GateLine(ReviewGateKind.ReviewGate), "👤 ", " · human review required · 0 open");
        Is(GateLine(ReviewGateKind.ReviewGate, ReviewSeverity.Blocker, ReviewSeverity.Major), "❌ ", " · blockers · 2 open (1 blocker, 1 major)");
    }

    [Test]
    public void The_cost_shows_only_when_ShowCost_shows_figures_and_without_a_public_url_the_name_is_plain_text()
    {
        var summary = Render(Walk(new() { SummaryShape = "compact", ShowCost = "summary" }), [Finding("F1", ReviewSeverity.Minor)]);
        summary.ShouldStartWith("<details><summary>💬 <a href=", Case.Sensitive);
        summary.ShouldContain(" · minors only · 1 open (1 minor) · &#36;0.44</summary>", Case.Sensitive);
        summary.ShouldNotContain("Cost and cache details", Case.Sensitive, "ShowCost summary adds no footer, so nothing is nested");

        var noUrl = Render(Walk(new() { SummaryShape = "compact" }, publicBaseUrl: null), [Finding("F1", ReviewSeverity.Minor)]);
        noUrl.ShouldStartWith("<details><summary>💬 Antiphon review · round 2 · minors only · 1 open (1 minor)</summary>", Case.Sensitive);

        ReviewCompactSummary.Line(("✅", "approved"), 1, ReviewCompactSummary.Counts.Of([]), "https://x.test/a\"b&c<d", null)
            .ShouldBe("✅ <a href=\"https://x.test/a&quot;b&amp;c&lt;d\">Antiphon review</a> · round 1 · approved · 0 open");
    }

    [Test]
    public void Compact_approval_is_a_check_line_with_the_advice_counts_the_body_inside_and_the_cost_details_nested()
    {
        var policy = new ReviewPolicySettings { ShowCost = "footer", SummaryShape = "compact" };
        var walk = Walk(policy);
        var url = ReviewRunUrl.Create(PublicBaseUrl, walk.Run.Id);
        var footer = ReviewRunUsage.FooterFor(walk, policy, "approval").ShouldNotBeNull();
        var advice = new[] { Finding("F2", ReviewSeverity.Minor) };
        var inner = ReviewDecideSteps.ApprovalBody(2, advice, "No person needed.");

        ReviewDecideSteps.ApprovalBodyFor(walk, policy, advice, "No person needed.", null, null, null, false).ShouldBe(
            $"<details><summary>✅ <a href=\"{url}\">Antiphon review</a> · round 2 · approved · 1 open (1 minor) · &#36;0.44</summary>\n\n"
            + $"{inner}\n\n{footer}\n\n</details>\n");
    }

    [Test]
    public void Compact_gate_summary_folds_the_default_body_and_a_template_keeps_its_own_shape()
    {
        var facts = Gate(compact: true) with { Cost = "&#36;1.00" };
        var body = ReviewGateSummary.Render(null, facts, new List<string>());
        body.ShouldBe(
            $"<details><summary>👤 <a href=\"{GateUrl}\">Antiphon review</a> · round 2 · human approval required · 0 open · &#36;1.00</summary>\n\n"
            + $"{ReviewGateSummary.DefaultBody(facts).Trim()}\n\n</details>\n");

        var warnings = new List<string>();
        ReviewGateSummary.Render("{{defaultBody}}", facts, warnings).ShouldBe(ReviewGateSummary.DefaultBody(facts).TrimEnd(),
            "an authored template keeps its shape and its defaultBody slot is the plain body");
        warnings.ShouldBeEmpty();
        ReviewGateSummary.Render("{{nope}}", facts, warnings).ShouldStartWith("<details><summary>👤 ", Case.Sensitive,
            "an unusable template falls back to the default body, which is compact");
    }

    /// <summary>
    /// CARD-2487 review D-1: model-written text cannot end the compact block early. A summary-only major whose body has a
    /// <c>&lt;/details&gt;</c> line, a summary-only minor whose body opens a fence it never closes, and a title carrying details tags
    /// still give one block: the tags balance, nothing is left inside an open fence, and the outer <c>&lt;/details&gt;</c> is the last
    /// element. Off, the same inputs give the body they always gave: the model's text as written, no fence added.
    /// </summary>
    [Test]
    public void Compact_model_written_details_tags_and_an_unclosed_fence_cannot_end_the_block_early_and_off_is_unchanged()
    {
        var inline = new[] { Finding("F1", ReviewSeverity.Major, title: "Lease </details> <DETAILS open> leak") };
        var summaryOnly = new[]
        {
            Finding("F2", ReviewSeverity.Major, title: "kept </Details >", body: "First line.\n</details>\nAfter the tag."),
            Finding("F3", ReviewSeverity.Minor, body: "Run this:\n```csharp\nvar lease = Take();\n</details>"),
        };

        var compact = Render(Walk(new() { ShowCost = "footer", SummaryShape = "compact" }), inline, summaryOnly: summaryOnly);
        ShouldBeOneFoldedBlock(compact);
        compact.ShouldContain($"Lease <{Zw}/details> <{Zw}DETAILS open> leak", Case.Sensitive, "the title's tags are inert");
        compact.ShouldContain($"kept <{Zw}/Details >", Case.Sensitive);
        compact.ShouldContain($"  <{Zw}/details>" + Environment.NewLine + "  After the tag.", Case.Sensitive, "the body line's tag is inert");
        compact.ShouldNotContain("&lt;", Case.Sensitive, "CARD-2508 A-4: an inert tag reads the same inside and outside code");
        compact.ShouldContain("Cost and cache details", Case.Sensitive, "the cost details are still nested last");

        foreach (var off in new ReviewPolicySettings[] { new() { ShowCost = "footer" }, new() { ShowCost = "footer", SummaryShape = "default" } })
        {
            var body = Render(Walk(off), inline, summaryOnly: summaryOnly);
            body.ShouldStartWith("**Antiphon review**, round 2", Case.Sensitive);
            body.ShouldNotContain("&lt;", Case.Sensitive, "off, the model's text is copied as written");
            body.ShouldContain(": Lease </details> <DETAILS open> leak" + Environment.NewLine, Case.Sensitive);
            body.ShouldContain("  </details>" + Environment.NewLine + "  After the tag.", Case.Sensitive);
            body.Split("```").Length.ShouldBe(2, "off, no closing fence is added to the model's body");
            Bytes(body).ShouldBe(Bytes(Render(Walk(new() { ShowCost = "footer" }), inline, summaryOnly: summaryOnly)));
        }
    }

    /// <summary>
    /// CARD-2487 review D-1 on the approval: an advice title or the recorded rationale carrying details tags cannot end the compact
    /// block early. Off, the body is <see cref="ReviewDecideSteps.ApprovalBody"/> as it was, the text as written.
    /// </summary>
    [Test]
    public void Compact_approval_advice_titles_and_rationale_cannot_end_the_block_early_and_off_is_unchanged()
    {
        var advice = new[] { Finding("F2", ReviewSeverity.Minor, title: "Rename </details> this", path: "src/<details>.cs") };
        const string rationale = "Simple bump.\n</details>\n<details><summary>x</summary>";
        var policy = new ReviewPolicySettings { ShowCost = "footer", SummaryShape = "compact" };
        var walk = Walk(policy);

        var compact = ReviewDecideSteps.ApprovalBodyFor(walk, policy, advice, rationale, null, null, null, false);
        ShouldBeOneFoldedBlock(compact);
        compact.ShouldContain($"Rename <{Zw}/details> this", Case.Sensitive);
        compact.ShouldContain($"`src/<{Zw}details>.cs:3`", Case.Sensitive, "CARD-2508 A-4: inside a code span the path reads as written");
        compact.ShouldNotContain("&lt;", Case.Sensitive);

        var plain = new ReviewPolicySettings { ShowCost = "footer" };
        var off = ReviewDecideSteps.ApprovalBodyFor(Walk(plain), plain, advice, rationale, null, null, null, false);
        Bytes(off).ShouldBe(Bytes(ReviewDecideSteps.ApprovalBody(2, advice, rationale, ReviewRunUsage.FooterFor(Walk(plain), plain, "approval"))));
        off.ShouldContain("Rename </details> this", Case.Sensitive);
        off.ShouldNotContain("&lt;", Case.Sensitive);
    }

    /// <summary>
    /// CARD-2508 A-4: an inert details tag looks the same inside code as outside it. The <c>&lt;</c> keeps its character and a zero-width
    /// space follows it, so a fence or a code span that quotes <c>&lt;details&gt;</c> does not show <c>&amp;lt;details</c>.
    /// </summary>
    [Test]
    public void Compact_an_inert_details_tag_inside_a_fence_or_a_code_span_reads_as_written()
    {
        var nl = Environment.NewLine;
        var summaryOnly = new[]
        {
            Finding("F2", ReviewSeverity.Major, title: "Quote `<details>` here", body: "```html\n<details><summary>x</summary>\n```\nThen `</details>` inline."),
        };

        var compact = Render(Walk(new() { ShowCost = "footer", SummaryShape = "compact" }), [], summaryOnly: summaryOnly);
        ShouldBeOneFoldedBlock(compact);
        compact.ShouldContain($"Quote `<{Zw}details>` here", Case.Sensitive);
        compact.ShouldContain($"  ```html{nl}  <{Zw}details><summary>x</summary>{nl}  ```{nl}  Then `<{Zw}/details>` inline.{nl}", Case.Sensitive);
        compact.ShouldNotContain("&lt;", Case.Sensitive);
    }

    /// <summary>
    /// CARD-2508 A-3: a fence line inside a raw HTML block is HTML, not a fence, so the compact body adds no closing fence for it (an
    /// added fence would open a new code block that swallows the block's <c>&lt;/details&gt;</c>). A blank line ends a type 6 or 7 block,
    /// a lone complete tag cannot interrupt a paragraph, and a comment ends on its <c>--&gt;</c> line.
    /// </summary>
    [Test]
    public void Compact_a_fence_line_inside_a_raw_html_block_gets_no_closing_fence()
    {
        var nl = Environment.NewLine;
        var summaryOnly = new[] { Finding("F2", ReviewSeverity.Major, body: "See:\n\n<div>\n```\nstill html\n\nAfter the block.") };

        var compact = Render(Walk(new() { ShowCost = "footer", SummaryShape = "compact" }), [], summaryOnly: summaryOnly);
        compact.ShouldContain($"  <div>{nl}  ```{nl}  still html{nl}  {nl}  After the block.{nl}{nl}  </details>", Case.Sensitive,
            "the fence line is HTML, so no fence is added after the body");
        compact.Split("```").Length.ShouldBe(2, "only the model's own fence line");

        // The scan reads the lines as shown: an inert <details> line is text, not an HTML block, so the fence after it is closed.
        var inertFirst = Render(Walk(new() { ShowCost = "footer", SummaryShape = "compact" }), [],
            summaryOnly: [Finding("F3", ReviewSeverity.Major, body: "<details>\n```\nvar lease = Take();")]);
        ShouldBeOneFoldedBlock(inertFirst);
        inertFirst.ShouldContain($"  <{Zw}details>{nl}  ```{nl}  var lease = Take();{nl}  ```{nl}", Case.Sensitive);

        ReviewCompactSummary.UnclosedFence(["<div>", "```", "x"]).ShouldBeNull("a fence line inside an HTML block is HTML");
        ReviewCompactSummary.UnclosedFence(["<div>", "", "```", "x"]).ShouldBe("```", "a blank line ends the HTML block");
        ReviewCompactSummary.UnclosedFence(["<span class=\"a\">", "~~~~", "x"]).ShouldBeNull("a lone complete tag opens an HTML block");
        ReviewCompactSummary.UnclosedFence(["Text.", "<span>", "```", "x"]).ShouldBe("```", "a lone tag cannot interrupt a paragraph");
        ReviewCompactSummary.UnclosedFence(["<!-- a", "```", "-->", "```", "x"]).ShouldBe("```", "a comment ends on its --> line");
        ReviewCompactSummary.UnclosedFence(["```", "<div>", "```"]).ShouldBeNull("an HTML tag inside a fence is code");
    }

    /// <summary>
    /// CARD-2508 A-5, both shapes: a body line opening a comment, <c>&lt;pre&gt;</c>, <c>&lt;textarea&gt;</c> (or script, style,
    /// <c>&lt;?</c>, <c>&lt;!X</c>, CDATA) that the body never closes would be raw HTML to the end of the list item and hide the rest
    /// of the summary. A zero-width space after its <c>&lt;</c> keeps it text. A block the body closes, and code, keep the text as written.
    /// </summary>
    [Test]
    public void An_unclosed_comment_pre_or_textarea_opening_a_body_line_cannot_hide_the_rest_in_either_shape()
    {
        var nl = Environment.NewLine;
        var summaryOnly = new[]
        {
            Finding("F2", ReviewSeverity.Major, body: "First.\n<!-- the rest is hidden\nStill shown."),
            Finding("F3", ReviewSeverity.Major, body: "<PRE class=\"x\">\nkept"),
            Finding("F4", ReviewSeverity.Minor, body: "Note:\n   <textarea\nkept"),
            Finding("F5", ReviewSeverity.Minor, body: "<!-- closed --> stays\n<pre>\nas written\n</pre>\n```\n<!-- in code\n```"),
        };

        foreach (var policy in new ReviewPolicySettings[] { new() { ShowCost = "footer" }, new() { ShowCost = "footer", SummaryShape = "compact" } })
        {
            var body = Render(Walk(policy), [], summaryOnly: summaryOnly);
            body.ShouldContain($"  First.{nl}  <{Zw}!-- the rest is hidden{nl}  Still shown.{nl}", Case.Sensitive);
            body.ShouldContain($"  <{Zw}PRE class=\"x\">{nl}  kept{nl}", Case.Sensitive);
            body.ShouldContain($"  Note:{nl}     <{Zw}textarea{nl}  kept{nl}", Case.Sensitive);
            body.ShouldContain($"  <!-- closed --> stays{nl}  <pre>{nl}  as written{nl}  </pre>{nl}  ```{nl}  <!-- in code{nl}  ```{nl}", Case.Sensitive,
                "a block the body closes, and code, keep the text as written");
            body.Split(Zw).Length.ShouldBe(4, "only the three unclosed openings are touched");
            if (policy.SummaryShape is "compact")
                ShouldBeOneFoldedBlock(body);
        }
    }

    /// <summary>
    /// CARD-2508 review D-1: the A-5 scan reads the lines as shown. In compact mode an inert <c>&lt;details&gt;</c> line is text, so an
    /// unclosed comment after it opens a raw comment; in both shapes a comment (or other type 1 to 5 start) inside an open raw HTML block
    /// (<c>&lt;div&gt;</c>, a real <c>&lt;details&gt;</c>, a closed <c>&lt;pre&gt;</c>, or later on the block's own line) is raw HTML to
    /// the browser. Each one the body never closes gets a zero-width space after its <c>&lt;</c>; a comment the body closes stays.
    /// </summary>
    [Test]
    public void An_unclosed_comment_after_a_details_line_or_inside_an_html_block_cannot_hide_the_rest_in_either_shape()
    {
        var nl = Environment.NewLine;
        var summaryOnly = new[]
        {
            Finding("F2", ReviewSeverity.Major, body: "<details>\n<!-- after details\nStill shown."),
            Finding("F3", ReviewSeverity.Major, body: "<div>\n<!-- after div\nStill shown."),
            Finding("F4", ReviewSeverity.Minor, body: "<pre>\n<!-- in pre\n</pre>\nAfter pre."),
            Finding("F5", ReviewSeverity.Minor, body: "<div><!-- same line\nkept"),
            Finding("F6", ReviewSeverity.Minor, body: "<div>\n<!-- closed -->\nkept"),
        };

        foreach (var policy in new ReviewPolicySettings[] { new() { ShowCost = "footer" }, new() { ShowCost = "footer", SummaryShape = "compact" } })
        {
            var compact = policy.SummaryShape is "compact";
            var body = Render(Walk(policy), [], summaryOnly: summaryOnly);
            var details = compact ? $"<{Zw}details>" : "<details>";
            body.ShouldContain($"  {details}{nl}  <{Zw}!-- after details{nl}  Still shown.{nl}", Case.Sensitive);
            body.ShouldContain($"  <div>{nl}  <{Zw}!-- after div{nl}  Still shown.{nl}", Case.Sensitive);
            body.ShouldContain($"  <pre>{nl}  <{Zw}!-- in pre{nl}  </pre>{nl}  After pre.{nl}", Case.Sensitive);
            body.ShouldContain($"  <div><{Zw}!-- same line{nl}  kept{nl}", Case.Sensitive);
            body.ShouldContain($"  <div>{nl}  <!-- closed -->{nl}  kept{nl}", Case.Sensitive, "a comment the body closes stays as written");
            body.Split(Zw).Length.ShouldBe(compact ? 6 : 5, "only the four unclosed comments, and in compact the inert details tag");
            if (compact)
                ShouldBeOneFoldedBlock(body);
        }
    }

    /// <summary>
    /// CARD-2508 review round 2 D-1: an end marker counts only while the enclosing raw HTML block is still open. A <c>&lt;div&gt;</c>
    /// block ends at a blank line and a <c>&lt;pre&gt;</c> block on the line holding <c>&lt;/pre&gt;</c>; a later <c>--&gt;</c> is
    /// escaped Markdown (or code), so the comment it seems to close still hides the rest. Each such comment gets its zero-width space.
    /// </summary>
    [Test]
    public void An_end_marker_after_the_enclosing_html_block_has_ended_does_not_close_the_comment_in_either_shape()
    {
        var nl = Environment.NewLine;
        var summaryOnly = new[]
        {
            Finding("F2", ReviewSeverity.Major, body: "<div>\n<!-- div blank\n\nStill hidden -->"),
            Finding("F3", ReviewSeverity.Major, body: "<div>\n<!-- div fence\n\n```\n-->\n```\nAfter."),
            Finding("F4", ReviewSeverity.Minor, body: "<pre>\n<!-- pre closed\n</pre>\nAfter pre -->"),
            Finding("F5", ReviewSeverity.Minor, body: "<pre>x</pre><!-- pre same line\n\nTail -->"),
        };

        foreach (var policy in new ReviewPolicySettings[] { new() { ShowCost = "footer" }, new() { ShowCost = "footer", SummaryShape = "compact" } })
        {
            var body = Render(Walk(policy), [], summaryOnly: summaryOnly);
            body.ShouldContain($"  <div>{nl}  <{Zw}!-- div blank{nl}", Case.Sensitive);
            body.ShouldContain($"  <div>{nl}  <{Zw}!-- div fence{nl}", Case.Sensitive);
            body.ShouldContain($"  <pre>{nl}  <{Zw}!-- pre closed{nl}  </pre>{nl}  After pre -->{nl}", Case.Sensitive);
            body.ShouldContain($"  <pre>x</pre><{Zw}!-- pre same line{nl}", Case.Sensitive);
            body.Split(Zw).Length.ShouldBe(5, "only the four comments the enclosing blocks never close");
            if (policy.SummaryShape is "compact")
                ShouldBeOneFoldedBlock(body);
        }
    }

    [Test]
    public void The_setting_resolves_through_repo_entries_and_policy_layers_and_an_unknown_value_is_refused()
    {
        var finding = new[] { Finding("F1", ReviewSeverity.Major) };
        var org = ReviewPolicyLayering.Resolve(new ReviewPolicySettings(), "acme/widgets",
            [new ReviewPolicyLayerInput(ReviewPolicyLayering.OrgLayer, "acme", JsonNode.Parse("""{ "summaryShape": "compact" }""")!.AsObject(), Detail: "org acme")]);
        org.Warnings.ShouldBeEmpty();
        var layered = ReviewPolicyLayering.ToSettings(org.Policy);
        layered.SummaryShape.ShouldBe("compact");
        Render(Walk(layered), finding).ShouldStartWith("<details><summary>⚠️ ", Case.Sensitive, "an org layer turns it on for every repo");
        ReviewPolicyLayering.Tree(new ReviewPolicySettings()).ContainsKey("summaryShape")
            .ShouldBeFalse("unset, it is left out of the policy tree, so no policy hash moves");

        var repoOn = new ReviewPolicySettings { Repos = new(StringComparer.OrdinalIgnoreCase) { ["acme/*"] = new() { SummaryShape = "compact" } } };
        Render(Walk(repoOn), finding).ShouldStartWith("<details><summary>", Case.Sensitive, "the repo entry turns it on");
        Render(Walk(repoOn, repo: "other/widgets"), finding).ShouldStartWith("**Antiphon review**", Case.Sensitive);
        var repoOff = new ReviewPolicySettings
        {
            SummaryShape = "compact", Repos = new(StringComparer.OrdinalIgnoreCase) { ["acme/*"] = new() { SummaryShape = "default" } },
        };
        Render(Walk(repoOff), finding).ShouldStartWith("**Antiphon review**", Case.Sensitive, "the repo entry turns it off");

        ReviewPolicySettingsValidator.Problems(new ReviewPolicySettings
            {
                SummaryShape = "folded",
                Repos = new(StringComparer.OrdinalIgnoreCase) { ["acme/x"] = new() { SummaryShape = "tiny" } },
            })
            .ShouldBe([
                "Review:Policy:SummaryShape 'folded' is not default, compact or layout.",
                "Review:Policy:Repos:acme/x:SummaryShape 'tiny' is not default, compact or layout.",
            ]);
        var bad = ReviewPolicyLayering.Resolve(new ReviewPolicySettings(), "acme/widgets",
            [new ReviewPolicyLayerInput(ReviewPolicyLayering.OrgLayer, "acme", JsonNode.Parse("""{ "summaryShape": "folded" }""")!.AsObject(), Detail: "org acme")]);
        ReviewPolicyLayering.ToSettings(bad.Policy).SummaryShape.ShouldBeNull("a layer with an unknown shape is left out");
        bad.Warnings.ShouldNotBeEmpty();
    }

    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    /// <summary>The zero-width space an inert or unhidden tag carries after its <c>&lt;</c> (CARD-2508).</summary>
    private const string Zw = "\u200B";

    private static readonly Regex DetailsTag = new(@"</?details\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// The body as Markdown reads it: outside fenced code, the details tags open and close in balance, never below zero, and the
    /// depth reaches zero only at the outer <c>&lt;/details&gt;</c>, the body's last element. Every fence opened is closed.
    /// </summary>
    internal static void ShouldBeOneFoldedBlock(string body)
    {
        var lines = body.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n');
        var depth = 0;
        string? fence = null;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimStart(' ');
            var run = line.Length >= 3 && line[0] is '`' or '~' ? new string(line[0], line.TakeWhile(c => c == line[0]).Count()) : null;
            if (run is { Length: < 3 })
                run = null;
            if (fence is null && run is not null)
            {
                fence = run;
                continue;
            }
            if (fence is not null)
            {
                if (run is not null && run[0] == fence[0] && run.Length >= fence.Length && line.TrimEnd().Length == run.Length)
                    fence = null;
                continue;
            }

            foreach (Match tag in DetailsTag.Matches(line))
            {
                depth += tag.Value.StartsWith("</", StringComparison.Ordinal) ? -1 : 1;
                depth.ShouldBeGreaterThanOrEqualTo(0, $"line {i + 1}: {lines[i]}{Environment.NewLine}{body}");
                if (depth == 0)
                    (i == lines.Length - 1 && tag.Index + tag.Length == line.Length).ShouldBeTrue(
                        $"the outer </details> closes only as the last element, not at line {i + 1}: {lines[i]}{Environment.NewLine}{body}");
            }
        }

        fence.ShouldBeNull($"a fence is left open, so the rest of the body is code{Environment.NewLine}{body}");
        depth.ShouldBe(0, body);
        body.ShouldStartWith("<details><summary>", Case.Sensitive);
    }

    private static void Is(string line, string start, string end, string? why = null)
    {
        line.ShouldStartWith(start, Case.Sensitive, why);
        line.ShouldEndWith(end, Case.Sensitive, why);
    }

    private static ReviewFinding Finding(string key, ReviewSeverity severity, string title = "kept", string? body = null, string path = "path") =>
        new() { Key = key, Severity = severity, FilePath = path, LineStart = 3, Title = title, Body = body };

    private static GateSummaryFacts Gate(ReviewGateKind kind = ReviewGateKind.ApprovalGate, IReadOnlyList<ReviewSeverity>? open = null,
        bool compact = false) =>
        new(2, 3, kind, ["the PR is large (size XL, LargeSizes)"], "@acme/payments", GateUrl,
            (open ?? []).Select((_, i) => $"F{i + 1}").ToList(), [], "Release the lease", "acme/widgets #278")
        {
            Compact = compact,
            OpenSeverities = open ?? [],
        };

    private static string Render(ReviewWalk walk, IReadOnlyList<ReviewFinding> inline, IReadOnlyList<ReviewCarriedFinding>? carried = null,
        string? fixCheck = null, IReadOnlyList<ReviewFinding>? summaryOnly = null)
    {
        var node = walk.Workflow.Node("publish")!;
        var carriedText = carried is null ? null : ReviewCarriedFindings.SummarySection(carried);
        return ReviewSummaryRenderer.Render(walk, node, null, null, inline, summaryOnly ?? [], 0, null, false, fixCheck: fixCheck, carried: carriedText,
            carriedFindings: carried).Body;
    }

    /// <summary>
    /// A round-2 run at iteration 3 whose stored node usage totals $0.44 ($0.40 actual, $0.04 estimated), as in
    /// <see cref="ReviewCostSummaryTests"/>.
    /// </summary>
    private static ReviewWalk Walk(ReviewPolicySettings policy, string repo = "acme/widgets", string? publicBaseUrl = PublicBaseUrl)
    {
        var services = new ServiceCollection()
            .AddSingleton(Options.Create(policy))
            .AddSingleton(Options.Create(new ReviewSettings { PublicBaseUrl = publicBaseUrl }))
            .BuildServiceProvider();
        var now = Now.UtcDateTime;
        var current = new ReviewIteration { Iteration = 3, Round = 2, StartedAt = now.AddSeconds(-45) };
        var run = new ReviewRun
        {
            Id = RunId, Round = 2, StartedAt = now.AddSeconds(-192),
            Subject = new ReviewSubject { Repo = repo, Title = "Lease fix" },
            Iterations = [new() { Iteration = 1, Round = 1 }, new() { Iteration = 2, Round = 2 }, current],
            Nodes =
            [
                Usage("categorise", 1, 1, 0.0003m, "actual"),
                Usage("reviewer", 1, 2, 0.02m, "api-equivalent"),
                Usage("reviewer", 2, 3, 0.02m, "api-equivalent"),
                Usage("verify", 3, 4, 0.3997m, "actual"),
            ],
        };
        return new ReviewWalk(services, null!, null!, run, current, ReviewWorkflowYaml.LoadDefault(), new FakeTimeProvider(Now));
    }

    private static ReviewNodeExecution Usage(string nodeId, int iteration, int sequence, decimal cost, string basis) => new()
    {
        Id = Guid.NewGuid(), NodeId = nodeId, Iteration = iteration, Sequence = sequence, Status = ReviewNodeStatus.Succeeded,
        Model = "scripted", InputTokens = 100, OutputTokens = 10, CostUsd = cost, CostBasis = basis,
    };
}
