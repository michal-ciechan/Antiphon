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

/// <summary>
/// GitHub #234: an accepted <c>/antiphon review</c> or <c>/antiphon recheck</c> is answered by the <c>eyes</c> reaction and the pending
/// commit status, with no conversation comment, and is never resent. A refused command keeps its reply and gets <c>confused</c>.
/// <c>Review:Polling:AcknowledgeSuccessWithComment</c> brings the old reply back.
/// </summary>
public partial class ReviewPollingApiTests
{
    [Test]
    public async Task C234_accepted_review_and_recheck_react_without_a_comment_and_a_refusal_replies_with_a_distinct_reaction()
    {
        const string repo = "acme/quiet-widgets";
        const int number = 2341;
        var settings = factory.Services.GetRequiredService<IOptions<ReviewPollingSettings>>().Value;
        var original = settings.Repos;
        var identity = new CodeHostRepositoryIdentity(new Uri("https://github.example/api/v3/"), 2341);
        var originalIdentity = factory.Host.RepositoryIdentity;
        factory.Host.RepositoryIdentity = target => target.Repo == repo ? identity : originalIdentity?.Invoke(target);
        factory.Host.ContainsPullRequest = (target, candidate) => target.Repo == repo && candidate is number or number + 1;
        var pr = factory.Host.Open(number, "Quiet acknowledgement", "tester", BaseSha, HeadSha, Files, Diff);
        pr.Labels.Add("antiphon:skip");
        ScriptRound(number);
        using var client = factory.CreateClient();
        try
        {
            settings.Repos = [new ReviewPollingRepo { Repo = repo }];
            var poller = ActivatorUtilities.CreateInstance<ReviewPoller>(factory.Services);

            // An accepted review: the reaction and the pending status, no comment, and the claim is answered.
            factory.Host.Comment(number, "23411", "tester", "COLLABORATOR", "/antiphon review");
            var pass = await PassAsync(poller);
            (pass.CommandsHandled, pass.RunsStarted).ShouldBe((1, 1));
            var id = (await RunIdsAsync()).ShouldHaveSingleItem().ToString();
            await WaitForAsync(client, id, "AwaitingFixes", iterations: 1);
            pr.Read(p => p.Reactions.ToList()).ShouldBe([("23411", ReviewPoller.AcceptedReaction)]);
            pr.Read(p => p.Statuses.Any(s => s.Status.Context == ReviewWalk.ReviewStatusContext && s.Status.State == CodeHostStatusState.Pending))
                .ShouldBeTrue("the commit status shows the run was picked up");
            pr.Read(p => p.ConversationReplies.ToList()).ShouldBeEmpty("an accepted review posts no comment");
            (await ClaimAsync("23411")).ShouldBe(("", true), "the empty reply is stamped answered");

            // An accepted recheck: the same.
            factory.Host.Comment(number, "23412", "tester", "COLLABORATOR", "/antiphon recheck");
            pass = await PassAsync(poller);
            pass.CommandsHandled.ShouldBe(1);
            await WaitForAsync(client, id, "AwaitingFixes", iterations: 2);
            pr.Read(p => p.Reactions.ToList()).ShouldBe([("23411", "eyes"), ("23412", "eyes")]);
            pr.Read(p => p.ConversationReplies.ToList()).ShouldBeEmpty("an accepted recheck posts no comment");
            (await ClaimAsync("23412")).ShouldBe(("", true));

            // The next passes resend nothing and run nothing again.
            pass = await PassAsync(poller);
            pass.CommandsHandled.ShouldBe(0);
            await PassAsync(ActivatorUtilities.CreateInstance<ReviewPoller>(factory.Services, new ReviewPollingState()));
            pr.Read(p => p.ConversationReplies.ToList()).ShouldBeEmpty("an accepted command without a comment is not resent");

            // A refused command keeps its reply and gets the distinct reaction.
            factory.Host.Comment(number, "23413", "tester", "COLLABORATOR", "/antiphon accept F99 known risk");
            pass = await PassAsync(poller);
            pass.CommandsHandled.ShouldBe(1);
            pr.Read(p => p.Reactions.Last()).ShouldBe(("23413", ReviewPoller.RefusedReaction));
            var refusal = pr.Read(p => p.ConversationReplies.ShouldHaveSingleItem());
            refusal.ShouldStartWith("Not applied: ");
            refusal.ShouldContain(ReviewCommand.AnswerTag("23413"));

            // With AcknowledgeSuccessWithComment the old reply is posted.
            settings.AcknowledgeSuccessWithComment = true;
            var loud = factory.Host.Open(number + 1, "Loud acknowledgement", "tester", BaseSha, HeadSha, Files, Diff);
            loud.Labels.Add("antiphon:skip");
            ScriptRound(number + 1);
            factory.Host.Comment(number + 1, "23421", "tester", "COLLABORATOR", "/antiphon review");
            pass = await PassAsync(poller);
            (pass.CommandsHandled, pass.RunsStarted).ShouldBe((1, 1));
            loud.Read(p => p.Reactions.ToList()).ShouldBe([("23421", "eyes")]);
            var reply = loud.Read(p => p.ConversationReplies.ShouldHaveSingleItem());
            reply.ShouldStartWith("Review started, round 1 queued.");
            reply.ShouldContain(ReviewCommand.AnswerTag("23421"));
        }
        finally
        {
            settings.Repos = original;
            settings.AcknowledgeSuccessWithComment = false;
            factory.Host.RepositoryIdentity = originalIdentity;
            factory.Host.ContainsPullRequest = null;
        }

        async Task<(string? Reply, bool Acknowledged)> ClaimAsync(string commentId)
        {
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var claim = await db.Set<ReviewPollingCommandClaim>().AsNoTracking()
                .SingleAsync(c => c.RepositoryKey == identity.Key && c.CommentId == commentId);
            return (claim.Reply, claim.AcknowledgedAt is not null);
        }

        async Task<List<Guid>> RunIdsAsync()
        {
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await db.ReviewRuns.AsNoTracking()
                .Where(r => r.Subject.ProviderRepositoryKey == identity.Key && r.Subject.PrNumber == number).Select(r => r.Id).ToListAsync();
        }
    }

    private void ScriptRound(int number)
    {
        factory.Decisions.Categorise(externalContract: 0.2);
        factory.Decisions.Yes("applies_seed_0001", 0.9).Yes("applies_seed_0002", 0.6).Yes("applies_seed_0003", 0.05)
            .Yes("applies_seed_0004", 0.8).Yes("applies_seed_0005", 0.2).Yes("applies_seed_0006", 0.7).Yes("applies_seed_0007", 0.1);
        factory.Reviewer.Script(number, 1, MixedGroup,
            new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Incomplete flush",
                "The release runs while the save's flush is still pending."));
    }
}
