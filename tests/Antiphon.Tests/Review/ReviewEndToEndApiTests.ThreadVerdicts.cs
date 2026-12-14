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
    /// GitHub #66: reconcile asks, per open thread another reviewer opened, whether it is addressed in the code at the head; a
    /// confident yes resolves it (with ResolveOthersThreads) and the report counts the verdicts.
    /// </summary>
    [Test]
    public async Task Reconcile_judges_other_reviewers_threads_and_resolves_an_addressed_one()
    {
        const int number = 127;
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Released before the save", "The lease is released early."));
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        var capabilities = factory.Host.Capabilities;
        using var client = factory.CreateClient();
        try
        {
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            await WaitForAsync(client, id, "AwaitingFixes");
            factory.Host.Threads[number] =
            [
                new CodeHostReviewThread("T9", IsResolved: false, IsOutdated: false, "src/Lease.cs", 3,
                    [new CodeHostThreadComment("950", "erin", "The save has no timeout.", DateTime.UtcNow, null)]),
            ];
            (await client.PostAsync($"/api/review-runs/{id}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
            var external = (await FindingsAsync(client, id)).Values.Single(f => f.GetProperty("checkId").GetString() == "external:erin");
            var key = external.GetProperty("key").GetString()!;

            factory.Host.Capabilities = capabilities with { CanReadFiles = true };
            factory.Host.FileContents[(HeadSha, "src/Lease.cs")] = "namespace Leasing;\n\nawait _db.SaveChangesAsync(ct).WaitAsync(TimeSpan.FromSeconds(30));\n";
            factory.Decisions.Yes($"addressed_{key.ToLowerInvariant()}", 0.9);
            policy.ResolveOthersThreads = true;
            policy.OthersReplyAudience = ReviewOthersReplyAudience.All;

            using var reconciled = await client.PostAsync($"/api/review-runs/{id}/reconcile", null);
            reconciled.StatusCode.ShouldBe(HttpStatusCode.OK, await reconciled.Content.ReadAsStringAsync());
            var after = (await FindingsAsync(client, id))[key];
            after.GetProperty("status").GetString().ShouldBe("Fixed");
            after.GetProperty("events").EnumerateArray().ShouldContain(e => e.GetProperty("action").GetString() == "Fixed"
                && e.GetProperty("text").GetString()!.StartsWith("Looks addressed at bbbbbbb"));
            var run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
            run.GetProperty("nodes").EnumerateArray().Single(n => n.GetProperty("nodeId").GetString() == "review-run-reconcile")
                .GetProperty("summary").GetString()!.ShouldContain("Other reviewers' threads (GitHub #66): 1 addressed, 0 not addressed, 0 unclear");
            factory.Decisions.Requests.ShouldContain(r => r.State.Contains("The save has no timeout.") && r.State.Contains("WaitAsync"));

            // CARD-2154: the recipient record. Finding sync posts the cited reply on comment 950 and resolves thread T9.
            await WaitForFindingAsync(client, id, key, BotFixedSynced);
            pr.Read(p => p.Replies.ToList())
                .ShouldContain(r => r.CommentId == "950" && r.Body.StartsWith("Fixed.\n\nLooks addressed at bbbbbbb at src/Lease.cs:3 ", StringComparison.Ordinal));
            pr.Read(p => p.Resolved.ToList()).ShouldContain("T9");
        }
        finally
        {
            policy.ResolveOthersThreads = false;
            policy.OthersReplyAudience = ReviewOthersReplyAudience.Bots;
            factory.Host.Capabilities = capabilities;
        }
    }
}
