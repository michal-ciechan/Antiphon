using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Messaging;
using Antiphon.Messaging.Client;
using Antiphon.Messaging.Client.Testing;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// GitHub #182 acceptance, end to end through the HTTP API on a real card: an agent starts a grill and gets a link; two people
/// answer and the card shows each answer and the disagreement, which the decider settles; a question whose condition an answer
/// rules out is never in that person's page state; sends made with no agent attached queue and are delivered when one is; a
/// thread question reaches the agent and its reply and follow-up question appear; an unknown send action is queued, not refused;
/// the agent's proposal is a diff and accepting it is a card revision; agent-provided HTML is served sandboxed and talks back
/// only through the bridge.
/// </summary>
[NotInParallel]
[ClassDataSource<CardGrillApiTests.GrillWebAppFactory>(Shared = SharedType.PerTestSession)]
[Category("Integration")]
public sealed class CardGrillApiTests(CardGrillApiTests.GrillWebAppFactory factory)
{
    private Guid _projectId;

    [Before(Test)]
    public async Task ResetAsync()
    {
        await factory.ResetAsync();
        factory.Agent.Reset();
    }

    [After(Test)]
    public async Task CleanupAsync()
    {
        if (_projectId == Guid.Empty)
            return;
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var boardIds = await db.Boards.Where(b => b.ProjectId == _projectId).Select(b => b.Id).ToListAsync();
        var cardIds = await db.Cards.Where(c => boardIds.Contains(c.BoardId)).Select(c => c.Id).ToListAsync();
        await db.Set<InboxItem>().Where(i => i.CardId != null && cardIds.Contains(i.CardId.Value)).ExecuteDeleteAsync();
        await db.CardRevisions.Where(r => cardIds.Contains(r.CardId)).ExecuteDeleteAsync();
        await db.CardComments.Where(c => cardIds.Contains(c.CardId)).ExecuteDeleteAsync();
        await db.Cards.Where(c => boardIds.Contains(c.BoardId)).ExecuteDeleteAsync();
        await db.BoardWorkflowDefinitions.Where(d => boardIds.Contains(d.BoardId)).ExecuteDeleteAsync();
        await db.BoardColumns.Where(c => boardIds.Contains(c.BoardId)).ExecuteDeleteAsync();
        await db.Boards.Where(b => boardIds.Contains(b.Id)).ExecuteDeleteAsync();
        await db.Projects.Where(p => p.Id == _projectId).ExecuteDeleteAsync();
        _projectId = Guid.Empty;
    }

    private const string RoundOne = """
        {"agent":{"status":"waiting"},"questions":[
          {"id":"q1","round":1,"title":"Where do drafts live?","body":"Everything else hangs on it.","level":"careful","levelReason":"high stakes, close call",
           "options":[{"k":"A","text":"Postgres"},{"k":"B","text":"Files"}],"rec":{"option":"A","why":"One store to back up."}},
          {"id":"q2","round":1,"title":"How are file drafts backed up?","showIf":{"q":"q1","in":["B"]},
           "options":[{"k":"A","text":"Nightly copy"},{"k":"B","text":"Git"}],"rec":{"option":"B","why":"History for free."}},
          {"id":"q3","round":1,"title":"Who may edit?","options":[{"k":"A","text":"Owner"},{"k":"B","text":"Anyone"}],"rec":{"option":"A","why":"Fewer surprises."}}]}
        """;

    [Test]
    public async Task Two_people_answer_the_card_shows_both_and_the_disagreement_branching_hides_an_out_of_scope_question_and_the_decider_settles()
    {
        var card = await SeedAsync();
        using var agent = Client("agent-bot");
        var start = await agent.PostAsJsonAsync($"/api/cards/{card.Id}/grill", new
        {
            topic = "Draft storage", intent = "Decide where drafts live.", people = new[] { "alice", "bob" }, decider = "carol",
            patch = JsonNode.Parse(RoundOne),
        });
        start.StatusCode.ShouldBe(HttpStatusCode.Created, await start.Content.ReadAsStringAsync());
        var started = (await start.Content.ReadFromJsonAsync<JsonObject>())!;
        var sessionId = (string)started["sessionId"]!;
        var pageUrl = (string)started["pageUrl"]!;
        pageUrl.ShouldBe($"/api/cards/{card.Id}/grill/{sessionId}/page");
        ((int)started["summary"]!["questions"]!).ShouldBe(3);

        using var alice = Client("alice");
        using var bob = Client("bob");
        using var carol = Client("carol");
        using var mallory = Client("mallory");
        (await mallory.GetAsync(pageUrl)).StatusCode.ShouldBe(HttpStatusCode.NotFound, "only the people asked open it");
        var page = await alice.GetStringAsync(pageUrl);
        page.ShouldContain("Antiphon grill adapter");
        page.ShouldContain("Send to Agent", Case.Sensitive, "upstream's page itself");
        (await alice.GetFromJsonAsync<JsonArray>("/api/inbox"))!.ShouldContain(i => (string)i!["kind"]! == "grill-asked");

        (await Send(alice, pageUrl, """{"actions":[{"q":"q1","type":"answer","kind":"accept"}]}""")).ShouldBe(1);
        var bobAnswer = await bob.PostAsJsonAsync($"/api/cards/{card.Id}/grill/{sessionId}/answers", new { question = "q1", option = "B", note = "Files diff well." });
        bobAnswer.StatusCode.ShouldBe(HttpStatusCode.OK, await bobAnswer.Content.ReadAsStringAsync());

        var status = (await carol.GetFromJsonAsync<JsonObject>($"/api/cards/{card.Id}/grill/{sessionId}"))!;
        var q1 = Question(status, "q1");
        ((bool)q1["disputed"]!).ShouldBeTrue("alice picked A and bob B");
        ((string)q1["status"]!).ShouldBe("reopened");
        q1["answers"]!.AsArray().Select(a => $"{a!["by"]}={a["label"]}").ShouldBe(["alice=A: Postgres", "bob=B: Files"]);
        (await carol.GetFromJsonAsync<JsonArray>("/api/inbox"))!.ShouldContain(i => (string)i!["kind"]! == "grill-disagreement");

        // Branching: q2 is shown only if q1 is B. Alice answered A: never in her state. Bob answered B: it is in his.
        var aliceState = JsonNode.Parse(await alice.GetStringAsync($"{pageUrl}/state"))!;
        Ids(aliceState).ShouldBe(["q1", "q3"]);
        ((string)aliceState["note"]!).ShouldContain("q2 (shown only if q1 is B)");
        ((string)Question(aliceState, "q1")["status"]!).ShouldBe("answered", "her own answer shows on her page");
        Ids(JsonNode.Parse(await bob.GetStringAsync($"{pageUrl}/state"))!).ShouldBe(["q1", "q2", "q3"]);

        // Only the owner or the decider settles.
        (await alice.PostAsJsonAsync($"/api/cards/{card.Id}/grill/{sessionId}/questions/q1/settle", new { option = "A" })).StatusCode
            .ShouldBe(HttpStatusCode.Forbidden);
        var settled = await carol.PostAsJsonAsync($"/api/cards/{card.Id}/grill/{sessionId}/questions/q1/settle", new { option = "B", reason = "Files diff well." });
        settled.StatusCode.ShouldBe(HttpStatusCode.OK, await settled.Content.ReadAsStringAsync());
        var decided = (await settled.Content.ReadFromJsonAsync<JsonObject>())!;
        ((string)decided["settledBy"]!).ShouldBe("carol");
        ((string)decided["status"]!).ShouldBe("answered");
        ((string)decided["decisionLabel"]!).ShouldBe("B: Files");

        var decisions = (await carol.GetFromJsonAsync<JsonObject>($"/api/cards/{card.Id}/decisions"))!;
        ((string)decisions["markdown"]!).ShouldContain("**q1 Where do drafts live?**: B: Files. Why: Files diff well. (decided by carol)");
    }

