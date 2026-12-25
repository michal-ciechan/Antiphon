using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    private const string SourcePin = "1111111111111111111111111111111111111111";
    private const string SourceTip = "2222222222222222222222222222222222222222";

    /// <summary>
    /// GitHub #68: a moved source's upstream commit is accepted (the effective pin moves, the source is current) or rejected
    /// (reported as rejected, not moved), and both decisions are kept as history.
    /// </summary>
    [Test]
    public async Task A_moved_source_is_accepted_or_rejected_and_the_decisions_are_kept()
    {
        foreach (var repo in new[] { "acme/prompts-a", "acme/prompts-b" })
        {
            factory.Host.RefComparisons[(repo, SourcePin, "main")] = new CodeHostComparison(SourcePin, SourceTip, SourcePin, 2, 0,
                [new("review/checks/sql.md", CodeHostFileStatus.Modified, 3, 1)]);
            factory.Host.RefComparisons[(repo, SourceTip, "main")] = new CodeHostComparison(SourceTip, SourceTip, SourceTip, 0, 0, []);
            factory.Host.RangeDiffs[(repo, SourcePin, SourceTip)] =
                "diff --git a/review/checks/sql.md b/review/checks/sql.md\n--- a/review/checks/sql.md\n+++ b/review/checks/sql.md\n@@ -1 +1 @@\n-old\n+new\n";
        }

        var settings = factory.Services.GetRequiredService<IOptions<ReviewSettings>>().Value;
        using var client = factory.CreateClient();
        try
        {
            settings.Sources =
            [
                new ReviewSourceSettings { Name = "prompts-a", Repo = "acme/prompts-a", Path = "review/checks", Sha = SourcePin, Ref = "main" },
                new ReviewSourceSettings { Name = "prompts-b", Repo = "acme/prompts-b", Path = "review/checks", Sha = SourcePin, Ref = "main" },
            ];
            var before = await client.PostAsync("/api/review-sources/check", null);
            // GitHub #182: the built-in grill-with-ui upstream is always watched as well; this test is about the two above.
            var configured = (await before.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray()
                .Where(s => s.GetProperty("name").GetString() is "prompts-a" or "prompts-b").ToList();
            configured.Count.ShouldBe(2);
            configured.ShouldAllBe(s => s.GetProperty("state").GetString() == "moved");

            using var wrong = await client.PostAsJsonAsync("/api/review-sources/prompts-a/accept", new { toSha = "3333" });
            wrong.StatusCode.ShouldBe(HttpStatusCode.Conflict, "only the upstream commit the watcher saw can be accepted");
            using var accepted = await client.PostAsJsonAsync("/api/review-sources/prompts-a/accept", new { toSha = SourceTip, note = "Reviewed the SQL check." });
            accepted.StatusCode.ShouldBe(HttpStatusCode.OK, await accepted.Content.ReadAsStringAsync());
            using var rejected = await client.PostAsJsonAsync("/api/review-sources/prompts-b/reject", new { toSha = SourceTip });
            rejected.StatusCode.ShouldBe(HttpStatusCode.OK, await rejected.Content.ReadAsStringAsync());

            var after = (await client.GetFromJsonAsync<JsonElement>("/api/review-sources")).EnumerateArray().ToDictionary(s => s.GetProperty("name").GetString()!);
            (after["prompts-a"].GetProperty("state").GetString(), after["prompts-a"].GetProperty("pinnedSha").GetString()).ShouldBe(("current", SourceTip));
            (after["prompts-b"].GetProperty("state").GetString(), after["prompts-b"].GetProperty("pinnedSha").GetString()).ShouldBe(("rejected", SourcePin));

            var history = (await client.GetFromJsonAsync<JsonElement>("/api/review-sources/prompts-a/history")).EnumerateArray().ShouldHaveSingleItem();
            (history.GetProperty("action").GetString(), history.GetProperty("fromSha").GetString(), history.GetProperty("toSha").GetString(),
                history.GetProperty("note").GetString()).ShouldBe(("Accepted", SourcePin, SourceTip, "Reviewed the SQL check."));
            history.GetProperty("changedPaths").EnumerateArray().Single().GetString().ShouldBe("review/checks/sql.md");
        }
        finally
        {
            settings.Sources = [];
        }
    }

    /// <summary>
    /// GitHub #119: a moved watch source is an open gate that flags exactly its declared outputs; with no draft chain the draft
    /// route says drafts are off, with one an agent drafts the conversion from the upstream diff, and the accept records the
    /// draft as the person edited it, the flagged outputs and the new pin.
    /// </summary>
    [Test]
    public async Task A_moved_watch_source_is_drafted_and_accepting_the_edited_draft_records_it_with_the_new_pin()
    {
        foreach (var repo in new[] { "acme/skill-c", "acme/guide-d" })
        {
            factory.Host.RefComparisons[(repo, SourceTip, "main")] = new CodeHostComparison(SourceTip, SourceTip, SourceTip, 0, 0, []);
            factory.Host.RangeDiffs[(repo, SourcePin, SourceTip)] =
                "diff --git a/SKILL.md b/SKILL.md\n--- a/SKILL.md\n+++ b/SKILL.md\n@@ -1 +1,2 @@\n x\n+Flag unbounded retries.\n";
        }

        factory.Host.RefComparisons[("acme/skill-c", SourcePin, "main")] = new CodeHostComparison(SourcePin, SourceTip, SourcePin, 1, 0,
            [new("SKILL.md", CodeHostFileStatus.Modified, 1, 0)]);
        factory.Host.RefComparisons[("acme/guide-d", SourcePin, "main")] = new CodeHostComparison(SourcePin, SourcePin, SourcePin, 0, 0, []);
        var settings = factory.Services.GetRequiredService<IOptions<ReviewSettings>>().Value;
        using var client = factory.CreateClient();
        try
        {
            settings.Sources =
            [
                new ReviewSourceSettings
                {
                    Name = "skill-c", Repo = "acme/skill-c", Sha = SourcePin, Ref = "main", Mode = "watch",
                    Outputs = new ReviewSourceOutputs { Checks = ["ACME-0001"], Instructions = ["review/reviewer.md"] },
                },
                new ReviewSourceSettings
                {
                    Name = "guide-d", Repo = "acme/guide-d", Sha = SourcePin, Ref = "main", Mode = "watch",
                    Outputs = new ReviewSourceOutputs { Checks = ["ACME-0002"] },
                },
            ];
            var before = (await (await client.PostAsync("/api/review-sources/check", null)).Content.ReadFromJsonAsync<JsonElement>())
                .EnumerateArray().ToDictionary(s => s.GetProperty("name").GetString()!);
            before["skill-c"].GetProperty("state").GetString().ShouldBe("moved");
            before["skill-c"].GetProperty("flagged").GetProperty("checks").EnumerateArray().Select(c => c.GetString()).ShouldBe(["ACME-0001"]);
            before["skill-c"].GetProperty("flagged").GetProperty("instructions").EnumerateArray().Select(c => c.GetString()).ShouldBe(["review/reviewer.md"]);
            before["guide-d"].GetProperty("flagged").GetProperty("checks").GetArrayLength().ShouldBe(0);

            using (var off = await client.PostAsync("/api/review-sources/skill-c/draft", null))
            {
                off.StatusCode.ShouldBe(HttpStatusCode.Conflict);
                (await off.Content.ReadAsStringAsync()).ShouldContain("review_source_draft_disabled");
            }

            settings.SourceDraftChain = "completions-cheap";
            factory.Completions.Prompted = (request, options, _) => Task.FromResult<CompletionResult?>(
                request.Inputs.Any(i => i.Name == "upstream-diff" && i.Body.Contains("+Flag unbounded retries."))
                    ? new CompletionResult("## ACME-0001\nAdd: flag unbounded retries.", new DecisionUsage(100, 20), 0.002m, "actual",
                        new DecisionServedBy(options.ProviderId, "Http", "draft-scripted"))
                    : null);
            using var drafted = await client.PostAsync("/api/review-sources/skill-c/draft", null);
            drafted.StatusCode.ShouldBe(HttpStatusCode.OK, await drafted.Content.ReadAsStringAsync());
            (await drafted.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("text").GetString().ShouldBe("## ACME-0001\nAdd: flag unbounded retries.");
            var listed = (await client.GetFromJsonAsync<JsonElement>("/api/review-sources")).EnumerateArray().Single(s => s.GetProperty("name").GetString() == "skill-c");
            listed.GetProperty("draft").GetProperty("upstreamSha").GetString().ShouldBe(SourceTip);

            using var accepted = await client.PostAsJsonAsync("/api/review-sources/skill-c/accept",
                new { toSha = SourceTip, note = "Took the retry rule.", draft = "## ACME-0001\nAdd: flag unbounded retries with no cap." });
            accepted.StatusCode.ShouldBe(HttpStatusCode.OK, await accepted.Content.ReadAsStringAsync());

            var after = (await client.GetFromJsonAsync<JsonElement>("/api/review-sources")).EnumerateArray().Single(s => s.GetProperty("name").GetString() == "skill-c");
            (after.GetProperty("state").GetString(), after.GetProperty("pinnedSha").GetString()).ShouldBe(("current", SourceTip));
            after.GetProperty("flagged").GetProperty("checks").GetArrayLength().ShouldBe(0);
            var history = (await client.GetFromJsonAsync<JsonElement>("/api/review-sources/skill-c/history")).EnumerateArray().ShouldHaveSingleItem();
            (history.GetProperty("action").GetString(), history.GetProperty("draftOrigin").GetString(), history.GetProperty("draft").GetString())
                .ShouldBe(("Accepted", "edited", "## ACME-0001\nAdd: flag unbounded retries with no cap."));
            history.GetProperty("flaggedOutputs").EnumerateArray().Select(o => o.GetString()).ShouldBe(["check:ACME-0001", "instructions:review/reviewer.md"]);
        }
        finally
        {
            settings.Sources = [];
            settings.SourceDraftChain = null;
            factory.Completions.Prompted = null;
        }
    }
}
