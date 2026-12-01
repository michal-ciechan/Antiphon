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
    /// <summary>GitHub #94: a suite replays as dry runs, posts nothing, and scores against its expectations.</summary>
    [Test]
    public async Task An_eval_suite_replays_its_cases_as_dry_runs_and_scores_them()
    {
        const int number = 118;
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Released before the save", "The lease is released early."));
        var root = Path.Combine(Path.GetTempPath(), "antiphon-evals-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "core"));
        await File.WriteAllTextAsync(Path.Combine(root, "core", "lease-release.yaml"), $"""
            host: GitHub
            repo: acme/widgets
            prNumber: {number}
            expect:
              mustFind:
                - file: src/Lease.cs
                  phrases: [released before the save]
                  minSeverity: major
              mustNotPost:
                - phrases: [naming]
              maxPosted: 3
            """);
        var settings = factory.Services.GetRequiredService<IOptions<ReviewSettings>>().Value;
        using var client = factory.CreateClient();
        try
        {
            settings.EvalSuitesPath = root;
            (await client.GetFromJsonAsync<JsonElement>("/api/review-evals/suites")).EnumerateArray().ShouldHaveSingleItem()
                .GetProperty("cases").EnumerateArray().Single().GetString().ShouldBe("lease-release");

            using var started = await client.PostAsJsonAsync("/api/review-evals/runs", new { suite = "core" });
            started.StatusCode.ShouldBe(HttpStatusCode.Accepted, await started.Content.ReadAsStringAsync());
            var body = await started.Content.ReadFromJsonAsync<JsonElement>();
            var evalId = body.GetProperty("evalId").GetString()!;
            var runId = body.GetProperty("cases").EnumerateArray().Single().GetProperty("runId").GetString()!;
            var run = await WaitForAsync(client, runId, "AwaitingFixes");
            run.GetProperty("dryRun").GetBoolean().ShouldBeTrue();
            pr.Read(p => p.Reviews.Count).ShouldBe(0, "an eval posts nothing");

            var score = await client.GetFromJsonAsync<JsonElement>($"/api/review-evals/runs/{evalId}");
            var only = score.GetProperty("cases").EnumerateArray().Single();
            only.GetProperty("state").GetString().ShouldBe("scored");
            only.GetProperty("passed").GetBoolean().ShouldBeTrue(only.ToString());
            score.GetProperty("recall").GetDouble().ShouldBe(1.0);
            score.GetProperty("passed").GetInt32().ShouldBe(1);
        }
        finally
        {
            settings.EvalSuitesPath = null;
            var file = Path.Combine(root, "core", "lease-release.yaml");
            if (File.Exists(file))
                File.Delete(file);
            Directory.Delete(Path.Combine(root, "core"));
            Directory.Delete(root);
        }
    }
}
