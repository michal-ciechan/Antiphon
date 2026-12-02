using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewPollingApiTests
{
    /// <summary>
    /// GitHub #64: a polling pass with nothing to refresh still syncs the PR's threads, and a "by design" reply on Antiphon's
    /// thread disputes the finding (a claim never closes it).
    /// </summary>
    [Test]
    public async Task A_quiet_pass_syncs_threads_and_a_by_design_reply_disputes_the_finding()
    {
        const int number = 310;
        factory.Host.ContainsPullRequest = (target, candidate) => target.Repo == Repo && candidate is number;
        factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.2);
        factory.Decisions.Yes("applies_seed_0001", 0.9).Yes("applies_seed_0002", 0.6).Yes("applies_seed_0003", 0.05)
            .Yes("applies_seed_0004", 0.8).Yes("applies_seed_0005", 0.2).Yes("applies_seed_0006", 0.7).Yes("applies_seed_0007", 0.1);
        factory.Reviewer.Script(number, 1, MixedGroup,
            new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, "The lock is released before the flush completes",
                "The release runs while the save's flush is still pending."));
        using var client = factory.CreateClient();
        var poller = factory.Services.GetRequiredService<ReviewPoller>();

        await PassAsync(poller);
        var id = (await RunsByPrAsync(client, number))[number];
        await WaitForAsync(client, id, "AwaitingFixes", iterations: 1);
        factory.Host.Threads[number] =
        [
            new CodeHostReviewThread("T1", IsResolved: false, IsOutdated: false, "src/Lease.cs", 13,
            [
                new CodeHostThreadComment("c1", "antiphon-bot", "**F1** The lock is released", DateTime.UtcNow.AddMinutes(-3), null),
                new CodeHostThreadComment("701", "dana", "This is by design: the flush is synchronous.", DateTime.UtcNow, null),
            ]),
        ];

        await PassAsync(poller);
        var findings = (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/findings")).GetProperty("items").EnumerateArray().ToList();
        var f1 = findings.Single(f => f.GetProperty("key").GetString() == "F1");
        f1.GetProperty("status").GetString().ShouldBe("Disputed");
        f1.GetProperty("events").EnumerateArray().ShouldContain(e => e.GetProperty("action").GetString() == "Dispute");

        // The class shares one database: close the run so later passes in other tests do not refresh it.
        using var closed = await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" });
        closed.EnsureSuccessStatusCode();
    }

    [Test]
    public void Reply_wording_maps_to_an_action_and_a_negated_fix_stays_a_reply()
    {
        ReviewThreadSync.Classify("Fixed in abc1234.").ShouldBe(ReviewFindingAction.Fixed);
        ReviewThreadSync.Classify("Done, thanks").ShouldBe(ReviewFindingAction.Fixed);
        ReviewThreadSync.Classify("Not fixed yet, working on it").ShouldBe(ReviewFindingAction.Reply);
        ReviewThreadSync.Classify("This is intended behaviour").ShouldBe(ReviewFindingAction.Dispute);
        ReviewThreadSync.Classify("Won't fix: out of scope").ShouldBe(ReviewFindingAction.Dispute);
        ReviewThreadSync.Classify("Can you explain why?").ShouldBe(ReviewFindingAction.Reply);
    }
}
