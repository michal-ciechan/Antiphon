using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    private const string AgentBot = "agent-bot-1[bot]";

    /// <summary>
    /// GitHub #346: a pull request a service account opened, whose body says <c>Requested by: @person-two</c>, is the requester's: the run's
    /// author is person-two, the bot is <c>openedByLogin</c> and <c>authorResolvedBy</c> is <c>requested-by</c>. It is in their "My PRs"
    /// (<c>author:@me</c>) and, at the merge gate, their personal digest; <c>-author:*[bot]</c> no longer hides it, <c>openedby:</c> finds
    /// it by the bot, and the requester may not approve it.
    /// </summary>
    [Test]
    public async Task C346_a_pr_a_service_account_opened_is_attributed_to_its_requester_and_reaches_their_lists_and_digest()
    {
        const int number = 3460;
        var pr = factory.Host.Open(number, "Export the widget list", AgentBot, BaseSha, HeadSha, Files, Diff);
        pr.Description = "Adds the CSV export.\n\nRequested by: @person-two. Please review the draft and mark it as ready when you are happy with it.";
        factory.Decisions.Categorise(externalContract: 0.9);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        using var client = factory.CreateClient();

        var id = await StartRunAsync(client, number);
        var run = await WaitForGateAsync(client, id, "ApprovalGate");
        var subject = run.GetProperty("subject");
        (subject.GetProperty("authorLogin").GetString(), subject.GetProperty("openedByLogin").GetString(), subject.GetProperty("authorResolvedBy").GetString())
            .ShouldBe(("person-two", AgentBot, "requested-by"));
        var resolution = subject.GetProperty("authorResolution");
        resolution.GetProperty("by").GetString().ShouldBe("requested-by");
        resolution.GetProperty("candidates").EnumerateArray().Select(c => (c.GetProperty("login").GetString(), c.GetProperty("signal").GetString()))
            .ShouldBe([("person-two", "requested-by")]);

        (await ListedAsync(client, "person-two", "author:@me", id)).ShouldNotBeNull("the requester's My PRs list it");
        (await ListedAsync(client, "lee", "repo:acme/widgets -author:*[bot]", id)).ShouldNotBeNull("an author filter for bots no longer hides it");
        (await ListedAsync(client, "lee", "openedby:*[bot]", id)).ShouldNotBeNull();
        (await ListedAsync(client, "lee", "repo:acme/widgets -openedby:*[bot]", id)).ShouldBeNull();

        using (var own = Request(HttpMethod.Post, $"/api/review-gates/{OpenGate(run, "ApprovalGate").GetProperty("id").GetString()}/decision", "person-two",
                   new { decision = "Approve" }))
        using (var refused = await client.SendAsync(own))
        {
            refused.StatusCode.ShouldNotBe(HttpStatusCode.OK);
            (await refused.Content.ReadAsStringAsync()).ShouldContain("You are the author");
        }

        await DecideAsync(client, OpenGate(run, "ApprovalGate"), "lee");
        await WaitForGateAsync(client, id, "MergeGate");
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        try
        {
            // The default MinWaitHours (2) would keep the just-gated PR off the list until later.
            policy.Chasers = new ReviewChasersSettings { Personal = new ReviewChaserSettings { Days = "Daily", MinWaitHours = 0 } };
            var digest = await AsAsync(client, HttpMethod.Get, "/api/review-chasers/preview?login=person-two", "person-two");
            digest.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("runId").GetString()).ShouldContain(id);
        }
        finally
        {
            policy.Chasers = null;
        }
    }

    /// <summary>
    /// GitHub #346: when the signals name different people (the body names person-two, the commit's author is person-three), a decision
    /// chain's <c>choice</c> decides and its pick and confidence are recorded. An edited body resolves it again on the next read, until a
    /// person decides a gate: after that the author stays.
    /// </summary>
    [Test]
    public async Task C346_conflicting_signals_are_chosen_by_the_model_and_an_edited_body_resolves_again_until_a_person_decides_a_gate()
    {
        const int number = 3461;
        var pr = factory.Host.Open(number, "Tidy the export", AgentBot, BaseSha, HeadSha, Files, Diff);
        pr.Description = "Requested by: @person-two";
        pr.Commits.Add(new CodeHostCommit(HeadSha, [BaseSha], "Tidy the export") { Author = new("Person Three", "p3@corp.example", "person-three") });
        pr.Commits.Add(new CodeHostCommit(BaseSha, [], "base"));
        factory.Decisions.Categorise(externalContract: 0.9).Pick(ReviewAuthorResolver.QuestionName, "person-three", DecisionQuestionKind.Choice, 0.8);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        using var client = factory.CreateClient();

        var id = await StartRunAsync(client, number);
        var run = await WaitForGateAsync(client, id, "ApprovalGate");
        var subject = run.GetProperty("subject");
        (subject.GetProperty("authorLogin").GetString(), subject.GetProperty("authorResolvedBy").GetString()).ShouldBe(("person-three", "model"));
        var resolution = subject.GetProperty("authorResolution");
        (resolution.GetProperty("modelPick").GetString(), resolution.GetProperty("modelConfidence").GetDouble()).ShouldBe(("person-three", 0.8));
        resolution.GetProperty("candidates").EnumerateArray().Select(c => (c.GetProperty("login").GetString(), c.GetProperty("signal").GetString()))
            .ShouldBe([("person-two", "requested-by"), ("person-three", "commit-author")]);
        var asked = factory.Decisions.Requests.Last(r => r.Questions.Any(q => q.Name == ReviewAuthorResolver.QuestionName));
        asked.Questions.Single().Options.Select(o => o.Value).ShouldBe(["person-two", "person-three"]);
        asked.State.ShouldContain($"Opened by the service account {AgentBot}");

        // The body is edited: the next read resolves it again (no conflict now).
        pr.Description = "Requested by: @person-three";
        (await client.PostAsync($"/api/review-runs/{id}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        subject = (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}")).GetProperty("subject");
        (subject.GetProperty("authorLogin").GetString(), subject.GetProperty("authorResolvedBy").GetString()).ShouldBe(("person-three", "requested-by"));

        // A person decided a gate: the author stays, whatever the body says now.
        await DecideAsync(client, OpenGate(run, "ApprovalGate"), "lee");
        await WaitForGateAsync(client, id, "MergeGate");
        pr.Description = "Requested by: @person-two";
        (await client.PostAsync($"/api/review-runs/{id}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        subject = (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}")).GetProperty("subject");
        (subject.GetProperty("authorLogin").GetString(), subject.GetProperty("authorResolvedBy").GetString()).ShouldBe(("person-three", "requested-by"));
    }

    /// <summary>GitHub #346: a bot's pull request that names nobody keeps the bot as its author, marked <c>unknown</c>; a person's is untouched.</summary>
    [Test]
    public async Task C346_a_bot_pr_that_names_nobody_is_unknown_and_a_person_s_pr_is_not_resolved()
    {
        factory.Host.Open(3462, "Bump the parser", AgentBot, BaseSha, HeadSha, Files, Diff).Description = "Automated dependency update.";
        factory.Host.Open(3463, "Fix the parser", "dana", BaseSha, HeadSha, Files, Diff).Description = "Requested by: @person-two";
        factory.Decisions.Categorise(externalContract: 0.9);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        using var client = factory.CreateClient();

        var bot = (await WaitForGateAsync(client, await StartRunAsync(client, 3462), "ApprovalGate")).GetProperty("subject");
        (bot.GetProperty("authorLogin").GetString(), bot.GetProperty("openedByLogin").GetString(), bot.GetProperty("authorResolvedBy").GetString())
            .ShouldBe((AgentBot, AgentBot, "unknown"));
        var person = (await WaitForGateAsync(client, await StartRunAsync(client, 3463), "ApprovalGate")).GetProperty("subject");
        (person.GetProperty("authorLogin").GetString(), Kind(person, "authorResolvedBy"), Kind(person, "authorResolution"))
            .ShouldBe(("dana", JsonValueKind.Null, JsonValueKind.Null));

        static JsonValueKind Kind(JsonElement element, string name) => element.TryGetProperty(name, out var value) ? value.ValueKind : JsonValueKind.Null;
    }
}
