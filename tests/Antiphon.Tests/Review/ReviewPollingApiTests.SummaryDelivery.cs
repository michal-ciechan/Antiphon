using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewPollingApiTests
{
    [Test]
    [Arguments(25741, "delayed")]
    [Arguments(25742, "restart")]
    [Arguments(25743, "missing-author")]
    [Arguments(25744, "changed-login")]
    [Arguments(25745, "other-pr")]
    [Arguments(25746, "before-claim")]
    public async Task C2571_command_summary_requires_its_own_verified_receipt(int number, string scenario)
    {
        var (client, poller, _, pr) = await DisputableRunAsync(number);
        using var http = client;
        var command = $"{number}1";
        var marker = ReviewCommand.AnswerTag(command);
        using var observer = factory.Services.CreateScope();
        var claims = observer.ServiceProvider.GetRequiredService<AppDbContext>().Set<ReviewPollingCommandClaim>().AsNoTracking()
            .Where(c => c.RepositoryKey == DefaultIdentity.Key && c.PrNumber == number && c.CommentId == command);
        var executor = factory.Services.GetRequiredService<IOptions<ReviewExecutorSettings>>().Value;
        var enabled = executor.Enabled;
        var originalLogin = factory.Host.PostingLogin;
        var originalFilter = factory.Host.ContainsPullRequest;
        factory.Decisions.Reset();
        factory.Decisions.Pick("fix_f1", "not-fixed", DecisionQuestionKind.Choice);
        executor.Enabled = false;
        factory.Host.PostingLogin = _ => ReviewWalk.BotLogin;
        factory.Host.Comment(number, command, "lee", "COLLABORATOR", "/antiphon check-fixes");
        try
        {
            if (scenario == "before-claim")
            {
                OtherPrMarker();
                (await PassAsync(poller)).CommandsHandled.ShouldBe(1);
            }
            else
            {
                if (scenario == "other-pr")
                    factory.Host.BeforeConversationReply = (_, _) => throw new IOException("Interrupted before acceptance");
                else
                    factory.Host.AfterConversationReply = (target, id, body) =>
                    {
                        target.Repository.ShouldBe(DefaultIdentity);
                        target.PrNumber.ShouldBe(number);
                        factory.Host.Comment(number, id, scenario == "missing-author" ? "" : "antiphon", "NONE", body);
                        throw new IOException("Interrupted after acceptance");
                    };

                if (scenario == "delayed")
                {
                    // The first poller has committed but still owes its reaction. A second wins the send.
                    factory.Host.BeforeReaction = async (_, _) =>
                    {
                        factory.Host.BeforeReaction = null;
                        using var second = Restart();
                        await InterruptAsync(second);
                    };
                    (await PassAsync(poller)).CommandsHandled.ShouldBe(1);
                }
                else
                {
                    await InterruptAsync(poller);
                    if (scenario == "other-pr")
                        OtherPrMarker();
                    if (scenario == "changed-login")
                        factory.Host.PostingLogin = _ => "new-writer[bot]";
                    using var restarted = Restart();
                    (await PassAsync(restarted)).CommandsHandled.ShouldBe(0);
                }
            }

            var posted = pr.Read(p => p.ConversationReplies.ShouldHaveSingleItem());
            posted.ShouldContain("F1 still present");
            posted.ShouldContain(marker);
            var claim = await claims.SingleAsync();
            claim.AcknowledgedAt.HasValue.ShouldBe(scenario is not ("missing-author" or "changed-login"));
            factory.Decisions.Requests.ShouldHaveSingleItem();
            pr.Read(p => p.Resolved.Count).ShouldBe(0);
        }
        finally
        {
            factory.Host.BeforeReaction = null;
            factory.Host.BeforeConversationReply = null;
            factory.Host.AfterConversationReply = null;
            factory.Host.PostingLogin = originalLogin;
            factory.Host.ContainsPullRequest = originalFilter;
            executor.Enabled = enabled;
            await claims.Where(c => c.AcknowledgedAt == null).ExecuteDeleteAsync();
        }

        ReviewPoller Restart() => ActivatorUtilities.CreateInstance<ReviewPoller>(factory.Services, new ReviewPollingState());

        async Task InterruptAsync(ReviewPoller sender)
        {
            var interrupted = await sender.PollOnceAsync("test", default);
            interrupted.Repos.Single().Error.ShouldNotBeNull().ShouldContain("Interrupted");
            factory.Host.BeforeConversationReply = null;
            factory.Host.AfterConversationReply = null;
            (await claims.SingleAsync()).AcknowledgedAt.ShouldBeNull();
            pr.Read(p => p.ConversationReplies.Count).ShouldBe(scenario == "other-pr" ? 0 : 1);
        }

        void OtherPrMarker()
        {
            var other = number + 1000;
            factory.Host.ContainsPullRequest = (target, candidate) => target.Repo == Repo && (candidate == number || candidate == other);
            factory.Host.Comment(other, $"{number}2", "antiphon", "NONE", marker);
        }
    }
}
