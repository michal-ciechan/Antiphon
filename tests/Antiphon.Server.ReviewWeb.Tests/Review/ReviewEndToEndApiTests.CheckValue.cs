using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>
    /// GitHub #358: after a real round, <c>GET /api/review-stats/checks</c> reports the round's selected checks with their share of the
    /// reviewer groups' calls, the group rows, and the finding a check raised; a bad team is refused.
    /// </summary>
    [Test]
    public async Task C358_the_checks_report_carries_a_rounds_selection_groups_spend_and_findings()
    {
        const int number = 358;
        factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.2);
        Applies(seed0001: 0.9, seed0002: 0.6, seed0004: 0.8, seed0006: 0.7);
        factory.Reviewer.Script(number, 1, MixedGroup,
            new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, "The lock is released before the flush completes",
                "The release runs while the save's flush is still pending."));
        using var client = factory.CreateClient();

        using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        await WaitForAsync(client, id, "AwaitingFixes");

        var since = DateTime.UtcNow.AddHours(-1).ToString("O");
        var until = DateTime.UtcNow.AddMinutes(5).ToString("O");
        using var response = await client.GetAsync($"/api/review-stats/checks?repo=acme/widgets&since={Uri.EscapeDataString(since)}&until={Uri.EscapeDataString(until)}");
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var report = await response.Content.ReadFromJsonAsync<JsonElement>();
        report.GetProperty("runs").GetInt32().ShouldBeGreaterThanOrEqualTo(1);
        var checks = report.GetProperty("checks").EnumerateArray().ToDictionary(c => c.GetProperty("checkId").GetString()!, c => c);
        checks.ShouldContainKey("SEED-0004");
        var seed4 = checks["SEED-0004"];
        seed4.GetProperty("roundsSelected").GetInt32().ShouldBeGreaterThanOrEqualTo(1);
        seed4.GetProperty("reviewerCalls").GetDouble().ShouldBeGreaterThan(0, "its share of the mixed group's call");
        seed4.GetProperty("raised").GetInt32().ShouldBeGreaterThanOrEqualTo(1);
        report.GetProperty("groups").EnumerateArray().Select(g => g.GetProperty("key").GetString()).ShouldContain(MixedGroup);

        using var bad = await client.GetAsync("/api/review-stats/checks?team=not-a-team");
        bad.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }
}