    [Test]
    public async Task Sends_queue_without_an_agent_reach_it_when_attached_and_its_thread_reply_and_follow_up_question_appear()
    {
        var card = await SeedAsync();
        using var agent = Client("agent-bot");
        var started = await StartAsync(agent, card.Id.ToString(), new { topic = "Draft storage", patch = JsonNode.Parse(RoundOne) });
        var sessionId = (string)started["sessionId"]!;
        var pageUrl = (string)started["pageUrl"]!;
        using var alice = Client("alice");

        JsonNode.Parse(await alice.GetStringAsync($"{pageUrl}/listener"))!["listening"]!.GetValue<bool>().ShouldBeFalse("no agent attached");
        (await Send(alice, pageUrl, """{"actions":[{"q":"q3","type":"thread","text":"What does each option cost us?"}]}""")).ShouldBe(1);
        (await Send(alice, pageUrl, """{"actions":[{"type":"summarize","detail":"a newer page's action"}]}""")).ShouldBe(2, "an unknown action is queued, not refused");
        factory.Agent.Messages.ShouldBeEmpty();
        var pending = (await agent.GetFromJsonAsync<JsonArray>($"/api/cards/{card.Id}/grill/{sessionId}/pending"))!;
        pending.Select(p => (int)p!["seq"]!).ShouldBe([1, 2]);
        var thread = pending[0]!["actions"]![0]!;
        ((string)thread["by"]!).ShouldBe("alice");
        ((bool)thread["recorded"]!).ShouldBeTrue("the message is already in the thread with its author");
        var q3Thread = Question(JsonNode.Parse(await alice.GetStringAsync($"{pageUrl}/state"))!, "q3")["thread"]!.AsArray();
        ((string)q3Thread.Single()!["by"]!).ShouldBe("alice");

        factory.Agent.Attached = true;
        JsonNode.Parse(await alice.GetStringAsync($"{pageUrl}/listener"))!["listening"]!.GetValue<bool>().ShouldBeTrue();
        var resumed = await agent.PostAsync($"/api/cards/{card.Id}/grill/{sessionId}/resume", null);
        ((int)(await resumed.Content.ReadFromJsonAsync<JsonObject>())!["delivered"]!).ShouldBe(2);
        var message = factory.Agent.Messages.Single().Message;
        message.ShouldContain("\"seq\":1");
        message.ShouldContain("\"type\":\"summarize\"");
        message.ShouldContain($"/api/cards/{card.Id}/grill/{sessionId}/patch");

        var patched = await agent.PostAsync($"/api/cards/{card.Id}/grill/{sessionId}/patch", new StringContent("""
            {"agent":{"status":"waiting","handled":2},"questions":[
              {"id":"q3","thread":[{"who":"agent","text":"Owner-only costs nothing; anyone needs an audit log."}]},
              {"id":"q4","round":2,"deps":["q3"],"title":"Do we need an audit log?","options":[{"k":"A","text":"Yes"},{"k":"B","text":"No"}],
               "rec":{"option":"A","why":"Cheap insurance."}}]}
            """, Encoding.UTF8, "application/json"));
        patched.StatusCode.ShouldBe(HttpStatusCode.OK, await patched.Content.ReadAsStringAsync());
        ((int)(await patched.Content.ReadFromJsonAsync<JsonObject>())!["handled"]!).ShouldBe(2);
        var state = JsonNode.Parse(await alice.GetStringAsync($"{pageUrl}/state"))!;
        Question(state, "q3")["thread"]!.AsArray().Select(m => (string)m!["who"]!).ShouldBe(["user", "agent"]);
        Ids(state).ShouldContain("q4", "the follow-up question the agent added from the thread");

        var refused = await agent.PostAsync($"/api/cards/{card.Id}/grill/{sessionId}/patch", new StringContent("""{"questions":[{"id":"q9","status":"open"}]}"""));
        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        ((string)JsonNode.Parse(await refused.Content.ReadAsStringAsync())!["detail"]!).ShouldContain("no question \"q9\" in state.json");

        (await Send(alice, pageUrl, """{"actions":[{"q":"q4","type":"answer","kind":"option","option":"A"}]}""")).ShouldBe(3);
        factory.Agent.Messages.Count.ShouldBe(2, "an attached agent gets each send as it is made");
        (await alice.PostAsync($"{pageUrl}/send", new StringContent("""{"actions":[]}"""))).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        using var forged = new HttpRequestMessage(HttpMethod.Post, $"{pageUrl}/send") { Content = new StringContent("""{"actions":[{"type":"finish"}]}""") };
        forged.Headers.Add("Origin", "null");
        (await alice.SendAsync(forged)).StatusCode.ShouldBe(HttpStatusCode.Forbidden, "the sandboxed visual's opaque origin");
    }

