using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>
    /// GH-62 S3 (D-4): the default with <c>await-fixes</c> replaced by <c>await-author</c>, a wait the
    /// embedded default does not have, with the same events and routes (including the limited back edge).
    /// </summary>
    private const string NewWaitOverlay = """
        extends: pr-review
        remove: [await-fixes]
        add:
          nodes:
            await-author: { kind: wait, on: [push, recheck, close, base-moved, update-requested], timeout: 14d, description: "Waits for the author." }
          edges:
            - route[findings] -> await-author
            - update-branch[open] -> await-author
            - { edge: "await-author[push|recheck] -> intake", maxIterations: 20, overflow: human-review }
            - await-author[base-moved] -> record-drift
            - record-drift -> await-author
            - await-author[update-requested] -> update-branch
        """;

    private static readonly TimeSpan TopologyTimeout = TimeSpan.FromSeconds(30);

    [Test]
    public async Task C62S3_a_run_pinned_to_a_graph_with_a_new_wait_wakes_on_push()
    {
        const int number = 621;
        var pr = factory.Host.Open(number, "Wait under another id", "dana", BaseSha, HeadSha, Files, Diff);
        using var client = factory.CreateClient();
        var id = await WalkToNewWaitAsync(client, number);

        pr.Push(FixedHeadSha, [new("src/Lease.cs", CodeHostFileStatus.Modified, 1, 1)], FixDiff);
        (await client.PostAsync($"/api/review-runs/{id}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);

        var run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
        var wait = Node(run, 1, "await-author");
        wait.GetProperty("status").GetString().ShouldBe("Succeeded", "the push is an event the pinned wait listens for");
        wait.GetProperty("outcome").GetString().ShouldBe("push");
        (await WaitForIterationAsync(client, id, 2)).GetProperty("trigger").GetString().ShouldBe("push");
    }

    [Test]
    public async Task C62S3_request_round_completes_a_new_wait_with_recheck()
    {
        const int number = 622;
        factory.Host.Open(number, "Recheck under another id", "dana", BaseSha, HeadSha, Files, Diff);
        using var client = factory.CreateClient();
        var id = await WalkToNewWaitAsync(client, number);

        using var round = await client.PostAsJsonAsync($"/api/review-runs/{id}/rounds", new { steerPrompt = (string?)null });
        round.StatusCode.ShouldBe(HttpStatusCode.OK, await round.Content.ReadAsStringAsync());

        var run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
        var wait = Node(run, 1, "await-author");
        wait.GetProperty("status").GetString().ShouldBe("Succeeded", "a recheck is an event the pinned wait listens for");
        wait.GetProperty("outcome").GetString().ShouldBe("recheck");
        (await WaitForIterationAsync(client, id, 2)).GetProperty("trigger").GetString().ShouldBe("recheck");
    }

    [Test]
    [Arguments(623, false, "Closed")]
    [Arguments(624, true, "AtGate")]
    public async Task A_live_run_at_the_edge_limit_stops_or_opens_its_configured_gate(int number, bool overflow, string status)
    {
        factory.Host.Open(number, "Bounded author wait", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Reviewer.Script(number, 2, MixedGroup,
            new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, "The lock is released before the flush completes",
                "The release runs while the save's flush is still pending."));
        using var client = factory.CreateClient();
        var overlay = NewWaitOverlay.Replace("maxIterations: 20, overflow: human-review",
            overflow ? "maxIterations: 1, overflow: human-review" : "maxIterations: 1");
        var id = await WalkToNewWaitAsync(client, number, overlay);

        using var first = await client.PostAsJsonAsync($"/api/review-runs/{id}/rounds", new { steerPrompt = (string?)null });
        first.StatusCode.ShouldBe(HttpStatusCode.OK, await first.Content.ReadAsStringAsync());
        await WaitForIterationAsync(client, id, 2);
        await WaitForAsync(client, id, "AwaitingFixes");
        using var second = await client.PostAsJsonAsync($"/api/review-runs/{id}/rounds", new { steerPrompt = (string?)null });
        second.StatusCode.ShouldBe(HttpStatusCode.OK, await second.Content.ReadAsStringAsync());

        var run = await WaitForAsync(client, id, status);
        run.GetProperty("iterations").GetArrayLength().ShouldBe(2);
        if (overflow)
            Node(run, 2, "human-review").GetProperty("summary").GetString()!.ShouldContain("await-author -> intake");
        else
        {
            var terminal = Node(run, 2, "await-author");
            terminal.GetProperty("outcome").GetString().ShouldBe("loop-limit");
            terminal.GetProperty("summary").GetString()!.ShouldContain("await-author -> intake passed its limit of 1");
            run.GetProperty("stage").GetString().ShouldBe("Done");
        }
    }

    /// <summary>Creates the run under the overlay and walks round 1 to findings, parked on <c>await-author</c>.</summary>
    private async Task<string> WalkToNewWaitAsync(HttpClient client, int number, string yaml = NewWaitOverlay)
    {
        factory.Decisions.Categorise(externalContract: 0.2);
        Applies(seed0001: 0.9, seed0002: 0.6, seed0004: 0.8, seed0006: 0.7);
        factory.Reviewer.Script(number, 1, MixedGroup,
            new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, "The lock is released before the flush completes",
                "The release runs while the save's flush is still pending."));

        var settings = factory.Services.GetRequiredService<IOptions<ReviewSettings>>().Value;
        var overlay = Path.Combine(Path.GetTempPath(), $"antiphon-overlay-{Guid.NewGuid():N}.yaml");
        string id;
        try
        {
            File.WriteAllText(overlay, yaml);
            settings.WorkflowOverlayPath = overlay;
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        }
        finally
        {
            settings.WorkflowOverlayPath = null;
            File.Delete(overlay);
        }

        var run = await WaitForAsync(client, id, "AwaitingFixes");
        var graph = await client.GetFromJsonAsync<JsonElement>($"/api/review-workflows/revisions/{run.GetProperty("workflowRevisionId").GetString()}");
        graph.GetProperty("nodes").EnumerateArray().Select(n => n.GetProperty("id").GetString()).ShouldNotContain("await-fixes");
        var wait = Node(run, 1, "await-author");
        wait.GetProperty("status").GetString().ShouldBe("Waiting");
        return id;
    }

    /// <summary>Polls, bounded at 30 s, until the run has <paramref name="number"/>; a Failed run fails the test.</summary>
    private static async Task<JsonElement> WaitForIterationAsync(HttpClient client, string id, int number)
    {
        var deadline = DateTime.UtcNow + TopologyTimeout;
        while (true)
        {
            var run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
            var iteration = run.GetProperty("iterations").EnumerateArray().FirstOrDefault(i => i.GetProperty("iteration").GetInt32() == number);
            if (iteration.ValueKind == JsonValueKind.Object)
                return iteration;
            if (run.GetProperty("status").GetString() == "Failed")
                throw new InvalidOperationException($"Run {id} failed before iteration {number}: {Failure(run)}");
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"Run {id} did not start iteration {number} within {TopologyTimeout}: {run}");
            await Task.Delay(100);
        }
    }
}
