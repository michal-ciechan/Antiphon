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
    /// <summary>
    /// GitHub #73: <c>Review:Policy:OwnGroupChecks</c> reaches the group step through the walk's policy, so a listed check
    /// gets a reviewer of its own instead of sharing its category's bin.
    /// </summary>
    [Test]
    public async Task A_check_on_the_OwnGroupChecks_policy_list_gets_its_own_reviewer_in_a_run()
    {
        const int number = 131;
        factory.Host.Open(number, "Tidy the lease names", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.9, seed0006: 0.2);
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        var original = policy.OwnGroupChecks;
        using var client = factory.CreateClient();
        try
        {
            policy.OwnGroupChecks = ["SEED-0004"];
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;

            var run = await WaitForGateAsync(client, id, "MergeGate");
            Node(run, 1, "group").GetProperty("summary").GetString().ShouldBe("2 groups: seed-0004 (1), correctness (1)");
            Reviewers(run, 1).ShouldBe(["correctness", "seed-0004"], "without the policy list the two checks share concurrency+correctness");
        }
        finally
        {
            policy.OwnGroupChecks = original;
        }
    }
}
