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
    private const string ExternalTwinUrl = "https://github.example/acme/widgets/pull/1#discussion_r950";

    /// <summary>
    /// CARD-2469 (GitHub #262): another reviewer opened a thread on line 13 before round one. The reviewers find the same defect
    /// (same file and line, similar title). Round one posts no second thread there and records the drop with the thread link;
    /// after the run settles, the thread sync imports the person's thread, so the run holds one open finding for the defect.
    /// </summary>
    [Test]
    public async Task External_twin_thread_opened_before_round_one_is_not_posted_again_and_the_drop_links_it()
    {
        const int number = 26201;
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Host.Threads[number] = [ExternalTwinThread()];
        factory.Decisions.Categorise(externalContract: 0.2);
        Applies(seed0001: 0.9, seed0002: 0.6, seed0004: 0.8, seed0006: 0.7);
        factory.Reviewer.Script(number, 1, MixedGroup,
            new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, LockTitle, "The release runs while the flush is pending."));
        using var client = factory.CreateClient();

        using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        await WaitSettledAsync(client, id);

        pr.Read(p => p.Reviews.Sum(r => r.Comments.Count)).ShouldBe(0, "no second thread at line 13 for the defect erin raised");
        pr.Read(p => p.Replies.Count).ShouldBe(0, "ExternalTwinReply is off by default");
        (await FindingsAsync(client, id)).Count.ShouldBe(0, "the candidate is dropped, not stored as a second finding");
        var dropped = (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/findings/dropped")).GetProperty("items")
            .EnumerateArray().ToList().ShouldHaveSingleItem();
        dropped.GetProperty("checkId").GetString().ShouldBe("SEED-0004");
        dropped.GetProperty("reason").GetString()!.ShouldStartWith($"duplicate of an external thread {ExternalTwinUrl} (raised by erin at src/Lease.cs:13");

        (await client.PostAsync($"/api/review-runs/{id}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var findings = await FindingsAsync(client, id);
        var only = findings.Values.ShouldHaveSingleItem();
        only.GetProperty("checkId").GetString().ShouldBe("external:erin");
        only.GetProperty("status").GetString().ShouldBe("Open");
    }

    /// <summary>
    /// CARD-2469 (GitHub #262): with <c>ExternalTwinReply</c> on, Antiphon's evidence for the defect goes on the person's thread as a
    /// reply, and still no second thread is opened.
    /// </summary>
    [Test]
    public async Task External_twin_reply_setting_puts_the_evidence_on_the_existing_thread()
    {
        const int number = 26202;
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Host.Threads[number] = [ExternalTwinThread()];
        factory.Decisions.Categorise(externalContract: 0.2);
        Applies(seed0001: 0.9, seed0002: 0.6, seed0004: 0.8, seed0006: 0.7);
        factory.Reviewer.Script(number, 1, MixedGroup,
            new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, LockTitle, "The release runs while the flush is pending."));
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        using var client = factory.CreateClient();
        try
        {
            policy.ExternalTwinReply = true;
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            await WaitSettledAsync(client, id);

            pr.Read(p => p.Reviews.Sum(r => r.Comments.Count)).ShouldBe(0, "a reply, not a second thread");
            var reply = pr.Read(p => p.Replies.ToList()).ShouldHaveSingleItem();
            reply.CommentId.ShouldBe("950");
            reply.Body.ShouldContain(LockTitle);
            reply.Body.ShouldContain("The release runs while the flush is pending.");
            reply.Body.ShouldContain("major");
            (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/findings/dropped")).GetProperty("items")
                .EnumerateArray().ToList().ShouldHaveSingleItem().GetProperty("reason").GetString()!
                .ShouldStartWith($"duplicate of an external thread {ExternalTwinUrl}");
        }
        finally
        {
            policy.ExternalTwinReply = false;
        }
    }

    /// <summary>
    /// CARD-2469 (GitHub #262): Antiphon raised the defect first and a person then opened their own thread on it. The import links the
    /// person's thread to Antiphon's finding instead of adding a second open finding: one open finding, "also raised by erin".
    /// </summary>
    [Test]
    public async Task External_twin_thread_imported_after_antiphon_raised_it_links_to_the_open_finding()
    {
        const int number = 26203;
        factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.2);
        Applies(seed0001: 0.9, seed0002: 0.6, seed0004: 0.8, seed0006: 0.7);
        factory.Reviewer.Script(number, 1, MixedGroup,
            new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, LockTitle, "The release runs while the flush is pending."));
        using var client = factory.CreateClient();

        using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        await WaitForAsync(client, id, "AwaitingFixes");
        (await FindingsAsync(client, id)).Keys.ShouldBe(["F1"]);

        factory.Host.Threads[number] = [ExternalTwinThread()];
        for (var pass = 0; pass < 2; pass++)
            (await client.PostAsync($"/api/review-runs/{id}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);

        var findings = await FindingsAsync(client, id);
        findings.Count.ShouldBe(2, "the thread is still imported once, keyed by its comment id");
        findings.Values.Count(f => f.GetProperty("status").GetString() == "Open").ShouldBe(1, "one open finding for the defect");
        findings["F1"].GetProperty("status").GetString().ShouldBe("Open");
        findings["F1"].GetProperty("events").EnumerateArray()
            .Count(e => e.GetProperty("text").GetString()!.Contains($"Also raised by erin on the PR: {ExternalTwinUrl}")).ShouldBe(1);
        var external = findings.Values.Single(f => f.GetProperty("key").GetString() != "F1");
        external.GetProperty("checkId").GetString().ShouldBe("external:erin");
        external.GetProperty("status").GetString().ShouldBe("Dismissed");
        external.GetProperty("events").EnumerateArray().ShouldContain(e => e.GetProperty("text").GetString()!.Contains("Same defect as F1"));
        (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}")).GetProperty("foundByOthers").GetInt32().ShouldBe(1);
    }

    /// <summary>
    /// CARD-2469 (GitHub #262): a dry run (an eval or shadow run) imports no thread and is not measured against what people said on the
    /// PR, so a matching thread drops nothing: the finding is kept, as before.
    /// </summary>
    [Test]
    public async Task External_twin_threads_are_not_read_in_a_dry_run()
    {
        const int number = 26204;
        factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Host.Threads[number] = [ExternalTwinThread()];
        factory.Decisions.Categorise(externalContract: 0.2);
        Applies(seed0001: 0.9, seed0002: 0.6, seed0004: 0.8, seed0006: 0.7);
        factory.Reviewer.Script(number, 1, MixedGroup,
            new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, LockTitle, "The release runs while the flush is pending."));
        using var client = factory.CreateClient();

        using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number, dryRun = true });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        await WaitSettledAsync(client, id);

        (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}")).GetProperty("dryRun").GetBoolean().ShouldBeTrue();
        (await FindingsAsync(client, id)).Values.ShouldHaveSingleItem().GetProperty("checkId").GetString().ShouldBe("SEED-0004");
        (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/findings/dropped")).GetProperty("items").GetArrayLength().ShouldBe(0);
    }

    /// <summary>Waits until round one has published and the walk is no longer queued or running (the thread sync skips a walking run).</summary>
    private static async Task WaitSettledAsync(HttpClient client, string id)
    {
        await WaitForNodeAsync(client, id, 1, "publish");
        var deadline = DateTime.UtcNow + StepTimeout;
        while (true)
        {
            var run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
            var current = run.GetProperty("status").GetString();
            if (current == "Failed")
                throw new InvalidOperationException($"Run {id} failed: {Failure(run)}");
            if (current is not ("Queued" or "Running"))
                return;
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"Run {id} did not settle within {StepTimeout}; it is {current}");
            await Task.Delay(100);
        }
    }

    private static CodeHostReviewThread ExternalTwinThread() =>
        new("T950", IsResolved: false, IsOutdated: false, "src/Lease.cs", 13,
            [new CodeHostThreadComment("950", "erin", LockTitleAgain + ".\nThe cache keeps serving the old value after the flush.", DateTime.UtcNow.AddMinutes(-8), ExternalTwinUrl)]);
}
