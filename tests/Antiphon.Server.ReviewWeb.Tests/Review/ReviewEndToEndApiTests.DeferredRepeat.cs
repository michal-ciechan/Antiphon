using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>
    /// GitHub #268: the author defers a finding; on the next push the reviewer raises it again at the same anchor, and restates it a
    /// line away with a similar title. Collate drops both as duplicates of the deferred finding, so no new finding is posted, and the
    /// round's packs list it under "Deferred findings".
    /// </summary>
    [Test]
    public async Task C268_a_finding_the_author_deferred_is_not_raised_again_on_a_later_push()
    {
        const int number = 2680;
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.2).Yes("still_present_f1", 0.9);
        Applies(seed0001: 0.9, seed0002: 0.6, seed0004: 0.8, seed0006: 0.7);
        factory.Reviewer.Script(number, 1, MixedGroup,
            new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, LockTitle, "The release runs while the flush is pending."),
            new ScriptedFinding("SEED-0006", "nit", 0.8, "tests/LeaseTests.cs", TestsAnchor, "The test class has no test", "Add a test."));
        factory.Reviewer.Script(number, 2, MixedGroup,
            new ScriptedFinding("SEED-0004", "nit", 0.8, "tests/LeaseTests.cs", TestsAnchor, "The test class has no test", "Still no test."),
            new ScriptedFinding("SEED-0004", "nit", 0.8, "tests/LeaseTests.cs", "// covers the release", "The test class still has no test",
                "The comment promises a test that is not there."));
        using var client = factory.CreateClient();

        using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        await WaitForAsync(client, id, "AwaitingFixes");
        var nit = (await FindingsAsync(client, id))["F2"];
        using (var defer = Request(HttpMethod.Post, $"/api/review-findings/{nit.GetProperty("id").GetString()}/responses", "dana",
                   new { action = "Defer", text = "The test lands with the next PR." }))
        using (var deferred = await client.SendAsync(defer))
            deferred.StatusCode.ShouldBe(HttpStatusCode.OK, await deferred.Content.ReadAsStringAsync());

        pr.Push(FixedHeadSha, [new("src/Lease.cs", CodeHostFileStatus.Modified, 1, 1)], FixDiff);
        (await client.PostAsync($"/api/review-runs/{id}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        await WaitForNodeAsync(client, id, 2, "publish");

        var findings = await FindingsAsync(client, id);
        findings.Keys.Order(StringComparer.Ordinal).ToList().ShouldBe(new List<string> { "F1", "F2" }, "neither repeat is a new finding");
        findings["F2"].GetProperty("status").GetString().ShouldBe("Deferred");
        var dropped = (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/findings/dropped")).GetProperty("items").EnumerateArray()
            .Where(d => d.GetProperty("iteration").GetInt32() == 2).Select(d => d.GetProperty("reason").GetString()!).ToList();
        dropped.ShouldContain("duplicate of deferred finding F2 (the author deferred it)");
        dropped.ShouldContain(r => r.StartsWith("duplicate of deferred finding F2 (the author deferred it; tests/LeaseTests.cs:2, 1 lines apart",
            StringComparison.Ordinal));
        factory.Reviewer.Requests.Where(r => r.Round == 2).ShouldNotBeEmpty();
        foreach (var request in factory.Reviewer.Requests.Where(r => r.Round == 2))
            PackSection(request.Pack, "## Deferred findings").ShouldContain("- F2 [Nit] tests/LeaseTests.cs: The test class has no test");
    }
}
