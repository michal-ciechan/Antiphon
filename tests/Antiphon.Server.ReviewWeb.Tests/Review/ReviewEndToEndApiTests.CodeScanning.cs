using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>
    /// GitHub #80 follow-up: with no SARIF file, the step reads the host's code scanning analysis for the head; with Placement
    /// summary its finding is listed in the summary, not inline; a note-level rule is reported as a configuration gap.
    /// </summary>
    [Test]
    public async Task Code_scanning_sarif_is_used_listed_in_the_summary_and_note_rules_are_configuration_gaps()
    {
        const int number = 126;
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Host.CodeScanning[HeadSha] = ReviewSarifTests.Sarif;
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.1, seed0002: 0.1, seed0004: 0.1, seed0006: 0.1);
        var root = Path.Combine(Path.GetTempPath(), "antiphon-codescan-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var overlayPath = Path.Combine(root, "overlay.yaml");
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
            policy.Sarif = new ReviewSarifSettings { CodeScanning = true, Placement = "summary" };
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            var run = await WaitForAsync(client, id, "AwaitingFixes");

            var analyse = Node(run, 1, "analyse").GetProperty("summary").GetString()!;
            analyse.ShouldContain("from code scanning at bbbbbbb");
            analyse.ShouldContain("CA1869: dotnet_diagnostic.CA1869.severity = warning in .editorconfig");
            var review = pr.Read(p => p.Reviews.ShouldHaveSingleItem());
            review.Comments.ShouldBeEmpty("Placement summary keeps analyzer findings out of inline comments");
            review.Body.ShouldContain("CA2016");
        }
        finally
        {
            settings.WorkflowOverlayPath = null;
            policy.Sarif = null;
            File.Delete(overlayPath);
            Directory.Delete(root);
        }
    }
}
