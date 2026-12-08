using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>GitHub #69: a run can be started on a named workflow revision; an unknown one is refused.</summary>
    [Test]
    public async Task A_run_starts_on_a_named_workflow_revision_and_an_unknown_one_is_refused()
    {
        const int number = 143;
        factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Released before the save", "The lease is released early."));
        using var client = factory.CreateClient();

        using var unknown = await client.PostAsJsonAsync("/api/review-runs",
            new { host = "GitHub", repo = "acme/widgets", prNumber = number, dryRun = true, workflowRevisionId = Guid.NewGuid() });
        unknown.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity, await unknown.Content.ReadAsStringAsync());

        using var first = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number, dryRun = true });
        var firstRun = await first.Content.ReadFromJsonAsync<JsonElement>();
        var revision = firstRun.GetProperty("workflowRevisionId").GetString()!;
        // GitHub #209: a second dry run on the same head is an explicit choice.
        using var second = await client.PostAsJsonAsync("/api/review-runs",
            new { host = "GitHub", repo = "acme/widgets", prNumber = number, dryRun = true, workflowRevisionId = revision, newRun = true });
        second.StatusCode.ShouldBe(HttpStatusCode.Created, await second.Content.ReadAsStringAsync());
        var secondRun = await second.Content.ReadFromJsonAsync<JsonElement>();
        secondRun.GetProperty("workflowRevisionId").GetString().ShouldBe(revision);
        await WaitForAsync(client, firstRun.GetProperty("id").GetString()!, "Closed");
        // Both runs settle here: a run left going would make model calls during the next test on the shared host.
        await WaitForAsync(client, secondRun.GetProperty("id").GetString()!, "Closed");
    }
}
