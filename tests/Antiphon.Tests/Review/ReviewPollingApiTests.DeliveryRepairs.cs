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
    [Test]
    [Arguments(25782, true)]
    [Arguments(25783, false)]
    public async Task C2571_interrupted_posts_are_bounded_and_leave_other_work_running(int number, bool command)
    {
        var (client, poller, id, pr) = await DisputableRunAsync(number);
        using var http = client;
        using var observer = factory.Services.CreateScope();
        var db = observer.ServiceProvider.GetRequiredService<AppDbContext>();
        var executor = factory.Services.GetRequiredService<IOptions<ReviewExecutorSettings>>().Value;
        var enabled = executor.Enabled;
        var runId = Guid.Parse(id);
        var now = DateTime.UtcNow;
        var failed = Summary(1);
        var healthy = Summary(2);
        var ordinary = new ReviewPollingCommandClaim
        {
            RepositoryKey = DefaultIdentity.Key, PrNumber = number, CommentId = $"{number}3",
            ClaimedAt = now, Reply = $"Queued.\n\n{ReviewCommand.AnswerTag($"{number}3")}",
        };
        var rows = db.Set<ReviewPollingCommandClaim>().AsNoTracking()
            .Where(c => c.RepositoryKey == DefaultIdentity.Key && c.PrNumber == number);
        executor.Enabled = false;
        try
        {
            db.AddRange(failed, healthy);
            if (command)
                db.Add(ordinary);
            else
                db.Add(new ReviewFindingEvent
                {
                    Id = Guid.NewGuid(), FindingId = await db.ReviewFindings.Where(f => f.RunId == runId).Select(f => f.Id).SingleAsync(),
                    Action = ReviewFindingAction.Reply, Text = "Please check the flush.", ActorLogin = "dana",
                    CreatedAt = now, SyncState = ReviewSyncState.Pending,
                });
            await db.SaveChangesAsync();

            var interruptions = 0;
            for (var pass = 0; pass < 7; pass++)
            {
                // Only the oldest summary fails. The second summary and ordinary reply can post.
                var first = true;
                factory.Host.BeforeConversationReply = (_, _) =>
                {
                    if (!first)
                        return Task.CompletedTask;
                    first = false;
                    interruptions++;
                    throw new IOException("Interrupted before acceptance");
                };
                if (command)
                    await poller.PollOnceAsync("test", default);
                else
                {
                    using var worker = factory.Services.CreateScope();
                    await worker.ServiceProvider.GetRequiredService<ReviewFindingSync>().SyncAsync(default);
                }

                if (pass == 0)
                {
                    (await rows.SingleAsync(c => c.CommentId == healthy.CommentId)).AcknowledgedAt.ShouldNotBeNull();
                    if (command)
                        (await rows.SingleAsync(c => c.CommentId == ordinary.CommentId)).AcknowledgedAt.ShouldNotBeNull();
                    else
                        pr.Read(p => p.Replies.ShouldHaveSingleItem().Body).ShouldContain("Please check the flush.");
                }
            }
            interruptions.ShouldBe(5);
            var pending = await rows.SingleAsync(c => c.CommentId == failed.CommentId);
            pending.AckAttempts.ShouldBe(5);
            pending.AcknowledgedAt.ShouldBeNull();
            pr.Read(p => p.ConversationReplies.ToArray()).ShouldBe(command ? [healthy.Reply!, ordinary.Reply!] : [healthy.Reply!]);
        }
        finally
        {
            factory.Host.BeforeConversationReply = null;
            executor.Enabled = enabled;
            await rows.ExecuteDeleteAsync();
        }

        ReviewPollingCommandClaim Summary(int index)
        {
            var key = $"fix-check:{runId:N}:{HeadSha}:{index:x64}";
            var delivery = command ? $"{number}{index}" : key;
            var tag = command ? ReviewCommand.AnswerTag(delivery) + "\n" : "";
            return new()
            {
                RepositoryKey = DefaultIdentity.Key, PrNumber = number, CommentId = delivery, ClaimedAt = now.AddMinutes(index - 3),
                Reply = $"**Fix check**\n- F{index} still present\n\n{tag}{ReviewCommand.AnswerTag(key)}",
            };
        }
    }
}
