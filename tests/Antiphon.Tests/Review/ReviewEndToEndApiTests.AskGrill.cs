using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Messaging;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Dtos;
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

/// <summary>GitHub #183: the grill's decisions on CARD-2339 (docs/features/015-actionable-asks/design.md, "Decisions").</summary>
public partial class ReviewEndToEndApiTests
{
    private const string JoConversation = "D0JO";

    /// <summary>
    /// Q5 and Q6, through the real review steps: jo sets how findings reach him (a digest only, his own cap, his own minimum severity
    /// Major; bad values are refused). The round raises a major and a minor finding: only the major one becomes an ask, and it reaches
    /// his Slack only in a digest, with no message of its own. mallory (made a recipient for the test) is refused <c>/wontfix</c>: only
    /// the PR author may. jo's <c>/wontfix &lt;reason&gt;</c> dismisses the finding through the finding response path (by design, with the
    /// reason), stamps the intent, writes a learn signal and answers the ask; the digest-only copy is never edited.
    /// </summary>
    [Test]
    public async Task An_authors_own_finding_preferences_choose_a_digest_and_severity_and_wontfix_from_the_author_dismisses_the_finding()
    {
        const int number = 18308;
        factory.Host.Open(number, "Release the lease, digest only", "jo", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.2);
        Applies(seed0001: 0.9, seed0002: 0.6, seed0004: 0.8, seed0006: 0.7);
        factory.Reviewer.Script(number, 1, MixedGroup,
            new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, "The lock is released before the flush completes",
                "The release runs while the save's flush is still pending."),
            new ScriptedFinding("SEED-0006", "minor", 0.8, "tests/LeaseTests.cs", TestsAnchor, "The test class has no test",
                "Add a test that saves and asserts the release."));
        using var client = factory.CreateClient();
        await LinkSlackAsync("jo", conversation: JoConversation, providerUserId: "U0JO");

