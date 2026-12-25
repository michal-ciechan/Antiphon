using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>
    /// GitHub #66: reconcile works on a merged run: it replies "still present" on Antiphon's open thread once per head, and
    /// posts the summary as a PR comment when asked.
    /// </summary>
    [Test]
    public async Task Reconcile_on_a_merged_run_replies_on_still_open_threads_once_and_posts_a_summary()
    {
        const int number = 124;
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Released before the save", "The lease is released early."));
        var capabilities = factory.Host.Capabilities;
        using var client = factory.CreateClient();
        try
        {
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            await WaitForAsync(client, id, "AwaitingFixes");
            factory.Host.Capabilities = capabilities with { CanReadFiles = true };
            factory.Host.FileContents[(HeadSha, "src/Lease.cs")] = "namespace Leasing;\n\n" + LeaseAnchor + "\n";
            pr.Merge();
            (await client.PostAsync($"/api/review-runs/{id}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
            await WaitForAsync(client, id, "Merged");

            using var first = await client.PostAsync($"/api/review-runs/{id}/reconcile?comment=true", null);
            first.StatusCode.ShouldBe(HttpStatusCode.OK, await first.Content.ReadAsStringAsync());
            (await client.PostAsync($"/api/review-runs/{id}/reconcile", null)).StatusCode.ShouldBe(HttpStatusCode.OK);

            var f1 = (await FindingsAsync(client, id))["F1"];
            f1.GetProperty("status").GetString().ShouldBe("Open");
            f1.GetProperty("events").EnumerateArray().Count(e => e.GetProperty("text").GetString() == "Still present in bbbbbbb at src/Lease.cs:3.")
                .ShouldBe(1, "once per head");
            pr.Read(p => p.ConversationReplies.ShouldHaveSingleItem()).ShouldStartWith("**Antiphon review reconciled**");
            var run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
            run.GetProperty("nodes").EnumerateArray().Count(n => n.GetProperty("nodeId").GetString() == "review-run-reconcile").ShouldBe(2);
        }
        finally
        {
            factory.Host.Capabilities = capabilities;
        }
    }
}
