using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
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
        factory.Completions.Probability = _ => 0.1;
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
}
