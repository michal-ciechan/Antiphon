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
    /// GitHub #65: a PR merged after an unreviewed push still gets its open findings checked against the final head: a
    /// finding whose line is gone is Fixed with a bot event, one still there stays open, and the run records the report.
    /// </summary>
    [Test]
    public async Task A_merge_after_an_unreviewed_push_checks_open_findings_against_the_final_head()
    {
        const int number = 123;
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Released before the save", "The lease is released early."),
            new ScriptedFinding("SEED-0006", "major", 0.9, "tests/LeaseTests.cs", TestsAnchor, "The test class has no test", "Add a test."));
        var capabilities = factory.Host.Capabilities;
        using var client = factory.CreateClient();
        try
        {
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            await WaitForAsync(client, id, "AwaitingFixes");
            (await FindingsAsync(client, id)).Count.ShouldBe(2);

            factory.Host.Capabilities = capabilities with { CanReadFiles = true };
            factory.Host.FileContents[(FixedHeadSha, "src/Lease.cs")] = "namespace Leasing;\n\nawait _db.SaveChangesAsync(ct);\n_lock.Release();\n";
            factory.Host.FileContents[(FixedHeadSha, "tests/LeaseTests.cs")] = "namespace Leasing;\n\npublic class LeaseTests { }\n";
            pr.Push(FixedHeadSha, [new("src/Lease.cs", CodeHostFileStatus.Modified, 1, 1)], FixDiff);
            pr.Merge();
            (await client.PostAsync($"/api/review-runs/{id}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);

            var run = await WaitForAsync(client, id, "Merged");
            var findings = await FindingsAsync(client, id);
            var fixedOne = findings.Values.Single(f => f.GetProperty("filePath").GetString() == "src/Lease.cs");
            fixedOne.GetProperty("status").GetString().ShouldBe("Fixed");
            fixedOne.GetProperty("events").EnumerateArray().ShouldContain(e => e.GetProperty("action").GetString() == "Fixed"
                && e.GetProperty("text").GetString()!.StartsWith("Fixed in ccccccc"));
            findings.Values.Single(f => f.GetProperty("filePath").GetString() == "tests/LeaseTests.cs").GetProperty("status").GetString().ShouldBe("Open");
            var report = run.GetProperty("nodes").EnumerateArray().Single(n => n.GetProperty("nodeId").GetString() == "review-run-finish");
            var summary = report.GetProperty("summary").GetString()!;
            summary.ShouldStartWith("Merged at ccccccc; the head moved after the last review");
            summary.ShouldContain("1 fixed, 1 still open, 0 outdated");
            summary.ShouldContain("tests/LeaseTests.cs:3");
        }
        finally
        {
            factory.Host.Capabilities = capabilities;
        }
    }
}
