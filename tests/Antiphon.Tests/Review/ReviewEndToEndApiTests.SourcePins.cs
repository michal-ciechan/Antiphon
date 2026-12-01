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
            (await before.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().ShouldAllBe(s => s.GetProperty("state").GetString() == "moved");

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
}
