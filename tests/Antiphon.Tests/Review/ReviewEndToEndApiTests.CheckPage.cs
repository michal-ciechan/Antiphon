using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Review;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>
    /// GitHub #213: on PostgreSQL, <c>GET /api/review-checks/{id}</c> loads, with and without a run, and its recent runs and rates read the
    /// run's select output (a jsonb column, matched by containment; a string match was <c>jsonb LIKE jsonb</c> and answered 500).
    /// </summary>
    [Test]
    public async Task The_check_page_loads_on_postgres_with_the_runs_that_selected_the_check()
    {
        const int number = 213;
        factory.Host.Open(number, "Check page on Postgres", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.1);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Released before the save", "The lease is released early."));
        using var client = factory.CreateClient();

        using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var id = Guid.Parse((await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!);
        await WaitForAsync(client, id.ToString(), "AwaitingFixes");

        ReviewCheckDetails.CandidateSelection("SEED-0001").ShouldBe("""{"candidates":[{"id":"SEED-0001"}]}""");
        using var withRun = await client.GetAsync($"/api/review-checks/SEED-0001?runId={id:D}");
        withRun.StatusCode.ShouldBe(HttpStatusCode.OK, await withRun.Content.ReadAsStringAsync());
        var detail = await withRun.Content.ReadFromJsonAsync<JsonElement>();
        detail.GetProperty("run").GetProperty("selected").GetBoolean().ShouldBeTrue();
        var recent = detail.GetProperty("recentRuns").EnumerateArray().Single(r => r.GetProperty("runId").GetGuid() == id);
        recent.GetProperty("selected").GetBoolean().ShouldBeTrue();
        recent.GetProperty("findings").GetInt32().ShouldBe(1);
        detail.GetProperty("stats").GetProperty("runsSelected").GetInt32().ShouldBeGreaterThanOrEqualTo(1);

        using var instance = await client.GetAsync("/api/review-checks/SEED-0001");
        instance.StatusCode.ShouldBe(HttpStatusCode.OK, await instance.Content.ReadAsStringAsync());
        (await instance.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("recentRuns").EnumerateArray()
            .Count(r => r.GetProperty("runId").GetGuid() == id).ShouldBe(1);
        using var other = await client.GetAsync("/api/review-checks/SEED-0002");
        other.StatusCode.ShouldBe(HttpStatusCode.OK, await other.Content.ReadAsStringAsync());
    }
}
