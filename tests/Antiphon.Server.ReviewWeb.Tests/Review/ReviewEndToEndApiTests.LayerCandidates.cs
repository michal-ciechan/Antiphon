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
    private const string CandidatePinSha = "1651165116511651165116511651165116511651";
    private const string CandidateNextSha = "1652165216521652165216521652165216521652";

    /// <summary>
    /// GitHub #165 follow-up: a layer bundle at a ref as an eval variant kind. One call stores a variant pointing the org layer at another commit
    /// of its bundle repo and replays the golden set twice, at the current pin and with the candidate; the candidate's runs read the bundle at its
    /// commit (marked a candidate in their stamp), and the verdict shows the golden must-find the candidate's check patch drops.
    /// </summary>
    [Test]
    public async Task A_layer_bundle_at_a_commit_is_replayed_on_the_golden_set_against_the_current_pin_and_its_regression_is_reported()
    {
        const int number = 1651;
        factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Host.FileContents[(CandidatePinSha, "company/prompts/reviewer.md")] = "Org layer rule at the pin.";
        factory.Host.FileContents[(CandidateNextSha, "company/prompts/reviewer.md")] = "Org layer rule at the candidate.";
        factory.Host.FileContents[(CandidateNextSha, "company/checks.patch.yaml")] = "disable: [SEED-0001]\n";
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Released before the save", "The lease is released early."));
        var settings = factory.Services.GetRequiredService<IOptions<ReviewSettings>>().Value;
        var capabilities = factory.Host.Capabilities;
        using var client = factory.CreateClient();
        using var root = new EvalRoot(EvalSettings);
        root.Write("golden", "lease", $"""
            host: GitHub
            repo: acme/widgets
            prNumber: {number}
            expect:
              mustFind:
                - file: src/Lease.cs
                  phrases: [released before the save]
                  minSeverity: major
            """);
        try
        {
            factory.Host.Capabilities = capabilities with { CanReadFiles = true };
            settings.Layers = new ReviewLayerSettings
            {
                Org = new ReviewBundleSourceSettings { Repo = "acme/review-config", Path = "company", Sha = CandidatePinSha },
            };

            using (var refused = await client.PostAsJsonAsync("/api/review-evals/layer-candidates", new { layer = "repo", @ref = "feature/x" }))
                refused.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity, "the repo layer is the case's own base SHA");

            using var started = await client.PostAsJsonAsync("/api/review-evals/layer-candidates", new { layer = "org", sha = CandidateNextSha });
            started.StatusCode.ShouldBe(HttpStatusCode.Accepted, await started.Content.ReadAsStringAsync());
            var body = await started.Content.ReadFromJsonAsync<JsonElement>();
            (body.GetProperty("variant").GetString(), body.GetProperty("suite").GetString()).ShouldBe(("layer-org-165216521652", "golden"));
            var baselineId = body.GetProperty("baselineEvalId").GetString()!;
            var candidateId = body.GetProperty("candidateEvalId").GetString()!;
            body.GetProperty("compare").GetString().ShouldBe($"/api/review-evals/compare?evals={baselineId},{candidateId}");
            (await client.GetFromJsonAsync<JsonElement>("/api/review-evals/variants/layer-org-165216521652")).GetProperty("bundles")
                .EnumerateArray().ShouldHaveSingleItem().GetProperty("sha").GetString().ShouldBe(CandidateNextSha);

            var verdict = await ScoreWhenSettledAsync(client, body.GetProperty("result").GetString()!);
            verdict.GetProperty("pending").GetInt32().ShouldBe(0);
            verdict.GetProperty("decision").GetString().ShouldBe("regressed", verdict.ToString());
            verdict.GetProperty("reasons").EnumerateArray().ShouldHaveSingleItem().GetString()!
                .ShouldStartWith("The case lease regresses: must find src/Lease.cs");
            var markdown = verdict.GetProperty("markdown").GetString()!;
            markdown.ShouldContain($"| current pin | `{baselineId}` | 1/1 |");
            markdown.ShouldContain($"| candidate (variant layer-org-165216521652) | `{candidateId}` | 0/1 |");

            // The candidate's run read the org bundle at the candidate commit, marked a candidate; the baseline's at the pin.
            var candidateRun = (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs?eval={candidateId}")).GetProperty("items").EnumerateArray().ShouldHaveSingleItem();
            var run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{candidateRun.GetProperty("id").GetString()}");
            var bundle = run.GetProperty("configBundles").GetProperty("bundles").EnumerateArray().ShouldHaveSingleItem();
            (bundle.GetProperty("sha").GetString(), bundle.GetProperty("candidate").GetBoolean()).ShouldBe((CandidateNextSha, true));

            using var noBaseline = await client.GetAsync($"/api/review-evals/layer-candidates/{candidateId}");
            noBaseline.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        }
        finally
        {
            settings.Layers = new ReviewLayerSettings();
            factory.Host.Capabilities = capabilities;
            // The class shares one database: leave no variant behind for the other tests' variant lists.
            using var _ = await client.DeleteAsync("/api/review-evals/variants/layer-org-165216521652");
        }
    }
}
