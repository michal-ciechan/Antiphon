using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Review.Checks;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    private static string RepoShadowCheck(string id, string status) => $"""
        ---
        id: {id}
        title: Lease order {id}
        severity: major
        status: {status}
        triggers:
          globs: ["src/**"]
        ---
        # @model: Check
        The lease is released only after the save completes.
        """;

    /// <summary>
    /// GitHub #366: a check only the repo defines, in shadow. A live run reads it as shadow; a newer dry run forces it on with
    /// <c>enableChecks</c>, as an A/B eval variant does. The check page without a run reads the definition from the live run (status
    /// shadow, <c>configRunKind: live</c>), lists only the live run and counts the dry run apart (<c>evalRuns</c>). A check only a dry run
    /// used is read from that dry run, and the page says so (<c>configRunKind: dry-run</c>), with no live runs or selections.
    /// </summary>
    [Test]
    public async Task The_check_page_reads_a_layer_check_from_the_newest_live_run_and_counts_eval_and_dry_runs_apart()
    {
        const int number = 36601;
        const int dryOnly = 36602;
        const string check = "lease-order-366";
        const string dryCheck = "lease-dry-366";
        var (baseSha, headSha) = ShasFor(number);
        var (dryBase, dryHead) = ShasFor(dryOnly);
        factory.Host.Open(number, "Release the lease after the save", "dana", baseSha, headSha, Files, Diff);
        factory.Host.Open(dryOnly, "Release the lease after the save, again", "dana", dryBase, dryHead, Files, Diff);
        factory.Host.FileContents[(baseSha, $"{ReviewCheckCatalogue.RepoChecksDirectory}/{check}.md")] = RepoShadowCheck(check, "shadow");
        factory.Host.FileContents[(dryBase, $"{ReviewCheckCatalogue.RepoChecksDirectory}/{dryCheck}.md")] = RepoShadowCheck(dryCheck, "shadow");
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.1);
        var capabilities = factory.Host.Capabilities;
        using var client = factory.CreateClient();
        try
        {
            factory.Host.Capabilities = capabilities with { CanReadFiles = true };
            var live = await StartAsync(client, "acme/check-366", number);
            await WaitForGateAsync(client, live, "MergeGate");
            var dry = await StartDryAsync("acme/check-366", number, check);
            var dryRun = await StartDryAsync("acme/check-366-dry", dryOnly, dryCheck);

            var page = await CheckPageAsync(check);
            page.GetProperty("from").GetString().ShouldBe("run");
            page.GetProperty("configRunId").GetString().ShouldBe(live, "the newer dry run forced the check on; the live run is the instance's");
            page.GetProperty("configRunKind").GetString().ShouldBe("live");
            page.GetProperty("status").GetString().ShouldBe("shadow");
            page.GetProperty("recentRuns").EnumerateArray().Select(r => r.GetProperty("runId").GetString()).ShouldBe([live]);
            var stats = page.GetProperty("stats");
            stats.GetProperty("evalRuns").GetInt32().ShouldBe(1);
            stats.GetProperty("runsSelected").GetInt32().ShouldBe(0, "the dry run's forced selection is not counted");

            var withDryRun = await CheckPageAsync(check, dry);
            withDryRun.GetProperty("configRunId").GetString().ShouldBe(dry);
            withDryRun.GetProperty("configRunKind").GetString().ShouldBe("dry-run");
            withDryRun.GetProperty("status").GetString().ShouldBe("active", "the dry run's own configuration, as asked");
            withDryRun.GetProperty("recentRuns").EnumerateArray().Select(r => r.GetProperty("runId").GetString()).ShouldBe([live]);

            var onlyDry = await CheckPageAsync(dryCheck);
            onlyDry.GetProperty("configRunId").GetString().ShouldBe(dryRun);
            onlyDry.GetProperty("configRunKind").GetString().ShouldBe("dry-run");
            onlyDry.GetProperty("status").GetString().ShouldBe("active");
            onlyDry.GetProperty("recentRuns").GetArrayLength().ShouldBe(0);
            onlyDry.GetProperty("stats").GetProperty("evalRuns").GetInt32().ShouldBe(1);
            onlyDry.GetProperty("stats").GetProperty("runsSelected").GetInt32().ShouldBe(0);
        }
        finally
        {
            factory.Host.Capabilities = capabilities;
        }

        async Task<string> StartDryAsync(string repo, int pr, string enable)
        {
            using var created = await client.PostAsJsonAsync("/api/review-runs",
                new { host = "GitHub", repo, prNumber = pr, dryRun = true, newRun = true, enableChecks = new[] { enable } });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            await WaitForAsync(client, id, "Closed");
            return id;
        }

        async Task<JsonElement> CheckPageAsync(string id, string? runId = null)
        {
            using var response = await client.GetAsync($"/api/review-checks/{id}" + (runId is null ? "" : $"?runId={runId}"));
            response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }
    }
}
