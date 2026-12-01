using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Review;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>GitHub #72: the repo's reviewer instructions at the base SHA close every reviewer pack, and their hash is recorded.</summary>
    [Test]
    public async Task The_repo_reviewer_instructions_reach_every_pack_and_their_hash_is_recorded()
    {
        const int number = 116;
        factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Host.FileContents[(BaseSha, ReviewReviewerInstructions.RepoPath)] = "Do not flag missing XML doc comments.\nWrite in plain English.";
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Released before the save", "The lease is released early."));
        var capabilities = factory.Host.Capabilities;
        using var client = factory.CreateClient();
        try
        {
            factory.Host.Capabilities = capabilities with { CanReadFiles = true };
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            var run = await WaitForAsync(client, id, "AwaitingFixes");

            var packs = factory.Reviewer.Requests.Where(r => r.RunId.ToString() == id).Select(r => r.Pack).ToList();
            packs.ShouldNotBeEmpty();
            packs.ShouldAllBe(p => p.Contains("# Reviewer instructions") && p.Contains("Do not flag missing XML doc comments."));
            Node(run, 1, "packs").GetProperty("summary").GetString()!.ShouldContain("Reviewer instructions ");
            Node(run, 1, "packs").GetProperty("summary").GetString()!.ShouldContain("(repo)");
        }
        finally
        {
            factory.Host.Capabilities = capabilities;
        }
    }
}
