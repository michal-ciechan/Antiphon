using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>CARD-2214 (GitHub #94): the eval routes end to end, past the unit scorer.</summary>
public partial class ReviewEndToEndApiTests
{
    /// <summary>A fresh suite root under the temp folder, set as <c>Review:EvalSuitesPath</c> until disposed.</summary>
    private sealed class EvalRoot : IDisposable
    {
        private readonly ReviewSettings _settings;

        public EvalRoot(ReviewSettings settings)
        {
            _settings = settings;
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "antiphon-evals-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
            settings.EvalSuitesPath = Path;
        }

        public string Path { get; }

        public string Write(string suite, string name, string yaml)
        {
            var folder = System.IO.Path.Combine(Path, suite);
            Directory.CreateDirectory(folder);
            var file = System.IO.Path.Combine(folder, name + ".yaml");
            File.WriteAllText(file, yaml);
            return file;
        }

        public void Dispose()
        {
            _settings.EvalSuitesPath = null;
            if (Directory.Exists(Path))
                Directory.Delete(Path, recursive: true);
        }
    }

    private ReviewSettings EvalSettings => factory.Services.GetRequiredService<IOptions<ReviewSettings>>().Value;

    private static async Task<JsonElement> ScoreWhenSettledAsync(HttpClient client, string path)
    {
        var deadline = DateTime.UtcNow + StepTimeout;
        while (true)
        {
            var score = await client.GetFromJsonAsync<JsonElement>(path);
            if (score.GetProperty("pending").GetInt32() == 0 || DateTime.UtcNow > deadline)
                return score;
            await Task.Delay(200);
        }
    }

    [Test]
    public async Task An_eval_case_runs_on_its_pinned_revision_is_scored_on_categories_and_checks_and_diffs_against_a_baseline()
    {
        const int number = 9902;
        factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Released before the save", "The lease is released early."));
        using var client = factory.CreateClient();

        using var probe = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number, dryRun = true });
        probe.StatusCode.ShouldBe(HttpStatusCode.Created, await probe.Content.ReadAsStringAsync());
        var probeRun = await probe.Content.ReadFromJsonAsync<JsonElement>();
        var revision = probeRun.GetProperty("workflowRevisionId").GetString()!;
        await WaitForAsync(client, probeRun.GetProperty("id").GetString()!, "AwaitingFixes");

        using var root = new EvalRoot(EvalSettings);
        root.Write("pinned", "lease", $"""
            host: GitHub
            repo: acme/widgets
            prNumber: {number}
            workflowRevisionId: {revision}
            expect:
              mustFind:
                - file: src/Lease.cs
                  phrases: [released before the save]
                  minSeverity: major
              categories: [bugfix]
              selectIncludes: [SEED-0001]
              selectExcludes: [SEED-0003]
            """);

        using var started = await client.PostAsJsonAsync("/api/review-evals/runs", new { suite = "pinned" });
        started.StatusCode.ShouldBe(HttpStatusCode.Accepted, await started.Content.ReadAsStringAsync());
        var body = await started.Content.ReadFromJsonAsync<JsonElement>();
        var first = body.GetProperty("evalId").GetString()!;
        var runId = body.GetProperty("cases").EnumerateArray().Single().GetProperty("runId").GetString()!;
        var run = await WaitForAsync(client, runId, "AwaitingFixes");
        run.GetProperty("workflowRevisionId").GetString().ShouldBe(revision, "the case's pinned revision");

        var score = await ScoreWhenSettledAsync(client, $"/api/review-evals/runs/{first}");
        var only = score.GetProperty("cases").EnumerateArray().Single();
        var checks = only.GetProperty("checks").EnumerateArray()
            .ToDictionary(c => c.GetProperty("expectation").GetString()!, c => (c.GetProperty("passed").GetBoolean(), c.GetProperty("detail").GetString()));
        checks.Keys.ShouldBe(["must find src/Lease.cs \"released before the save\"", "category bugfix", "select includes SEED-0001", "select excludes SEED-0003"],
            ignoreOrder: true);
        checks.Values.ShouldAllBe(c => c.Item1, only.ToString());

        // The same case again, with the reviewer now finding nothing: the must-find is a regression against the first eval.
        factory.Reviewer.Reset();
        using var again = await client.PostAsJsonAsync("/api/review-evals/runs", new { suite = "pinned" });
        again.StatusCode.ShouldBe(HttpStatusCode.Accepted, await again.Content.ReadAsStringAsync());
        var secondBody = await again.Content.ReadFromJsonAsync<JsonElement>();
        var second = secondBody.GetProperty("evalId").GetString()!;

        var diffed = await ScoreWhenSettledAsync(client, $"/api/review-evals/runs/{second}?baseline={first}");
        diffed.GetProperty("baselineEvalId").GetString().ShouldBe(first);
        var diff = diffed.GetProperty("diff").EnumerateArray().ShouldHaveSingleItem();
        diff.GetProperty("case").GetString().ShouldBe("lease");
        diff.GetProperty("regressions").EnumerateArray().Select(r => r.GetString()).ShouldBe(["must find src/Lease.cs \"released before the save\""]);
        (await client.GetFromJsonAsync<JsonElement>($"/api/review-evals/runs/{second}")).GetProperty("diff").ValueKind.ShouldBe(JsonValueKind.Null,
            "no baseline, no diff");
    }

    [Test]
    public async Task Importing_a_run_writes_a_case_refuses_a_run_with_nothing_to_learn_an_existing_case_and_a_bad_name()
    {
        const int number = 9903;
        factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Released before the save", "The lease is released early."));
        using var client = factory.CreateClient();
        using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number, dryRun = true });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        await WaitForAsync(client, id, "AwaitingFixes");
        using var root = new EvalRoot(EvalSettings);
        const string route = "/api/review-evals/suites/imported/import";

        using (var nothing = await client.PostAsJsonAsync(route, new { runId = id, @case = "lease" }))
        {
            nothing.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity, "an open finding is not a labelled outcome");
            (await nothing.Content.ReadAsStringAsync()).ShouldContain("runId");
        }

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var runGuid = Guid.Parse(id);
            (await db.ReviewFindings.Where(f => f.RunId == runGuid).ExecuteUpdateAsync(s => s.SetProperty(f => f.Status, ReviewFindingStatus.Fixed)))
                .ShouldBe(1);
        }

        using (var imported = await client.PostAsJsonAsync(route, new { runId = id, @case = "lease" }))
        {
            imported.StatusCode.ShouldBe(HttpStatusCode.OK, await imported.Content.ReadAsStringAsync());
            var body = await imported.Content.ReadFromJsonAsync<JsonElement>();
            (body.GetProperty("suite").GetString(), body.GetProperty("case").GetString(), body.GetProperty("mustFind").GetInt32()).ShouldBe(("imported", "lease", 1));
        }

        var file = Path.Combine(root.Path, "imported", "lease.yaml");
        var written = await File.ReadAllTextAsync(file);
        written.ShouldContain("src/Lease.cs");
        written.ShouldContain($"prNumber: {number}");

        await File.WriteAllTextAsync(file, "edited by hand\n");
        using (var exists = await client.PostAsJsonAsync(route, new { runId = id, @case = "lease" }))
        {
            exists.StatusCode.ShouldBe(HttpStatusCode.Conflict);
            (await exists.Content.ReadAsStringAsync()).ShouldContain("review_eval_case_exists");
        }

        (await File.ReadAllTextAsync(file)).ShouldBe("edited by hand\n", "a refused import leaves the case alone");
        using (var replaced = await client.PostAsJsonAsync(route, new { runId = id, @case = "lease", overwrite = true }))
            replaced.StatusCode.ShouldBe(HttpStatusCode.OK, await replaced.Content.ReadAsStringAsync());
        (await File.ReadAllTextAsync(file)).ShouldBe(written);

        foreach (var bad in new[] { "../escape", "has space", new string('x', 60) })
        {
            using var refused = await client.PostAsJsonAsync(route, new { runId = id, @case = bad });
            refused.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity, bad);
        }

        Directory.GetFiles(Path.Combine(root.Path, "imported")).Select(Path.GetFileName).ShouldBe(["lease.yaml"]);
    }

    [Test]
    public async Task Eval_routes_refuse_an_unknown_suite_or_eval_an_empty_suite_a_bad_pin_and_a_misspelt_minSeverity()
    {
        factory.Host.Open(9904, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        using var client = factory.CreateClient();
        using var root = new EvalRoot(EvalSettings);
        Directory.CreateDirectory(Path.Combine(root.Path, "empty"));
        root.Write("badpin", "pinned", $"host: GitHub\nrepo: acme/widgets\nprNumber: 9904\nworkflowRevisionId: {Guid.NewGuid()}\n");
        root.Write("typo", "sev", "host: GitHub\nrepo: acme/widgets\nprNumber: 9904\nexpect:\n  mustFind:\n    - file: src/Lease.cs\n      minSeverity: majr\n");

        using (var missing = await client.PostAsJsonAsync("/api/review-evals/runs", new { suite = "nosuch" }))
            missing.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        using (var empty = await client.PostAsJsonAsync("/api/review-evals/runs", new { suite = "empty" }))
            empty.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        using (var slug = await client.PostAsJsonAsync("/api/review-evals/runs", new { suite = "../x" }))
            slug.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        using (var pinned = await client.PostAsJsonAsync("/api/review-evals/runs", new { suite = "badpin" }))
            pinned.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity, "the case's pin reaches intake, which refuses an unknown revision");
        (await client.GetAsync("/api/review-evals/runs/000000000000")).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        using var typo = await client.PostAsJsonAsync("/api/review-evals/runs", new { suite = "typo" });
        var text = await typo.Content.ReadAsStringAsync();
        typo.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity, text);
        var errors = JsonDocument.Parse(text).RootElement.GetProperty("errors");
        errors.TryGetProperty("sev.expect.mustFind[0].minSeverity", out var field).ShouldBeTrue(text);
        field.EnumerateArray().Single().GetString()!.ShouldContain("majr");
        (await client.GetFromJsonAsync<JsonElement>("/api/review-runs?repo=acme/widgets")).GetProperty("items").EnumerateArray()
            .Any(r => r.GetProperty("subject").GetProperty("prNumber").ValueKind == JsonValueKind.Number
                && r.GetProperty("subject").GetProperty("prNumber").GetInt32() == 9904).ShouldBeFalse("a refused suite starts no run");
    }
}
