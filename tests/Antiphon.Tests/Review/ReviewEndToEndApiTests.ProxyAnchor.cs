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
    /// <summary>GitHub #93: with ProxyAnchor same-file, a finding outside the diff is a thread on an innocent diff line of its file.</summary>
    [Test]
    public async Task A_finding_outside_the_diff_is_posted_as_a_thread_on_a_proxy_line_with_a_note()
    {
        const int number = 113;
        const string anchor = "public Lease(IDbContext db)";
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Host.FileContents[(HeadSha, "src/Lease.cs")] = "namespace Leasing;\n\npublic sealed class Lease\n{\n    " + anchor + "\n    {\n    }\n}\n";
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", anchor, "The constructor never takes the lock",
                "The lease is usable before it holds the lock."));
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        var capabilities = factory.Host.Capabilities;
        using var client = factory.CreateClient();
        try
        {
            policy.ProxyAnchor = "same-file";
            factory.Host.Capabilities = capabilities with { CanReadFiles = true };
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            var run = await WaitForAsync(client, id, "AwaitingFixes");

            var comment = pr.Read(p => p.Reviews.ShouldHaveSingleItem().Comments.ShouldHaveSingleItem());
            comment.Path.ShouldBe("src/Lease.cs");
            comment.Line.ShouldBe(15, "line 5 is the finding's real line, outside the diff; 15 is the hunk's closing bracket");
            comment.Body.ShouldStartWith("ℹ️ This thread is about `src/Lease.cs:5`");
            comment.Body.ShouldContain("The constructor never takes the lock");
            Node(run, 1, "publish").GetProperty("summary").GetString()!.ShouldContain("Threads on a proxy line (GitHub #93): F1 about src/Lease.cs:5 on src/Lease.cs:15 (same file, closing bracket)");
        }
        finally
        {
            policy.ProxyAnchor = "off";
            factory.Host.Capabilities = capabilities;
        }
    }

    private const string LeaseFile = "namespace Leasing;\n\npublic sealed class Lease\n{\n    public Lease(IDbContext db)\n    {\n    }\n}\n";

    /// <summary>
    /// GitHub #93: two off-diff findings in one publish get different proxy lines (the closing bracket, then the first line in the
    /// diff), and an off-diff nit stays in the summary.
    /// </summary>
    [Test]
    public async Task Two_off_diff_findings_get_different_proxy_lines_and_a_nit_stays_in_the_summary()
    {
        const int number = 2350;
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Host.FileContents[(HeadSha, "src/Lease.cs")] = LeaseFile;
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", "public Lease(IDbContext db)", "The constructor never takes the lock", "Take it."),
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", "public sealed class Lease", "The class is not disposable", "Implement IDisposable."),
            new ScriptedFinding("SEED-0001", "nit", 0.9, "src/Lease.cs", "namespace Leasing;", "Use a file-scoped namespace", "Style."));
        await WithProxyAnchorAsync("same-file", async client =>
        {
            var id = await StartAsync(client, "acme/widgets", number);
            var run = await WaitForAsync(client, id, "AwaitingFixes");

            var review = pr.Read(p => p.Reviews.ShouldHaveSingleItem());
            review.Comments.Select(c => (c.Path, c.Line)).ShouldBe([("src/Lease.cs", 15), ("src/Lease.cs", 10)]);
            review.Comments[1].Body.ShouldStartWith("ℹ️ This thread is about `src/Lease.cs:3`");
            review.Comments.ShouldNotContain(c => c.Body.Contains("file-scoped"));
            review.Body.ShouldContain("Listed here only");
            review.Body.ShouldContain("Use a file-scoped namespace");
            Node(run, 1, "publish").GetProperty("summary").GetString()!.ShouldContain(
                "F1 about src/Lease.cs:5 on src/Lease.cs:15 (same file, closing bracket); F2 about src/Lease.cs:3 on src/Lease.cs:10 (same file, first line in the diff)");
        });
    }

    /// <summary>GitHub #93: a code host that takes no reviews gets no proxy threads; the findings stay in Antiphon.</summary>
    [Test]
    public async Task A_host_that_takes_no_reviews_proxies_nothing()
    {
        const int number = 2352;
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Host.FileContents[(HeadSha, "src/Lease.cs")] = LeaseFile;
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", "public Lease(IDbContext db)", "The constructor never takes the lock", "Take it."));
        var capabilities = factory.Host.Capabilities;
        try
        {
            await WithProxyAnchorAsync("any-file", async client =>
            {
                factory.Host.Capabilities = factory.Host.Capabilities with { CanPostReviews = false };
                var id = await StartAsync(client, "acme/widgets", number);
                var run = await WaitForAsync(client, id, "AwaitingFixes");
                pr.Read(p => p.Reviews.Count).ShouldBe(0);
                var summary = Node(run, 1, "publish").GetProperty("summary").GetString()!;
                summary.ShouldContain("kept in Antiphon (the code host takes no reviews)");
                summary.ShouldNotContain("proxy");
            });
        }
        finally
        {
            factory.Host.Capabilities = capabilities;
        }
    }

    /// <summary>
    /// GitHub #93 over two rounds: the author's reply syncs on the proxy thread; in round 2 the still-open proxied finding gets no
    /// new thread, and a new off-diff finding does not take the line the round-1 proxy thread sits on.
    /// </summary>
    [Test]
    public async Task A_second_round_keeps_the_proxy_thread_and_does_not_reuse_its_line()
    {
        const int number = 2351;
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Host.FileContents[(HeadSha, "src/Lease.cs")] = LeaseFile;
        factory.Host.FileContents[(FixedHeadSha, "src/Lease.cs")] = LeaseFile;
        factory.Decisions.Categorise(externalContract: 0.1).Yes("still_present_f1", 0.9);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        var constructor = new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", "public Lease(IDbContext db)", "The constructor never takes the lock", "Take it.");
        factory.Reviewer.Script(number, 1, "correctness", constructor);
        factory.Reviewer.Script(number, 2, "correctness", constructor,
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", "public sealed class Lease", "The class is not disposable", "Implement IDisposable."));
        await WithProxyAnchorAsync("same-file", async client =>
        {
            var id = await StartAsync(client, "acme/widgets", number);
            await WaitForAsync(client, id, "AwaitingFixes");
            pr.Read(p => p.Reviews.ShouldHaveSingleItem().Comments.ShouldHaveSingleItem()).Line.ShouldBe(15);

            var f1 = (await FindingsAsync(client, id))["F1"];
            using (var answer = Request(HttpMethod.Post, $"/api/review-findings/{f1.GetProperty("id").GetString()}/responses", "dana",
                       new { action = "WillFix", text = "Taking the lock in the constructor." }))
            using (var answered = await client.SendAsync(answer))
                answered.StatusCode.ShouldBe(HttpStatusCode.OK, await answered.Content.ReadAsStringAsync());
            await WaitForFindingAsync(client, id, "F1", f => f.GetProperty("syncState").GetString() == "Synced");
            pr.Read(p => p.Replies.ShouldHaveSingleItem()).CommentId.ShouldBe("c1", "the reply is on the proxy thread");

            pr.Push(FixedHeadSha, [new("src/Lease.cs", CodeHostFileStatus.Modified, 1, 1)], FixDiff);
            (await client.PostAsync($"/api/review-runs/{id}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
            await WaitForNodeAsync(client, id, 2, "publish");

            var second = pr.Read(p => p.Reviews.Count == 2 ? p.Reviews[1] : null).ShouldNotBeNull();
            var comment = second.Comments.ShouldHaveSingleItem("F1 keeps its round-1 thread");
            comment.Body.ShouldContain("The class is not disposable");
            comment.Line.ShouldBe(10, "line 15 already hosts F1's proxy thread");
            var findings = await FindingsAsync(client, id);
            findings.Keys.Order().ToList().ShouldBe(new List<string> { "F1", "F2" });
            findings["F1"].GetProperty("externalThreadUrl").GetString()!.ShouldEndWith("#discussion_r1", Case.Sensitive);
        });
    }

    private async Task WithProxyAnchorAsync(string mode, Func<HttpClient, Task> body)
    {
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        var capabilities = factory.Host.Capabilities;
        using var client = factory.CreateClient();
        try
        {
            policy.ProxyAnchor = mode;
            factory.Host.Capabilities = capabilities with { CanReadFiles = true };
            await body(client);
        }
        finally
        {
            policy.ProxyAnchor = "off";
            factory.Host.Capabilities = capabilities;
        }
    }
}