    [Test]
    public async Task The_agents_proposed_requirements_are_a_diff_and_accepting_them_saves_a_card_revision()
    {
        var card = await SeedAsync();
        using var agent = Client("agent-bot");
        var started = await StartAsync(agent, card.Id.ToString(), new { topic = "Draft storage", decider = "carol", patch = JsonNode.Parse(RoundOne) });
        var sessionId = (string)started["sessionId"]!;
        var proposed = await agent.PostAsJsonAsync($"/api/cards/{card.Id}/proposals", new
        {
            sessionId, checkpoint = "final", reason = "From the grill's decisions",
            description = "Body\n\n## Requirements\n- Drafts live in files, backed up with git.\n", designDoc = "# Draft storage design",
        });
        proposed.StatusCode.ShouldBe(HttpStatusCode.Created, await proposed.Content.ReadAsStringAsync());
        var proposal = (await proposed.Content.ReadFromJsonAsync<JsonObject>())!;
        ((string)proposal["diff"]!).ShouldContain("+## Requirements");
        ((string)proposal["diff"]!).ShouldContain(" Body");
        using var carol = Client("carol");
        (await carol.GetFromJsonAsync<JsonArray>("/api/inbox?unread=true"))!.ShouldContain(i => (string)i!["kind"]! == "card-proposal");

        using var alice = Client("alice");
        (await alice.PostAsJsonAsync($"/api/cards/{card.Id}/proposals/{proposal["id"]}/accept", new { })).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        var before = await RevisionCountAsync(card.Id);
        var accepted = await carol.PostAsJsonAsync($"/api/cards/{card.Id}/proposals/{proposal["id"]}/accept", new { });
        accepted.StatusCode.ShouldBe(HttpStatusCode.OK, await accepted.Content.ReadAsStringAsync());
        var result = (await accepted.Content.ReadFromJsonAsync<JsonObject>())!;
        ((string)result["status"]!).ShouldBe("accepted");
        ((int)result["revisionNumber"]!).ShouldBe(before + 1);
        var updated = (await carol.GetFromJsonAsync<JsonObject>($"/api/cards/{card.Id}"))!;
        ((string)updated["description"]!).ShouldContain("Drafts live in files");
        var revisions = (await carol.GetFromJsonAsync<JsonArray>($"/api/cards/{card.Id}/revisions"))!;
        revisions.ShouldContain(r => (string?)r!["editedBy"] == "carol" && ((string?)r["description"] ?? "") == "Body");
        (await carol.PostAsJsonAsync($"/api/cards/{card.Id}/proposals/{proposal["id"]}/reject", new { })).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var told = (await agent.GetFromJsonAsync<JsonArray>($"/api/cards/{card.Id}/grill/{sessionId}/pending"))!;
        told.SelectMany(e => e!["actions"]!.AsArray()).ShouldContain(a => (string)a!["type"]! == "proposal" && (string)a["status"]! == "accepted");
    }

