using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    private const string ShadowBundleSha = "2102102102102102102102102102102102102102";

    /// <summary>
    /// GitHub #210: a shadow check (an org layer's checks.patch.yaml sets SEED-0004 to shadow) is selected and reviewed by a reviewer
    /// of its own. Its major finding is recorded on the run apart from the real review, and nothing counts it. The round is clean:
    /// no review is posted, the run is bot-approved, and the run has no findings.
    /// </summary>
    [Test]
    public async Task A_shadow_check_is_reviewed_apart_and_its_finding_is_recorded_but_never_posted_or_counted()
    {
        const int number = 2101;
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.9, seed0006: 0.2);
        factory.Reviewer.Answer = request => request.GroupKey.StartsWith(ReviewGroup.ShadowPrefix, StringComparison.Ordinal)
            ? [new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, "The lock is released before the flush completes",
                "The release runs while the save's flush is still pending.")]
            : null;
        var restore = UseShadowBundle();
        using var client = factory.CreateClient();
        try
        {
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            var run = await WaitForGateAsync(client, id, "MergeGate");

            var select = Node(run, 1, "select").GetProperty("summary").GetString()!;
            select.ShouldContain("1 selected: SEED-0001 (seed)");
            select.ShouldContain("Shadow: 1 candidates, 1 selected: SEED-0004 (reviewed in shadow, never posted)");
            var reviewers = Reviewers(run, 1);
            reviewers.Count.ShouldBe(2);
            reviewers.ShouldContain("correctness");
            var shadowGroup = reviewers.Single(r => r.StartsWith(ReviewGroup.ShadowPrefix, StringComparison.Ordinal));
            factory.Reviewer.Requests.Single(r => r.RunId.ToString() == id && r.GroupKey == shadowGroup).AssignedChecks.ShouldBe(["SEED-0004"]);
            factory.Reviewer.Requests.Single(r => r.RunId.ToString() == id && r.GroupKey == "correctness").Pack.ShouldNotContain("SEED-0004",
                Case.Sensitive, "the real reviewer's pack never names the shadow check");
            Node(run, 1, "collate").GetProperty("summary").GetString()!.ShouldContain("Shadow: 1 findings from 1 shadow reviewers");

            var shadow = run.GetProperty("shadowFindings").EnumerateArray().ShouldHaveSingleItem();
            (shadow.GetProperty("checkId").GetString(), shadow.GetProperty("severity").GetString(), shadow.GetProperty("filePath").GetString(),
                shadow.GetProperty("line").GetInt32(), shadow.GetProperty("group").GetString()).ShouldBe(("SEED-0004", "major", "src/Lease.cs", 13, shadowGroup));
            var row = run.GetProperty("shadowChecks").EnumerateArray().ShouldHaveSingleItem();
            (row.GetProperty("checkId").GetString(), row.GetProperty("status").GetString()).ShouldBe(("SEED-0004", "finding"));

            (await FindingsAsync(client, id)).ShouldBeEmpty("a shadow finding is never a finding of the run");
            run.GetProperty("openFindings").GetInt32().ShouldBe(0);
            run.GetProperty("needsHumanApproval").GetBoolean().ShouldBeFalse();
            pr.Read(p => p.Reviews.Count).ShouldBe(0, "a shadow finding is never posted: the round is clean");
            pr.Read(p => p.Approvals.ToList()).ShouldBe([HeadSha], "a shadow finding never blocks bot approval");
            pr.Status("antiphon/review", HeadSha)!.Description.ShouldBe("No findings above the bar");
        }
        finally
        {
            restore();
        }
    }

    /// <summary>GitHub #210: a repo's <c>ShadowChecks: false</c> turns shadow checks off: they are not selected or reviewed.</summary>
    [Test]
    public async Task A_repo_with_ShadowChecks_off_does_not_review_shadow_checks()
    {
        const int number = 2102;
        const string repo = "acme/noshadow";
        factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.9, seed0006: 0.2);
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        var restore = UseShadowBundle();
        using var client = factory.CreateClient();
        try
        {
            policy.Repos[repo] = new() { ShadowChecks = false };
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo, prNumber = number });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            var run = await WaitForGateAsync(client, id, "MergeGate");

            Reviewers(run, 1).ShouldBe(["correctness"]);
            Node(run, 1, "select").GetProperty("summary").GetString()!.ShouldNotContain("Shadow:");
            run.GetProperty("shadowFindings").GetArrayLength().ShouldBe(0);
        }
        finally
        {
            policy.Repos.Remove(repo);
            restore();
        }
    }

    /// <summary>
    /// GitHub #210: <c>enableChecks</c> on a dry run makes a shadow check active for that run alone: it is reviewed with the real review
    /// and its finding is a finding of the run. Without <c>dryRun: true</c> the request is refused.
    /// </summary>
    [Test]
    public async Task EnableChecks_on_a_dry_run_reviews_a_shadow_check_as_active_and_a_live_run_is_refused()
    {
        const int number = 2103;
        factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.9, seed0006: 0.2);
        factory.Reviewer.Answer = request => request.AssignedChecks.Contains("SEED-0004")
            ? [new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, "The lock is released before the flush completes",
                "The release runs while the save's flush is still pending.")]
            : null;
        var restore = UseShadowBundle();
        using var client = factory.CreateClient();
        try
        {
            using var refused = await client.PostAsJsonAsync("/api/review-runs",
                new { host = "GitHub", repo = "acme/widgets", prNumber = number, enableChecks = new[] { "SEED-0004" } });
            refused.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity, await refused.Content.ReadAsStringAsync());
            (await refused.Content.ReadAsStringAsync()).ShouldContain("enableChecks needs dryRun: true");

            using var created = await client.PostAsJsonAsync("/api/review-runs",
                new { host = "GitHub", repo = "acme/widgets", prNumber = number, dryRun = true, enableChecks = new[] { "SEED-0004", "NOPE-1" } });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            var run = await WaitForAsync(client, id, "Closed");

            var select = Node(run, 1, "select").GetProperty("summary").GetString()!;
            select.ShouldContain("run enables SEED-0004 (was shadow)");
            select.ShouldContain("SEED-0004 (seed)");
            select.ShouldNotContain("Shadow:");
            Reviewers(run, 1).ShouldAllBe(r => !r.StartsWith(ReviewGroup.ShadowPrefix, StringComparison.Ordinal));
            run.GetProperty("shadowFindings").GetArrayLength().ShouldBe(0);
            (await FindingsAsync(client, id)).Values.ShouldHaveSingleItem().GetProperty("checkId").GetString().ShouldBe("SEED-0004");
        }
        finally
        {
            restore();
        }
    }

    /// <summary>An org layer whose checks.patch.yaml puts SEED-0004 in shadow; returns the restore action.</summary>
    private Action UseShadowBundle()
    {
        factory.Host.FileContents[(ShadowBundleSha, "company/checks.patch.yaml")] = "change:\n  SEED-0004: { status: shadow }\n";
        var settings = factory.Services.GetRequiredService<IOptions<ReviewSettings>>().Value;
        var capabilities = factory.Host.Capabilities;
        factory.Host.Capabilities = capabilities with { CanReadFiles = true };
        settings.Layers = new ReviewLayerSettings
        {
            Org = new ReviewBundleSourceSettings { Repo = "acme/review-config", Path = "company", Sha = ShadowBundleSha },
        };
        return () =>
        {
            settings.Layers = new ReviewLayerSettings();
            factory.Host.Capabilities = capabilities;
        };
    }
}
