using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewPollingApiTests
{
    [Test]
    [Arguments(25754, "steer")]
    [Arguments(25755, "wrong-body")]
    [Arguments(25756, "missing-verdict")]
    [Arguments(25757, "missing-command")]
    [Arguments(25758, "invalid-audit")]
    [Arguments(25759, "audited")]
    [Arguments(25760, "legacy-steer")]
    [Arguments(25761, "legacy-exact")]
    public async Task C2571_quoted_command_tags_cannot_acknowledge_a_summary(int number, string scenario)
    {
        var (client, poller, _, pr) = await DisputableRunAsync(number);
        using var http = client;
        using var observer = factory.Services.CreateScope();
        var command = $"{number}1";
        var claims = CommandClaims(observer, number, command);
        var login = factory.Host.PostingLogin;
        factory.Host.PostingLogin = _ => ReviewWalk.BotLogin;
        factory.Decisions.Reset();
        factory.Decisions.Pick("fix_f1", "not-fixed", DecisionQuestionKind.Choice);
        factory.Host.Comment(number, command, "lee", "COLLABORATOR", "/antiphon check-fixes");
        factory.Host.BeforeConversationReply = (_, _) => throw new CodeHostException(CodeHostFailureKind.Unavailable, "Not accepted");
        try
        {
            (await PassAsync(poller)).CommandsHandled.ShouldBe(1);
            factory.Host.BeforeConversationReply = null;
            var original = await claims.SingleAsync();
            original.AcknowledgedAt.ShouldBeNull();
            var body = original.Reply.ShouldNotBeNull();
            var tag = ReviewCommand.AnswerTag(command);
            var verdict = ReviewCommand.AnswerTag((await SummaryClaims(observer, number).SingleAsync()).CommentId);
            body.ShouldEndWith($"{tag}\n{verdict}");
            var legacy = body[..body.LastIndexOf('\n')];
            if (scenario.StartsWith("legacy", StringComparison.Ordinal))
                await claims.ExecuteUpdateAsync(set => set.SetProperty(c => c.Reply, legacy));

            var otherReply = scenario switch
            {
                "steer" or "legacy-steer" => $"Round 2 queued, steer: {tag}.\n\n{ReviewCommand.AnswerTag($"{number}2")}",
                "wrong-body" => $"**Fix check**\n- F1 fixed\n\n{tag}\n{verdict}",
                "missing-verdict" or "legacy-exact" => legacy,
                "missing-command" => body.Replace(tag + "\n", ""),
                "invalid-audit" => body + "\n\n<!-- antiphon-write:other -->",
                "audited" => body + $"\n\n<!-- antiphon-write:{Guid.NewGuid():N} -->",
                _ => throw new ArgumentOutOfRangeException(nameof(scenario)),
            };
            factory.Host.Comment(number, $"{number}3", "antiphon", "NONE", otherReply);
            using var restart = ActivatorUtilities.CreateInstance<ReviewPoller>(factory.Services, new ReviewPollingState());
            (await PassAsync(restart)).CommandsHandled.ShouldBe(0);
            var recovered = await claims.SingleAsync();
            recovered.AckAttempts.ShouldBe(2);
            recovered.AcknowledgedAt.HasValue.ShouldBe(scenario is "audited" or "legacy-exact");
            pr.Read(p => p.ConversationReplies.Count).ShouldBe(0, "a conflicting marker must also prevent a resend");
            factory.Decisions.Requests.ShouldHaveSingleItem();
        }
        finally
        {
            factory.Host.BeforeConversationReply = null;
            factory.Host.PostingLogin = login;
            await claims.Where(c => c.AcknowledgedAt == null).ExecuteDeleteAsync();
        }
    }

    private static IQueryable<ReviewPollingCommandClaim> CommandClaims(IServiceScope scope, int number, string command) =>
        scope.ServiceProvider.GetRequiredService<AppDbContext>().Set<ReviewPollingCommandClaim>().AsNoTracking()
            .Where(c => c.RepositoryKey == DefaultIdentity.Key && c.PrNumber == number && c.CommentId == command);
}
