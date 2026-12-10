using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>
    /// GitHub #226: the runs list carries what its sections need. A run at a gate lists who the gate's open ask is addressed to
    /// (the "Waiting for me" section) and no claim; after Pick up (the gate assign), the summary carries the claimer's login, so
    /// the run moves to their "Waiting for me" and the rest of the team sees "claimed by".
    /// </summary>
    [Test]
    public async Task C226_Run_summaries_carry_the_gate_ask_recipients_and_the_claimer_for_the_runs_list_sections()
    {
        const int number = 22601;
        factory.Host.Open(number, "Split the lease store", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.9);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        using var client = factory.CreateClient();

        string id;
        using (var start = Request(HttpMethod.Post, "/api/review-runs", "lee", new { host = "GitHub", repo = "acme/widgets", prNumber = number }))
        using (var created = await client.SendAsync(start))
        {
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        }

        var run = await WaitForGateAsync(client, id, "ApprovalGate");
        var gateId = OpenGate(run, "ApprovalGate").GetProperty("id").GetString()!;
        await SweepAsksAsync();

        var gate = await ListedOpenGateAsync(client, id);
        gate.GetProperty("id").GetString().ShouldBe(gateId);
        gate.GetProperty("addressedTo").EnumerateArray().Select(l => l.GetString()).ShouldBe(["lee"], "lee started the review, so the ask is addressed to lee");
        gate.GetProperty("assigneeLogin").ValueKind.ShouldBe(JsonValueKind.Null, "no one has picked it up");

        // Pick up: the gate assign with the viewer's own login.
        using (var pick = Request(HttpMethod.Post, $"/api/review-gates/{gateId}/assign", "lee", new { login = "lee" }))
        using (var picked = await client.SendAsync(pick))
            picked.StatusCode.ShouldBe(HttpStatusCode.OK, await picked.Content.ReadAsStringAsync());

        gate = await ListedOpenGateAsync(client, id);
        gate.GetProperty("assigneeLogin").GetString().ShouldBe("lee");
    }

    /// <summary>
    /// GitHub #226: the runs list says which of a waiting run's owner teams are the viewer's (their configured teams, the ones the
    /// review queue uses), so a member sees it under the team, another team's member sees an empty list ("Waiting for anyone"),
    /// and a viewer with no known membership gets null (every owner team is shown).
    /// </summary>
    [Test]
    public async Task C226_The_runs_list_marks_the_owner_teams_the_viewer_belongs_to()
    {
        const int number = 22602;
        var settings = factory.Services.GetRequiredService<IOptions<ReviewSettings>>().Value;
        var original = settings.Owners;
        factory.Host.Open(number, "Owner team sections", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.9);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        using var client = factory.CreateClient();
        try
        {
            settings.Owners = new ReviewOwnerSettings
            {
                Fallbacks = [ReviewOwnerSettings.Fixed],
                Repos = { ["acme/widgets"] = new() { Owners = ["@acme/sections-team", "@acme/deploy-team"] } },
            };
            settings.Viewers["gail226"] = new ReviewViewerSettings { Teams = ["acme/sections-team", "deploy-team"] };
            settings.Viewers["hank226"] = new ReviewViewerSettings { Teams = ["acme/other-team"] };
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            await WaitForGateAsync(client, id, "ApprovalGate");

            async Task<JsonElement> Listed(string viewer) =>
                (await AsAsync(client, HttpMethod.Get, "/api/review-runs?repo=acme/widgets", viewer)).GetProperty("items").EnumerateArray()
                    .Single(r => r.GetProperty("id").GetString() == id);

            (await Listed("gail226")).GetProperty("viewerTeams").EnumerateArray().Select(t => t.GetString())
                .ShouldBe(["@acme/sections-team", "@acme/deploy-team"], "both owner teams are gail's: one by full name, one by short name");
            (await Listed("hank226")).GetProperty("viewerTeams").EnumerateArray().ShouldBeEmpty("hank's team owns none of it");
            var unknown = await Listed("ivy226");
            (!unknown.TryGetProperty("viewerTeams", out var none) || none.ValueKind == JsonValueKind.Null)
                .ShouldBeTrue("no configured teams and the fake code host cannot read membership");
        }
        finally
        {
            settings.Owners = original;
            settings.Viewers.Remove("gail226");
            settings.Viewers.Remove("hank226");
        }
    }

    /// <summary>
    /// CARD-2408: the code host claims it can read team membership and that read throws. The runs list must leave
    /// <c>viewerTeams</c> null so the page shows every owner team. A thrown read is not an answer.
    /// </summary>
    [Test]
    public async Task C2408_A_thrown_team_membership_read_keeps_the_every_owner_team_fallback()
    {
        const int number = 24081;
        var settings = factory.Services.GetRequiredService<IOptions<ReviewSettings>>().Value;
        var original = settings.Owners;
        var capabilities = factory.Host.Capabilities;
        var membership = factory.Host.TeamMembership;
        factory.Host.Open(number, "Thrown membership read", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.9);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        using var client = factory.CreateClient();
        try
        {
            settings.Owners = new ReviewOwnerSettings
            {
                Fallbacks = [ReviewOwnerSettings.Fixed],
                Repos = { ["acme/widgets"] = new() { Owners = ["@acme/sections-team"] } },
            };
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            await WaitForGateAsync(client, id, "ApprovalGate");

            var asked = 0;
            factory.Host.Capabilities = capabilities with { CanReadTeamMembership = true };
            factory.Host.TeamMembership = (_, _, _) =>
            {
                asked++;
                throw new CodeHostException(CodeHostFailureKind.Unavailable, "team membership read failed");
            };

            var row = (await AsAsync(client, HttpMethod.Get, "/api/review-runs?repo=acme/widgets", "ivy2408"))
                .GetProperty("items").EnumerateArray().Single(r => r.GetProperty("id").GetString() == id);
            asked.ShouldBeGreaterThan(0, "the host claims it can read membership, so the runs list asks it");
            var teams = row.GetProperty("viewerTeams");
            teams.ValueKind.ShouldBe(JsonValueKind.Null,
                "the host claims it can read team membership and that read throws, so viewerTeams stays null and every owner team is shown");
        }
        finally
        {
            settings.Owners = original;
            factory.Host.Capabilities = capabilities;
            factory.Host.TeamMembership = membership;
        }
    }

    private static async Task<JsonElement> ListedOpenGateAsync(HttpClient client, string id) =>
        (await client.GetFromJsonAsync<JsonElement>("/api/review-runs?repo=acme/widgets")).GetProperty("items").EnumerateArray()
            .Single(r => r.GetProperty("id").GetString() == id).GetProperty("openGate");
}
