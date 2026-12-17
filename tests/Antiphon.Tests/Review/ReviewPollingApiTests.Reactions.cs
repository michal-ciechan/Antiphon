using System.Net.Http.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewPollingApiTests
{
    /// <summary>
    /// GitHub #335: a poll reads the reactions on Antiphon's inline finding comment when the thread listing's count changes: they show on
    /// the finding, write weighted learn signals (the PR author's negative counts half), never change the finding's status, are not read
    /// again while the count stands, and a reaction taken back is withdrawn. (The event is ReviewReactionEventsTests': this factory runs
    /// without the event stream.)
    /// </summary>
    [Test]
    public async Task GH335_reactions_on_a_finding_comment_show_on_the_finding_write_learn_signals_and_are_read_only_when_the_count_changes()
    {
        const int number = 3351;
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
        var f1 = await FindingAsync(client, id, "F1");
        // The scripted host posts comment cN at ...#discussion_rN.
        var commentId = "c" + f1.GetProperty("externalThreadUrl").GetString()!.Split("discussion_r")[1];
        void Thread(int reactions) => factory.Host.Threads[number] =
        [
            new CodeHostReviewThread("t1", IsResolved: false, IsOutdated: false, "src/Lease.cs", 13,
                [new CodeHostThreadComment(commentId, "antiphon[bot]", "**F1** The lock is released", DateTime.UtcNow.AddMinutes(-3), null) { Reactions = reactions }]),
        ];
        factory.Host.Reactions[commentId] =
        [
            new CodeHostReaction("dana", "-1", DateTime.UtcNow.AddMinutes(-2)), new CodeHostReaction("lee", "rocket", DateTime.UtcNow.AddMinutes(-1)),
            new CodeHostReaction("antiphon[bot]", "eyes", DateTime.UtcNow.AddMinutes(-1)),
        ];
        Thread(3);

        await PassAsync(poller);
        f1 = await FindingAsync(client, id, "F1");
        f1.GetProperty("status").GetString().ShouldBe("Open", "a reaction never closes or dismisses a finding");
        var shown = f1.GetProperty("reactions");
        (shown.GetProperty("positive").GetInt32(), shown.GetProperty("negative").GetInt32()).ShouldBe((1, 1));
        shown.GetProperty("items").EnumerateArray().Select(i => (i.GetProperty("login").GetString(), i.GetProperty("content").GetString(),
            i.GetProperty("meaning").GetString())).ShouldBe([("dana", "-1", "negative"), ("lee", "rocket", "positive")], "the bot's own is not kept");
        factory.Host.ReactionReads[commentId].ShouldBe(1);

        var findingId = f1.GetProperty("id").GetGuid();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var signals = await db.ReviewLearnSignals.AsNoTracking().Where(s => s.FindingId == findingId).OrderBy(s => s.ActorLogin).ToListAsync();
            signals.Select(s => (s.Kind, s.ActorLogin, s.Outcome, s.Confidence, s.CheckId)).ShouldBe([
                ("reaction", "dana", ReviewReplyIntent.FalsePositive, (double?)0.5, "SEED-0004"),
                ("reaction", "lee", ReviewReplyIntent.Accepted, (double?)1, "SEED-0004"),
            ]);
        }

        // The same count: no read.
        await PassAsync(poller);
        factory.Host.ReactionReads[commentId].ShouldBe(1, "a sync reads a comment's reactions only when its count changed");

        // dana takes the 👎 back: read again, no longer counted, and a withdrawal replaces dana's signal.
        factory.Host.Reactions[commentId] =
        [
            new CodeHostReaction("lee", "rocket", DateTime.UtcNow.AddMinutes(-1)), new CodeHostReaction("antiphon[bot]", "eyes", DateTime.UtcNow.AddMinutes(-1)),
        ];
        Thread(2);
        await PassAsync(poller);
        factory.Host.ReactionReads[commentId].ShouldBe(2);
        shown = (await FindingAsync(client, id, "F1")).GetProperty("reactions");
        (shown.GetProperty("positive").GetInt32(), shown.GetProperty("negative").GetInt32()).ShouldBe((1, 0));
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var signals = await scope.ServiceProvider.GetRequiredService<AppDbContext>().ReviewLearnSignals.AsNoTracking()
                .Where(s => s.FindingId == findingId && s.ActorLogin == "dana").OrderBy(s => s.CreatedAt).Select(s => s.Outcome).ToListAsync();
            signals.ShouldBe([ReviewReplyIntent.FalsePositive, ReviewReplyIntent.Other]);
        }

        using var closed = await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" });
        closed.EnsureSuccessStatusCode();
    }
}
