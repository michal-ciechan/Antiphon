using System.Net;
using System.Net.Http.Json;
using Antiphon.Checkpoints;
using Antiphon.Messaging.Client;
using Antiphon.Messaging.Client.Testing;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Shouldly;

namespace Antiphon.Tests.Review;

[Category("Integration")]
[ClassDataSource<ReviewPackComparisonTests.Factory>(Shared = SharedType.PerClass)]
public sealed class ReviewPackComparisonTests(ReviewPackComparisonTests.Factory factory)
{
    private const string Suite = "golden";
    private const string Source = "src/Lease.cs";
    private const string EvalRoute = "/api/review-evals";

    [Test]
    public async Task Golden_suite_replays_both_pack_modes_and_reports_the_effect_of_unchanged_evidence()
    {
        var root = Path.Combine(RepoPaths.FindRoot(AppContext.BaseDirectory), "tests", "Antiphon.Tests",
            "Review", "Fixtures", "PackComparison");
        using var client = factory.CreateClient();
        factory.Services.GetRequiredService<IOptions<ReviewSettings>>().Value.EvalSuitesPath = root;
        factory.Host.Capabilities = factory.Host.Capabilities with { CanReadFiles = true };
        factory.Decisions.Categorise(externalContract: 0.1).Yes("applies_seed_0001", 0.9);
        foreach (var id in new[] { "0002", "0003", "0004", "0005", "0006", "0007" })
            factory.Decisions.Yes($"applies_seed_{id}", 0.05);

        var cases = ReviewEvals.Load(root, Suite);
        foreach (var fixture in cases)
        {
            var diff = await File.ReadAllTextAsync(Path.Combine(root, Suite, fixture.Name + ".diff"));
            factory.Host.Open(fixture.PrNumber!.Value, fixture.Name, "fixture", fixture.BaseSha!, fixture.HeadSha!,
                [new(Source, CodeHostFileStatus.Modified, 1, 1)], diff);
        }

        var related = cases.Single(c => c.Name == "related-lease");
        var visible = cases.Single(c => c.Name == "visible-lease");
        factory.Host.FileContents[(related.HeadSha!, Source)] = "class Lease\n{\n    void Finish() { Save(); }\n}";
        factory.Host.FileContents[(related.HeadSha!, "lib/Caller.cs")] =
            "class Caller { void CallerWaitsForLease() { Finish(); } }";
        // The fake reviewer answers from the pack it received, independently of the mode setting.
        factory.Reviewer.BeforeRun = (request, _) =>
        {
            if (request.PrNumber == related.PrNumber && request.Pack.Contains("CallerWaitsForLease", StringComparison.Ordinal))
                Answer(request, "void Finish() { Save(); }", "Caller waits for the lease");
            if (request.PrNumber == visible.PrNumber && request.Pack.Contains("while (true)", StringComparison.Ordinal))
                Answer(request, "void Finish() { while (true) { } }", "Lease is never released");
            return Task.CompletedTask;
        };

        var packSettings = factory.Services.GetRequiredService<IOptions<ReviewContextSelectionSettings>>().Value.Packs;
        packSettings.Mode = ReviewPackContextMode.Diff;
        var shared = await RunAndExportAsync(client, cases.Count);
        packSettings.Mode = ReviewPackContextMode.UnitsPerCheck;
        var perCheck = await RunAndExportAsync(client, cases.Count);

        var request = new ReviewEvalPackComparisonRequest(shared, perCheck);
        using var response = await client.PostAsJsonAsync(EvalRoute + "/compare-packs", request, ReviewWalk.Json);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var report = (await response.Content.ReadFromJsonAsync<ReviewEvalPackComparison>(ReviewWalk.Json)).ShouldNotBeNull();
        (report.Suite, report.SharedEvalId, report.UnitsPerCheckEvalId).ShouldBe((Suite, shared.EvalId, perCheck.EvalId));
        report.Cases.Select(c => c.Case).ShouldBe(["clean-lease", "related-lease", "visible-lease"]);
        (report.Shared.Recall, report.UnitsPerCheck.Recall).ShouldBe((0.5, 1.0));
        (report.Shared.Precision, report.UnitsPerCheck.Precision).ShouldBe((1.0, 1.0));
        var improved = report.Cases.Single(c => c.Case == related.Name);
        var finding = improved.ExpectedFindings.Single();
        finding.SharedFindingKey.ShouldBeNull();
        finding.UnitsPerCheckFindingKey.ShouldBe(improved.UnitsPerCheck.Findings.Single().Key);
        improved.Shared.Packs.Single().EstimatedTokens.ShouldNotBe(improved.UnitsPerCheck.Packs.Single().EstimatedTokens);
        report.Shared.PackCount.ShouldBe(3);
        report.UnitsPerCheck.EstimatedPackTokens.ShouldBe(report.Cases.Sum(c => c.UnitsPerCheck.Metrics.EstimatedPackTokens));
        report.UnitsPerCheck.InputTokens.ShouldBeGreaterThan(0);
        report.UnitsPerCheck.OutputTokens.ShouldBeGreaterThan(0);
        report.UnitsPerCheck.CostUsd.ShouldBeGreaterThan(0);

        using var incomplete = await client.PostAsJsonAsync(EvalRoute + "/compare-packs",
            request with { Shared = shared with { Cases = [] } }, ReviewWalk.Json);
        incomplete.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);

        void Answer(ReviewAgentRequest review, string anchor, string title) =>
            factory.Reviewer.Script(review.PrNumber!.Value, review.Round, review.GroupKey,
                new ScriptedFinding("SEED-0001", "major", 0.9, Source, anchor, title, title + "."));
    }

    private static async Task<ReviewEvalArtifactBundle> RunAndExportAsync(HttpClient client, int count)
    {
        using var started = await client.PostAsJsonAsync(EvalRoute + "/runs", new { suite = Suite, modelCache = "bypass" });
        started.StatusCode.ShouldBe(HttpStatusCode.Accepted, await started.Content.ReadAsStringAsync());
        var eval = (await started.Content.ReadFromJsonAsync<ReviewEvalStarted>()).ShouldNotBeNull();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        while (true)
        {
            using var response = await client.GetAsync($"{EvalRoute}/runs/{eval.EvalId}/artifacts", timeout.Token);
            if (response.IsSuccessStatusCode)
            {
                var bundle = (await response.Content.ReadFromJsonAsync<ReviewEvalArtifactBundle>(ReviewWalk.Json, timeout.Token)).ShouldNotBeNull();
                if (bundle.Cases.Count == count)
                    return bundle;
            }
            else
                response.StatusCode.ShouldBe(HttpStatusCode.NotFound, await response.Content.ReadAsStringAsync(timeout.Token));
            await Task.Delay(100, timeout.Token);
        }
    }

    public sealed class Factory : ReviewEndToEndApiTests.Factory
    {
        protected override void ApplyTestOverrides(IServiceCollection services)
        {
            base.ApplyTestOverrides(services);
            var messaging = new FakeAntiphonMessagingClient();
            services.RemoveAll<IAntiphonMessagingProducer>();
            services.RemoveAll<IAntiphonMessagingConsumer>();
            services.AddSingleton<IAntiphonMessagingProducer>(messaging);
            services.AddSingleton<IAntiphonMessagingConsumer>(messaging);
            services.PostConfigure<ReviewArtifactSettings>(settings =>
            {
                settings.Path = Path.Combine(Path.GetDirectoryName(OperatorTokenPath)!, "review-artifacts");
                settings.ExcludePullRequestText = false;
            });
        }
    }
}
