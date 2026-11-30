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
    /// <summary>The repo with a simple-change rule (<c>Review:Policy:Repos</c>, GitHub #86).</summary>
    private const string DeploymentsRepo = "acme/deployments";

    private const string ValuesPath = "tenants/web/values.yaml";

    private static readonly ReviewSimpleChangeRule ImageBumpRule = new()
    {
        Id = "release-image-bump",
        Files = ["tenants/**/values.yaml"],
        AllowedKeys = ["image.tag", "**.image.tag"],
        ValuePattern = @"^\d+(\.\d+){1,3}$",
    };

    [Test]
    public async Task A_release_image_bump_skips_the_model_review_and_is_bot_approved()
    {
        const int number = 105;
        var pr = factory.Host.Open(number, "Bump web to 7.1.287", "dana", BaseSha, HeadSha,
            [new(ValuesPath, CodeHostFileStatus.Modified, 1, 1)],
            $"diff --git a/{ValuesPath} b/{ValuesPath}\n--- a/{ValuesPath}\n+++ b/{ValuesPath}\n@@ -2 +2 @@\n-  tag: 7.1.275\n+  tag: 7.1.287\n");
        factory.Host.FileContents[(BaseSha, ValuesPath)] = "image:\n  repository: registry/web\n  tag: 7.1.275\n";
        factory.Host.FileContents[(HeadSha, ValuesPath)] = "image:\n  repository: registry/web\n  tag: 7.1.287\n";
        using var client = factory.CreateClient();

        using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = DeploymentsRepo, prNumber = number });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;

        var run = await WaitForGateAsync(client, id, "MergeGate");
        Outcomes(run, 1).Take(5).ShouldBe(
        [
            ("intake", "Succeeded", null), ("delta", "Succeeded", "full"), ("simple-change", "Succeeded", "simple"),
            ("needs-human-approval", "Succeeded", "no"), ("bot-approve", "Succeeded", null),
        ]);
        Node(run, 1, "simple-change").GetProperty("summary").GetString()!
            .ShouldStartWith($"simple-change: release-image-bump (1 files; policy: Review:Policy:Repos:{DeploymentsRepo})");
        Reviewers(run, 1).ShouldBeEmpty("no model review");
        pr.Read(p => p.Approvals.ToList()).ShouldBe([HeadSha]);
        pr.Status("antiphon/review", HeadSha)!.Description.ShouldBe("Simple change (release-image-bump): no model review");
    }

    [Test]
    public async Task A_pre_release_image_tag_takes_the_normal_review()
    {
        const int number = 106;
        factory.Host.Open(number, "Bump web to a branch build", "dana", BaseSha, HeadSha,
            [new(ValuesPath, CodeHostFileStatus.Modified, 1, 1)],
            $"diff --git a/{ValuesPath} b/{ValuesPath}\n--- a/{ValuesPath}\n+++ b/{ValuesPath}\n@@ -1 +1 @@\n-  tag: 7.1.275\n+  tag: 7.1.287-rc.1\n");
        factory.Host.FileContents[(BaseSha, ValuesPath)] = "image:\n  tag: 7.1.275\n";
        factory.Host.FileContents[(HeadSha, ValuesPath)] = "image:\n  tag: 7.1.287-rc.1\n";
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        using var client = factory.CreateClient();

        using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = DeploymentsRepo, prNumber = number });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;

        var run = await WaitForGateAsync(client, id, "MergeGate");
        var simple = Node(run, 1, "simple-change");
        simple.GetProperty("outcome").GetString().ShouldBe("normal");
        simple.GetProperty("summary").GetString()!.ShouldContain("value '7.1.287-rc.1' does not match");
        Node(run, 1, "categorise").GetProperty("status").GetString().ShouldBe("Succeeded");
        Reviewers(run, 1).ShouldBe(["correctness"]);
    }
}
