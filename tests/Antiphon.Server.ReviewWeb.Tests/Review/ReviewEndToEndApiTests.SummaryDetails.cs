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
    /// <summary>GitHub #92: with SummaryOnlyDetails, a major outside the diff reaches the PR in full, saying why it is not inline.</summary>
    [Test]
    public async Task A_major_outside_the_diff_is_posted_in_full_in_the_summary()
    {
        using var restored = OutOfDiffMode("block");
        const int number = 114;
        const string anchor = "public Lease(IDbContext db)";
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Host.FileContents[(HeadSha, "src/Lease.cs")] = "namespace Leasing;\n\npublic sealed class Lease\n{\n    " + anchor + "\n    {\n    }\n}\n";
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", anchor, "The constructor never takes the lock",
                "The lease is usable before it holds the lock.\nTake it in the constructor."));
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        var capabilities = factory.Host.Capabilities;
        using var client = factory.CreateClient();
        var details = policy.SummaryOnlyDetails;
        try
        {
            policy.SummaryOnlyDetails = true;
            factory.Host.Capabilities = capabilities with { CanReadFiles = true };
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            await WaitForAsync(client, id, "AwaitingFixes");

            var review = pr.Read(p => p.Reviews.ShouldHaveSingleItem());
            review.Comments.ShouldBeEmpty("off-diff and ProxyAnchor is off");
            review.Body.ShouldContain("- F1 major · `src/Lease.cs:5`: The constructor never takes the lock");
            review.Body.ShouldContain("<details><summary>Not inline: `src/Lease.cs:5` is outside this PR's diff</summary>");
            review.Body.ShouldContain("  The lease is usable before it holds the lock.");
        }
        finally
        {
            policy.SummaryOnlyDetails = details;
            factory.Host.Capabilities = capabilities;
        }
    }

    /// <summary>GitHub #92: a major in a file the PR does not touch is posted in full in the summary too.</summary>
    [Test]
    public async Task A_major_in_a_file_the_pr_does_not_touch_is_posted_in_full_in_the_summary()
    {
        using var restored = OutOfDiffMode("block");
        const int number = 2360;
        const string anchor = "public static int Count;";
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Host.FileContents[(HeadSha, "src/Other.cs")] = "namespace Leasing;\n\npublic static class Other\n{\n    " + anchor + "\n}\n";
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Other.cs", anchor, "The counter is shared without a lock",
                "Two leases race on Count."));
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        var capabilities = factory.Host.Capabilities;
        var details = policy.SummaryOnlyDetails;
        using var client = factory.CreateClient();
        try
        {
            policy.SummaryOnlyDetails = true;
            factory.Host.Capabilities = capabilities with { CanReadFiles = true };
            var id = await StartAsync(client, "acme/widgets", number);
            await WaitForAsync(client, id, "AwaitingFixes");

            var review = pr.Read(p => p.Reviews.ShouldHaveSingleItem());
            review.Comments.ShouldBeEmpty("the file is not in the PR and ProxyAnchor is off");
            review.Body.ShouldContain("- F1 major · `src/Other.cs:5`: The counter is shared without a lock");
            review.Body.ShouldContain("<details><summary>Not inline: `src/Other.cs:5` is outside this PR's diff</summary>");
            review.Body.ShouldContain("  Two leases race on Count.");
        }
        finally
        {
            policy.SummaryOnlyDetails = details;
            factory.Host.Capabilities = capabilities;
        }
    }

    /// <summary>
    /// GitHub #193: a minor at an added line that the verifier rated worth 0.40 (below WorthSummaryBelow 0.50) is in the summary
    /// for its worth, and the summary says so, not "outside this PR's diff".
    /// </summary>
    [Test]
    public async Task An_in_diff_minor_the_worth_rule_demoted_names_the_worth_in_the_summary()
    {
        var review = await WorthDemotedAsync(2370, worthDemotedInline: false);
        review.Comments.ShouldBeEmpty("the worth rule lists it in the summary only");
        review.Body.ShouldContain("- F1 minor · `src/Lease.cs:13`: The release can run twice");
        review.Body.ShouldContain("<details><summary>Not inline: the verifier rated it worth 0.40, below 0.50</summary>");
        review.Body.ShouldNotContain("outside this PR's diff");
    }

    /// <summary>GitHub #193: with WorthDemotedInline, the same finding is posted inline, as advice, and not in the summary.</summary>
    [Test]
    public async Task With_worth_demoted_inline_an_in_diff_minor_the_worth_rule_demoted_is_posted_inline_as_advice()
    {
        var review = await WorthDemotedAsync(2371, worthDemotedInline: true);
        var comment = review.Comments.ShouldHaveSingleItem();
        comment.Line.ShouldBe(13);
        comment.Body.ShouldContain("_Advice: the verifier rated it worth 0.40, below 0.50._");
        review.Body.ShouldNotContain("Listed here only");
    }

    private async Task<Antiphon.Server.Application.Interfaces.CodeHostReview> WorthDemotedAsync(int number, bool worthDemotedInline)
    {
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "minor", 0.9, "src/Lease.cs", LeaseAnchor, "The release can run twice", "A second release throws."));
        factory.Completions.Probability = name => name.StartsWith("worth_", StringComparison.Ordinal) ? 0.4 : 0.9;
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        var (details, inline) = (policy.SummaryOnlyDetails, policy.WorthDemotedInline);
        using var client = factory.CreateClient();
        try
        {
            policy.SummaryOnlyDetails = true;
            policy.WorthDemotedInline = worthDemotedInline;
            var id = await StartAsync(client, "acme/widgets", number);
            await WaitForAsync(client, id, "AwaitingFixes");
            return pr.Read(p => p.Reviews.ShouldHaveSingleItem());
        }
        finally
        {
            (policy.SummaryOnlyDetails, policy.WorthDemotedInline) = (details, inline);
            factory.Completions.Probability = _ => 0.9;
        }
    }

    /// <summary>
    /// GitHub #267: with WorthAdviceBelow 0.30, a major whose facts hold but that the verifier rated worth 0.10 (a stated design choice)
    /// is listed as advice: in the summary, flagged worth-advice, not blocking, so the round is clean and the bot approves; the run
    /// counts it in openAdvice, apart from its open problems.
    /// </summary>
    [Test]
    public async Task C267_a_major_below_the_worth_advice_floor_is_advice_that_does_not_block_and_is_counted_apart()
    {
        const int number = 2372;
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", LeaseAnchor, "The release can run twice", "A second release throws."));
        factory.Completions.Probability = name => name.StartsWith("worth_", StringComparison.Ordinal) ? 0.1 : 0.9;
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        var (details, floor) = (policy.SummaryOnlyDetails, policy.WorthAdviceBelow);
        using var client = factory.CreateClient();
        try
        {
            policy.SummaryOnlyDetails = true;
            policy.WorthAdviceBelow = 0.3;
            var id = await StartAsync(client, "acme/widgets", number);
            var run = await WaitForGateAsync(client, id, "MergeGate");

            var finding = (await FindingsAsync(client, id))["F1"];
            finding.GetProperty("status").GetString().ShouldBe("Open");
            finding.GetProperty("flags").EnumerateArray().Select(f => f.GetString()).ShouldContain("worth-advice");
            (run.GetProperty("openFindings").GetInt32(), run.GetProperty("openBlockers").GetInt32(), run.GetProperty("openAdvice").GetInt32(),
                run.GetProperty("openBelowBar").GetInt32()).ShouldBe((1, 0, 1, 0));
            pr.Read(p => p.Approvals.ToList()).ShouldBe([HeadSha], "advice never blocks bot approval");
            var review = pr.Read(p => p.Reviews.ShouldHaveSingleItem());
            review.Comments.ShouldBeEmpty("advice is placed like a demoted minor: the summary");
            review.Body.ShouldContain("<details><summary>Not inline: the verifier rated it worth 0.10, below 0.30</summary>");
        }
        finally
        {
            (policy.SummaryOnlyDetails, policy.WorthAdviceBelow) = (details, floor);
            factory.Completions.Probability = _ => 0.9;
        }
    }
}
