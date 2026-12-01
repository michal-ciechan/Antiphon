using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Interfaces;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>
    /// GH-62 S4: a workflow saved for one run's next round is pending until that round starts, is pinned by the push that
    /// starts it, and never reaches a new run's intake.
    /// </summary>
    [Test]
    public async Task A_next_round_revision_is_pinned_when_the_next_round_starts_and_not_used_by_new_runs()
    {
        const int number = 129;
        const int other = 130;
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Host.Open(other, "Another change", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Released before the save", "The lease is released early."));
        using var client = factory.CreateClient();
        using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        var run = await WaitForAsync(client, id, "AwaitingFixes");
        var pinned = run.GetProperty("workflowRevisionId").GetString();

        var graph = JsonNode.Parse(await client.GetStringAsync("/api/review-workflows/default"))!.AsObject();
        graph["description"] = "Next round only (GH-62 S4)";
        using var saved = await client.PostAsJsonAsync("/api/review-workflows/revisions",
            new { scope = "NextRound", runId = id, name = "next-round", note = "Try a tweak on this run.", graph });
        saved.StatusCode.ShouldBe(HttpStatusCode.Created, await saved.Content.ReadAsStringAsync());
        var revision = (await saved.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
        (run.GetProperty("workflowRevisionId").GetString(), run.GetProperty("pendingWorkflowRevisionId").GetString()).ShouldBe((pinned, revision));

        using var newRun = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = other, dryRun = true });
        (await newRun.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("workflowRevisionId").GetString().ShouldNotBe(revision);

        factory.Decisions.Yes("still_present_f1", 0.9);
        pr.Push(FixedHeadSha, [new("src/Lease.cs", CodeHostFileStatus.Modified, 1, 1)], FixDiff);
        (await client.PostAsync($"/api/review-runs/{id}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var deadline = DateTime.UtcNow.AddSeconds(60);
        do
        {
            run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
            if (run.GetProperty("workflowRevisionId").GetString() == revision && run.GetProperty("status").GetString() != "Queued")
                break;
            await Task.Delay(250);
        }
        while (DateTime.UtcNow < deadline);
        run.GetProperty("workflowRevisionId").GetString().ShouldBe(revision);
        await WaitForAsync(client, id, "AwaitingFixes");
        run.GetProperty("pendingWorkflowRevisionId").ValueKind.ShouldBe(JsonValueKind.Null);
    }
}