    [Test]
    public async Task Agent_provided_HTML_is_served_sandboxed_and_reaches_Antiphon_only_through_the_bridge()
    {
        var card = await SeedAsync();
        using var agent = Client("agent-bot");
        var started = await StartAsync(agent, card.Id.ToString(), new { topic = "Draft storage", patch = JsonNode.Parse(RoundOne) });
        var sessionId = (string)started["sessionId"]!;
        var pageUrl = (string)started["pageUrl"]!;
        using var alice = Client("alice");
        (await alice.GetAsync($"{pageUrl}/visual")).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        const string html = "<!doctype html><html><head><title>v1</title></head><body><script>fetch('/api/cards').catch(()=>{})</script>Draft flow</body></html>";
        var published = await agent.PostAsJsonAsync($"/api/cards/{card.Id}/agent-pages", new { name = "visual", kind = "html", content = html, sessionId });
        published.StatusCode.ShouldBe(HttpStatusCode.Created, await published.Content.ReadAsStringAsync());
        ((int)(await published.Content.ReadFromJsonAsync<JsonObject>())!["version"]!).ShouldBe(1);
        (await agent.PostAsJsonAsync($"/api/cards/{card.Id}/agent-pages", new { name = "visual", kind = "html", content = html.Replace("v1", "v2"), sessionId }))
            .StatusCode.ShouldBe(HttpStatusCode.Created);

        var visual = await alice.GetAsync($"{pageUrl}/visual");
        visual.StatusCode.ShouldBe(HttpStatusCode.OK);
        var csp = visual.Headers.GetValues("Content-Security-Policy").Single();
        csp.ShouldStartWith("sandbox allow-scripts");
        csp.ShouldContain("connect-src 'none'");
        (await visual.Content.ReadAsStringAsync()).ShouldContain("<title>v2</title>");

        var host = await alice.GetStringAsync($"/api/cards/{card.Id}/agent-pages/visual?v=1");
        host.ShouldContain("sandbox=\"allow-scripts\"");
        host.ShouldContain("/content?v=1");
        var content = await alice.GetAsync($"/api/cards/{card.Id}/agent-pages/visual/content?v=1");
        content.Headers.GetValues("Content-Security-Policy").Single().ShouldContain("sandbox allow-scripts");
        (await content.Content.ReadAsStringAsync()).ShouldContain("window.antiphon=");

        var bridged = await alice.PostAsJsonAsync($"/api/cards/{card.Id}/agent-pages/visual/bridge",
            new { type = "answer", question = "q3", answer = new { kind = "option", option = "B" } });
        bridged.StatusCode.ShouldBe(HttpStatusCode.OK, await bridged.Content.ReadAsStringAsync());
        var status = (await alice.GetFromJsonAsync<JsonObject>($"/api/cards/{card.Id}/grill/{sessionId}"))!;
        Question(status, "q3")["answers"]!.AsArray().Single()!["by"]!.GetValue<string>().ShouldBe("alice");
        (await alice.PostAsJsonAsync($"/api/cards/{card.Id}/agent-pages/visual/bridge", new { type = "delete-card" })).StatusCode
            .ShouldBe(HttpStatusCode.UnprocessableEntity, "the bridge takes answer, thread and info only");
        using var forged = new HttpRequestMessage(HttpMethod.Post, $"/api/cards/{card.Id}/agent-pages/visual/bridge")
        {
            Content = JsonContent.Create(new { type = "info", text = "from the sandbox directly" }),
        };
        forged.Headers.Add("Origin", "null");
        (await alice.SendAsync(forged)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        var schema = await agent.PostAsJsonAsync($"/api/cards/{card.Id}/agent-pages", new
        {
            name = "rank-backends", kind = "schema",
            content = """{"title":"Rank the backends","questions":[{"id":"r1","title":"Order them","kind":"ranking","options":[{"k":"A","text":"Postgres"},{"k":"B","text":"Files"}]}]}""",
        });
        schema.StatusCode.ShouldBe(HttpStatusCode.Created, await schema.Content.ReadAsStringAsync());
        (await alice.GetStringAsync($"/api/cards/{card.Id}/agent-pages/rank-backends/content")).ShouldContain("data-kind=\"ranking\"");
    }

    [Test]
    public async Task The_skill_route_serves_the_adapter_notes_and_upstreams_unmodified_skill()
    {
        using var client = Client("alice");
        var skill = await client.GetStringAsync("/api/card-grill/skill");
        skill.ShouldStartWith("# grill-with-ui on an Antiphon card (adapter notes)");
        skill.ShouldContain("Review happens on the grill page.");
        skill.ShouldContain("At Finish post the final proposal");
        // #182 follow-up (2026-12-09): fewer rounds, and a revise is answered with the revised proposal and its questions at once.
        skill.ShouldContain("Ask every question you can ask now in one round");
        skill.ShouldContain("up to **8** per round");
        skill.ShouldContain("overrides SKILL.md's \"up to three per round\"");
        skill.ShouldContain("\"Other\" text on a review question is an instruction to revise.");
        skill.ShouldContain("revises: \"<proposal id>\"");
        skill.ShouldContain("patch in any follow-up questions the revision raises");
        skill.ShouldContain(Antiphon.Server.Application.Core.GrillUpstream.ReadText("SKILL.md"));
    }

    // ---- #182 follow-up: Finish applies the final proposal; review happens on the grill page ----

    [Test]
    public async Task The_decider_presses_Finish_and_the_final_proposal_is_accepted_automatically_as_a_card_revision()
    {
        var card = await SeedAsync();
        using var agent = Client("agent-bot");
        var started = await StartAsync(agent, card.Id.ToString(), new { topic = "Draft storage", decider = "carol", patch = JsonNode.Parse(RoundOne) });
        var sessionId = (string)started["sessionId"]!;
        var pageUrl = (string)started["pageUrl"]!;
        using var carol = Client("carol");
        await Send(carol, pageUrl, """{"actions":[{"type":"finish"}]}""");
        var before = await RevisionCountAsync(card.Id);

        var proposed = await agent.PostAsJsonAsync($"/api/cards/{card.Id}/proposals", new
        {
            sessionId, final = true, reason = "From the grill's decisions", description = "Body\n\n## Requirements\n- Drafts live in files.\n", designDoc = "# Design",
        });
        proposed.StatusCode.ShouldBe(HttpStatusCode.Created, await proposed.Content.ReadAsStringAsync());
        var proposal = (await proposed.Content.ReadFromJsonAsync<JsonObject>())!;
        ((string)proposal["status"]!).ShouldBe("accepted");
        ((string)proposal["checkpoint"]!).ShouldBe("final");
        ((string)proposal["resolvedBy"]!).ShouldBe("carol");
        ((string)proposal["resolutionNote"]!).ShouldBe("accepted automatically at Finish by carol");
        ((int)proposal["revisionNumber"]!).ShouldBe(before + 1);
        ((string)(await carol.GetFromJsonAsync<JsonObject>($"/api/cards/{card.Id}"))!["description"]!).ShouldContain("Drafts live in files");
        (await carol.GetFromJsonAsync<JsonArray>($"/api/cards/{card.Id}/revisions"))!
            .ShouldContain(r => (string?)r!["editedBy"] == "carol" && ((string?)r["description"] ?? "") == "Body", "the superseded text is kept");

        using (var scope = factory.Services.CreateScope())
        {
            var thread = await scope.ServiceProvider.GetRequiredService<CardCommentService>().ListAsync(card.Id, CancellationToken.None);
            thread.ShouldContain(c => c.Body.Contains("accepted automatically at Finish by carol") && c.Body.Contains("+## Requirements"));
        }

        var told = (await agent.GetFromJsonAsync<JsonArray>($"/api/cards/{card.Id}/grill/{sessionId}/pending"))!;
        told.SelectMany(e => e!["actions"]!.AsArray()).ShouldContain(a => (string)a!["type"]! == "proposal" && (string)a["status"]! == "accepted"
            && a["atFinish"] != null && (bool)a["atFinish"]!);
        var status = (await carol.GetFromJsonAsync<JsonObject>($"/api/cards/{card.Id}/grill/{sessionId}"))!;
        Ids(status["state"]!).ShouldNotContain(id => id.StartsWith("review-"), "an applied proposal needs no review on the page");
    }

    [Test]
    public async Task Finish_pressed_by_someone_else_or_with_the_setting_off_for_the_board_leaves_the_final_proposal_pending_on_the_page()
    {
        var card = await SeedAsync();
        var revisions = await RevisionCountAsync(card.Id);
        using var agent = Client("agent-bot");
        using var alice = Client("alice");
        using var carol = Client("carol");

        // Alice is neither the owner (agent-bot started it) nor the decider.
        var first = await StartAsync(agent, card.Id.ToString(), new { topic = "Draft storage", decider = "carol", patch = JsonNode.Parse(RoundOne) });
        await Send(alice, (string)first["pageUrl"]!, """{"actions":[{"type":"finish"}]}""");
        var byAlice = await ProposeAsync(agent, card.Id, (string)first["sessionId"]!, "final");
        ((string)byAlice["status"]!).ShouldBe("proposed");
        var page = JsonNode.Parse(await alice.GetStringAsync($"{(string)first["pageUrl"]!}/state"))!;
        ((string)Question(page, "review-1")["kind"]!).ShouldBe("review", "it waits on the grill page instead");

        // The decider finishes, but the board turned auto-accept off.
        var settings = factory.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<CardGrillSettings>>().Value;
        settings.Boards[card.BoardId.ToString("D")] = new CardGrillBoardSettings { AutoAcceptOnFinish = false };
        try
        {
            var second = await StartAsync(agent, card.Id.ToString(), new { topic = "Draft storage, again", decider = "carol", patch = JsonNode.Parse(RoundOne) });
            await Send(carol, (string)second["pageUrl"]!, """{"actions":[{"type":"finish"}]}""");
            var off = await ProposeAsync(agent, card.Id, (string)second["sessionId"]!, "final");
            ((string)off["status"]!).ShouldBe("proposed");
        }
        finally
        {
            settings.Boards.Remove(card.BoardId.ToString("D"));
        }

        (await RevisionCountAsync(card.Id)).ShouldBe(revisions, "nothing was applied");
    }

    [Test]
    public async Task A_midway_proposal_appears_on_the_grill_page_and_the_deciders_Accept_there_applies_it()
    {
        var card = await SeedAsync();
        using var agent = Client("agent-bot");
        var started = await StartAsync(agent, card.Id.ToString(), new { topic = "Draft storage", people = new[] { "alice" }, decider = "carol", patch = JsonNode.Parse(RoundOne) });
        var sessionId = (string)started["sessionId"]!;
        var pageUrl = (string)started["pageUrl"]!;
        var proposal = await ProposeAsync(agent, card.Id, sessionId, "midway");
        ((string)proposal["status"]!).ShouldBe("proposed");

        using var alice = Client("alice");
        using var carol = Client("carol");
        var review = Question(JsonNode.Parse(await alice.GetStringAsync($"{pageUrl}/state"))!, "review-1");
        ((string)review["kind"]!).ShouldBe("review");
        ((string)review["review"]!["proposal"]!).ShouldBe((string)proposal["id"]!);
        ((string)review["body"]!).ShouldContain("+## Requirements");
        review["options"]!.AsArray().Select(o => (string)o!["k"]!).ShouldBe(["A", "B", "C"], "Accept, Reject, Edit");

        // Alice's answer is an opinion: the proposal stays pending.
        await Send(alice, pageUrl, """{"actions":[{"q":"review-1","type":"answer","kind":"option","option":"A"}]}""");
        ((string)(await agent.GetFromJsonAsync<JsonObject>($"/api/cards/{card.Id}/proposals/{proposal["id"]}"))!["status"]!).ShouldBe("proposed");

        // The decider accepts on the page, in the same Send flow: a card revision.
        var before = await RevisionCountAsync(card.Id);
        await Send(carol, pageUrl, """{"actions":[{"q":"review-1","type":"answer","kind":"accept"}]}""");
        var decided = (await agent.GetFromJsonAsync<JsonObject>($"/api/cards/{card.Id}/proposals/{proposal["id"]}"))!;
        ((string)decided["status"]!).ShouldBe("accepted");
        ((string)decided["resolvedBy"]!).ShouldBe("carol");
        (await RevisionCountAsync(card.Id)).ShouldBe(before + 1);
        ((string)(await carol.GetFromJsonAsync<JsonObject>($"/api/cards/{card.Id}"))!["description"]!).ShouldContain("Drafts live in files");
        var status = (await carol.GetFromJsonAsync<JsonObject>($"/api/cards/{card.Id}/grill/{sessionId}"))!;
        var settled = Question(status["state"]!, "review-1");
        ((string)settled["status"]!).ShouldBe("answered");
        ((string)settled["review"]!["status"]!).ShouldBe("accepted");
        status["proposals"]!.AsArray().ShouldContain(p => (string)p!["id"]! == (string)proposal["id"]! && (string)p["status"]! == "accepted",
            "the card's Grill tab keeps the history");
    }

    // ---- #182 follow-up (2026-12-09): Other text is a revise instruction; the revised proposal replaces it; Edit is deliberate ----

    [Test]
    public async Task Other_text_on_a_review_question_asks_the_agent_to_revise_and_the_revised_proposal_replaces_it_on_the_same_question()
    {
        var card = await SeedAsync();
        using var agent = Client("agent-bot");
        var started = await StartAsync(agent, card.Id.ToString(), new { topic = "Draft storage", decider = "carol", patch = JsonNode.Parse(RoundOne) });
        var sessionId = (string)started["sessionId"]!;
        var pageUrl = (string)started["pageUrl"]!;
        var first = await ProposeAsync(agent, card.Id, sessionId, "midway");
        var firstId = (string)first["id"]!;
        var revisions = await RevisionCountAsync(card.Id);

        using var carol = Client("carol");
        await Send(carol, pageUrl, """{"actions":[{"q":"review-1","type":"answer","kind":"text","text":"Say who backs the files up."}]}""");

        // The proposal stays pending and the card is unchanged: the short text is not the new description.
        ((string)(await agent.GetFromJsonAsync<JsonObject>($"/api/cards/{card.Id}/proposals/{firstId}"))!["status"]!).ShouldBe("proposed");
        (await RevisionCountAsync(card.Id)).ShouldBe(revisions);
        ((string)(await carol.GetFromJsonAsync<JsonObject>($"/api/cards/{card.Id}"))!["description"]!).ShouldBe("Body");
        var page = JsonNode.Parse(await carol.GetStringAsync($"{pageUrl}/state"))!;
        var asked = Question(page, "review-1");
        ((string)asked["status"]!).ShouldBe("open", "a revise instruction is not an answer to the proposal");
        asked["thread"]!.AsArray().ShouldContain(m => (string)m!["text"]! == "revision requested: Say who backs the files up." && (string)m["by"]! == "carol");
        ((string)asked["review"]!["revision"]!["instruction"]!).ShouldBe("Say who backs the files up.");

        // The agent gets a `revise` action: the proposal, the instruction and who asked.
        var pending = (await agent.GetFromJsonAsync<JsonArray>($"/api/cards/{card.Id}/grill/{sessionId}/pending"))!;
        pending.SelectMany(e => e!["actions"]!.AsArray()).ShouldContain(a => (string)a!["type"]! == "revise" && (string)a["proposal"]! == firstId
            && (string)a["instruction"]! == "Say who backs the files up." && (string)a["by"]! == "carol" && (string)a["q"]! == "review-1");

        // The revised proposal replaces the pending one on the same question; the old one is superseded in the history.
        var response = await agent.PostAsJsonAsync($"/api/cards/{card.Id}/proposals", new
        {
            sessionId, checkpoint = "midway", revises = firstId, reason = "Backups named",
            description = "Body\n\n## Requirements\n- Drafts live in files.\n- A nightly job backs them up.\n",
        });
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var revised = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        ((string)revised["status"]!).ShouldBe("proposed");
        var old = (await agent.GetFromJsonAsync<JsonObject>($"/api/cards/{card.Id}/proposals/{firstId}"))!;
        ((string)old["status"]!).ShouldBe("superseded");
        ((string)old["resolutionNote"]!).ShouldContain((string)revised["id"]!);

        page = JsonNode.Parse(await carol.GetStringAsync($"{pageUrl}/state"))!;
        Ids(page).Count(id => id.StartsWith("review-")).ShouldBe(1, "the revision is shown in place, not as a second question");
        var replaced = Question(page, "review-1");
        ((string)replaced["review"]!["proposal"]!).ShouldBe((string)revised["id"]!);
        ((string)replaced["status"]!).ShouldBe("open");
        ((string)replaced["body"]!).ShouldContain("+- A nightly job backs them up.");
        replaced["review"]!["history"]!.AsArray().ShouldContain(h => (string)h!["proposal"]! == firstId && (string)h["status"]! == "superseded"
            && (string)h["revision"]!["instruction"]! == "Say who backs the files up.");
        replaced["options"]!.AsArray().Select(o => (string)o!["k"]!).ShouldBe(["A", "B", "C"]);

        // The person can Accept the new one there.
        await Send(carol, pageUrl, """{"actions":[{"q":"review-1","type":"answer","kind":"accept"}]}""");
        ((string)(await agent.GetFromJsonAsync<JsonObject>($"/api/cards/{card.Id}/proposals/{revised["id"]}"))!["status"]!).ShouldBe("accepted");
        ((string)(await carol.GetFromJsonAsync<JsonObject>($"/api/cards/{card.Id}"))!["description"]!).ShouldContain("A nightly job backs them up.");
    }

    [Test]
    public async Task Edit_on_a_review_question_shows_the_text_to_change_and_accepting_the_edited_text_is_a_deliberate_edited_accept()
    {
        var card = await SeedAsync();
        using var agent = Client("agent-bot");
        var started = await StartAsync(agent, card.Id.ToString(), new { topic = "Draft storage", decider = "carol", patch = JsonNode.Parse(RoundOne) });
        var sessionId = (string)started["sessionId"]!;
        var pageUrl = (string)started["pageUrl"]!;
        var proposal = await ProposeAsync(agent, card.Id, sessionId, "midway");
        var id = (string)proposal["id"]!;

        // Edit without text: the proposed description goes to the thread to copy; nothing is decided.
        using var carol = Client("carol");
        await Send(carol, pageUrl, """{"actions":[{"q":"review-1","type":"answer","kind":"option","option":"C"}]}""");
        ((string)(await agent.GetFromJsonAsync<JsonObject>($"/api/cards/{card.Id}/proposals/{id}"))!["status"]!).ShouldBe("proposed");
        var page = JsonNode.Parse(await carol.GetStringAsync($"{pageUrl}/state"))!;
        Question(page, "review-1")["thread"]!.AsArray().ShouldContain(m => ((string)m!["text"]!).Contains("- Drafts live in files.") && ((string)m["text"]!).Contains("Edit:"));

        // "Other" starting with Edit: is the edited description, accepted as written.
        var before = await RevisionCountAsync(card.Id);
        await Send(carol, pageUrl, """{"actions":[{"q":"review-1","type":"answer","kind":"text","text":"Edit:\nBody\n\n## Requirements\n- Drafts live in Postgres.\n"}]}""");
        var decided = (await agent.GetFromJsonAsync<JsonObject>($"/api/cards/{card.Id}/proposals/{id}"))!;
        ((string)decided["status"]!).ShouldBe("accepted");
        ((string)decided["resolutionNote"]!).ShouldBe("accepted with edits");
        (await RevisionCountAsync(card.Id)).ShouldBe(before + 1);
        var description = (string)(await carol.GetFromJsonAsync<JsonObject>($"/api/cards/{card.Id}"))!["description"]!;
        description.ShouldContain("Drafts live in Postgres.");
        description.ShouldNotContain("Edit:");
        var told = (await agent.GetFromJsonAsync<JsonArray>($"/api/cards/{card.Id}/grill/{sessionId}/pending"))!;
        told.SelectMany(e => e!["actions"]!.AsArray()).ShouldContain(a => (string)a!["type"]! == "proposal" && (string)a["status"]! == "accepted" && (bool)a["edited"]!);
        told.SelectMany(e => e!["actions"]!.AsArray()).ShouldNotContain(a => (string)a!["type"]! == "revise", "an Edit is not a revise");
        var status = (await carol.GetFromJsonAsync<JsonObject>($"/api/cards/{card.Id}/grill/{sessionId}"))!;
        ((string)Question(status["state"]!, "review-1")["answer"]!["option"]!).ShouldBe("C");

        // Through the API, Edit (C) carries the edited text in the same answer.
        var second = await ProposeAsync(agent, card.Id, sessionId, "requested");
        var answered = await carol.PostAsJsonAsync($"/api/cards/{card.Id}/grill/{sessionId}/answers",
            new { question = "review-2", option = "C", text = "Body\n\n- Edited through the API.\n" });
        answered.StatusCode.ShouldBe(HttpStatusCode.OK, await answered.Content.ReadAsStringAsync());
        ((string)(await agent.GetFromJsonAsync<JsonObject>($"/api/cards/{card.Id}/proposals/{second["id"]}"))!["status"]!).ShouldBe("accepted");
        ((string)(await carol.GetFromJsonAsync<JsonObject>($"/api/cards/{card.Id}"))!["description"]!).ShouldContain("Edited through the API.");
    }

    private static async Task<JsonObject> ProposeAsync(HttpClient agent, Guid cardId, string sessionId, string checkpoint)
    {
        var response = await agent.PostAsJsonAsync($"/api/cards/{cardId}/proposals", new
        {
            sessionId, checkpoint, reason = "From the grill's decisions", description = "Body\n\n## Requirements\n- Drafts live in files.\n",
        });
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonObject>())!;
    }

