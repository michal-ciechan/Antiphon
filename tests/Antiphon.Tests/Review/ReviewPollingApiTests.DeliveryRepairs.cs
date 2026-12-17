using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Review;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewPollingApiTests
{
    [Test]
    [Arguments(25780, false)]
    [Arguments(25781, true)]
    public async Task C2571_redelivered_webhook_recovers_only_the_committed_summary(int number, bool accepted)
    {
        var (client, _, id, pr) = await DisputableRunAsync(number);
        using var http = client;
        using var observer = factory.Services.CreateScope();
        var command = number * 10 + 1;
        var claims = CommandClaims(observer, number, command.ToString());
        var evt = new ReviewWebhookEvent("issue_comment", "created", JsonSerializer.SerializeToElement(new
        {
            repository = new { id = DefaultIdentity.Id, full_name = Repo },
            issue = new { number, pull_request = new { } },
            comment = new { id = command, body = "/antiphon check-fixes", user = new { login = "lee" }, author_association = "COLLABORATOR" },
        }), Guid.NewGuid().ToString(), false);
        var action = ReviewWebhookEvents.Map(evt, "/antiphon");
        var login = factory.Host.PostingLogin;
        factory.Host.PostingLogin = _ => ReviewWalk.BotLogin;
        factory.Decisions.Reset();
        factory.Decisions.Pick("fix_f1", "not-fixed", DecisionQuestionKind.Choice);
        try
        {
            if (accepted)
                factory.Host.AfterConversationReply = (_, key, body) =>
                {
                    factory.Host.Comment(number, key, ReviewWalk.BotLogin, "NONE", body);
                    throw new IOException("Lost the response");
                };
            else
                factory.Host.BeforeReaction = (_, _) => throw new IOException("Stopped after committing the verdict");

            (await DispatchAsync()).ShouldBeFalse();
            var pending = await claims.SingleAsync();
            pending.AcknowledgedAt.ShouldBeNull();
            var original = pending.Reply.ShouldNotBeNull();
            original.ShouldContain("F1 still present");
            original.ShouldContain(ReviewCommand.AnswerTag(command.ToString()));
            original.ShouldContain(ReviewCommand.AnswerTag((await SummaryClaims(observer, number).SingleAsync()).CommentId));
            pr.Read(p => p.ConversationReplies.Count).ShouldBe(accepted ? 1 : 0);

            factory.Host.BeforeReaction = null;
            factory.Host.AfterConversationReply = null;
            pr.Push(FixedHeadSha, FixFiles, FixDiff);
            (await DispatchAsync()).ShouldBeTrue();
            (await claims.SingleAsync()).AcknowledgedAt.ShouldNotBeNull();
            (await DispatchAsync()).ShouldBeTrue();
            pr.Read(p => p.ConversationReplies.ShouldHaveSingleItem()).ShouldBe(original);
            factory.Decisions.Requests.ShouldHaveSingleItem();
        }
        finally
        {
            factory.Host.BeforeReaction = null;
            factory.Host.AfterConversationReply = null;
            factory.Host.PostingLogin = login;
            await claims.Where(c => c.AcknowledgedAt == null).ExecuteDeleteAsync();
        }

        // A restarted consumer knows about the tracked run, but has no enrolled repositories.
        async Task<bool> DispatchAsync()
        {
            var services = factory.Services;
            var scopes = services.GetRequiredService<IServiceScopeFactory>();
            var options = Options.Create(new ReviewPollingSettings());
            using var snapshot = new ReviewTriggerSnapshot(scopes, options, Options.Create(new ReviewTriggerRuleSettings()),
                TimeProvider.System, NullLogger<ReviewTriggerSnapshot>.Instance);
            using var poller = new ReviewPoller(scopes, new ReviewPollingState(), options, TimeProvider.System,
                NullLogger<ReviewPoller>.Instance, policy: snapshot);
            var actions = new ReviewTriggerActions(poller, snapshot, services.GetRequiredService<IOptions<ReviewCodeHostSettings>>());
            var route = (await actions.RouteAsync(action, evt, default)).ShouldNotBeNull();
            route.Enrolled.ShouldBeFalse();
            route.Tracked.ShouldHaveSingleItem().RunId.ShouldBe(Guid.Parse(id));
            var dispatcher = new ReviewTriggerDispatcher(actions, services.GetRequiredService<ReviewTriggerHealth>(),
                NullLogger<ReviewTriggerDispatcher>.Instance);
            return await dispatcher.HandleAsync(action, default, evt);
        }
    }
}
