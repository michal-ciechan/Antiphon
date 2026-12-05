using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>
    /// GitHub #142 (the #141 case): one allowed key bump plus a whole-file LF to CRLF rewrite. The conventions node runs before
    /// simple-change, reports the flip, and the change is not simple: it takes the normal review, which posts the finding.
    /// </summary>
    [Test]
    public async Task A_whole_file_LF_to_CRLF_rewrite_beside_an_image_bump_is_a_convention_finding_and_not_simple()
    {
        const int number = 14201;
        var (baseSha, headSha) = ShasFor(number);
        factory.Host.Open(number, "Bump web to 7.1.287", "dana", baseSha, headSha,
            [new(ValuesPath, CodeHostFileStatus.Modified, 3, 3)],
            $"diff --git a/{ValuesPath} b/{ValuesPath}\n--- a/{ValuesPath}\n+++ b/{ValuesPath}\n@@ -1,3 +1,3 @@\n"
            + "-image:\n-  repository: registry/web\n-  tag: 7.1.275\n+image:\r\n+  repository: registry/web\r\n+  tag: 7.1.287\r\n");
        factory.Host.FileContents[(baseSha, ValuesPath)] = "image:\n  repository: registry/web\n  tag: 7.1.275\n";
        factory.Host.FileContents[(headSha, ValuesPath)] = "image:\r\n  repository: registry/web\r\n  tag: 7.1.287\r\n";
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        using var client = factory.CreateClient();

        using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = DeploymentsRepo, prNumber = number });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;

        var run = await WaitForNodeReachedAsync(client, id, 1, "await-fixes");
        Node(run, 1, "conventions").GetProperty("summary").GetString()!
            .ShouldStartWith("1 file-convention findings in 1 of 1 files: 1 line-endings");
        var simple = Node(run, 1, "simple-change");
        simple.GetProperty("outcome").GetString().ShouldBe("normal");
        simple.GetProperty("summary").GetString()!.ShouldStartWith(
            $"1 file-convention findings ({ValuesPath}: Line endings changed LF -> CRLF): the normal review");
        Reviewers(run, 1).ShouldBe(["correctness"], "the normal review ran");

        var findings = await FindingsAsync(client, id);
        var finding = findings.Values.Single(f => f.GetProperty("checkId").GetString() == "file-conventions/line-endings");
        finding.GetProperty("severity").GetString().ShouldBe("Minor", "the default FileConventions severity");
    }
}
