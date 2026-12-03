using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>GitHub #79: a finding the verifier disproved is listed with its probability, and exported.</summary>
    [Test]
    public async Task A_disproved_finding_is_listed_as_dropped_with_the_verifier_probability_and_exported()
    {
        const int number = 109;
        factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.85, "src/Lease.cs", LeaseAnchor, "The release can run twice",
                "A second release throws."));
        factory.Completions.Probability = name => name.StartsWith("facts_", StringComparison.Ordinal) ? 0.1 : 0.9;
        using var client = factory.CreateClient();
        try
        {
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            await WaitForGateAsync(client, id, "MergeGate");

            var dropped = (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/findings/dropped"))
                .GetProperty("items").EnumerateArray().ToList();
            var item = dropped.ShouldHaveSingleItem();
            item.GetProperty("stage").GetString().ShouldBe("verify");
            item.GetProperty("checkId").GetString().ShouldBe("SEED-0001");
            item.GetProperty("title").GetString().ShouldBe("The release can run twice");
            item.GetProperty("severity").GetString().ShouldBe("major");
            item.GetProperty("confidence").GetDouble().ShouldBe(0.85);
            item.GetProperty("verifierProbability").GetDouble().ShouldBe(0.1);
            var verification = item.GetProperty("verification");
            verification.GetProperty("facts").GetDouble().ShouldBe(0.1);
            verification.GetProperty("worth").GetDouble().ShouldBe(0.9);
            verification.GetProperty("factsReason").GetString().ShouldBe("scripted evidence");
            verification.GetProperty("worthReason").GetString().ShouldBe("scripted evidence");
            item.GetProperty("reason").GetString().ShouldBe("disproved by the verifier (p=0.10)");
            item.GetProperty("filePath").GetString().ShouldBe("src/Lease.cs");

            var export = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/findings/export");
            export.GetProperty("posted").GetArrayLength().ShouldBe(0);
            export.GetProperty("notPosted").GetArrayLength().ShouldBe(0);
            export.GetProperty("dropped").GetArrayLength().ShouldBe(1);
        }
        finally
        {
            factory.Completions.Probability = _ => 0.9;
        }
    }

    /// <summary>
    /// GitHub #79: the export splits posted from kept-below-the-bar findings (a swap of the two lists turns this red) and lists
    /// collate's drops: a same-check duplicate, an anchor not found, and a cross-check merge.
    /// </summary>
    [Test]
    public async Task The_export_splits_posted_from_below_bar_findings_and_lists_collate_drops()
    {
        const int number = 2301;
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.2);
        Applies(seed0001: 0.9, seed0002: 0.6, seed0004: 0.8, seed0006: 0.7);
        factory.Reviewer.Script(number, 1, MixedGroup,
            new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, "The lock is released before the flush completes",
                "The release runs while the save's flush is still pending."),
            new ScriptedFinding("SEED-0004", "major", 0.7, "src/Lease.cs", LeaseAnchor, "The lock is released early", "Same line, same check."),
            new ScriptedFinding("SEED-0001", "minor", 0.8, "src/Lease.cs", "try { await _db.SaveChangesAsync(ct); }",
                "The lock is released before the flush has completed", "Another check sees the same defect a line above."),
            new ScriptedFinding("SEED-0001", "minor", 0.3, "src/Lease.cs", "_released = true;", "The released flag is never read",
                "Low confidence: below round 1's bar."),
            new ScriptedFinding("SEED-0006", "nit", 0.8, "tests/LeaseTests.cs", "public void Missing() { }", "The test is missing",
                "The anchor is nowhere at the head."));
        using var client = factory.CreateClient();

        using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        await WaitForAsync(client, id, "AwaitingFixes");

        var export = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/findings/export");
        var posted = export.GetProperty("posted").EnumerateArray().ToList().ShouldHaveSingleItem();
        posted.GetProperty("key").GetString().ShouldBe("F1");
        posted.GetProperty("verification").GetProperty("facts").GetDouble().ShouldBe(0.9);
        posted.GetProperty("title").GetString().ShouldBe("The lock is released before the flush completes");
        var below = export.GetProperty("notPosted").EnumerateArray().ToList().ShouldHaveSingleItem();
        below.GetProperty("title").GetString().ShouldBe("The released flag is never read");
        below.GetProperty("posted").GetBoolean().ShouldBeFalse();

        var dropped = export.GetProperty("dropped").EnumerateArray().ToList();
        dropped.Select(d => (d.GetProperty("stage").GetString(), d.GetProperty("checkId").GetString(), d.GetProperty("reason").GetString())).ShouldBe(
        [
            ("collate", "SEED-0004", "duplicate across reviewer groups"),
            ("collate", "SEED-0006", "anchor not found at the reviewed head"),
            ("collate", "SEED-0001", "merged into SEED-0004 at src/Lease.cs:13 (same file, 1 lines apart, similar title)"),
        ]);
        dropped[1].GetProperty("line").ValueKind.ShouldBe(JsonValueKind.Null, "an anchor not found has no line");
        dropped[2].GetProperty("line").GetInt32().ShouldBe(12);
        dropped[2].GetProperty("severity").GetString().ShouldBe("minor");
        pr.Read(p => p.Reviews.ShouldHaveSingleItem().Comments.ShouldHaveSingleItem()).Line.ShouldBe(13);
    }

    /// <summary>
    /// GitHub #79: a node that ran twice in one iteration lists only its latest drops, newest iteration first; an output
    /// stored before the reviewer's fields existed reads as nulls; an unknown run is 404.
    /// </summary>
    [Test]
    public async Task Dropped_lists_only_each_nodes_latest_run_per_iteration_newest_first_and_old_outputs_read_as_nulls()
    {
        const int number = 2302;
        factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.85, "src/Lease.cs", LeaseAnchor, "The release can run twice", "A second release throws."));
        factory.Completions.Probability = _ => 0.1;
        using var client = factory.CreateClient();
        try
        {
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            await WaitForGateAsync(client, id, "MergeGate");
            (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/findings/dropped")).GetProperty("items").GetArrayLength().ShouldBe(1);

            // The verifier runs again in iteration 1 (its output stored before #79's fields), and collate in a later iteration.
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var runId = Guid.Parse(id);
                var verify = await db.ReviewNodeExecutions.AsNoTracking()
                    .SingleAsync(n => n.RunId == runId && n.NodeId == "verify" && n.Iteration == 1 && n.ItemKey == null);
                var collate = await db.ReviewNodeExecutions.AsNoTracking()
                    .SingleAsync(n => n.RunId == runId && n.NodeId == "collate" && n.Iteration == 1 && n.ItemKey == null);
                var sequence = await db.ReviewNodeExecutions.Where(n => n.RunId == runId).MaxAsync(n => n.Sequence);
                db.ReviewNodeExecutions.Add(Copy(verify, 1, sequence + 1,
                    """{"kept":[],"dropped":[{"group":"correctness","check":"SEED-0001","file":"src/Lease.cs","anchor":"old anchor","reason":"disproved by the verifier (p=0.20)"}],"verified":true}"""));
                db.ReviewNodeExecutions.Add(Copy(collate, 2, sequence + 2,
                    """{"candidates":[],"dropped":[{"group":"correctness","check":"SEED-0001","file":"src/Lease.cs","anchor":"gone","reason":"anchor not found at the reviewed head"}],"unverifiedChecks":[]}"""));
                await db.SaveChangesAsync();
            }

            var items = (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/findings/dropped")).GetProperty("items").EnumerateArray().ToList();
            items.Select(i => (i.GetProperty("iteration").GetInt32(), i.GetProperty("stage").GetString(), i.GetProperty("anchor").GetString()))
                .ShouldBe([(2, "collate", "gone"), (1, "verify", "old anchor")], "the first verify run of iteration 1 is replaced by its latest");
            foreach (var field in new[] { "severity", "confidence", "title", "line", "verifierProbability" })
                items[1].GetProperty(field).ValueKind.ShouldBe(JsonValueKind.Null, field);
            (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/findings/export")).GetProperty("dropped").GetArrayLength().ShouldBe(2);

            using var missing = await client.GetAsync($"/api/review-runs/{Guid.NewGuid()}/findings/dropped");
            missing.StatusCode.ShouldBe(HttpStatusCode.NotFound);
            using var missingExport = await client.GetAsync($"/api/review-runs/{Guid.NewGuid()}/findings/export");
            missingExport.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }
        finally
        {
            factory.Completions.Probability = _ => 0.9;
        }

        static ReviewNodeExecution Copy(ReviewNodeExecution from, int iteration, int sequence, string output) => new()
        {
            Id = Guid.NewGuid(), RunId = from.RunId, NodeId = from.NodeId, Iteration = iteration, Sequence = sequence, Kind = from.Kind,
            Status = ReviewNodeStatus.Succeeded, Summary = "seeded", OutputJson = output, StartedAt = from.StartedAt, CompletedAt = from.CompletedAt,
        };
    }
}
