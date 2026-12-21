using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>The repo whose image-bump rule requires a human on a pre-release tag (GitHub #99).</summary>
    private const string StrictDeploymentsRepo = "acme/deployments-strict";

    private static readonly ReviewSimpleChangeRule StrictImageBumpRule = new()
    {
        Id = "release-image-bump",
        Files = ["tenants/**/values.yaml"],
        AllowedKeys = ["image.tag", "**.image.tag"],
        ValuePattern = @"^\d+(\.\d+){1,3}$",
        OnPatternMismatch = "human",
    };

    [Test]
    public async Task A_pre_release_tag_under_OnPatternMismatch_human_is_reviewed_and_needs_a_person_by_rule()
    {
        const int number = 111;
        var (baseSha, headSha) = ShasFor(number);
        factory.Host.Open(number, "Bump web to a branch build", "dana", baseSha, headSha,
            [new(ValuesPath, CodeHostFileStatus.Modified, 1, 1)],
            $"diff --git a/{ValuesPath} b/{ValuesPath}\n--- a/{ValuesPath}\n+++ b/{ValuesPath}\n@@ -1 +1 @@\n-  tag: 7.1.275\n+  tag: 7.1.287-feature-x\n");
        factory.Host.FileContents[(baseSha, ValuesPath)] = "image:\n  tag: 7.1.275\n";
        factory.Host.FileContents[(headSha, ValuesPath)] = "image:\n  tag: 7.1.287-feature-x\n";
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        using var client = factory.CreateClient();

        using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = StrictDeploymentsRepo, prNumber = number });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;

        var run = await WaitForGateAsync(client, id, "ApprovalGate");
        Node(run, 1, "simple-change").GetProperty("outcome").GetString().ShouldBe("normal");
        Reviewers(run, 1).ShouldBe(["correctness"], "the PR still gets the normal review for findings");
        Node(run, 1, "needs-human-approval").GetProperty("outcome").GetString().ShouldBe("yes");
        OpenGate(run, "ApprovalGate").GetProperty("reasons").EnumerateArray().Select(r => r.GetString()).ShouldContain(
            $"simple-change release-image-bump: value '7.1.287-feature-x' of image.tag in {ValuesPath} does not match {StrictImageBumpRule.ValuePattern} (OnPatternMismatch: human)");
    }

    [Test]
    public async Task A_release_tag_under_OnPatternMismatch_human_is_still_simple_and_bot_approved()
    {
        // CARD-2214 (GitHub #99 item 4): the strict rule only adds a person for a refused value; a release value stays simple.
        const int number = 9901;
        var (baseSha, headSha) = ShasFor(number);
        var pr = factory.Host.Open(number, "Bump web to 7.1.287", "dana", baseSha, headSha,
            [new(ValuesPath, CodeHostFileStatus.Modified, 1, 1)],
            $"diff --git a/{ValuesPath} b/{ValuesPath}\n--- a/{ValuesPath}\n+++ b/{ValuesPath}\n@@ -1 +1 @@\n-  tag: 7.1.275\n+  tag: 7.1.287\n");
        factory.Host.FileContents[(baseSha, ValuesPath)] = "image:\n  tag: 7.1.275\n";
        factory.Host.FileContents[(headSha, ValuesPath)] = "image:\n  tag: 7.1.287\n";
        using var client = factory.CreateClient();

        using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = StrictDeploymentsRepo, prNumber = number });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;

        var run = await WaitForGateAsync(client, id, "MergeGate");
        Node(run, 1, "simple-change").GetProperty("outcome").GetString().ShouldBe("simple");
        Node(run, 1, "needs-human-approval").GetProperty("outcome").GetString().ShouldBe("no");
        Reviewers(run, 1).ShouldBeEmpty("no model review");
        pr.Read(p => p.Approvals.ToList()).ShouldBe([headSha]);
    }
}
