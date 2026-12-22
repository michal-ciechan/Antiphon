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
    /// <summary>
    /// GitHub #80: an overlay inserts AnalyseSarif on group -> packs; its diagnostic on a changed line is listed in the packs,
    /// posted as a finding with the rule as its check, and a model finding on the same line folds into it.
    /// </summary>
    [Test]
    public async Task An_overlaid_sarif_step_posts_analyzer_findings_and_folds_a_model_finding_on_the_same_line()
    {
        const int number = 142;
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Cancellation is not forwarded", "Pass ct on."));
        var root = Path.Combine(Path.GetTempPath(), "antiphon-sarif-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var sarifPath = Path.Combine(root, HeadSha + ".sarif");
        var overlayPath = Path.Combine(root, "overlay.yaml");
        await File.WriteAllTextAsync(sarifPath, ReviewSarifTests.Sarif);
        await File.WriteAllTextAsync(overlayPath, """
            extends: pr-review
            insert:
              - node: analyse
                between: "group -> packs"
                section: intake
                definition: { kind: code, run: AnalyseSarif, onFailure: continue, description: "Static analysis from SARIF." }
            """);
        var settings = factory.Services.GetRequiredService<IOptions<ReviewSettings>>().Value;
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        using var client = factory.CreateClient();
        try
        {
            settings.WorkflowOverlayPath = overlayPath;
            policy.Sarif = new ReviewSarifSettings { PathTemplate = Path.Combine(root, "{sha}.sarif") };
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            var run = await WaitForAsync(client, id, "AwaitingFixes");

            Node(run, 1, "analyse").GetProperty("summary").GetString()!.ShouldStartWith("1 static-analysis findings on changed lines");
            factory.Reviewer.Requests.Where(r => r.RunId.ToString() == id).ShouldAllBe(r => r.Pack.Contains("## Static analysis"));
            var finding = (await FindingsAsync(client, id)).Values.ShouldHaveSingleItem("the model finding on line 13 folds into the analyzer's");
            finding.GetProperty("checkId").GetString().ShouldBe("CA2016");
            pr.Read(p => p.Reviews.ShouldHaveSingleItem().Comments.ShouldHaveSingleItem().Line).ShouldBe(13);
        }
        finally
        {
            settings.WorkflowOverlayPath = null;
            policy.Sarif = null;
            File.Delete(sarifPath);
            File.Delete(overlayPath);
            Directory.Delete(root);
        }
    }

    /// <summary>
    /// GitHub #80: malformed SARIF (a non-numeric startLine) fails the overlaid AnalyseSarif node, and with
    /// <c>onFailure: continue</c> the walk goes on to post the model's finding instead of stalling.
    /// </summary>
    [Test]
    public async Task GH80_Malformed_sarif_fails_the_analyse_node_and_the_walk_continues()
    {
        const int number = 147;
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Cancellation is not forwarded", "Pass ct on."));
        var root = Path.Combine(Path.GetTempPath(), "antiphon-sarif-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var sarifPath = Path.Combine(root, HeadSha + ".sarif");
        var overlayPath = Path.Combine(root, "overlay.yaml");
        await File.WriteAllTextAsync(sarifPath, ReviewSarifTests.NonNumericStartLine);
        await File.WriteAllTextAsync(overlayPath, """
            extends: pr-review
            insert:
              - node: analyse
                between: "group -> packs"
                section: intake
                definition: { kind: code, run: AnalyseSarif, onFailure: continue, description: "Static analysis from SARIF." }
            """);
        var settings = factory.Services.GetRequiredService<IOptions<ReviewSettings>>().Value;
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        using var client = factory.CreateClient();
        try
        {
            settings.WorkflowOverlayPath = overlayPath;
            policy.Sarif = new ReviewSarifSettings { PathTemplate = Path.Combine(root, "{sha}.sarif") };
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            var run = await WaitForAsync(client, id, "AwaitingFixes");

            Node(run, 1, "analyse").GetProperty("status").GetString().ShouldBe("FailedContinued");
            factory.Reviewer.Requests.Where(r => r.RunId.ToString() == id).ShouldAllBe(r => !r.Pack.Contains("## Static analysis"));
            var finding = (await FindingsAsync(client, id)).Values.ShouldHaveSingleItem();
            finding.GetProperty("checkId").GetString().ShouldBe("SEED-0001");
            pr.Read(p => p.Reviews.ShouldHaveSingleItem().Comments.ShouldHaveSingleItem().Line).ShouldBe(13);
        }
        finally
        {
            settings.WorkflowOverlayPath = null;
            policy.Sarif = null;
            File.Delete(sarifPath);
            File.Delete(overlayPath);
            Directory.Delete(root);
        }
    }
}
