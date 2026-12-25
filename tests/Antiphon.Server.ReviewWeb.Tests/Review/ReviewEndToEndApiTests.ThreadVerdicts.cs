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

    /// <summary>
    /// CARD-2154 (D-5): with Review:Policy:AutoThreadVerdicts off (the default), a merge does not judge other reviewers' threads:
    /// no decision after the merge names the thread, and the thread gets no verdict reply.
    /// </summary>
    [Test]
    public async Task Merge_finish_does_not_judge_other_threads_when_auto_verdicts_are_off()
    {
        const int number = 21541;
        const string body = "Merge finish, auto off: the save has no timeout.";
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
            policy.AutoThreadVerdicts = false;
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            await WaitForAsync(client, id, "AwaitingFixes");
            factory.Host.Threads[number] =
            [
                new CodeHostReviewThread("T9", IsResolved: false, IsOutdated: false, "src/Lease.cs", 3,
                    [new CodeHostThreadComment("950", "coderabbit[bot]", body, DateTime.UtcNow, null)]),
            ];
            (await client.PostAsync($"/api/review-runs/{id}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
            var key = (await FindingsAsync(client, id)).Values.Single(f => f.GetProperty("checkId").GetString() == "external:coderabbit[bot]")
                .GetProperty("key").GetString()!;
            factory.Host.Capabilities = capabilities with { CanReadFiles = true };
            factory.Host.FileContents[(HeadSha, "src/Lease.cs")] = "namespace Leasing;\n\n" + LeaseAnchor + "\n";
            var mark = factory.Decisions.Requests.Count;

            pr.Merge();
            (await client.PostAsync($"/api/review-runs/{id}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
            await WaitForAsync(client, id, "Merged");

            factory.Decisions.Requests.Skip(mark).ShouldNotContain(r => r.State.Contains(body)
                || r.Questions.Any(q => q.Name == $"addressed_{key.ToLowerInvariant()}"), "auto off: the merge asks nothing about the thread");
            (await FindingsAsync(client, id))[key].GetProperty("events").EnumerateArray().ShouldNotContain(e => e.GetProperty("action").GetString() == "Reply"
                && e.GetProperty("actorLogin").GetString() == Antiphon.Server.Application.Review.Execution.ReviewWalk.BotLogin);
        }
        finally
        {
            policy.AutoThreadVerdicts = false;
            factory.Host.Capabilities = capabilities;
        }
    }

    /// <summary>
    /// CARD-2154 (D-5): with AutoThreadVerdicts on, a merge judges other reviewers' threads once and the verdict reply reaches the
    /// thread; Antiphon's own open finding gets no "still present" reply from that path (replyStillPresent stays off).
    /// </summary>
    [Test]
    public async Task Merge_finish_judges_other_threads_when_auto_verdicts_are_on()
    {
        const int number = 21542;
        const string body = "Merge finish, auto on: the save has no timeout.";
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
            const string own = "F1";
            factory.Host.Threads[number] =
            [
                new CodeHostReviewThread("T9", IsResolved: false, IsOutdated: false, "src/Lease.cs", 3,
                    [new CodeHostThreadComment("950", "coderabbit[bot]", body, DateTime.UtcNow, null)]),
            ];
            (await client.PostAsync($"/api/review-runs/{id}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
            var key = (await FindingsAsync(client, id)).Values.Single(f => f.GetProperty("checkId").GetString() == "external:coderabbit[bot]")
                .GetProperty("key").GetString()!;
            factory.Host.Capabilities = capabilities with { CanReadFiles = true };
            // The final head keeps the own finding's anchor (still open) and has line 3 for the thread's citation.
            factory.Host.FileContents[(HeadSha, "src/Lease.cs")] = "namespace Leasing;\n\n" + LeaseAnchor + "\n";
            factory.Decisions.Yes($"addressed_{key.ToLowerInvariant()}", 0.9);
            policy.AutoThreadVerdicts = true;
            var mark = factory.Decisions.Requests.Count;

            pr.Merge();
            (await client.PostAsync($"/api/review-runs/{id}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
            await WaitForAsync(client, id, "Merged");

            factory.Decisions.Requests.Skip(mark).Count(r => r.State.Contains(body)).ShouldBe(1, "auto on: the merge judges the thread once");
            await WaitForFindingAsync(client, id, key, f => f.GetProperty("events").EnumerateArray().Any(e => e.GetProperty("action").GetString() == "Reply"
                && e.GetProperty("actorLogin").GetString() == Antiphon.Server.Application.Review.Execution.ReviewWalk.BotLogin
                && e.GetProperty("syncState").GetString() == "Synced"));
            var replies = pr.Read(p => p.Replies.ToList());
            replies.ShouldContain(r => r.CommentId == "950"
                && r.Body.StartsWith($"{Antiphon.Server.Application.Review.Execution.ReviewWalk.BotLogin}:\n\nLooks addressed at", StringComparison.Ordinal));
            replies.ShouldNotContain(r => r.Body.Contains("Still present in", StringComparison.Ordinal), "merge finish posts no still-present reply");
            (await FindingsAsync(client, id))[own].GetProperty("events").EnumerateArray()
                .ShouldNotContain(e => e.GetProperty("text").GetString() != null && e.GetProperty("text").GetString()!.StartsWith("Still present in", StringComparison.Ordinal));
        }
        finally
        {
            policy.AutoThreadVerdicts = false;
            factory.Host.Capabilities = capabilities;
        }
    }
}
