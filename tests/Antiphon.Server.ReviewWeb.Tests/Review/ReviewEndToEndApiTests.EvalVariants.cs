using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #165: named variants per eval run, labels on runs, the eval list, N-way comparison and imported runs, end to end.</summary>
public partial class ReviewEndToEndApiTests
{
    [Test]
    public async Task A_named_variant_applies_to_its_eval_runs_alone_which_are_labelled_listed_compared_with_an_import_and_trace_diffed()
    {
        const int number = 9905;
        factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Released before the save", "The lease is released early."));
        using var client = factory.CreateClient();
        using var root = new EvalRoot(EvalSettings);
        root.Write("variants", "lease", $"""
            host: GitHub
            repo: acme/widgets
            prNumber: {number}
            expect:
              mustFind:
                - file: src/Lease.cs
                  phrases: [released before the save]
                  minSeverity: major
            """);

        // The class shares one database, so another test's variant (the layer-candidate test's) may already be listed: this test checks
        // what it adds to the list, whatever order the class's tests ran in.
        async Task<List<string?>> VariantNamesAsync() => (await client.GetFromJsonAsync<JsonElement>("/api/review-evals/variants")).EnumerateArray()
            .Select(v => v.GetProperty("name").GetString()).ToList();
        var earlier = await VariantNamesAsync();
        earlier.ShouldNotContain("no-seed-0001");

        // A variant whose check set leaves SEED-0001 out: its runs cannot find the lease bug; the baseline's can.
        using (var created = await client.PostAsJsonAsync("/api/review-evals/variants",
                   new { name = "no-seed-0001", description = "without the lease check", checkIds = new[] { "SEED-0002", "SEED-0004", "SEED-0006" }, modelCache = "bypass" }))
        {
            created.StatusCode.ShouldBe(HttpStatusCode.OK, await created.Content.ReadAsStringAsync());
            (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("revision").GetInt32().ShouldBe(1);
        }
        using (var stale = await client.PutAsJsonAsync("/api/review-evals/variants/no-seed-0001",
                   new { checkIds = new[] { "SEED-0002" }, expectedRevision = 0 }))
            stale.StatusCode.ShouldBe(HttpStatusCode.Conflict, "a write over another revision is refused");
        using (var badChain = await client.PostAsJsonAsync("/api/review-evals/variants", new { name = "bad", decisionChain = "no-such-chain" }))
            badChain.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        (await VariantNamesAsync()).Except(earlier).ShouldBe(["no-seed-0001"]); // only the variant created here is new; the refused ones are not stored
        (await client.PostAsJsonAsync("/api/review-evals/runs", new { suite = "variants", variant = "nosuch" })).StatusCode
            .ShouldBe(HttpStatusCode.NotFound);

        using var baselineStart = await client.PostAsJsonAsync("/api/review-evals/runs", new { suite = "variants" });
        baselineStart.StatusCode.ShouldBe(HttpStatusCode.Accepted, await baselineStart.Content.ReadAsStringAsync());
        var baseline = await baselineStart.Content.ReadFromJsonAsync<JsonElement>();
        using var variantStart = await client.PostAsJsonAsync("/api/review-evals/runs", new { suite = "variants", variant = "no-seed-0001", repeats = 2 });
        variantStart.StatusCode.ShouldBe(HttpStatusCode.Accepted, await variantStart.Content.ReadAsStringAsync());
        var variant = await variantStart.Content.ReadFromJsonAsync<JsonElement>();
        var baselineId = baseline.GetProperty("evalId").GetString()!;
        var variantId = variant.GetProperty("evalId").GetString()!;
        variant.GetProperty("variant").GetString().ShouldBe("no-seed-0001");
        var variantRuns = variant.GetProperty("cases").EnumerateArray().Select(c => (Run: c.GetProperty("runId").GetString()!, Repeat: c.GetProperty("repeat").GetInt32())).ToList();
        variantRuns.Select(r => r.Repeat).ShouldBe([1, 2]);

        var baselineRun = await WaitForAsync(client, baseline.GetProperty("cases").EnumerateArray().Single().GetProperty("runId").GetString()!, "Closed");
        baselineRun.GetProperty("eval").GetProperty("variant").ValueKind.ShouldBe(JsonValueKind.Null);
        baselineRun.GetProperty("modelCache").ValueKind.ShouldBe(JsonValueKind.Null, "the variant's cache directive is its runs' alone");
        foreach (var (runId, repeat) in variantRuns)
        {
            var run = await WaitForAsync(client, runId, "Closed");
            var eval = run.GetProperty("eval");
            (eval.GetProperty("evalId").GetString(), eval.GetProperty("suite").GetString(), eval.GetProperty("case").GetString(),
                eval.GetProperty("variant").GetString(), eval.GetProperty("repeat").GetInt32()).ShouldBe((variantId, "variants", "lease", "no-seed-0001", repeat));
            run.GetProperty("modelCache").GetString().ShouldBe("bypass");
        }

        // Labels on the runs list (filters), the eval list, and each eval's score.
        var listed = await client.GetFromJsonAsync<JsonElement>("/api/review-runs?suite=variants&variant=no-seed-0001");
        listed.GetProperty("items").EnumerateArray().Select(r => r.GetProperty("id").GetString()).Order()
            .ShouldBe(variantRuns.Select(r => r.Run).Order());
        (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs?eval={baselineId}")).GetProperty("items").EnumerateArray().ShouldHaveSingleItem();
        var evals = (await client.GetFromJsonAsync<JsonElement>("/api/review-evals/runs?suite=variants")).EnumerateArray()
            .ToDictionary(e => e.GetProperty("evalId").GetString()!);
        evals.Keys.Order().ShouldBe(new[] { baselineId, variantId }.Order());
        (evals[variantId].GetProperty("variant").GetString(), evals[variantId].GetProperty("runs").GetInt32(), evals[variantId].GetProperty("runsDone").GetInt32(),
            evals[variantId].GetProperty("status").GetString()).ShouldBe(("no-seed-0001", 2, 2, "done"));
        evals[baselineId].GetProperty("passed").GetInt32().ShouldBe(1);
        evals[variantId].GetProperty("passed").GetInt32().ShouldBe(0, "the variant's check set has no lease check");
        (await client.GetFromJsonAsync<JsonElement>("/api/review-evals/runs?variant=no-seed-0001")).EnumerateArray().ShouldHaveSingleItem();

        // A run made elsewhere, imported as its eval artifact bundle, is scored beside them.
        var bundle = new
        {
            version = 1, evalId = "elsewhere01", suite = "variants",
            cases = new[]
            {
                new
                {
                    @case = "lease",
                    state = new
                    {
                        runId = Guid.NewGuid(), status = "Closed", categories = Array.Empty<string>(), selected = new[] { "SEED-0001" }, costUsd = 0.5m,
                        findings = new[] { new { key = "F1", file = "src/Lease.cs", line = 12, severity = "Major", title = "Released before the save", body = "", posted = true } },
                    },
                },
            },
        };
        using var imported = await client.PostAsJsonAsync("/api/review-evals/imports", new { bundle, variant = "engine-9", source = "replay engine 9" });
        imported.StatusCode.ShouldBe(HttpStatusCode.OK, await imported.Content.ReadAsStringAsync());
        var importedBody = await imported.Content.ReadFromJsonAsync<JsonElement>();
        var importId = importedBody.GetProperty("evalId").GetString()!;
        importedBody.GetProperty("score").GetProperty("passed").GetInt32().ShouldBe(1);
        (await client.GetFromJsonAsync<JsonElement>($"/api/review-evals/runs/{importId}")).GetProperty("recall").GetDouble().ShouldBe(1.0);
        (await client.GetFromJsonAsync<JsonElement>("/api/review-evals/runs?suite=variants")).EnumerateArray()
            .Single(e => e.GetProperty("evalId").GetString() == importId).GetProperty("status").GetString().ShouldBe("imported");

        // The N-way comparison: variants by case, repeats as mean and range, and each expectation's finding per eval.
        var comparison = await client.GetFromJsonAsync<JsonElement>($"/api/review-evals/compare?evals={baselineId},{variantId},{importId}");
        comparison.GetProperty("columns").EnumerateArray().Select(c => c.GetProperty("label").GetString())
            .ShouldBe([baselineId, "no-seed-0001", "engine-9"]);
        var cells = comparison.GetProperty("cases").EnumerateArray().Single().GetProperty("cells").EnumerateArray().ToList();
        cells.Select(c => c.GetProperty("recall").GetProperty("mean").GetDouble()).ShouldBe([1.0, 0.0, 1.0]);
        cells[1].GetProperty("recall").GetProperty("n").GetInt32().ShouldBe(2, "both repeats");
        var outcomes = comparison.GetProperty("cases").EnumerateArray().Single().GetProperty("expectations").EnumerateArray().Single()
            .GetProperty("outcomes").EnumerateArray().ToList();
        outcomes[0].GetProperty("hits").EnumerateArray().Single().GetProperty("findingKey").GetString().ShouldNotBeNullOrWhiteSpace();
        outcomes[1].GetProperty("hits").EnumerateArray().Select(h => h.GetProperty("passed").GetBoolean()).ShouldBe([false, false]);
        outcomes[2].GetProperty("hits").EnumerateArray().Single().GetProperty("findingKey").GetString().ShouldBe("F1");
        (await client.GetAsync($"/api/review-evals/compare?evals={baselineId}")).StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);

        // The trace diff beyond two runs: each eval's first run of the case, aligned; the import has no stored trace.
        var traces = await client.GetFromJsonAsync<JsonElement>($"/api/review-evals/compare/trace-diff?evals={baselineId},{variantId},{importId}");
        var traced = traces.GetProperty("cases").EnumerateArray().Single();
        traced.GetProperty("runIds").EnumerateArray().Select(r => r.ValueKind).ShouldBe([JsonValueKind.String, JsonValueKind.String, JsonValueKind.Null]);
        traced.GetProperty("diff").GetProperty("nodes").EnumerateArray().ShouldNotBeEmpty();

        // The eval labels in the run's trace.
        var trace = await client.GetStringAsync($"/api/review-runs/{variantRuns[1].Run}/trace");
        trace.ShouldContain("antiphon.eval.variant");
        trace.ShouldContain("no-seed-0001");

        using (var deleted = await client.DeleteAsync("/api/review-evals/variants/no-seed-0001"))
            deleted.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.GetAsync("/api/review-evals/variants/no-seed-0001")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }
}
