using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Messaging;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    private const string AuthorConversation = "D0FIO";
    private const string AuthorSlackUser = "U0FIO";

    /// <summary>
    /// GitHub #183 phase 3 acceptance, through the real review steps: a round posts two major findings on fiona's pull request.
    /// While fiona has no linked chat account she gets nothing beyond the PR thread; opted out she gets nothing either. Linked and
    /// opted in, with the throttle at one ask per pull request and round, F1 reaches her linked Slack conversation as a
    /// <c>review-finding</c> ask with <c>/fixed</c>, <c>/wontfix</c>, <c>/dispute</c> and <c>/explain</c>, and its digest line names F2,
    /// which is not sent (a later sweep keeps it that way). <c>/fixed</c> pressed from her linked account records the finding response
    /// (F1 is Fixed, by fiona), stamps its intent and writes a learn signal like a PR thread reply (#190), answers the ask, and edits
    /// the chat copy in place.
    /// </summary>
    [Test]
    public async Task A_major_finding_reaches_the_authors_linked_chat_and_fixed_from_it_records_the_response_and_closes_the_ask()
    {
        const int number = 18303;
        factory.Host.Open(number, "Release the lease for the author", "fiona", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.2);
        Applies(seed0001: 0.9, seed0002: 0.6, seed0004: 0.8, seed0006: 0.7);
        factory.Reviewer.Script(number, 1, MixedGroup,
            new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, "The lock is released before the flush completes",
                "The release runs while the save's flush is still pending."),
            new ScriptedFinding("SEED-0006", "major", 0.8, "tests/LeaseTests.cs", TestsAnchor, "The test class has no test",
                "Add a test that saves and asserts the release."));
        using var client = factory.CreateClient();
        var id = await StartRunAsync(client, number);
        await WaitForAsync(client, id, "AwaitingFixes");
        var findings = await FindingsAsync(client, id);
        findings["F1"].GetProperty("severity").GetString().ShouldBe("Major");
        findings["F2"].GetProperty("severity").GetString().ShouldBe("Major");
        findings.Values.ShouldAllBe(f => f.GetProperty("posted").GetBoolean());

        // No linked chat account: nothing beyond the PR thread.
        var mark = factory.Messaging.SentReplies.Count;
        await SweepAsksAsync();
        (await AsAsync(client, HttpMethod.Get, "/api/asks?state=all", "fiona")).EnumerateArray().ShouldBeEmpty();
        SentSince(mark).ShouldBeEmpty();

        // Linked but opted out: nothing either.
        await LinkSlackAsync("fiona");
        (await PreferencesAsync(client, "fiona", findingAsks: false)).GetProperty("findingAsks").GetBoolean().ShouldBeFalse();
        await SweepAsksAsync();
        (await AsAsync(client, HttpMethod.Get, "/api/asks?state=all", "fiona")).EnumerateArray().ShouldBeEmpty();

        // Opted back in, throttled to one ask per pull request and round: F1 is sent, its digest line names F2.
        var prefs = await PreferencesAsync(client, "fiona", findingAsks: true);
        (prefs.GetProperty("findingAsks").GetBoolean(), prefs.GetProperty("findingMinSeverity").GetString()).ShouldBe((true, "Major"));
        var throttle = factory.Services.GetRequiredService<IOptions<AskSettings>>().Value.Findings;
        throttle.MaxPerPullRequestRound = 1;
        try
        {
            await SweepAsksAsync();
            await SweepAsksAsync();
        }
        finally
        {
            throttle.MaxPerPullRequestRound = 3;
        }

        var ask = (await AsAsync(client, HttpMethod.Get, "/api/asks", "fiona")).EnumerateArray().ShouldHaveSingleItem("F2 stays in the digest");
        var askId = ask.GetProperty("id").GetString()!;
        (ask.GetProperty("kind").GetString(), ask.GetProperty("subject").GetProperty("id").GetString())
            .ShouldBe(("review-finding", findings["F1"].GetProperty("id").GetString()));
        ask.GetProperty("title").GetString().ShouldBe($"acme/widgets#{number} F1 (major): The lock is released before the flush completes");
        ask.GetProperty("body").GetString()!.ShouldContain("not sent here: 1 more (F2 major: The test class has no test)");
        ask.GetProperty("recipients").EnumerateArray().Select(r => $"{r.GetProperty("login").GetString()}: {r.GetProperty("reason").GetString()}")
            .ShouldBe(["fiona: author of the pull request"]);
        ask.GetProperty("actions").EnumerateArray().Select(a => a.GetProperty("command").GetString())
            .ShouldBe(["/fixed", "/wontfix <reason>", "/dispute <reason>", "/explain", "/help"]);
        var delivered = SentSince(mark).Where(r => r.Ask?.Id == askId).ShouldHaveSingleItem();
        (delivered.Channel, delivered.ConversationId, delivered.Kind).ShouldBe(("slack", AuthorConversation, ChannelReplyKind.Question));
        delivered.Actions!.Select(a => a.Id).ShouldBe(["fixed", "wontfix", "dispute", "explain"]);
        delivered.Text!.ShouldContain("/fixed · /wontfix <reason> · /dispute <reason> · /explain · /help");

        // fiona presses Fixed on the message: the finding response is recorded, the ask answered, and the copy edited in place.
        mark = factory.Messaging.SentReplies.Count;
        (await InboundAsync(Press("1700.2", askId, "fixed"))).ShouldBeTrue();
        var sent = SentSince(mark);
        sent.Where(r => r.Ask is null).ShouldHaveSingleItem().Text.ShouldBe("F1 marked fixed by fiona; the next round verifies it.");
        var edit = sent.Single(r => r.Ask?.Id == askId);
        (edit.Kind, edit.EditMessageId).ShouldBe((ChannelReplyKind.Answer, "1700.1"));
        edit.Actions.ShouldNotBeNull().ShouldBeEmpty();
        edit.Text!.ShouldContain("Answered by fiona at ");
        var answered = await AsAsync(client, HttpMethod.Get, $"/api/asks/{askId}", "fiona");
        (answered.GetProperty("state").GetString(), answered.GetProperty("answeredBy").GetString(), answered.GetProperty("answerActionId").GetString())
            .ShouldBe(("Answered", "fiona", "fixed"));

        var f1 = (await FindingsAsync(client, id))["F1"];
        f1.GetProperty("status").GetString().ShouldBe("Fixed");
        var evt = f1.GetProperty("events").EnumerateArray().ShouldHaveSingleItem();
        (evt.GetProperty("action").GetString(), evt.GetProperty("actorLogin").GetString()).ShouldBe(("Fixed", "fiona"));
        (evt.GetProperty("intent").GetProperty("outcome").GetString(), evt.GetProperty("intent").GetProperty("classifier").GetString())
            .ShouldBe(("FixedOrWillFix", ReviewService.AskClassifier));
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var findingId = Guid.Parse(f1.GetProperty("id").GetString()!);
            var signal = (await scope.ServiceProvider.GetRequiredService<AppDbContext>().ReviewLearnSignals.AsNoTracking()
                .Where(s => s.FindingId == findingId).ToListAsync()).ShouldHaveSingleItem();
            (signal.Kind, signal.Classifier, signal.ActorLogin, signal.Outcome.ToString()).ShouldBe(("reply-intent", "ask", "fiona", "FixedOrWillFix"));
        }

        // F2 is still not sent: the round was throttled.
        await SweepAsksAsync();
        (await AsAsync(client, HttpMethod.Get, "/api/asks?state=all", "fiona")).EnumerateArray().Count().ShouldBe(1);
    }

    /// <summary>
    /// GitHub #183 phase 3: a finding's ask closes when the finding is settled another way. fiona disputes F1 through the finding
    /// responses API (as from the review page): the next sweep answers the ask as hers (dispute) and edits the chat copy.
    /// </summary>
    [Test]
    public async Task A_finding_ask_closes_when_the_finding_is_answered_another_way()
    {
        const int number = 18304;
        factory.Host.Open(number, "Release the lease, answered on the page", "fiona", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.2);
        Applies(seed0001: 0.9, seed0002: 0.6, seed0004: 0.8, seed0006: 0.7);
        factory.Reviewer.Script(number, 1, MixedGroup,
            new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, "The lock is released before the flush completes",
                "The release runs while the save's flush is still pending."));
        using var client = factory.CreateClient();
        await LinkSlackAsync("fiona");
        var id = await StartRunAsync(client, number);
        await WaitForAsync(client, id, "AwaitingFixes");
        var f1 = (await FindingsAsync(client, id))["F1"];
        await SweepAsksAsync();
        var askId = (await AsAsync(client, HttpMethod.Get, "/api/asks", "fiona")).EnumerateArray().ShouldHaveSingleItem().GetProperty("id").GetString()!;

        using (var dispute = Request(HttpMethod.Post, $"/api/review-findings/{f1.GetProperty("id").GetString()}/responses", "fiona",
                   new { action = "Dispute", text = "By design: the flush is synchronous here." }))
        using (var disputed = await client.SendAsync(dispute))
            disputed.StatusCode.ShouldBe(HttpStatusCode.OK, await disputed.Content.ReadAsStringAsync());
        var mark = factory.Messaging.SentReplies.Count;
        await SweepAsksAsync();

        var closed = await AsAsync(client, HttpMethod.Get, $"/api/asks/{askId}", "fiona");
        (closed.GetProperty("state").GetString(), closed.GetProperty("answeredBy").GetString(), closed.GetProperty("answerActionId").GetString())
            .ShouldBe(("Answered", "fiona", "dispute"));
        closed.GetProperty("closedReason").GetString().ShouldBe("Settled on the finding itself: Disputed (fiona).");
        var edit = SentSince(mark).Where(r => r.Ask?.Id == askId).ShouldHaveSingleItem();
        (edit.Kind, edit.ConversationId).ShouldBe((ChannelReplyKind.Answer, AuthorConversation));
    }

    private static async Task<string> StartRunAsync(HttpClient client, int number)
    {
        using var start = Request(HttpMethod.Post, "/api/review-runs", "lee", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
        using var created = await client.SendAsync(start);
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        return (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
    }

    /// <summary>A Slack account linked to <paramref name="login"/> (the /link flow itself is covered by the phase 2 test).</summary>
    private async Task LinkSlackAsync(string login)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IAskChatStore>().AddLinkAsync(new ChatIdentityLink
        {
            Id = Guid.NewGuid(), Provider = "slack", Workspace = "T0TESTTEAM", ProviderUserId = AuthorSlackUser, DisplayName = login, Login = login,
            ConversationId = AuthorConversation, ReplyHandle = AuthorConversation, GatewayId = ChatGateway, Enabled = true, CreatedAt = DateTime.UtcNow,
        }, login, CancellationToken.None);
    }

    private static async Task<JsonElement> PreferencesAsync(HttpClient client, string viewer, bool findingAsks)
    {
        using var request = Request(HttpMethod.Put, "/api/asks/preferences", viewer, new { findingAsks });
        using var response = await client.SendAsync(request);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    /// <summary>A button press on the ask's message (posted as 1700.1) from fiona's Slack account, through the trusted gateway, signed.</summary>
    private static ChannelMessage Press(string messageId, string askId, string actionId, string? reason = null) =>
        ChannelSignature.Stamp(new ChannelMessage
        {
            Id = Guid.NewGuid().ToString("N"), Channel = "slack", ChannelMessageId = messageId,
            Conversation = new Conversation { Id = AuthorConversation, Kind = ConversationKind.Direct },
            Author = new Participant { Id = AuthorSlackUser, DisplayName = "Fiona" }, Timestamp = DateTimeOffset.UtcNow, ReplyHandle = AuthorConversation,
            Raw = JsonDocument.Parse("{}").RootElement.Clone(), ReplyTo = new ReplyReference { ChannelMessageId = "1700.1" },
            Action = new ChannelAction { AskId = askId, ActionId = actionId, Reason = reason },
            Sender = new VerifiedSender { ProviderUserId = AuthorSlackUser, DisplayName = "Fiona", Workspace = "T0TESTTEAM" },
        }, ChatGateway, ChatSecret);
}