    /// <summary>
    /// GitHub #183: a grill's round of questions opens an ask for each named person in their asks inbox, one action per option.
    /// A prompt on it goes to the card's agent through the session queue and the agent's reply comes back into the ask's thread.
    /// Answering through the ask records that person's answer on the grill; a question is answered once through the ask, and the
    /// ask is answered when every question of its round has their answer.
    /// </summary>
    [Test]
    public async Task A_grill_round_opens_an_ask_per_person_and_answering_it_records_the_answer_on_the_grill()
    {
        var card = await SeedAsync();
        using var agent = Client("agent-bot");
        var started = await StartAsync(agent, card.Id.ToString(), new { topic = "Draft storage", people = new[] { "alice", "bob" }, patch = JsonNode.Parse(RoundOne) });
        var sessionId = (string)started["sessionId"]!;
        using var alice = Client("alice");
        using var bob = Client("bob");

        JsonNode MineOn(JsonArray asks) => asks.Single(a => (string)a!["subject"]!["id"]! == sessionId)!;
        var ask = MineOn((await alice.GetFromJsonAsync<JsonArray>("/api/asks"))!);
        ((string)ask["kind"]!).ShouldBe("card-question");
        ((string)ask["title"]!).ShouldBe($"{card.Identifier}: 3 questions on \"Draft storage\"");
        ask["actions"]!.AsArray().Select(a => (string)a!["command"]!).ShouldContain("/answer q1 A");
        ask["recipients"]!.AsArray().Select(r => (string)r!["login"]!).ShouldBe(["alice"]);
        var askId = (string)ask["id"]!;
        ((string)MineOn((await bob.GetFromJsonAsync<JsonArray>("/api/asks"))!)["id"]!).ShouldNotBe(askId, "each person has their own ask");

        // A prompt goes to the card's agent, whose reply comes back into the thread.
        factory.Agent.Attached = true;
        var prompted = await alice.PostAsJsonAsync($"/api/asks/{askId}/act", new { text = "Which option is cheaper to run?" });
        prompted.StatusCode.ShouldBe(HttpStatusCode.OK, await prompted.Content.ReadAsStringAsync());
        ((string)(await prompted.Content.ReadFromJsonAsync<JsonObject>())!["reply"]!).ShouldBe("Sent to the agent; its answer will appear in this thread.");
        factory.Agent.Messages.ShouldContain(m => m.Message.Contains("Which option is cheaper to run?") && m.Message.Contains($"asks reply {askId}"));
        var replied = await agent.PostAsJsonAsync($"/api/asks/{askId}/reply", new { text = "Postgres: it is backed up already." });
        replied.StatusCode.ShouldBe(HttpStatusCode.OK, await replied.Content.ReadAsStringAsync());

        async Task<JsonObject> Act(string text)
        {
            var response = await alice.PostAsJsonAsync($"/api/asks/{askId}/act", new { text });
            response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
            return (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        }

        var first = await Act("/answer q1 A");
        ((string)first["ask"]!["state"]!).ShouldBe("Open", "q2 and q3 are still to answer");
        var status = (await alice.GetFromJsonAsync<JsonObject>($"/api/cards/{card.Id}/grill/{sessionId}"))!;
        Question(status, "q1")["answers"]!.AsArray().Select(a => $"{a!["by"]}={a["label"]}").ShouldBe(["alice=A: Postgres"]);
        var again = await alice.PostAsJsonAsync($"/api/asks/{askId}/act", new { text = "/answer q1 B" });
        again.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await again.Content.ReadAsStringAsync()).ShouldContain("q1 already answered by alice");

        await Act("/answer q2 B");
        var last = await Act("/answer q3 A");
        ((string)last["ask"]!["state"]!).ShouldBe("Answered");
        ((string)last["ask"]!["answeredBy"]!).ShouldBe("alice");
        last["ask"]!["thread"]!.AsArray().Select(t => (string)t!["kind"]!).ShouldContain("reply");
    }

