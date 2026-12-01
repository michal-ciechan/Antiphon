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
