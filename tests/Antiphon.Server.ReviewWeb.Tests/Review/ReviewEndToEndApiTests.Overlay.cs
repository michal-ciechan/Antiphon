using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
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

    /// <summary>
    /// CARD-2164: a both-sides rebase keeps the newest good graph until a person accepts the gate, then the next run pins the accepted graph.
    /// </summary>
    [Test]
    public async Task C2164_A_rebased_overlay_keeps_the_last_good_revision_until_the_gate_is_accepted()
    {
        var settings = factory.Services.GetRequiredService<IOptions<ReviewSettings>>().Value;
        var overlay = Path.Combine(Path.GetTempPath(), $"antiphon-overlay-{Guid.NewGuid():N}.yaml");
        factory.Host.Open(21641, "First overlay run", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Host.Open(21642, "Rebased overlay run", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Host.Open(21643, "Rebased run overlay", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Host.Open(21644, "Accepted overlay run", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Offline = true;
        using var client = factory.CreateClient();
        Guid inserted = Guid.Empty;
        try
        {
            settings.WorkflowOverlayPath = overlay;
            File.WriteAllText(overlay, "extends: pr-review\noverride:\n  publish: { description: \"C2164 first overlay.\" }\n");
            await CreateRunAsync(client, 21641);

            var oldBase = WithDescription(ReviewWorkflowYaml.LoadDefault(), "publish", "old upstream");
            var oldHash = oldBase.Hash();
            inserted = Guid.NewGuid();
            await using (var seed = factory.Services.CreateAsyncScope())
            {
                var db = seed.ServiceProvider.GetRequiredService<AppDbContext>();
                db.ReviewWorkflowRevisions.Add(new ReviewWorkflowRevision
                {
                    Id = inserted,
                    Name = oldBase.Name,
                    Hash = oldHash,
                    GraphJson = JsonSerializer.Serialize(ReviewWorkflowService.ToDto(oldBase, null), ReviewWorkflowService.GraphJsonOptions),
                    CreatedAt = DateTime.UtcNow,
                });
                await db.SaveChangesAsync();
            }

            var rebased = $"extends: pr-review@{oldHash}\noverride:\n  publish: {{ description: \"instance tune\" }}\n";
            File.WriteAllText(overlay, rebased);
            var opened = await Task.WhenAll(
                CreateRunAsync(client, 21642),
                CreateRunAsync(client, 21643, "extends: pr-review\nskip: [context-plan]\n"));

            var plain = await GraphAsync(client, opened[0]);
            var skipped = await GraphAsync(client, opened[1]);
            Publish(plain).GetProperty("description").GetString().ShouldBe("C2164 first overlay.",
                "a both-sides re-merge keeps the newest good graph while the gate is open");
            Publish(skipped).GetProperty("description").GetString().ShouldBe("C2164 first overlay.");
            skipped.GetProperty("nodes").EnumerateArray().ShouldNotContain(node => node.GetProperty("id").GetString() == "context-plan");

            using (var gateResponse = await client.GetAsync("/api/review-workflow-overlay/remerge"))
            {
                gateResponse.StatusCode.ShouldBe(HttpStatusCode.OK, await gateResponse.Content.ReadAsStringAsync());
                var gate = await gateResponse.Content.ReadFromJsonAsync<JsonElement>();
                gate.GetProperty("open").GetBoolean().ShouldBeTrue();
                gate.GetProperty("conflicts").EnumerateArray().Select(item => item.GetString())
                    .ShouldContain("override: 'publish.description' changed on the default and in the overlay");
                if (gate.GetProperty("confidence").ValueKind == JsonValueKind.Number)
                    gate.GetProperty("confidence").GetDouble().ShouldBeLessThan(0.8);
                gate.GetProperty("toSha").GetString().ShouldBe(ReviewWorkflowYaml.LoadDefault().Hash());

                await using var pendingScope = factory.Services.CreateAsyncScope();
                var pendingDb = pendingScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var pending = await OverlayPinsAsync(pendingDb);
                pending.Count.ShouldBe(1);
                pending[0].Action.ShouldBe("Pending");
                pending[0].MergeMethod.ShouldBeOneOf([null, "agent"], "pending merge method is null or agent");
                (await OutboxCountAsync(pendingDb)).ShouldBe(0);

                using var invalid = await client.PostAsJsonAsync("/api/review-workflow-overlay/remerge/accept",
                    new { toSha = gate.GetProperty("toSha").GetString(), draft = "extends: pr-review\noverride:\n  renamed-upstream: { description: x }\n" });
                invalid.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
                (await invalid.Content.ReadAsStringAsync()).ShouldContain("review_overlay_remerge_invalid");
                (await OverlayPinsAsync(pendingDb)).Single().Action.ShouldBe("Pending");
                (await OutboxCountAsync(pendingDb)).ShouldBe(0);

                using var accepted = await client.PostAsJsonAsync("/api/review-workflow-overlay/remerge/accept",
                    new { toSha = gate.GetProperty("toSha").GetString(), draft = rebased });
                accepted.StatusCode.ShouldBe(HttpStatusCode.OK, await accepted.Content.ReadAsStringAsync());
            }

            await using (var acceptedScope = factory.Services.CreateAsyncScope())
            {
                var acceptedDb = acceptedScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var row = (await OverlayPinsAsync(acceptedDb)).Single();
                row.Action.ShouldBe("Accepted");
                row.Actor.ShouldNotBeNullOrWhiteSpace();
                (await OutboxCountAsync(acceptedDb)).ShouldBe(1);
                var moved = await acceptedDb.ReviewOutboxEvents.AsNoTracking()
                    .SingleAsync(item => item.Type == "review.source.pin_moved" && item.PartitionKey == "review:source:workflow-overlay");
                moved.PartitionKey.ShouldBe("review:source:workflow-overlay");
            }

            var after = await CreateRunAsync(client, 21644);
            Publish(await GraphAsync(client, after)).GetProperty("description").GetString().ShouldBe("instance tune");

            // A plain scope has no HTTP user, so ReviewViewer throws (the scheduled-learn witness). The system scope is how this host resolves ReviewService outside a request.
            await using var services = ReviewSystemViewer.CreateScope(factory.Services.GetRequiredService<IServiceScopeFactory>(), "ops");
            services.ServiceProvider.GetRequiredService<ReviewService>().ShouldNotBeNull();
            services.ServiceProvider.GetRequiredService<IReviewLayerMergeAgent>().ShouldNotBeNull();
            services.ServiceProvider.GetRequiredService<IOptions<ReviewCompletionSettings>>().Value.Chains
                .ContainsKey("completions-deep").ShouldBeFalse();
        }
        finally
        {
            settings.WorkflowOverlayPath = null;
            if (File.Exists(overlay))
                File.Delete(overlay);
            if (inserted != Guid.Empty)
            {
                await using var cleanup = factory.Services.CreateAsyncScope();
                var db = cleanup.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.ReviewWorkflowRevisions.Where(row => row.Id == inserted).ExecuteDeleteAsync();
            }
        }
    }

    private static async Task<string> CreateRunAsync(HttpClient client, int number, string? workflowOverlay = null)
    {
        using var created = await client.PostAsJsonAsync("/api/review-runs",
            new { host = "GitHub", repo = "acme/widgets", prNumber = number, workflowOverlay });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        return (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}")).GetProperty("workflowRevisionId").GetString()!;
    }

    private static async Task<JsonElement> GraphAsync(HttpClient client, string revisionId) =>
        (await client.GetFromJsonAsync<JsonElement>($"/api/review-workflows/revisions/{revisionId}"))!;

    private static JsonElement Publish(JsonElement graph) =>
        graph.GetProperty("nodes").EnumerateArray().Single(node => node.GetProperty("id").GetString() == "publish");

    private static async Task<List<ReviewSourcePinEvent>> OverlayPinsAsync(AppDbContext db) =>
        await db.ReviewSourcePinEvents.AsNoTracking().Where(row => row.SourceName == "workflow-overlay").OrderBy(row => row.At).ToListAsync();

    private static async Task<int> OutboxCountAsync(AppDbContext db) =>
        await db.ReviewOutboxEvents.AsNoTracking()
            .CountAsync(row => row.Type == "review.source.pin_moved" && row.PartitionKey == "review:source:workflow-overlay");

    private static WorkflowDefinition WithDescription(WorkflowDefinition graph, string nodeId, string description) =>
        graph with { Nodes = graph.Nodes.Select(node => node.Id == nodeId ? node with { Description = description } : node).ToList() };
}
