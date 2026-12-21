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
    private const string PromptsSha = "c0ffee00c0ffee00c0ffee00c0ffee00c0ffee00";

    /// <summary>
    /// GitHub #67: a pinned source's checks join the catalogue as their own layer, named with the source and its SHA, and an
    /// instructions source reaches every pack.
    /// </summary>
    [Test]
    public async Task Pinned_sources_add_checks_and_reviewer_instructions_named_by_source_and_sha()
    {
        const int number = 144;
        factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Host.FileContents[(PromptsSha, "review/checks/correctness/EXT-0001.md")] = """
            ---
            id: EXT-0001
            title: SQL is built by string concatenation
            severity: blocker
            status: active
            triggers: {}
            ---
            # @model: Selector
            Does this change build a SQL statement?
            # @model: Prompt
            Look for SQL text joined with variables.
            """;
        factory.Host.FileContents[(PromptsSha, "review/reviewer.md")] = "Keep each finding short.";
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Decisions.Yes("applies_ext_0001", 0.9);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Released before the save", "The lease is released early."));
        var settings = factory.Services.GetRequiredService<IOptions<ReviewSettings>>().Value;
        var capabilities = factory.Host.Capabilities;
        using var client = factory.CreateClient();
        try
        {
            factory.Host.Capabilities = capabilities with { CanReadFiles = true };
            settings.Sources =
            [
                new ReviewSourceSettings { Name = "prompts", Repo = "acme/prompts", Path = "review/checks", Sha = PromptsSha, Mode = "checks" },
                new ReviewSourceSettings { Name = "style", Repo = "acme/prompts", Path = "review/reviewer.md", Sha = PromptsSha, Mode = "instructions" },
                // GitHub #119: a watched skill feeds nothing into the review; SEED-0001 was converted from it.
                new ReviewSourceSettings
                {
                    Name = "skill", Repo = "acme/prompts", Path = "skills/review.md", Sha = PromptsSha, Ref = "main", Mode = "watch",
                    Outputs = new ReviewSourceOutputs { Checks = ["SEED-0001"] },
                },
            ];
            factory.Host.FileContents[(PromptsSha, "skills/review.md")] = "UPSTREAM SKILL: post the review as one PR comment.";
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            var run = await WaitForAsync(client, id, "AwaitingFixes");

            var select = Node(run, 1, "select").GetProperty("summary").GetString()!;
            select.ShouldContain("1 from source prompts@c0ffee00c0ff");
            select.ShouldContain("EXT-0001 (source prompts@c0ffee00c0ff)");
            Node(run, 1, "select").GetProperty("decision").GetProperty("selectedChecks").EnumerateArray()
                .Single(c => c.GetProperty("id").GetString() == "EXT-0001").GetProperty("layer").GetString().ShouldBe("source prompts@c0ffee00c0ff");
            factory.Reviewer.Requests.Where(r => r.RunId.ToString() == id)
                .ShouldAllBe(r => r.Pack.Contains("## source style@c0ffee00c0ff") && r.Pack.Contains("Keep each finding short."));
            var seed = Node(run, 1, "select").GetProperty("decision").GetProperty("selectedChecks").EnumerateArray()
                .Single(c => c.GetProperty("id").GetString() == "SEED-0001");
            (seed.GetProperty("layer").GetString(), seed.GetProperty("derivedFrom").GetString()).ShouldBe(("seed", "skill@c0ffee00c0ff"));
            select.ShouldContain("SEED-0001 (seed, from skill@c0ffee00c0ff)");
            factory.Reviewer.Requests.Where(r => r.RunId.ToString() == id).ShouldAllBe(r => !r.Pack.Contains("UPSTREAM SKILL"));
            select.ShouldNotContain("from source skill");
        }
        finally
        {
            settings.Sources = [];
            factory.Host.Capabilities = capabilities;
            factory.Host.FileContents.TryRemove((PromptsSha, "skills/review.md"), out _);
        }
    }
}
