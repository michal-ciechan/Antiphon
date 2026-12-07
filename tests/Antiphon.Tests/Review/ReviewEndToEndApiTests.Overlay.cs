using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>GitHub #81: a new run pins the default with the instance overlay applied, and keeps the last good graph while it conflicts.</summary>
    [Test]
    public async Task A_run_pins_the_overlaid_workflow_and_a_conflicting_overlay_keeps_the_last_good_one()
    {
        var settings = factory.Services.GetRequiredService<IOptions<ReviewSettings>>().Value;
        var overlay = Path.Combine(Path.GetTempPath(), $"antiphon-overlay-{Guid.NewGuid():N}.yaml");
        factory.Host.Open(107, "Overlay run", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Host.Open(108, "Conflicted overlay run", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Offline = true;
        using var client = factory.CreateClient();
        try
        {
            File.WriteAllText(overlay, "extends: pr-review\noverride:\n  publish: { description: \"Publish, as this instance tunes it.\" }\n");
            settings.WorkflowOverlayPath = overlay;
            var first = await CreateAsync(107);
            var revision = first.GetProperty("workflowRevisionId").GetString()!;
            var graph = await client.GetFromJsonAsync<JsonElement>($"/api/review-workflows/revisions/{revision}");
            var publish = graph.GetProperty("nodes").EnumerateArray().Single(n => n.GetProperty("id").GetString() == "publish");
            publish.GetProperty("description").GetString().ShouldBe("Publish, as this instance tunes it.");

            File.WriteAllText(overlay, "extends: pr-review\noverride:\n  renamed-upstream: { description: x }\n");
            var second = await CreateAsync(108);
            second.GetProperty("workflowRevisionId").GetString().ShouldBe(revision, "a conflicted overlay keeps the last good graph");
        }
        finally
        {
            settings.WorkflowOverlayPath = null;
            File.Delete(overlay);
        }

        async Task<JsonElement> CreateAsync(int number)
        {
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            return await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
        }
    }

    /// <summary>
    /// GitHub #81 follow-up: a run's own <c>workflowOverlay</c> is the run layer of the overlay stack: the run pins the graph with it, records
    /// each node it skipped with the layer, and says so on the intake step; an overlay that does not apply, or one with a named revision, is 422.
    /// </summary>
    [Test]
    public async Task A_run_overlay_is_the_run_layer_and_the_run_records_the_nodes_it_skipped()
    {
        factory.Host.Open(905, "Run overlay run", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Host.Open(906, "Conflicted run overlay", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Offline = true;
        using var client = factory.CreateClient();
        const string Overlay = "extends: pr-review\nskip: [context-plan]\nset:\n  \"review.params.maxReviewers\": 4\n";

        using var created = await client.PostAsJsonAsync("/api/review-runs",
            new { host = "GitHub", repo = "acme/widgets", prNumber = 905, workflowOverlay = Overlay });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        var run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");

        var skipped = run.GetProperty("configBundles").GetProperty("skippedNodes").EnumerateArray().ShouldHaveSingleItem();
        skipped.GetProperty("node").GetString().ShouldBe("context-plan");
        skipped.GetProperty("layer").GetString().ShouldBe("run");
        skipped.GetProperty("next").GetString().ShouldBe("group");
        run.GetProperty("configBundles").GetProperty("workflow").EnumerateArray().Select(n => n.GetString())
            .ShouldContain("run workflow.yaml applied");
        Node(run, 1, "intake").GetProperty("summary").GetString()!.ShouldContain("Skipped nodes: context-plan (by run; edges go to group).");
        var graph = await client.GetFromJsonAsync<JsonElement>($"/api/review-workflows/revisions/{run.GetProperty("workflowRevisionId").GetString()}");
        graph.GetProperty("nodes").EnumerateArray().ShouldNotContain(n => n.GetProperty("id").GetString() == "context-plan");
        var review = graph.GetProperty("nodes").EnumerateArray().Single(n => n.GetProperty("id").GetString() == "review");
        review.GetProperty("params").GetProperty("maxReviewers").GetInt32().ShouldBe(4);
        review.GetProperty("params").GetProperty("overlayLayer").GetString().ShouldBe("run");

        using var conflicted = await client.PostAsJsonAsync("/api/review-runs",
            new { host = "GitHub", repo = "acme/widgets", prNumber = 906, workflowOverlay = "extends: pr-review\nremove: [renamed-upstream]\n" });
        conflicted.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        (await conflicted.Content.ReadAsStringAsync()).ShouldContain("renamed-upstream");

        using var named = await client.PostAsJsonAsync("/api/review-runs",
            new { host = "GitHub", repo = "acme/widgets", prNumber = 906, workflowOverlay = Overlay, workflowRevisionId = Guid.NewGuid() });
        named.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        (await named.Content.ReadAsStringAsync()).ShouldContain("leave out workflowRevisionId");
    }

    /// <summary>
    /// GitHub #81: with two good overlays in turn, a conflicting overlay keeps the newest good graph (the second), not the
    /// first one stored.
    /// </summary>
    [Test]
    public async Task A_conflicting_overlay_keeps_the_newest_of_two_good_overlay_graphs()
    {
        var settings = factory.Services.GetRequiredService<IOptions<ReviewSettings>>().Value;
        var overlay = Path.Combine(Path.GetTempPath(), $"antiphon-overlay-{Guid.NewGuid():N}.yaml");
        factory.Host.Open(133, "First overlay run", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Host.Open(134, "Second overlay run", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Host.Open(135, "Conflicted overlay run", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Offline = true;
        using var client = factory.CreateClient();
        try
        {
            settings.WorkflowOverlayPath = overlay;
            File.WriteAllText(overlay, "extends: pr-review\noverride:\n  publish: { description: \"First overlay.\" }\n");
            var first = await CreateAsync(133);
            File.WriteAllText(overlay, "extends: pr-review\noverride:\n  publish: { description: \"Second overlay.\" }\n");
            var second = await CreateAsync(134);
            second.ShouldNotBe(first, "each good overlay graph is its own revision");

            File.WriteAllText(overlay, "extends: pr-review\nremove: [renamed-upstream]\n");
            var third = await CreateAsync(135);

            third.ShouldBe(second, "the newest good overlay graph, not the first");
            var graph = await client.GetFromJsonAsync<JsonElement>($"/api/review-workflows/revisions/{third}");
            graph.GetProperty("nodes").EnumerateArray().Single(n => n.GetProperty("id").GetString() == "publish")
                .GetProperty("description").GetString().ShouldBe("Second overlay.");
        }
        finally
        {
            settings.WorkflowOverlayPath = null;
            File.Delete(overlay);
        }

        async Task<string> CreateAsync(int number)
        {
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            return (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}")).GetProperty("workflowRevisionId").GetString()!;
        }
    }
}
