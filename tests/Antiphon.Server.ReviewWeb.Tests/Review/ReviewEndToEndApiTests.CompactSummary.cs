using System.Net;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>The repo whose entry sets <c>Review:Policy:Repos:&lt;repo&gt;:SummaryShape</c> compact (GitHub #278).</summary>
    private const string CompactRepo = "acme/compact-summary";

    /// <summary>
    /// CARD-2487 review D-2, GitHub #278 through the real Publish step: round 1 posts a major, the fix check finds it still present
    /// and round 2 finds one new major elsewhere. Round 2's compact line counts the new major and the major carried from round 1 (the
    /// step passes its carried findings to the renderer): 2 open, not the 1 open of this round's findings alone.
    /// </summary>
    [Test]
    public async Task A_compact_round_summary_counts_the_findings_carried_from_an_earlier_round()
    {
        const int number = 2487;
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.2).Yes("still_present_f1", 0.9);
        Applies(seed0001: 0.9, seed0002: 0.6, seed0004: 0.8, seed0006: 0.7);
        factory.Reviewer.Script(number, 1, MixedGroup,
            new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, LockTitle, "The release runs while the flush is pending."));
        factory.Reviewer.Script(number, 2, MixedGroup,
            new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, LockTitle, "Still there."),
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", TryAnchor, "The save is retried without a deadline",
                "A transient failure loops for ever."));
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        using var client = factory.CreateClient();
        try
        {
            policy.Repos[CompactRepo] = new() { SummaryShape = "compact" };
            var id = await StartAsync(client, CompactRepo, number);
            await WaitForAsync(client, id, "AwaitingFixes");
            var link = $"https://antiphon.test/reviews/{id}";
            pr.Read(p => p.Reviews.ShouldHaveSingleItem()).Body.ShouldStartWith(
                $"<details><summary>⚠️ <a href=\"{link}\">Antiphon review</a> · round 1 · majors · 1 open (1 major)</summary>", Case.Sensitive);

            pr.Push(FixedHeadSha, [new("src/Lease.cs", CodeHostFileStatus.Modified, 1, 1)], FixDiff);
            (await client.PostAsync($"/api/review-runs/{id}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
            await WaitForNodeAsync(client, id, 2, "publish");

            var reviews = pr.Read(p => p.Reviews.ToList());
            reviews.Count.ShouldBe(2, "round 2 posts its summary for its new finding");
            var summary = reviews[1].Body;
            summary.ShouldStartWith(
                $"<details><summary>⚠️ <a href=\"{link}\">Antiphon review</a> · round 2 · majors · 2 open (2 major)</summary>", Case.Sensitive,
                "the major carried from round 1 is still open, so it counts beside round 2's new one");
            summary.ShouldContain("**Still open from earlier rounds** · carried from round 1: F1 major", Case.Sensitive);
            ReviewCompactSummaryTests.ShouldBeOneFoldedBlock(summary);
        }
        finally
        {
            policy.Repos.Remove(CompactRepo);
        }
    }
}
