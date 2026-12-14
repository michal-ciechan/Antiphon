using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    private const string ComposeId = "compose-summary";

    /// <summary>
    /// GH-63 S2: Publish reads a declared Prompt's accepted <c>summary</c> as an attributed overview. A successful
    /// Prompt adds the labelled block once and leaves the legacy sections and inline comments unchanged; an absent
    /// or failed-continued Prompt posts the legacy body byte for byte.
    /// </summary>
    [Test]
    public async Task C2110_S2_pg_Composed_overview_is_attributed_and_legacy_body_and_placement_stay_exact()
    {
        var inline = PublishCandidate("A", "Inline <literal>", 13) with { Check = "SEED-0004", Suggestion = "replacement\n" };
        var nit = PublishCandidate("B", "Summary nit", 16) with { Severity = ReviewSeverity.Nit };
        var outside = PublishCandidate("C", "Outside hunk", 55) with { InDiff = false };
        var composed = new PromptOutput(new Dictionary<string, string> { ["summary"] = "Low risk <b>@dana</b>\nTwo lines" },
        [
            new("primary", "SchemaFailure", "model-p", 10, 5, 0.01m, "actual", 12),
            new("fallback", "ok", "model-x", 10, 5, 0.02m, "actual", 15),
        ]);
        var failed = new PromptOutput(null, [new("primary", "SchemaFailure", "model-p", 10, 5, 0.01m, "actual", 12)]);
        var withPrompt = new[] { "collate", "verify", ComposeId };

        var settings = factory.Services.GetRequiredService<IOptions<ReviewSettings>>().Value;
        var publicBaseUrl = settings.PublicBaseUrl;
        settings.PublicBaseUrl = null;
        var observed = new List<(string Label, CodeHostReview Review, PublishOutput Output)>();
        try
        {
            observed.Add(await Post("legacy", 21130, PromptGraph(["collate", "verify"], routed: false), null));
            observed.Add(await Post("absent", 21131, PromptGraph(withPrompt, routed: false), null));
            observed.Add(await Post("failed-continued", 21132, PromptGraph(withPrompt, routed: true), (failed, ReviewNodeStatus.FailedContinued)));
            observed.Add(await Post("succeeded", 21133, PromptGraph(withPrompt, routed: true), (composed, ReviewNodeStatus.Succeeded)));
            observed.Add(await Post("slot", 21134, PromptGraph(withPrompt, routed: true, "{{defaultBody}}\n\n{{composedText}}"),
                (composed, ReviewNodeStatus.Succeeded)));
        }
        finally
        {
            settings.PublicBaseUrl = publicBaseUrl;
        }

        string[] header = ["**Antiphon review**, round 1 (iteration 1)", ""];
        string[] sections = ["Findings:", "- **F1** major · \x60src/Lease.cs\x60: Inline <literal>", "", AnswerHintLine("F2", "F3"), "Listed here only:",
            "- F2 nit · \x60src/Lease.cs:16\x60: Summary nit", "- F3 major · \x60src/Lease.cs:55\x60: Outside hunk",
            "  <details><summary>Not inline: \x60src/Lease.cs:55\x60 is outside this PR's diff</summary>", "", "  Body for C", "", "  </details>", ""];
        const string label = "**Model-written overview** · model&#45;x via fallback";
        const string text = "Low risk &#60;b&#62;&#64;&#8203;dana&#60;&#47;b&#62; Two lines";
        var legacy = System.Text.Encoding.UTF8.GetBytes(Lines([.. header, .. sections]));
        foreach (var (name, review, _) in observed.Take(3))
            System.Text.Encoding.UTF8.GetBytes(review.Body).ShouldBe(legacy, $"{name} must post the legacy body byte for byte");

        var succeeded = observed[3].Review.Body;
        succeeded.ShouldBe(Lines([.. header, label, "", text, "", .. sections]), "the overview follows the header and the legacy sections follow it");
        succeeded.Split("Model-written overview").Length.ShouldBe(2, "the overview is emitted once");
        foreach (var raw in new[] { "<b>", "@dana" })
            succeeded.ShouldNotContain(raw);
        observed[4].Review.Body.ShouldEndWith($"\n\n{label}\n\n{text}");
        observed[4].Review.Body.Split("Model-written overview").Length.ShouldBe(2, "a slotted overview is not appended again");

        var fence = new string('\x60', 3);
        var expectedComment = Lines("**F1 · major** Inline <literal>", "", "Body for A", "", fence + "suggestion", "replacement", fence, "",
            "_Check SEED-0004_", "");
        foreach (var (name, review, output) in observed)
        {
            output.Inline.ShouldBe(["F1"], name);
            output.SummaryOnly.ShouldBe(["F2", "F3"], name);
            var comment = review.Comments.ShouldHaveSingleItem(name);
            (comment.Path, comment.Line, comment.Body).ShouldBe((inline.File, inline.Line, expectedComment), name);
        }

        async Task<(string, CodeHostReview, PublishOutput)> Post(string name, int number, WorkflowDefinition graph,
            (PromptOutput Output, ReviewNodeStatus Status)? prompt)
        {
            var pr = factory.Host.Open(number, "Prompt fixture", "dana", BaseSha, HeadSha, Files, Diff);
            List<FindingCandidate> candidates = [inline, nit, outside];
            List<Antiphon.Server.Domain.Entities.ReviewNodeExecution> rows =
            [
                Producer("collate", ReviewNodeKind.Join, 1, new CollateOutput(candidates, [], [])),
                Producer("verify", ReviewNodeKind.Completion, 2, new VerifyOutput(candidates.Select(c => c.Cid).ToList(), [], true)),
            ];
            if (prompt is { } seeded)
                rows.Add(Producer(ComposeId, ReviewNodeKind.Prompt, 3, seeded.Output, seeded.Status));
            var id = await WalkPublishAsync(number, graph, rows);

            await using var reader = factory.Services.CreateAsyncScope();
            var db = reader.ServiceProvider.GetRequiredService<Antiphon.Server.Infrastructure.Data.AppDbContext>();
            var publish = db.ReviewNodeExecutions.Single(n => n.RunId == id && n.NodeId == "publish");
            publish.Status.ShouldBe(ReviewNodeStatus.Succeeded, $"{name}: {publish.Summary}");
            var output = ReviewWalk.Output<PublishOutput>(publish).ShouldNotBeNull(name);
            return (name, Receipt(pr, output).Review, output);
        }
    }

    /// <summary>The default graph with a Prompt node; routed puts it between verify and publish, otherwise it stays off the walk.</summary>
    private static WorkflowDefinition PromptGraph(string[] inputs, bool routed, string? template = null)
    {
        var parameters = new Dictionary<string, object?> { ["inputs"] = inputs };
        if (template is not null)
            parameters["summaryTemplate"] = template;
        var graph = PublishGraph(parameters);
        var prompt = new WorkflowNode(ComposeId, ReviewNodeKind.Prompt, null, "Writes a short overview.",
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["inputs"] = new List<object?> { "verify" },
                ["chain"] = ReviewCompletionSettings.DefaultChain,
                ["onFailure"] = "continue",
                ["outputSchema"] = new Dictionary<string, object?>(StringComparer.Ordinal) { ["summary"] = "string" },
                ["prompt"] = "Summarise {{input.verify}}.",
            });
        var edges = routed
            ? graph.Edges.Where(e => (e.From, e.To) != ("verify", "publish"))
                .Concat([new("verify", ComposeId, null, null, null, null), new(ComposeId, "publish", null, null, null, null)]).ToList()
            : graph.Edges.ToList();
        return graph with { Nodes = [.. graph.Nodes, prompt], Edges = edges };
    }
}