    /// <summary>
    /// GitHub #183 grill Q1 and Q4: a round of card questions reaches the named person's linked chat too, as a low-urgency ask: during
    /// their quiet hours it waits (in the inbox), and when they end it comes in the digest, then as its own message with one button per
    /// option and the grill page. A press from the linked account records that person's grill answer exactly as the inbox does, and
    /// the chat copy is edited to drop the answered question's buttons.
    /// </summary>
    [Test]
    public async Task A_grill_round_reaches_the_persons_linked_chat_in_the_digest_and_a_button_press_records_their_answer()
    {
        var card = await SeedAsync();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IAskChatStore>().AddLinkAsync(new ChatIdentityLink
            {
                Id = Guid.NewGuid(), Provider = "slack", Workspace = "T0TESTTEAM", ProviderUserId = "U0ALICE", DisplayName = "Alice", Login = "alice",
                ConversationId = "D0ALICE", ReplyHandle = "D0ALICE", GatewayId = GrillWebAppFactory.Gateway, Enabled = true, CreatedAt = DateTime.UtcNow,
            }, "alice", CancellationToken.None);
        }

        using var alice = Client("alice");
        var now = DateTime.UtcNow;
        string Window(int fromHours, int toHours) => $"{now.AddHours(fromHours):HH:mm}-{now.AddHours(toHours):HH:mm}";
        (await alice.PutAsJsonAsync("/api/asks/preferences", new { quietHours = Window(-2, 2), timeZone = "UTC" })).StatusCode.ShouldBe(HttpStatusCode.OK);

