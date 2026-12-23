using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Messaging;
using Antiphon.Messaging.Teams;
using Antiphon.Messaging.Tests.FakeTeams;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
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
        // The grill's Q5: every posted finding including Minor, by default.
        (prefs.GetProperty("findingAsks").GetBoolean(), prefs.GetProperty("findingMinSeverity").GetString()).ShouldBe((true, "Minor"));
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
            .ShouldBe(["/fixed", "/wontfix <reason>", "/dispute <reason>", "/fix [note]", "/explain", "/help"]);
        var delivered = SentSince(mark).Where(r => r.Ask?.Id == askId).ShouldHaveSingleItem();
        (delivered.Channel, delivered.ConversationId, delivered.Kind).ShouldBe(("slack", AuthorConversation, ChannelReplyKind.Question));
        delivered.Actions!.Select(a => a.Id).ShouldBe(["fixed", "wontfix", "dispute", "fix", "explain"]);
        delivered.Text!.ShouldContain("/fixed · /wontfix <reason> · /dispute <reason> · /fix [note] · /explain · /help");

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
    /// GitHub #183 phase 3: a finding's ask closes when the finding is settled another way. gina disputes F1 through the finding
    /// responses API (as from the review page): the next sweep answers the ask as hers (dispute) and edits the chat copy.
    /// </summary>
    [Test]
    public async Task A_finding_ask_closes_when_the_finding_is_answered_another_way()
    {
        const int number = 18304;
        factory.Host.Open(number, "Release the lease, answered on the page", "gina", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.2);
        Applies(seed0001: 0.9, seed0002: 0.6, seed0004: 0.8, seed0006: 0.7);
        factory.Reviewer.Script(number, 1, MixedGroup,
            new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, "The lock is released before the flush completes",
                "The release runs while the save's flush is still pending."));
        using var client = factory.CreateClient();
        await LinkSlackAsync("gina");
        var id = await StartRunAsync(client, number);
        await WaitForAsync(client, id, "AwaitingFixes");
        var f1 = (await FindingsAsync(client, id))["F1"];
        await SweepAsksAsync();
        var askId = (await AsAsync(client, HttpMethod.Get, "/api/asks", "gina")).EnumerateArray().ShouldHaveSingleItem().GetProperty("id").GetString()!;

        using (var dispute = Request(HttpMethod.Post, $"/api/review-findings/{f1.GetProperty("id").GetString()}/responses", "gina",
                   new { action = "Dispute", text = "By design: the flush is synchronous here." }))
        using (var disputed = await client.SendAsync(dispute))
            disputed.StatusCode.ShouldBe(HttpStatusCode.OK, await disputed.Content.ReadAsStringAsync());
        var mark = factory.Messaging.SentReplies.Count;
        await SweepAsksAsync();

        var closed = await AsAsync(client, HttpMethod.Get, $"/api/asks/{askId}", "gina");
        (closed.GetProperty("state").GetString(), closed.GetProperty("answeredBy").GetString(), closed.GetProperty("answerActionId").GetString())
            .ShouldBe(("Answered", "gina", "dispute"));
        closed.GetProperty("closedReason").GetString().ShouldBe("Settled on the finding itself: Disputed (gina).");
        var edit = SentSince(mark).Where(r => r.Ask?.Id == askId).ShouldHaveSingleItem();
        (edit.Kind, edit.ConversationId).ShouldBe((ChannelReplyKind.Answer, AuthorConversation));
    }

    /// <summary>
    /// GitHub #236 acceptance, from the chat ask: jules's PR was built by an agent task on its head branch. Pressing "Send agent to fix"
    /// on the finding's ask resumes that agent with the finding (and jules's note) as its brief, records the fix on the change as
    /// jules's, answers the ask with the fix action and tells jules what happened.
    /// </summary>
    [Test]
    public async Task Send_agent_to_fix_from_a_finding_ask_resumes_the_agent_that_built_the_change()
    {
        const int number = 18307;
        factory.Host.Open(number, "Release the lease, fixed by the agent", "jules", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.2);
        Applies(seed0001: 0.9, seed0002: 0.6, seed0004: 0.8, seed0006: 0.7);
        factory.Reviewer.Script(number, 1, MixedGroup,
            new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, "The lock is released before the flush completes",
                "The release runs while the save's flush is still pending."));
        var prior = await SeedBuildingTaskAsync($"fix/pr-{number}", "jules");
        using var client = factory.CreateClient();
        await LinkSlackAsync("jules");
        try
        {
            var id = await StartRunAsync(client, number);
            await WaitForAsync(client, id, "AwaitingFixes");
            var f1 = (await FindingsAsync(client, id))["F1"];
            await SweepAsksAsync();
            var askId = (await AsAsync(client, HttpMethod.Get, "/api/asks", "jules")).EnumerateArray().ShouldHaveSingleItem().GetProperty("id").GetString()!;

            var mark = factory.Messaging.SentReplies.Count;
            (await InboundAsync(Press("1700.3", askId, "fix", "keep the lease API"))).ShouldBeTrue();
            var reply = SentSince(mark).Where(r => r.Ask is null).ShouldHaveSingleItem().Text!;
            reply.ShouldStartWith("jules sent the agent that built the change to fix F1 (task ");
            reply.ShouldEndWith("); it pushes to the PR branch and the next round verifies it.");
            var answered = await AsAsync(client, HttpMethod.Get, $"/api/asks/{askId}", "jules");
            (answered.GetProperty("state").GetString(), answered.GetProperty("answerActionId").GetString()).ShouldBe(("Answered", "fix"));

            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var runId = Guid.Parse(id);
            var fix = (await db.Set<ChangeFix>().AsNoTracking().Where(f => f.RunId == runId).ToListAsync()).ShouldHaveSingleItem();
            (fix.StartedBy, fix.Automatic, fix.Mode, fix.Reason).ShouldBe(("jules", false, ChangeFix.ModeResumed, "Sent from the F1 ask by jules"));
            fix.FindingIds.ShouldBe([Guid.Parse(f1.GetProperty("id").GetString()!)]);
            var task = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == fix.AgentTaskId);
            (task.FollowUpOfTaskId, task.OwnerLogin).ShouldBe((prior, "jules"));
            task.Goal.ShouldContain($"git push origin HEAD:fix/pr-{number}");
            task.Goal.ShouldContain("Note from jules: keep the lease API");
            task.Goal.ShouldContain("The lock is released before the flush completes (finding F1)");
        }
        finally
        {
            await UnlinkChatAsync("jules");
        }
    }

    /// <summary>An agent task that built <paramref name="branch"/> for <paramref name="owner"/>, on an idle pool delegate.</summary>
    private async Task<Guid> SeedBuildingTaskAsync(string branch, string owner)
    {
        var directory = Directory.CreateTempSubdirectory("e2e236-").FullName;
        var now = DateTime.UtcNow;
        var agent = new Agent
        {
            Id = Guid.NewGuid(), Name = $"e2e236-{Guid.NewGuid():N}"[..15], Slug = $"e2e236-{Guid.NewGuid():N}"[..15], WorkingDirectory = directory,
            Details = "The delegate that built the branch.", Status = AgentStatus.Idle, IsPoolDelegate = true, CreatedAt = now, UpdatedAt = now,
        };
        var task = new AgentTask
        {
            Id = Guid.NewGuid(), Title = "Build the lease release", Goal = "Build the lease release", WorkingDirectory = directory,
            Status = AgentTaskStatus.Succeeded, Role = AgentTaskRole.Code, AgentId = agent.Id, WorktreeBranch = branch, OwnerLogin = owner, CreatedAt = now,
        };
        task.RootTaskId = task.Id;
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Agents.Add(agent);
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();
        return task.Id;
    }

    /// <summary>
    /// GitHub #183 phase 4 acceptance, Teams and delivery receipts: hana's chat account is in Teams. Her finding's ask reaches a
    /// fake Bot Framework through the real Teams adapter as an Adaptive Card with the ask's buttons. The gateway's delivery receipt
    /// (signed, from the trusted gateway) tells Antiphon the card's id; a receipt from an untrusted gateway is dropped. When the
    /// finding is settled on the review page, the router edits the card by that id, so a restarted gateway with no memory of the card
    /// updates it in place instead of posting a new one.
    /// </summary>
    [Test]
    public async Task A_finding_ask_reaches_teams_as_a_card_and_the_receipted_card_is_updated_in_place()
    {
        const int number = 18305;
        factory.Host.Open(number, "Release the lease, in Teams", "hana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.2);
        Applies(seed0001: 0.9, seed0002: 0.6, seed0004: 0.8, seed0006: 0.7);
        factory.Reviewer.Script(number, 1, MixedGroup,
            new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, "The lock is released before the flush completes",
                "The release runs while the save's flush is still pending."));
        await using var teams = new FakeTeamsServer();
        await teams.StartAsync();
        TeamsChannelAdapter TeamsAdapter() => new(new HttpClient(), new TeamsSettings
        {
            AppId = FakeTeamsServer.AppId, AppPassword = FakeTeamsServer.AppPassword, TokenUrl = teams.TokenUrl, ServiceUrl = teams.ServiceUrl,
        }, NullLogger<TeamsChannelAdapter>.Instance);
        using var client = factory.CreateClient();
        await LinkSlackAsync("hana", provider: "teams", conversation: "a:hana", workspace: "tenant-1");
        var id = await StartRunAsync(client, number);
        await WaitForAsync(client, id, "AwaitingFixes");
        var f1 = (await FindingsAsync(client, id))["F1"];
        var mark = factory.Messaging.SentReplies.Count;
        await SweepAsksAsync();
        var askId = (await AsAsync(client, HttpMethod.Get, "/api/asks", "hana")).EnumerateArray().ShouldHaveSingleItem().GetProperty("id").GetString()!;
        var delivered = SentSince(mark).Where(r => r.Ask?.Id == askId).ShouldHaveSingleItem();
        (delivered.Channel, delivered.ConversationId).ShouldBe(("teams", "a:hana"));

        // The gateway posts it through the Teams adapter: an Adaptive Card with the finding's buttons.
        await using (var adapter = TeamsAdapter())
        {
            var posted = await adapter.SendAsync(delivered, CancellationToken.None);
            posted.Ok.ShouldBeTrue(posted.Error);
            var card = teams.SentActivities.ShouldHaveSingleItem().Body["attachments"]![0]!["content"]!;
            card["actions"]!.AsArray().Select(a => (string?)a!["title"]).ShouldBe(["Fixed", "Won't fix", "Dispute", "Send agent to fix", "Explain"]);
            card["body"]!.AsArray().ShouldContain(b => (string?)b!["type"] == "Input.Text", "wontfix and dispute need a reason");

            // Its delivery receipt: dropped from an untrusted gateway, recorded from the trusted one.
            (await InboundAsync(Receipt("teams", "a:hana", askId, delivered.Ask!.Version, posted.ChannelMessageId!, gateway: "gw-rogue"))).ShouldBeTrue();
            (await InboundAsync(Receipt("teams", "a:hana", askId, delivered.Ask!.Version, posted.ChannelMessageId!))).ShouldBeTrue();
        }

        // Settled on the review page; a restarted gateway (a new adapter) still updates the card in place, by the receipted id.
        using (var dispute = Request(HttpMethod.Post, $"/api/review-findings/{f1.GetProperty("id").GetString()}/responses", "hana",
                   new { action = "Dispute", text = "By design." }))
        using (var disputed = await client.SendAsync(dispute))
            disputed.StatusCode.ShouldBe(HttpStatusCode.OK, await disputed.Content.ReadAsStringAsync());
        mark = factory.Messaging.SentReplies.Count;
        await SweepAsksAsync();
        var edit = SentSince(mark).Where(r => r.Ask?.Id == askId).ShouldHaveSingleItem();
        edit.EditMessageId.ShouldBe("act-1", "learnt from the delivery receipt");
        await using (var restarted = TeamsAdapter())
            (await restarted.SendAsync(edit, CancellationToken.None)).ChannelMessageId.ShouldBe("act-1");
        teams.SentActivities.Count.ShouldBe(1, "updated, not posted again");
        var updated = teams.UpdatedActivities.ShouldHaveSingleItem();
        updated.Id.ShouldBe("act-1");
        updated.Body["attachments"]![0]!["content"]!["actions"]!.AsArray().ShouldBeEmpty();
        ((string?)updated.Body["attachments"]![0]!["content"]!["body"]![0]!["text"])!.ShouldContain("Answered by hana at ");
    }

    /// <summary>
    /// GitHub #183 phase 4 acceptance, quiet hours and digests: ines's quiet hours cover now, so her low-urgency finding ask is not
    /// sent (it waits in the inbox). Once her quiet hours are over, the next sweep sends one digest message listing it, and then the
    /// ask itself with its actions. Urgent kinds (gates) are always sent at once (Asks:Digest:ImmediateKinds).
    /// </summary>
    [Test]
    public async Task A_quiet_hours_author_gets_a_digest_instead_of_an_immediate_message_for_a_finding()
    {
        const int number = 18306;
        factory.Host.Open(number, "Release the lease, after hours", "ines", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.2);
        Applies(seed0001: 0.9, seed0002: 0.6, seed0004: 0.8, seed0006: 0.7);
        factory.Reviewer.Script(number, 1, MixedGroup,
            new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, "The lock is released before the flush completes",
                "The release runs while the save's flush is still pending."));
        using var client = factory.CreateClient();
        await LinkSlackAsync("ines");
        var now = DateTime.UtcNow;
        string Window(int fromHours, int toHours) => $"{now.AddHours(fromHours):HH:mm}-{now.AddHours(toHours):HH:mm}";
        var quiet = await PreferencesAsync(client, "ines", new { quietHours = Window(-2, 2), timeZone = "UTC" });
        (quiet.GetProperty("quietHours").GetString(), quiet.GetProperty("timeZone").GetString()).ShouldBe((Window(-2, 2), "UTC"));
        quiet.GetProperty("immediateKinds").EnumerateArray().Select(k => k.GetString()).ShouldBe(["review-gate", "agent-question"]);
        using (var bad = Request(HttpMethod.Put, "/api/asks/preferences", "ines", new { quietHours = "late" }))
        using (var refused = await client.SendAsync(bad))
            refused.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);

        var id = await StartRunAsync(client, number);
        await WaitForAsync(client, id, "AwaitingFixes");
        var mark = factory.Messaging.SentReplies.Count;
        await SweepAsksAsync();
        var ask = (await AsAsync(client, HttpMethod.Get, "/api/asks", "ines")).EnumerateArray().ShouldHaveSingleItem("it waits in the inbox");
        var askId = ask.GetProperty("id").GetString()!;
        SentSince(mark).Where(r => r.ConversationId == AuthorConversation).ShouldBeEmpty("quiet hours: nothing is sent at once");

        // Quiet hours over: one digest that lists the ask, then the ask itself with its actions.
        await PreferencesAsync(client, "ines", new { quietHours = Window(3, 4) });
        await SweepAsksAsync();
        var sent = SentSince(mark).Where(r => r.ConversationId == AuthorConversation).ToList();
        sent.Count.ShouldBe(2);
        sent[0].Ask.ShouldBeNull();
        sent[0].Text!.ShouldStartWith("**Antiphon digest: 1 ask for ines**");
        sent[0].Text.ShouldContain(ask.GetProperty("title").GetString()!);
        sent[1].Ask!.Id.ShouldBe(askId);
        sent[1].Actions!.Select(a => a.Id).ShouldBe(["fixed", "wontfix", "dispute", "fix", "explain"]);
        (await AsAsync(client, HttpMethod.Get, "/api/asks/preferences", "ines")).GetProperty("lastDigestAt").ValueKind.ShouldBe(JsonValueKind.String);

        // Nothing more to digest: the next sweep sends nothing.
        mark = factory.Messaging.SentReplies.Count;
        await SweepAsksAsync();
        SentSince(mark).Where(r => r.ConversationId == AuthorConversation).ShouldBeEmpty();
    }

    /// <summary>A gateway's delivery receipt for an ask's message, stamped and signed as the gateway's outbound does.</summary>
    private static ChannelMessage Receipt(string channel, string conversation, string askId, int version, string messageId, string gateway = ChatGateway) =>
        ChannelSignature.Stamp(new ChannelMessage
        {
            Id = Guid.NewGuid().ToString("N"), Channel = channel, ChannelMessageId = $"receipt:{askId}:{version}:{messageId}",
            Conversation = new Conversation { Id = conversation, Kind = ConversationKind.Direct },
            Author = new Participant { Id = gateway, IsSelf = true }, Timestamp = DateTimeOffset.UtcNow, ReplyHandle = conversation,
            Raw = JsonDocument.Parse("{}").RootElement.Clone(),
            Sender = new VerifiedSender { ProviderUserId = gateway },
            Receipt = new ChannelDeliveryReceipt { AskId = askId, Version = version, ChannelMessageId = messageId },
        }, gateway, gateway == ChatGateway ? ChatSecret : "rogue-secret");

    private static async Task<string> StartRunAsync(HttpClient client, int number)
    {
        using var start = Request(HttpMethod.Post, "/api/review-runs", "lee", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
        using var created = await client.SendAsync(start);
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        return (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
    }

    /// <summary>A Slack account linked to <paramref name="login"/> (the /link flow itself is covered by the phase 2 test).</summary>
    private async Task LinkSlackAsync(string login, string provider = "slack", string conversation = AuthorConversation, string workspace = "T0TESTTEAM",
        string providerUserId = AuthorSlackUser)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IAskChatStore>().AddLinkAsync(new ChatIdentityLink
        {
            Id = Guid.NewGuid(), Provider = provider, Workspace = workspace, ProviderUserId = providerUserId, DisplayName = login, Login = login,
            ConversationId = conversation, ReplyHandle = conversation, GatewayId = ChatGateway, Enabled = true, CreatedAt = DateTime.UtcNow,
        }, login, CancellationToken.None);
    }

    /// <summary>Revokes every active chat link of <paramref name="login"/>: the class shares one database, so a test that links a login unlinks it.</summary>
    private async Task UnlinkChatAsync(string login)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IAskChatStore>();
        foreach (var link in await store.ListLinksAsync(login, includeRevoked: false, CancellationToken.None))
            (await store.UpdateLinkAsync(link.Id, login, enabled: null, revoke: true, DateTime.UtcNow, CancellationToken.None)).ShouldBeTrue();
    }

    private static Task<JsonElement> PreferencesAsync(HttpClient client, string viewer, bool findingAsks) =>
        PreferencesAsync(client, viewer, new { findingAsks });

    private static async Task<JsonElement> PreferencesAsync(HttpClient client, string viewer, object body)
    {
        using var request = Request(HttpMethod.Put, "/api/asks/preferences", viewer, body);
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
