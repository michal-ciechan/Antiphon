using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #146: a person marks a finding Fixed in Antiphon. The bot replies that the next push rechecks it and leaves the thread
/// open; the recheck (on the normal and the simple path), an outdated thread, a merge, or a trusted author then resolves it.
/// </summary>
public partial class ReviewEndToEndApiTests
{
    [Test]
    public async Task A_persons_fixed_is_rechecked_on_the_next_push_and_its_thread_resolved()
    {
        const int number = 14601;
        using var client = factory.CreateClient();
        var (pr, id) = await StartWithLeaseFindingAsync(client, number);
        await MarkFixedAsync(client, pr, id);

        // The flagged line changed in the fix commit but is still in the file: the model judges the claim.
        var fixedHead = $"{number:D4}".PadRight(40, 'c');
        factory.Decisions.Pick(ReviewFixVerifier.VerdictName("F1"), "fixed", DecisionQuestionKind.Choice);
        pr.Push(fixedHead, [new("src/Lease.cs", CodeHostFileStatus.Modified, 1, 1)], FixDiff);
        (await client.PostAsync($"/api/review-runs/{id}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);

        var run = await WaitForGateAsync(client, id, "MergeGate");
        Node(run, 2, "fix-verify").GetProperty("summary").GetString()!.ShouldContain("F1 fixed");
        var f1 = await WaitForFindingAsync(client, id, "F1", BotFixedSynced);
        f1.GetProperty("status").GetString().ShouldBe("Fixed");
        pr.Read(p => p.Resolved.ToList()).ShouldBe(["t1"]);
        factory.Decisions.Requests.ShouldContain(r => r.Questions.Any(q => q.Name == ReviewFixVerifier.VerdictName("F1")));
    }

    [Test]
    public async Task On_the_simple_path_a_persons_fixed_whose_line_is_gone_is_resolved_with_no_model_call()
    {
        const int number = 14602;
        var (baseSha, headSha) = ShasFor(number);
        var bumpedHead = $"{number:D4}".PadRight(40, 'c');
        const string rcAnchor = "tag: 7.1.287-rc.1";
        var pr = factory.Host.Open(number, "Bump web to a branch build", "dana", baseSha, headSha,
            [new(ValuesPath, CodeHostFileStatus.Modified, 1, 1)], BumpDiff(ValuesPath, "7.1.275", "7.1.287-rc.1"));
        factory.Host.FileContents[(baseSha, ValuesPath)] = "image:\n  tag: 7.1.275\n";
        factory.Host.FileContents[(headSha, ValuesPath)] = "image:\n  tag: 7.1.287-rc.1\n";
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.9, ValuesPath, rcAnchor, "A branch build is deployed", "Deploy a release build."));
        var capabilities = factory.Host.Capabilities;
        using var client = factory.CreateClient();
        try
        {
            var id = await StartAsync(client, DeploymentsRepo, number);
            await WaitForAsync(client, id, "AwaitingFixes");
            Node(await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}"), 1, "simple-change").GetProperty("outcome").GetString()
                .ShouldBe("normal", "a pre-release tag takes the normal review");
            await MarkFixedAsync(client, pr, id);

            // The author bumps to a release build: a simple change, and the flagged line is gone at the head.
            factory.Host.Capabilities = capabilities with { CanReadFiles = true };
            factory.Host.FileContents[(bumpedHead, ValuesPath)] = "image:\n  tag: 7.1.288\n";
            pr.Push(bumpedHead, [new(ValuesPath, CodeHostFileStatus.Modified, 1, 1)], BumpDiff(ValuesPath, "7.1.287-rc.1", "7.1.288"));
            (await client.PostAsync($"/api/review-runs/{id}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);

            var run = await WaitForGateAsync(client, id, "MergeGate");
            var path = Outcomes(run, 2);
            path.ShouldContain(("fix-verify", "Succeeded", null));
            path.ShouldContain(("simple-change", "Succeeded", "simple"));
            Reviewers(run, 2).ShouldBeEmpty("simple: no model review");
            var f1 = await WaitForFindingAsync(client, id, "F1", BotFixedSynced);
            BotFixed(f1).GetProperty("text").GetString()!.ShouldContain($"the flagged line is no longer in {ValuesPath}");
            pr.Read(p => p.Resolved.ToList()).ShouldBe(["t1"]);
            factory.Decisions.Requests.ShouldNotContain(r => r.Questions.Any(q => q.Name == ReviewFixVerifier.VerdictName("F1")),
                "the rule needs no model");
        }
        finally
        {
            factory.Host.Capabilities = capabilities;
        }
    }

    [Test]
    public async Task With_trust_author_a_persons_fixed_resolves_its_thread_at_once()
    {
        const int number = 14603;
        var fixVerify = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value.FixVerify;
        using var client = factory.CreateClient();
        try
        {
            fixVerify.TrustAuthorFixed = true;
            var (pr, id) = await StartWithLeaseFindingAsync(client, number);

            await RespondFixedAsync(client, id);
            await WaitForFindingAsync(client, id, "F1", f => f.GetProperty("syncState").GetString() == "Synced");

            var reply = pr.Read(p => p.Replies.ShouldHaveSingleItem());
            reply.Body.ShouldContain("marked this fixed.");
            reply.Body.ShouldNotContain("rechecks");
            pr.Read(p => p.Resolved.ToList()).ShouldBe(["t1"], "the author is trusted: no recheck");
        }
        finally
        {
            fixVerify.TrustAuthorFixed = false;
        }
    }

    [Test]
    public async Task Refresh_resolves_a_persons_fixed_whose_thread_the_code_host_reports_outdated()
    {
        const int number = 14604;
        using var client = factory.CreateClient();
        var (pr, id) = await StartWithLeaseFindingAsync(client, number);
        await MarkFixedAsync(client, pr, id);

        factory.Host.Threads[number] =
        [
            new CodeHostReviewThread("t1", IsResolved: false, IsOutdated: true, "src/Lease.cs", 13,
                [new CodeHostThreadComment("c1", "antiphon", "**F1** Released before the save", DateTime.UtcNow.AddMinutes(-5), null)]),
        ];
        (await client.PostAsync($"/api/review-runs/{id}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);

        var f1 = await WaitForFindingAsync(client, id, "F1", BotFixedSynced);
        BotFixed(f1).GetProperty("text").GetString()!.ShouldContain("The thread is outdated");
        pr.Read(p => p.Resolved.ToList()).ShouldBe(["t1"]);
    }

    [Test]
    public async Task On_merge_a_persons_fixed_gets_its_thread_resolved()
    {
        const int number = 14605;
        using var client = factory.CreateClient();
        var (pr, id) = await StartWithLeaseFindingAsync(client, number);
        await MarkFixedAsync(client, pr, id);

        pr.Merge();
        (await client.PostAsync($"/api/review-runs/{id}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);

        await WaitForAsync(client, id, "Merged");
        var f1 = await WaitForFindingAsync(client, id, "F1", BotFixedSynced);
        BotFixed(f1).GetProperty("text").GetString()!.ShouldStartWith("Resolved when the PR was merged");
        pr.Read(p => p.Resolved.ToList()).ShouldBe(["t1"], "the finish check's bot Fixed is not dropped as a repeat on a Fixed finding");
    }

    /// <summary>Round 1 of a PR of its own on acme/widgets: one major finding, F1, inline on the lease anchor (thread t1).</summary>
    private async Task<(ScriptedPr Pr, string Id)> StartWithLeaseFindingAsync(HttpClient client, int number)
    {
        var (baseSha, headSha) = ShasFor(number);
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", baseSha, headSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Released before the save", "The lease is released early."));
        var id = await StartAsync(client, "acme/widgets", number);
        await WaitForAsync(client, id, "AwaitingFixes");
        pr.Read(p => p.Reviews.ShouldHaveSingleItem().Comments.Count).ShouldBe(1);
        return (pr, id);
    }

    /// <summary>Dana marks F1 Fixed: the bot replies that the next push rechecks it, and the thread stays open.</summary>
    private static async Task MarkFixedAsync(HttpClient client, ScriptedPr pr, string id)
    {
        await RespondFixedAsync(client, id);
        var f1 = await WaitForFindingAsync(client, id, "F1", f => f.GetProperty("syncState").GetString() == "Synced");
        f1.GetProperty("status").GetString().ShouldBe("Fixed");
        pr.Read(p => p.Replies.ShouldHaveSingleItem()).Body.ShouldContain("says this is fixed; the next push rechecks it.");
        pr.Read(p => p.Resolved.Count).ShouldBe(0, "a person's Fixed is a claim until a check confirms it");
    }

    private static async Task RespondFixedAsync(HttpClient client, string id)
    {
        var f1 = (await FindingsAsync(client, id))["F1"];
        using var answer = Request(HttpMethod.Post, $"/api/review-findings/{f1.GetProperty("id").GetString()}/responses", "dana",
            new { action = "Fixed", text = "Released after the flush now." });
        using var answered = await client.SendAsync(answer);
        answered.StatusCode.ShouldBe(HttpStatusCode.OK, await answered.Content.ReadAsStringAsync());
    }

    /// <summary>The finding has a bot Fixed event, synced to its thread.</summary>
    private static bool BotFixedSynced(JsonElement finding) =>
        finding.GetProperty("events").EnumerateArray().Any(e => e.GetProperty("action").GetString() == "Fixed"
            && e.GetProperty("actorLogin").GetString() == Antiphon.Server.Application.Review.Execution.ReviewWalk.BotLogin
            && e.GetProperty("syncState").GetString() == "Synced");

    private static JsonElement BotFixed(JsonElement finding) =>
        finding.GetProperty("events").EnumerateArray().Last(e => e.GetProperty("action").GetString() == "Fixed"
            && e.GetProperty("actorLogin").GetString() == Antiphon.Server.Application.Review.Execution.ReviewWalk.BotLogin);
}
