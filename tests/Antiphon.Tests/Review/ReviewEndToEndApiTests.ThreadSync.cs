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
    /// GitHub #64: Refresh reads the PR's review threads: a reply on Antiphon's thread becomes a finding event and its
    /// resolved state accepts the finding; another reviewer's thread is imported once as an external finding.
    /// </summary>
    [Test]
    public async Task Refresh_syncs_replies_resolved_state_and_other_reviewers_threads()
    {
        const int number = 122;
        factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Released before the save", "The lease is released early."));
        using var client = factory.CreateClient();
        using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        await WaitForAsync(client, id, "AwaitingFixes");
        var mine = (await FindingsAsync(client, id))["F1"].GetProperty("externalThreadUrl").GetString();
        mine.ShouldNotBeNull();

        var now = DateTime.UtcNow;
        factory.Host.Threads[number] =
        [
            new CodeHostReviewThread("T1", IsResolved: true, IsOutdated: false, "src/Lease.cs", 13,
            [
                new CodeHostThreadComment("c1", "antiphon-bot", "**F1** Released before the save", now.AddMinutes(-5), null),
                new CodeHostThreadComment("901", "dana", "Fixed in abc1234.", now.AddMinutes(-2), null),
            ]),
            new CodeHostReviewThread("T2", IsResolved: false, IsOutdated: false, "src/Lease.cs", 12,
            [
                new CodeHostThreadComment("902", "erin", "The save has no timeout.\nIt can hang.", now.AddMinutes(-1), "https://github.example/c/902"),
            ]),
        ];

        for (var pass = 0; pass < 2; pass++)
            (await client.PostAsync($"/api/review-runs/{id}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);

        var run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
        run.GetProperty("foundByOthers").GetInt32().ShouldBe(1);
        var findings = await FindingsAsync(client, id);
        findings.Count.ShouldBe(2, "the second refresh imports nothing new");
        findings["F1"].GetProperty("status").GetString().ShouldBe("Accepted");
        findings["F1"].GetProperty("events").EnumerateArray().Count(e => e.GetProperty("text").GetString()!.StartsWith("Fixed in abc1234.")).ShouldBe(1);
        var external = findings.Values.Single(f => f.GetProperty("key").GetString() != "F1");
        external.GetProperty("checkId").GetString().ShouldBe("external:erin");
        external.GetProperty("title").GetString().ShouldBe("The save has no timeout.");
        external.GetProperty("status").GetString().ShouldBe("Open");
    }
}