        using var agent = Client("agent-bot");
        var started = await StartAsync(agent, card.Id.ToString(), new { topic = "Draft storage", people = new[] { "alice" }, patch = JsonNode.Parse(RoundOne) });
        var sessionId = (string)started["sessionId"]!;
        List<ChannelReply> ToAlice(int from) => factory.Messaging.SentReplies.Skip(from).Where(r => r.ConversationId == "D0ALICE").ToList();
        var mark = factory.Messaging.SentReplies.Count;
        await SweepAsksAsync();
        ToAlice(mark).ShouldBeEmpty("quiet hours: a card question waits for the digest");
        var askId = (string)(await alice.GetFromJsonAsync<JsonArray>("/api/asks"))!.Single(a => (string)a!["subject"]!["id"]! == sessionId)!["id"]!;

        // Quiet hours over: the digest, then the ask with a button per option and the grill page.
        (await alice.PutAsJsonAsync("/api/asks/preferences", new { quietHours = Window(3, 4) })).StatusCode.ShouldBe(HttpStatusCode.OK);
        await SweepAsksAsync();
        // Other tests of this class may leave asks for alice; this one's are the digest and its own message.
        var sent = ToAlice(mark);
        var digestIndex = sent.FindIndex(r => r.Ask is null);
        digestIndex.ShouldBeGreaterThanOrEqualTo(0, "the digest");
        sent[digestIndex].Text!.ShouldStartWith("**Antiphon digest: ");
        var deliveredIndex = sent.FindIndex(r => r.Ask?.Id == askId);
        deliveredIndex.ShouldBeGreaterThan(digestIndex, "the ask follows the digest");
        sent.Count(r => r.Ask?.Id == askId).ShouldBe(1);
        var delivered = sent[deliveredIndex];
        delivered.Actions!.Select(a => a.Id).ShouldBe(["q1:A", "q1:B", "q2:A", "q2:B", "q3:A", "q3:B", "explain", "defer"]);
        delivered.Text!.ShouldContain($"Grill page: /api/cards/{card.Id}/grill/{sessionId}/page");
        delivered.Text.ShouldContain("/answer q1 A");