        // The defaults: every finding including Minor, one message each, the same per-round cap.
        var defaults = await AsAsync(client, HttpMethod.Get, "/api/asks/preferences", "jo");
        (defaults.GetProperty("findingMinSeverity").GetString(), defaults.GetProperty("findingMaxPerRound").GetInt32(),
            defaults.GetProperty("findingDelivery").GetString()).ShouldBe(("Minor", 3, "each"));
        foreach (var bad in new object[] { new { findingDelivery = "sometimes" }, new { findingMaxPerRound = 99 }, new { findingMinSeverity = "Huge" } })
        {
            using var request = Request(HttpMethod.Put, "/api/asks/preferences", "jo", bad);
            using var refused = await client.SendAsync(request);
            refused.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity, JsonSerializer.Serialize(bad));
        }

        var own = await PreferencesAsync(client, "jo", new { findingDelivery = "digest", findingMinSeverity = "major", findingMaxPerRound = 5 });
        (own.GetProperty("findingDelivery").GetString(), own.GetProperty("findingMinSeverity").GetString(), own.GetProperty("findingMaxPerRound").GetInt32(),
            own.GetProperty("ownFindingMaxPerRound").GetInt32(), own.GetProperty("defaultFindingMaxPerRound").GetInt32()).ShouldBe(("digest", "Major", 5, 5, 3));

        var id = await StartRunAsync(client, number);
        await WaitForAsync(client, id, "AwaitingFixes");
        var findings = await FindingsAsync(client, id);
        var major = findings.Values.Single(f => f.GetProperty("severity").GetString() == "Major");
        findings.Values.ShouldContain(f => f.GetProperty("severity").GetString() == "Minor");

        var mark = factory.Messaging.SentReplies.Count;
        await SweepAsksAsync();
        var ask = (await AsAsync(client, HttpMethod.Get, "/api/asks", "jo")).EnumerateArray().ShouldHaveSingleItem("the minor finding is below jo's own minimum");
        var askId = ask.GetProperty("id").GetString()!;
        ask.GetProperty("subject").GetProperty("id").GetString().ShouldBe(major.GetProperty("id").GetString());
        var sent = SentSince(mark).Where(r => r.ConversationId == JoConversation).ToList();
        var digest = sent.ShouldHaveSingleItem("digest only: no message of its own");
        digest.Ask.ShouldBeNull();
        digest.Text!.ShouldStartWith("**Antiphon digest: 1 ask for jo**");
        digest.Text.ShouldContain(ask.GetProperty("title").GetString()!);
        digest.Text.ShouldContain("You get findings in digests only");
        mark = factory.Messaging.SentReplies.Count;
        await SweepAsksAsync();
        SentSince(mark).Where(r => r.ConversationId == JoConversation).ShouldBeEmpty("listed once");

        // Only the PR author may /wontfix (Q6); anyone else is refused with the reason, and nothing changes.
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Set<AskRecipient>().Add(new AskRecipient { Id = Guid.NewGuid(), AskId = Guid.Parse(askId), Login = "mallory", Reason = "test", AddedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }

        using (var refused = await SendActAsync(client, askId, "mallory", "/wontfix not worth it"))
        {
            refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
            var problem = await refused.Content.ReadFromJsonAsync<JsonElement>();
            problem.GetProperty("detail").GetString()!.ShouldContain("Only the pull request's author (jo) may /wontfix");
        }

        (await FindingsAsync(client, id)).Values.Single(f => f.GetProperty("id").GetString() == major.GetProperty("id").GetString())
            .GetProperty("status").GetString().ShouldBe("Open");

        var wontfix = await ActAsync(client, askId, "jo", "/wontfix the flush is synchronous here");
        wontfix.GetProperty("applied").GetBoolean().ShouldBeTrue();
        wontfix.GetProperty("reply").GetString()!.ShouldStartWith($"{major.GetProperty("key").GetString()} dismissed by jo: won't fix (the flush is synchronous here)");
        (wontfix.GetProperty("ask").GetProperty("state").GetString(), wontfix.GetProperty("ask").GetProperty("answerActionId").GetString())
            .ShouldBe(("Answered", "wontfix"));
        var dismissed = (await FindingsAsync(client, id)).Values.Single(f => f.GetProperty("id").GetString() == major.GetProperty("id").GetString());
        dismissed.GetProperty("status").GetString().ShouldBe("Dismissed");
        var evt = dismissed.GetProperty("events").EnumerateArray().ShouldHaveSingleItem();
        (evt.GetProperty("action").GetString(), evt.GetProperty("actorLogin").GetString(), evt.GetProperty("reasonCategory").GetString(),
            evt.GetProperty("text").GetString()).ShouldBe(("Dismiss", "jo", "ByDesign", "Won't fix: the flush is synchronous here"));
        evt.GetProperty("intent").GetProperty("outcome").GetString().ShouldBe("ByDesign");
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var findingId = Guid.Parse(major.GetProperty("id").GetString()!);
            var signal = (await scope.ServiceProvider.GetRequiredService<AppDbContext>().ReviewLearnSignals.AsNoTracking()
                .Where(s => s.FindingId == findingId).ToListAsync()).ShouldHaveSingleItem();
            (signal.Kind, signal.Classifier, signal.ActorLogin, signal.Outcome.ToString()).ShouldBe(("reply-intent", "ask", "jo", "ByDesign"));
        }

        mark = factory.Messaging.SentReplies.Count;
        await SweepAsksAsync();
        SentSince(mark).Where(r => r.ConversationId == JoConversation).ShouldBeEmpty("a digest-only copy has no message to edit");
    }

    /// <summary>
    /// Q7 for gates: a gate's ask never expires. Four hours on, one reminder goes in its thread and in the chat copy's thread; a day on,
    /// the recipients widen (to the gate's code owners and team, plus <c>Asks:Kinds:review-gate:WidenTo</c>) and the new recipient's
    /// linked chat gets the ask. Nothing acts on its own: the gate stays open.
    /// </summary>
    [Test]
    public async Task An_unanswered_gate_ask_reminds_after_four_hours_widens_after_a_day_and_never_acts_on_its_own()
    {
        const int number = 18309;
        factory.Host.Open(number, "Change the lease contract, unanswered", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.9);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        using var client = factory.CreateClient();
        await LinkSlackAsync("lee", conversation: "D0LEE9", providerUserId: "U0LEE9");
        await LinkSlackAsync("oli", conversation: "D0OLI", providerUserId: "U0OLI");
        var kinds = factory.Services.GetRequiredService<IOptions<AskSettings>>().Value.Kinds;
        kinds[AskKinds.ReviewGate] = new AskKindSettings { WidenTo = ["oli"] };
        try
        {
            var id = await StartRunAsync(client, number);
            var run = await WaitForGateAsync(client, id, "ApprovalGate");
            var gateId = OpenGate(run, "ApprovalGate").GetProperty("id").GetString()!;
            await SweepAsksAsync();
            var ask = (await AsAsync(client, HttpMethod.Get, "/api/asks", "lee")).EnumerateArray()
                .Single(a => a.GetProperty("subject").GetProperty("id").GetString() == gateId);
            var askId = ask.GetProperty("id").GetString()!;
            (ask.GetProperty("expiresAt").ValueKind, ask.GetProperty("escalation").GetString()).ShouldBe((JsonValueKind.Null, "expire"));
            SentSince(0).ShouldContain(r => r.Ask != null && r.Ask.Id == askId && r.ConversationId == "D0LEE9");

            // Four hours on: one reminder, in the thread and in the chat copy's thread.
            var mark = factory.Messaging.SentReplies.Count;
            await BackdateAskAsync(askId, TimeSpan.FromHours(5));
            await SweepAsksAsync();
            var reminded = await AsAsync(client, HttpMethod.Get, $"/api/asks/{askId}", "lee");
            reminded.GetProperty("thread").EnumerateArray().Where(t => t.GetProperty("kind").GetString() == "reminder")
                .ShouldHaveSingleItem().GetProperty("text").GetString()!.ShouldStartWith("Reminder: still waiting for lee since ");
            SentSince(mark).Where(r => r.ConversationId == "D0LEE9").ShouldHaveSingleItem().Text!.ShouldStartWith("Reminder: still waiting for lee");
            await SweepAsksAsync();
            (await AsAsync(client, HttpMethod.Get, $"/api/asks/{askId}", "lee")).GetProperty("thread").EnumerateArray()
                .Count(t => t.GetProperty("kind").GetString() == "reminder").ShouldBe(1, "one reminder");

            // A day on: the recipients widen and oli's chat gets the ask.
            mark = factory.Messaging.SentReplies.Count;
            await BackdateAskAsync(askId, TimeSpan.FromHours(20));
            await SweepAsksAsync();
            var widened = await AsAsync(client, HttpMethod.Get, $"/api/asks/{askId}", "lee");
            widened.GetProperty("recipients").EnumerateArray().Select(r => $"{r.GetProperty("login").GetString()}: {r.GetProperty("reason").GetString()}")
                .ShouldContain("oli: nobody answered in 1d");
            widened.GetProperty("thread").EnumerateArray().Select(t => t.GetProperty("text").GetString()!)
                .ShouldContain(t => t.StartsWith("Nobody answered in 1d; also asked ") && t.Contains("oli"));
            SentSince(mark).ShouldContain(r => r.Ask != null && r.Ask.Id == askId && r.ConversationId == "D0OLI");

            // Never acts on its own: days later the ask is still open and so is the gate.
            await BackdateAskAsync(askId, TimeSpan.FromDays(10));
            await SweepAsksAsync();
            (await AsAsync(client, HttpMethod.Get, $"/api/asks/{askId}", "oli")).GetProperty("state").GetString().ShouldBe("Open");
            run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
            (run.GetProperty("status").GetString(), OpenGate(run, "ApprovalGate").GetProperty("id").GetString()).ShouldBe(("AtGate", gateId));
        }
        finally
        {
            kinds.Remove(AskKinds.ReviewGate);
            // lee's gate ask stays open (that is the point), so a later ask test that links lee must not find this link too.
            await UnlinkChatAsync("lee");
            await UnlinkChatAsync("oli");
        }
    }

    /// <summary>Q7 for card questions and findings: one reminder after a day, then they expire (card questions after three days, findings after two).</summary>
    [Test]
    public async Task Card_question_and_finding_asks_remind_once_and_then_expire()
    {
        using var client = factory.CreateClient();
        Guid card, finding;
        await using (var scope = ReviewSystemViewer.CreateScope(factory.Services.GetRequiredService<IServiceScopeFactory>(), "antiphon"))
        {
            var asks = scope.ServiceProvider.GetRequiredService<IAskService>();
            card = (await asks.OpenAsync(new OpenAskRequest(AskKinds.CardQuestion, "card-grill", Guid.NewGuid().ToString("D"), "/api/cards/c/grill/s/page",
                "CARD-1: 1 question on \"Drafts\"", "- **q1** Where?", AskActions.CardQuestions([new AskQuestion("q1", "Where?", [new("A", "Here"), new("B", "There")])]),
                [new AskRecipientDto("kim", "named on the grill")], $"card-question:{Guid.NewGuid():D}", "agent-bot",
                Data: new Dictionary<string, string?> { ["questions"] = "q1" }), CancellationToken.None)).Id;
            finding = (await asks.OpenAsync(new OpenAskRequest(AskKinds.ReviewFinding, "review-finding", Guid.NewGuid().ToString("D"), null,
                "acme/widgets#1 F1 (minor): A finding", "body", AskActions.ReviewFinding(), [new AskRecipientDto("kim", "author of the pull request")],
                $"review-finding:{Guid.NewGuid():D}", "antiphon"), CancellationToken.None)).Id;
        }

        async Task<JsonElement> Ask(Guid ask) => await AsAsync(client, HttpMethod.Get, $"/api/asks/{ask:D}", "kim");
        static int Reminders(JsonElement ask) => ask.GetProperty("thread").EnumerateArray().Count(t => t.GetProperty("kind").GetString() == "reminder");

        await BackdateAskAsync(card.ToString("D"), TimeSpan.FromHours(25));
        await BackdateAskAsync(finding.ToString("D"), TimeSpan.FromHours(25));
        await SweepAsksAsync();
        foreach (var ask in new[] { await Ask(card), await Ask(finding) })
            (ask.GetProperty("state").GetString(), Reminders(ask)).ShouldBe(("Open", 1));

        await BackdateAskAsync(finding.ToString("D"), TimeSpan.FromHours(24));
        await BackdateAskAsync(card.ToString("D"), TimeSpan.FromHours(24));
        await SweepAsksAsync();
        (await Ask(finding)).GetProperty("state").GetString().ShouldBe("Expired", "a finding expires after two days");
        var stillOpen = await Ask(card);
        (stillOpen.GetProperty("state").GetString(), Reminders(stillOpen)).ShouldBe(("Open", 1), "reminded once only");

        await BackdateAskAsync(card.ToString("D"), TimeSpan.FromHours(24));
        await SweepAsksAsync();
        (await Ask(card)).GetProperty("state").GetString().ShouldBe("Expired", "a card question expires after three days");
    }

    /// <summary>
    /// Q8: the smoke test, hop by hop. With no linked chat account it says where to link (Inbox &gt; Chat accounts). With one, it opens
    /// a test ask, produces it to the outbound topic for the linked conversation, and waits for the gateway's delivery receipt: the
    /// receipt (signed, from the trusted gateway) arrives and every hop passes.
    /// </summary>
    [Test]
    public async Task The_smoke_test_reports_each_hop_and_passes_when_the_gateway_receipts_the_test_ask()
    {
        using var client = factory.CreateClient();
        var unlinked = await SmokeTestAsync(client, "sam", waitSeconds: 0);
        unlinked.GetProperty("ok").GetBoolean().ShouldBeFalse();
        var link = unlinked.GetProperty("hops").EnumerateArray().Single(h => h.GetProperty("name").GetString() == "link");
        link.GetProperty("ok").GetBoolean().ShouldBeFalse();
        link.GetProperty("detail").GetString()!.ShouldContain("Inbox > Chat accounts");

        await LinkSlackAsync("sam", conversation: "D0SAM", providerUserId: "U0SAM");
        var mark = factory.Messaging.SentReplies.Count;
        var running = SmokeTestAsync(client, "sam", waitSeconds: 30);
        ChannelReply? posted = null;
        for (var i = 0; i < 200 && posted is null; i++)
        {
            posted = SentSince(mark).FirstOrDefault(r => r.ConversationId == "D0SAM" && r.Ask is not null);
            if (posted is null)
                await Task.Delay(100);
        }

        posted.ShouldNotBeNull("the test ask was produced for sam's conversation");
        posted.Text!.ShouldContain("Antiphon smoke test");
        posted.Actions!.Select(a => a.Id).ShouldContain("ok");
        // The gateway's receipt comes after the copy is recorded (as a real gateway's would, after posting it).
        var testAsk = Guid.Parse(posted.Ask!.Id);
        for (var i = 0; i < 200; i++)
        {
            await using var scope = factory.Services.CreateAsyncScope();
            if ((await scope.ServiceProvider.GetRequiredService<IAskChatStore>().ListDeliveriesAsync(testAsk, CancellationToken.None)).Count > 0)
                break;
            await Task.Delay(100);
        }

        (await InboundAsync(Receipt("slack", "D0SAM", posted.Ask!.Id, posted.Ask.Version, "1800.1"))).ShouldBeTrue();

        var result = await running;
        var hops = result.GetProperty("hops").EnumerateArray().ToList();
        hops.Select(h => h.GetProperty("name").GetString()).ShouldBe(["settings", "link", "gateway", "open", "outbound", "receipt", "inbound"]);
        hops.Where(h => !h.GetProperty("ok").GetBoolean()).Select(h => $"{h.GetProperty("name").GetString()}: {h.GetProperty("detail").GetString()}")
            .ShouldBeEmpty();
        result.GetProperty("ok").GetBoolean().ShouldBeTrue();
        hops.Single(h => h.GetProperty("name").GetString() == "receipt").GetProperty("detail").GetString()!.ShouldContain("slack message 1800.1");
        result.GetProperty("askId").GetString().ShouldBe(posted.Ask.Id);
    }

    private static async Task<JsonElement> SmokeTestAsync(HttpClient client, string viewer, int waitSeconds)
    {
        using var request = Request(HttpMethod.Post, "/api/asks/smoke-test", viewer, new { waitSeconds });
        using var response = await client.SendAsync(request);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    /// <summary>Moves the ask's clock back by <paramref name="by"/> (opened, expiry and next step), as if that much time had passed.</summary>
    private async Task BackdateAskAsync(string askId, TimeSpan by)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var ask = await db.Set<Ask>().SingleAsync(a => a.Id == Guid.Parse(askId));
        ask.CreatedAt -= by;
        ask.ExpiresAt -= by;
        ask.NextDueAt -= by;
        await db.SaveChangesAsync();
    }
}
