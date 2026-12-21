using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>A repo whose policy entry turns on the GitHub #362 ownership findings (the test host turns them off).</summary>
    private const string OwnershipRepo = "acme/ownership-362";

    /// <summary>
    /// GitHub #362: a service-account PR in a repo with no CODEOWNERS gets one "Could not resolve the owning team" and one "Could not
    /// resolve the author" finding, file-less and shown as advice. After a `Requested by:` line names a person and a new round runs,
    /// the author finding is settled as fixed; the team finding stays open (one copy, not raised again).
    /// </summary>
    [Test]
    public async Task C362_an_unowned_bot_pr_gets_the_ownership_findings_and_the_author_one_settles_once_resolved()
    {
        const int number = 362;
        var pr = factory.Host.Open(number, "Bump the image", "release-bot[bot]", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.1, seed0002: 0.1, seed0004: 0.1, seed0006: 0.1);
        using var client = factory.CreateClient();

        using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = OwnershipRepo, prNumber = number });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        var run = await WaitForStatusAsync(client, id, "AtGate", "AwaitingMerge", "Approved", "AwaitingFixes");

        var findings = (await FindingsAsync(client, id)).Values.ToList();
        var team = findings.Single(f => f.GetProperty("checkId").GetString() == ReviewOwnershipFindings.TeamCheck);
        var author = findings.Single(f => f.GetProperty("checkId").GetString() == ReviewOwnershipFindings.AuthorCheck);
        team.GetProperty("title").GetString().ShouldBe("Could not resolve the owning team");
        team.GetProperty("severity").GetString()!.ShouldBe("Major", StringCompareShould.IgnoreCase);
        team.GetProperty("filePath").GetString().ShouldBe("");
        author.GetProperty("title").GetString().ShouldBe("Could not resolve the author");
        run.GetProperty("waitingOn").GetString().ShouldNotBe("Author", "advice findings do not send the run back for fixes");

        // A Requested by: line resolves the author; the next round settles the author finding and keeps the team one.
        pr.Read(p => p.Description = "Bumps the image.\n\nRequested by: @dana");
        pr.Push(FixedHeadSha, [new("src/Lease.cs", CodeHostFileStatus.Modified, 1, 1)], FixDiff);
        (await client.PostAsync($"/api/review-runs/{id}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var deadline = DateTime.UtcNow + StepTimeout;
        List<JsonElement> after;
        do
        {
            await Task.Delay(200);
            after = (await FindingsAsync(client, id)).Values.ToList();
        }
        while (after.Single(f => f.GetProperty("checkId").GetString() == ReviewOwnershipFindings.AuthorCheck).GetProperty("status").GetString() != "Fixed"
               && DateTime.UtcNow < deadline);
        after.Single(f => f.GetProperty("checkId").GetString() == ReviewOwnershipFindings.AuthorCheck).GetProperty("status").GetString().ShouldBe("Fixed");
        after.Count(f => f.GetProperty("checkId").GetString() == ReviewOwnershipFindings.TeamCheck).ShouldBe(1, "not raised again");
        after.Single(f => f.GetProperty("checkId").GetString() == ReviewOwnershipFindings.TeamCheck).GetProperty("status").GetString().ShouldBe("Open");
    }

    private static async Task<JsonElement> WaitForStatusAsync(HttpClient client, string id, params string[] statuses)
    {
        var deadline = DateTime.UtcNow + StepTimeout;
        while (true)
        {
            var run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
            if (statuses.Contains(run.GetProperty("status").GetString()))
                return run;
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"Run {id} is {run.GetProperty("status").GetString()}, not {string.Join("/", statuses)}: {Failure(run)}");
            await Task.Delay(100);
        }
    }
}
