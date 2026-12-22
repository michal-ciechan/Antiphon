using Antiphon.Server.Application.Review;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewPollingApiTests
{
    /// <summary>
    /// GitHub #359: a PR whose live run waits while a newer dry run on the same PR has Closed. <c>/antiphon recheck</c> acts on the live run;
    /// the reply never names the dry run nor says a run "is Closed".
    /// </summary>
    [Test]
    [Arguments(35901, ReviewRunStatus.AtGate)]
    [Arguments(35902, ReviewRunStatus.AwaitingFixes)]
    public async Task C359_a_command_acts_on_the_live_run_not_a_newer_closed_dry_run(int number, ReviewRunStatus liveStatus)
    {
        var pr = factory.Host.Open(number, "Live run with a newer dry run", "dana", BaseSha, FixedHeadSha, FixFiles, FixDiff);
        var live = await SeedPauseRunAsync(number, status: liveStatus);
        await Task.Delay(20);
        var dry = await SeedPauseRunAsync(number, dryRun: true, status: ReviewRunStatus.Closed);
        try
        {
            var dispatcher = factory.Services.GetRequiredService<ReviewTriggerDispatcher>();
            (await SendCommentAsync(dispatcher, CommentEvent(number, $"{number}1", "dana", "MEMBER", "/antiphon recheck", DateTime.UtcNow)))
                .ShouldBeTrue();
            var reply = pr.Read(p => p.ConversationReplies.LastOrDefault()) ?? "";
            reply.ShouldNotContain(dry.ToString(), Case.Insensitive, reply);
            reply.ShouldNotContain("is Closed", Case.Sensitive, reply);
            // The seeded live run was never read from the code host, so its round is refused for that; the refusal names the live run.
            if (liveStatus == ReviewRunStatus.AwaitingFixes)
                reply.ShouldContain(live.ToString(), Case.Insensitive, reply);
        }
        finally
        {
            await RetireSeededRunsAsync(number, dry);
            await RetireSeededRunsAsync(number, live);
        }
    }
}
