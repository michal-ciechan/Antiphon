using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Review;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>
    /// GitHub #344: a person ignores a pull request for themselves alone. Their list says so (<c>ignoredByMe</c>), <c>-ignored:me</c> and their
    /// sections leave it out (with the count of what was left out), while another viewer still sees it with who ignores it and when. Under
    /// the default <c>IgnoreUntil: gate</c> a gate opening afterwards brings it back with the reason; ignoring again and Un-ignore work, and
    /// a section's ignored mode must be hide, show or only.
    /// </summary>
    [Test]
    public async Task C344_an_ignore_hides_the_pr_for_that_person_only_and_a_new_gate_brings_it_back_with_the_reason()
    {
        const int number = 3440;
        factory.Host.Open(number, "Change the lease contract", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.9);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        using var client = factory.CreateClient();

        var id = await StartRunAsync(client, number);
        var run = await WaitForGateAsync(client, id, "ApprovalGate");

        var ignored = await AsAsync(client, HttpMethod.Put, $"/api/review-runs/{id}/ignore", "ana");
        (ignored.GetProperty("ignoredByMe").GetBoolean(), ignored.GetProperty("ignoreCount").GetInt32()).ShouldBe((true, 1));
        ignored.GetProperty("ignoredBy").EnumerateArray().Select(i => i.GetProperty("login").GetString()).ShouldBe(["ana"]);

        // Another viewer sees it, with who ignores it and when.
        var forLee = await ListedAsync(client, "lee", "repo:acme/widgets", id);
        var seen = forLee.ShouldNotBeNull("another viewer still sees the PR");
        (seen.GetProperty("ignoredByMe").GetBoolean(), seen.GetProperty("ignoreCount").GetInt32()).ShouldBe((false, 1));
        seen.GetProperty("ignoredBy")[0].GetProperty("at").GetDateTime().ShouldBeGreaterThan(DateTime.UtcNow.AddMinutes(-10));
        (await ListedAsync(client, "lee", "ignores:>0", id)).ShouldNotBeNull();
        (await ListedAsync(client, "lee", "ignored:ana", id)).ShouldNotBeNull();

        // The person's own list: -ignored:me leaves it out, ignored:me finds it, and their sections leave it out with the count.
        (await ListedAsync(client, "ana", "repo:acme/widgets -ignored:me", id)).ShouldBeNull();
        (await ListedAsync(client, "ana", "ignored:me", id)).ShouldNotBeNull();
        var groups = (await AsAsync(client, HttpMethod.Get, "/api/review-runs?groupBy=sections&q=repo:acme/widgets", "ana")).GetProperty("groups");
        groups.EnumerateArray().ShouldNotContain(g => g.GetProperty("runIds").EnumerateArray().Any(r => r.GetString() == id));
        groups.EnumerateArray().Sum(g => g.GetProperty("ignored").GetInt32()).ShouldBeGreaterThanOrEqualTo(1);
        var bad = new HttpRequestMessage(HttpMethod.Put, "/api/review-queue-sections")
        {
            Content = JsonContent.Create(new { state = new Dictionary<string, object> { ["anyone"] = new { ignored = "maybe" } } }),
        };
        bad.Headers.Add(ReviewViewer.HeaderName, "ana");
        using (var refused = await client.SendAsync(bad))
            refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest, await refused.Content.ReadAsStringAsync());

        // IgnoreUntil gate (the default): the merge gate opening after the ignore brings it back to ana, with why.
        await DecideAsync(client, OpenGate(run, "ApprovalGate"), "lee");
        await WaitForGateAsync(client, id, "MergeGate");
        var back = (await ListedAsync(client, "ana", "repo:acme/widgets", id)).ShouldNotBeNull();
        (back.GetProperty("ignoredByMe").GetBoolean(), back.GetProperty("ignoreCount").GetInt32()).ShouldBe((false, 0));
        back.GetProperty("ignoreBack").GetString().ShouldBe("a new gate opened");
        (await ListedAsync(client, "lee", "repo:acme/widgets", id)).ShouldNotBeNull().TryGetProperty("ignoreBack", out _)
            .ShouldBeFalse("only the person who ignored it is told why it came back");

        // Ignoring again holds from now; Un-ignore clears it.
        (await AsAsync(client, HttpMethod.Put, $"/api/review-runs/{id}/ignore", "ana")).GetProperty("ignoredByMe").GetBoolean().ShouldBeTrue();
        var cleared = await AsAsync(client, HttpMethod.Delete, $"/api/review-runs/{id}/ignore", "ana");
        (cleared.GetProperty("ignoredByMe").GetBoolean(), cleared.GetProperty("ignoreCount").GetInt32()).ShouldBe((false, 0));
        cleared.TryGetProperty("ignoreBack", out _).ShouldBeFalse();
    }

    /// <summary>The run as <paramref name="viewer"/>'s runs list (query <paramref name="q"/>) shows it, or null when the list leaves it out.</summary>
    private static async Task<JsonElement?> ListedAsync(HttpClient client, string viewer, string q, string id)
    {
        var list = await AsAsync(client, HttpMethod.Get, $"/api/review-runs?q={Uri.EscapeDataString(q)}", viewer);
        return list.GetProperty("items").EnumerateArray().Where(r => r.GetProperty("id").GetString() == id).Select(r => (JsonElement?)r.Clone())
            .FirstOrDefault();
    }
}