        // alice presses q1 A in Slack: her grill answer is recorded as from the inbox, and the copy drops q1's buttons.
        mark = factory.Messaging.SentReplies.Count;
        var press = ChannelSignature.Stamp(new ChannelMessage
        {
            Id = Guid.NewGuid().ToString("N"), Channel = "slack", ChannelMessageId = "action:1900.1:1900.2",
            Conversation = new Conversation { Id = "D0ALICE", Kind = ConversationKind.Direct },
            Author = new Participant { Id = "U0ALICE", DisplayName = "Alice" }, Timestamp = DateTimeOffset.UtcNow, ReplyHandle = "D0ALICE",
            Raw = JsonDocument.Parse("{}").RootElement.Clone(), ReplyTo = new ReplyReference { ChannelMessageId = "1900.1" },
            Action = new ChannelAction { AskId = askId, ActionId = "q1:A" },
            Sender = new VerifiedSender { ProviderUserId = "U0ALICE", DisplayName = "Alice", Workspace = "T0TESTTEAM" },
        }, GrillWebAppFactory.Gateway, GrillWebAppFactory.Secret);
        await using (var scope = factory.Services.CreateAsyncScope())
            (await scope.ServiceProvider.GetRequiredService<AskChatService>().HandleInboundAsync(press, CancellationToken.None)).ShouldBeTrue();
        var after = ToAlice(mark);
        after.Where(r => r.Ask is null).ShouldHaveSingleItem().Text!.ShouldStartWith("Recorded alice's answer to q1");
        var edit = after.Single(r => r.Ask?.Id == askId);
        (edit.EditMessageId, edit.Kind).ShouldBe(("1900.1", ChannelReplyKind.Question));
        edit.Actions!.Select(a => a.Id).ShouldBe(["q2:A", "q2:B", "q3:A", "q3:B", "explain", "defer"]);
        var status = (await alice.GetFromJsonAsync<JsonObject>($"/api/cards/{card.Id}/grill/{sessionId}"))!;
        Question(status, "q1")["answers"]!.AsArray().Select(a => $"{a!["by"]}={a["label"]}").ShouldBe(["alice=A: Postgres"]);
    }

    // ---- helpers ----

    private async Task SweepAsksAsync()
    {
        await using var scope = ReviewSystemViewer.CreateScope(factory.Services.GetRequiredService<IServiceScopeFactory>(), AskService.System);
        await scope.ServiceProvider.GetRequiredService<AskService>().SweepAsync(CancellationToken.None);
    }

    private HttpClient Client(string viewer)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Review-Viewer", viewer);
        return client;
    }

    private static async Task<int> Send(HttpClient client, string pageUrl, string body)
    {
        var response = await client.PostAsync($"{pageUrl}/send", new StringContent(body, Encoding.UTF8, "application/json"));
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var sent = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        ((bool)sent["ok"]!).ShouldBeTrue();
        return (int)sent["seq"]!;
    }

    private static async Task<JsonObject> StartAsync(HttpClient client, string card, object request)
    {
        var response = await client.PostAsJsonAsync($"/api/cards/{card}/grill", request);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonObject>())!;
    }

    private static JsonNode Question(JsonNode status, string id) =>
        (status["questions"] ?? status["state"]!["questions"])!.AsArray().First(q => (string)q!["id"]! == id)!;

    private static IReadOnlyList<string> Ids(JsonNode state) => state["questions"]!.AsArray().Select(q => (string)q!["id"]!).ToList();

    private async Task<int> RevisionCountAsync(Guid cardId)
    {
        using var scope = factory.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<CardService>().GetByIdAsync(cardId, CancellationToken.None)).RevisionCount;
    }

    private async Task<CardDto> SeedAsync()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = DateTime.UtcNow;
        var project = new Project
        {
            Id = Guid.NewGuid(), Name = $"Grill Project {Guid.NewGuid():N}", GitRepositoryUrl = "https://example.test/repo.git",
            LocalRepositoryPath = Path.Combine(Path.GetTempPath(), $"antiphon-grill-{Guid.NewGuid():N}"), BaseBranch = "main", CreatedAt = now, UpdatedAt = now,
        };
        db.Projects.Add(project);
        await db.SaveChangesAsync();
        _projectId = project.Id;
        var board = await scope.ServiceProvider.GetRequiredService<BoardService>()
            .CreateAsync(new CreateBoardRequest(project.Id, $"Grill Board {Guid.NewGuid():N}"), CancellationToken.None);
        return await scope.ServiceProvider.GetRequiredService<CardService>()
            .CreateAsync(board.Id, new CreateCardRequest(null, "Draft storage", "Body"), CancellationToken.None);
    }

    /// <summary>The card's agent: attached or not, and every message Antiphon delivered to it.</summary>
    public sealed class FakeCardAgent : ICardAgentNotifier
    {
        public Guid SessionId { get; } = Guid.NewGuid();

        public volatile bool Attached;

        public ConcurrentQueue<(Guid CardId, string Message)> Messages { get; } = new();

        public void Reset()
        {
            Attached = false;
            Messages.Clear();
        }

        public Task<Guid?> AttachedSessionAsync(Guid cardId, CancellationToken ct) => Task.FromResult(Attached ? SessionId : (Guid?)null);

        public Task<Guid?> TryNotifyAsync(Guid cardId, string message, CancellationToken ct)
        {
            if (!Attached)
                return Task.FromResult<Guid?>(null);
            Messages.Enqueue((cardId, message));
            return Task.FromResult<Guid?>(SessionId);
        }
    }

    public sealed class GrillWebAppFactory : AntiphonWebAppFactory
    {
        /// <summary>GitHub #183 grill Q1: the trusted gateway of these tests and its signing secret (test-only values).</summary>
        public const string Gateway = "gw-grill-test";

        public const string Secret = "test-only-grill-signing-secret";

        public FakeCardAgent Agent { get; } = new();

        /// <summary>The messaging bus as the server sees it (no Kafka): card questions to linked chat accounts land here.</summary>
        public FakeAntiphonMessagingClient Messaging { get; } = new();

        protected override void ApplyTestOverrides(IServiceCollection services)
        {
            services.RemoveAll<IAntiphonMessagingProducer>();
            services.AddSingleton<IAntiphonMessagingProducer>(Messaging);
            services.RemoveAll<ICardAgentNotifier>();
            services.AddSingleton<ICardAgentNotifier>(Agent);
            services.PostConfigure<ReviewSettings>(s => s.AllowViewerHeader = true);
            services.PostConfigure<CardGrillSettings>(s => s.Upstream.Watch = false);
            // GitHub #183: card questions open asks; the sweep never ticks during the tests.
            services.PostConfigure<AskSettings>(s =>
            {
                s.Enabled = true;
                s.SweepSeconds = 3600;
                s.Chat.Gateways[Gateway] = new AskChatGatewaySettings { Secret = Secret };
            });
        }
    }
}
