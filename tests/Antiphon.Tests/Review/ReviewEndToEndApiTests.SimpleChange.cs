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

    /// <summary>
    /// SHAs of their own for PR <paramref name="number"/>: the scripted host keys file contents by (sha, path) only, so PRs
    /// that shared SHAs would read each other's files.
    /// </summary>
    private static (string Base, string Head) ShasFor(int number) =>
        ($"{number:D4}".PadRight(40, 'a'), $"{number:D4}".PadRight(40, 'b'));

    [Test]
    public async Task A_release_image_bump_skips_the_model_review_and_is_bot_approved()
    {
        const int number = 105;
        var (baseSha, headSha) = ShasFor(number);
        var pr = factory.Host.Open(number, "Bump web to 7.1.287", "dana", baseSha, headSha,
            [new(ValuesPath, CodeHostFileStatus.Modified, 1, 1)],
            $"diff --git a/{ValuesPath} b/{ValuesPath}\n--- a/{ValuesPath}\n+++ b/{ValuesPath}\n@@ -2 +2 @@\n-  tag: 7.1.275\n+  tag: 7.1.287\n");
        factory.Host.FileContents[(baseSha, ValuesPath)] = "image:\n  repository: registry/web\n  tag: 7.1.275\n";
        factory.Host.FileContents[(headSha, ValuesPath)] = "image:\n  repository: registry/web\n  tag: 7.1.287\n";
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
        pr.Read(p => p.Approvals.ToList()).ShouldBe([headSha]);
        pr.Status("antiphon/review", headSha)!.Description.ShouldBe("Simple change (release-image-bump): no model review");
    }

    [Test]
    public async Task A_pre_release_image_tag_takes_the_normal_review()
    {
        const int number = 106;
        var (baseSha, headSha) = ShasFor(number);
        factory.Host.Open(number, "Bump web to a branch build", "dana", baseSha, headSha,
            [new(ValuesPath, CodeHostFileStatus.Modified, 1, 1)],
            $"diff --git a/{ValuesPath} b/{ValuesPath}\n--- a/{ValuesPath}\n+++ b/{ValuesPath}\n@@ -1 +1 @@\n-  tag: 7.1.275\n+  tag: 7.1.287-rc.1\n");
        factory.Host.FileContents[(baseSha, ValuesPath)] = "image:\n  tag: 7.1.275\n";
        factory.Host.FileContents[(headSha, ValuesPath)] = "image:\n  tag: 7.1.287-rc.1\n";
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

    /// <summary>A repo whose simple-change rule is the image bump and whose every PR is large (<c>LargeSizes: [XS]</c>).</summary>
    private const string LargeDeploymentsRepo = "acme/deployments-large";

    private static string BumpDiff(string path, string from, string to) =>
        $"diff --git a/{path} b/{path}\n--- a/{path}\n+++ b/{path}\n@@ -1,2 +1,2 @@\n image:\n-  tag: {from}\n+  tag: {to}\n";

    private async Task<string> StartAsync(HttpClient client, string repo, int number)
    {
        using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo, prNumber = number });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        return (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
    }

    [Test]
    public async Task A_simple_change_still_needs_a_person_when_an_approval_rule_fires()
    {
        const int number = 117;
        var (baseSha, headSha) = ShasFor(number);
        var pr = factory.Host.Open(number, "Bump web to 7.1.287", "dana", baseSha, headSha,
            [new(ValuesPath, CodeHostFileStatus.Modified, 1, 1)], BumpDiff(ValuesPath, "7.1.275", "7.1.287"));
        factory.Host.FileContents[(baseSha, ValuesPath)] = "image:\n  tag: 7.1.275\n";
        factory.Host.FileContents[(headSha, ValuesPath)] = "image:\n  tag: 7.1.287\n";
        using var client = factory.CreateClient();

        var run = await WaitForGateAsync(client, await StartAsync(client, LargeDeploymentsRepo, number), "ApprovalGate");

        Outcomes(run, 1).Take(4).ShouldBe(
        [
            ("intake", "Succeeded", null), ("delta", "Succeeded", "full"), ("simple-change", "Succeeded", "simple"),
            ("needs-human-approval", "Succeeded", "yes"),
        ]);
        OpenGate(run, "ApprovalGate").GetProperty("reasons").EnumerateArray().Select(r => r.GetString())
            .ShouldContain("the PR is large (size XS, LargeSizes)");
        Reviewers(run, 1).ShouldBeEmpty("simple: no model review, but the approval rules still apply");
        pr.Read(p => p.Approvals.Count).ShouldBe(0);
    }

    [Test]
    public async Task A_file_the_code_host_cannot_read_takes_the_normal_review()
    {
        const int number = 118;
        const string apiValues = "tenants/api/values.yaml";
        var (baseSha, headSha) = ShasFor(number);
        factory.Host.Open(number, "Bump api and web to 7.1.287", "dana", baseSha, headSha,
            [new(apiValues, CodeHostFileStatus.Modified, 1, 1), new(ValuesPath, CodeHostFileStatus.Modified, 1, 1)],
            BumpDiff(apiValues, "7.1.275", "7.1.287") + BumpDiff(ValuesPath, "7.1.275", "7.1.287"));
        factory.Host.FileContents[(baseSha, apiValues)] = "image:\n  tag: 7.1.275\n";
        factory.Host.FileContents[(headSha, apiValues)] = "image:\n  tag: 7.1.287\n";
        factory.Host.FileContents[(baseSha, ValuesPath)] = "image:\n  tag: 7.1.275\n";
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        using var client = factory.CreateClient();

        var run = await WaitForGateAsync(client, await StartAsync(client, DeploymentsRepo, number), "MergeGate");

        var simple = Node(run, 1, "simple-change");
        simple.GetProperty("outcome").GetString().ShouldBe("normal", "the readable file alone would be simple");
        simple.GetProperty("summary").GetString()!.ShouldStartWith($"{ValuesPath} could not be read");
        Reviewers(run, 1).ShouldBe(["correctness"]);
    }

    [Test]
    public async Task A_renamed_values_file_takes_the_normal_review()
    {
        const int number = 119;
        const string oldPath = "tenants/www/values.yaml";
        var (baseSha, headSha) = ShasFor(number);
        factory.Host.Open(number, "Rename the web tenant", "dana", baseSha, headSha,
            [new(ValuesPath, CodeHostFileStatus.Renamed, 1, 1, oldPath)], BumpDiff(ValuesPath, "7.1.275", "7.1.287"));
        factory.Host.FileContents[(baseSha, ValuesPath)] = "image:\n  tag: 7.1.275\n";
        factory.Host.FileContents[(headSha, ValuesPath)] = "image:\n  tag: 7.1.287\n";
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        using var client = factory.CreateClient();

        var run = await WaitForGateAsync(client, await StartAsync(client, DeploymentsRepo, number), "MergeGate");

        var simple = Node(run, 1, "simple-change");
        simple.GetProperty("outcome").GetString().ShouldBe("normal");
        simple.GetProperty("summary").GetString()!.ShouldContain("added, deleted or renamed");
    }

    [Test]
    public async Task Open_findings_from_an_earlier_round_send_a_simple_change_to_the_normal_review()
    {
        const int number = 120;
        var (baseSha, headSha) = ShasFor(number);
        var fixedHead = $"{number:D4}".PadRight(40, 'c');
        var pr = factory.Host.Open(number, "Bump web to a branch build", "dana", baseSha, headSha,
            [new(ValuesPath, CodeHostFileStatus.Modified, 1, 1)], BumpDiff(ValuesPath, "7.1.275", "7.1.287-rc.1"));
        factory.Host.FileContents[(baseSha, ValuesPath)] = "image:\n  tag: 7.1.275\n";
        factory.Host.FileContents[(headSha, ValuesPath)] = "image:\n  tag: 7.1.287-rc.1\n";
        factory.Host.FileContents[(fixedHead, ValuesPath)] = "image:\n  tag: 7.1.287\n";
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.9, ValuesPath, "tag: 7.1.287-rc.1", "A branch build is deployed", "Deploy a release tag."));
        using var client = factory.CreateClient();
        var id = await StartAsync(client, DeploymentsRepo, number);
        var run = await WaitForAsync(client, id, "AwaitingFixes");
        Node(run, 1, "simple-change").GetProperty("outcome").GetString().ShouldBe("normal");

        // The author pushes a release tag: on its own a simple change, but F1 is still open (still present) when the step runs.
        factory.Decisions.Yes("still_present_f1", 0.9);
        pr.Push(fixedHead, [new(ValuesPath, CodeHostFileStatus.Modified, 1, 1)], BumpDiff(ValuesPath, "7.1.287-rc.1", "7.1.287"));
        (await client.PostAsync($"/api/review-runs/{id}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        run = await WaitForNodeAsync(client, id, 2, "await-fixes");

        var simple = Node(run, 2, "simple-change");
        simple.GetProperty("outcome").GetString().ShouldBe("normal");
        simple.GetProperty("summary").GetString()!.ShouldStartWith("1 findings are open from an earlier round");
        Node(run, 2, "categorise").GetProperty("status").GetString().ShouldBe("Succeeded");
        pr.Read(p => p.Approvals.Count).ShouldBe(0);
    }

    /// <summary>Waits until iteration <paramref name="iteration"/> has reached <paramref name="nodeId"/> (any status).</summary>
    private static async Task<JsonElement> WaitForNodeAsync(HttpClient client, string id, int iteration, string nodeId)
    {
        var deadline = DateTime.UtcNow + StepTimeout;
        while (true)
        {
            var run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
            if (run.GetProperty("nodes").EnumerateArray().Any(n => n.GetProperty("iteration").GetInt32() == iteration
                    && n.GetProperty("nodeId").GetString() == nodeId && n.GetProperty("itemKey").ValueKind == JsonValueKind.Null))
                return run;
            if (run.GetProperty("status").GetString() == "Failed")
                throw new InvalidOperationException($"Run {id} failed while waiting for {nodeId} in iteration {iteration}: {Failure(run)}");
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"Run {id} did not reach {nodeId} in iteration {iteration} within {StepTimeout}: {run}");
            await Task.Delay(100);
        }
    }
}
