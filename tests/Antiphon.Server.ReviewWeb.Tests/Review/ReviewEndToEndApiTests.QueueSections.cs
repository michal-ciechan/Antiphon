using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>The repo of the GitHub #281 queue section runs.</summary>
    private const string QueueSectionRepo = "acme/queue-sections";

    /// <summary>
    /// GitHub #281 through the API: a configured "Service accounts" section (<c>bot:true</c>, collapsed) and a renamed, reordered built-in
    /// section are listed in order; the runs list tags the bot's run with the section; <c>groupBy=sections</c> places it there and leaves
    /// the person's run in everything else; a viewer's own section and hidden choice are checked, kept, read back and applied.
    /// </summary>
    [Test]
    public async Task C281_queue_sections_from_config_and_the_viewer_tag_and_group_the_runs_list()
    {
        const int human = 2811, bot = 2812;
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        factory.Host.Open(human, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Host.Open(bot, "Bump Lease.Core to 2.1", "renovate[bot]", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.2);
        Applies(seed0001: 0.9, seed0002: 0.6, seed0004: 0.8, seed0006: 0.7);
        foreach (var number in new[] { human, bot })
        {
            factory.Reviewer.Script(number, 1, MixedGroup,
                new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, LockTitle, "The release runs while the flush is pending."));
        }

        using var client = factory.CreateClient();
        try
        {
            policy.QueueSections =
            [
                new() { Name = "Service accounts", Query = "bot:true", Collapsed = true, Order = 90 },
                new() { Name = "Mine first", BuiltIn = "me", Order = 5 },
            ];
            var humanRun = await StartAsync(client, QueueSectionRepo, human);
            var botRun = await StartAsync(client, QueueSectionRepo, bot);
            await WaitForAsync(client, humanRun, "AwaitingFixes");
            await WaitForAsync(client, botRun, "AwaitingFixes");

            using (var sections = await client.GetAsync("/api/review-queue-sections"))
            {
                sections.StatusCode.ShouldBe(HttpStatusCode.OK, await sections.Content.ReadAsStringAsync());
                var listed = (await sections.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sections").EnumerateArray()
                    .Select(s => (s.GetProperty("key").GetString(), s.GetProperty("name").GetString(), s.GetProperty("collapsed").GetBoolean())).ToList();
                listed.ShouldBe(
                [
                    ("me", "Mine first", false), ("my-prs", "Mine: waiting for approval", false), ("teams", "Waiting for my teams", false), ("other-teams", "Waiting for other teams", true),
                    ("anyone", "Unauthored or unowned", false), ("fixes", "Awaiting fixes", true), ("running", "Running", true), ("queued", "Queued", true),
                    ("failed", "Failed", false), ("evals", "Evals and dry runs", true), ("s:service accounts", "Service accounts", true),
                    ("rest", "Everything else", true), ("finished", "Finished", true),
                ]);
            }

            var tags = await SectionTagsAsync(client, null);
            tags[bot].ShouldBe(["s:service accounts"]);
            tags[human].ShouldBeEmpty();

            var groups = await GroupsAsync(client, null);
            groups["s:service accounts"].ShouldBe([botRun]);
            groups["fixes"].ShouldBe([humanRun], "the person's run waits on its author: awaiting fixes (GitHub #285); the bot's run left it for its section");
            groups["rest"].ShouldBeEmpty();

            using (var refused = await client.GetAsync($"/api/review-runs?repo={QueueSectionRepo}&groupBy=teams"))
                refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

            // The viewer's own section and their choice to hide the bots: checked, kept, read back, applied.
            using (var refused = await client.SendAsync(Request(HttpMethod.Put, "/api/review-queue-sections", "pat",
                       new { personal = new[] { new { name = "Broken", query = "round:>x" } } })))
            {
                refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
                var error = await refused.Content.ReadAsStringAsync();
                error.ShouldContain("invalid_query");
                error.ShouldContain("not a number");
            }

            using (var saved = await client.SendAsync(Request(HttpMethod.Put, "/api/review-queue-sections", "pat",
                       new
                       {
                           personal = new[] { new { name = "Dana", query = "author:dana", order = 20 } },
                           state = new Dictionary<string, object> { ["s:service accounts"] = new { hidden = true } },
                       })))
                saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
            using (var mine = await client.SendAsync(Request(HttpMethod.Get, "/api/review-queue-sections", "pat", new { })))
            {
                var body = await mine.Content.ReadFromJsonAsync<JsonElement>();
                body.GetProperty("state").GetProperty("s:service accounts").GetProperty("hidden").GetBoolean().ShouldBeTrue();
                var own = body.GetProperty("sections").EnumerateArray().Single(s => s.GetProperty("source").GetString() == "mine");
                own.GetProperty("key").GetString().ShouldBe("my:dana");
            }

            var theirs = await GroupsAsync(client, "pat");
            theirs["my:dana"].ShouldBe([humanRun], "the viewer's own section takes the person's run");
            theirs["fixes"].ShouldBeEmpty();
            theirs["s:service accounts"].ShouldBe([botRun], "a hidden section keeps its runs");
            (await GroupHiddenAsync(client, "pat", "s:service accounts")).ShouldBeTrue();

            using (var queue = await client.GetAsync("/api/review-queue?scope=All"))
                queue.StatusCode.ShouldBe(HttpStatusCode.OK, await queue.Content.ReadAsStringAsync());
        }
        finally
        {
            policy.QueueSections = null;
        }
    }

    /// <summary>
    /// GitHub #361: <c>groupBy=sections</c> as dana (on the repo's owner team): her PR waiting on her is Mine: waiting for me, her PR at a
    /// gate is Mine: waiting for approval, erin's PR at the gate is Waiting for the team, and a service account's PR whose author stayed
    /// unknown is Unauthored or unowned (and <c>authored:unknown</c> lists it).
    /// </summary>
    [Test]
    public async Task C361_groupBy_sections_splits_mine_to_do_mine_waiting_my_team_and_unowned()
    {
        const string repo = "acme/sections-361";
        const int waitingOnMe = 36101, atGate = 36102, teamPr = 36103, botPr = 36104;
        var settings = factory.Services.GetRequiredService<IOptions<ReviewSettings>>().Value;
        var originalOwners = settings.Owners;
        foreach (var (number, author) in new[] { (waitingOnMe, "dana"), (atGate, "dana"), (teamPr, "erin"), (botPr, "release-bot[bot]") })
            factory.Host.Open(number, $"Sections {number}", author, BaseSha, HeadSha, Files, Diff);
        factory.Decisions.OfflineButCategorise();
        using var client = factory.CreateClient();
        try
        {
            settings.Owners = new ReviewOwnerSettings
            {
                Fallbacks = [ReviewOwnerSettings.Fixed],
                Repos = { [repo] = new() { Owners = ["@acme/s361-team"] } },
            };
            settings.Viewers["dana"] = new ReviewViewerSettings { Teams = ["acme/s361-team"] };
            var ids = new Dictionary<int, string>();
            foreach (var number in new[] { waitingOnMe, atGate, teamPr, botPr })
            {
                ids[number] = await StartAsync(client, repo, number);
                await WaitForAsync(client, ids[number], "AtGate");
            }

            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var mine = Guid.Parse(ids[waitingOnMe]);
                await db.ReviewRuns.Where(r => r.Id == mine).ExecuteUpdateAsync(u => u.SetProperty(r => r.WaitingOn, ReviewWaitingOn.Author));
                var bot = await db.ReviewRuns.Include(r => r.Subject).SingleAsync(r => r.Id == Guid.Parse(ids[botPr]));
                bot.Subject.AuthorResolvedBy = ReviewAuthorResolution.Unknown;
                await db.SaveChangesAsync();
            }

            var path = $"/api/review-runs?repo={repo}&groupBy=sections";
            using var response = await client.SendAsync(Request(HttpMethod.Get, path, "dana", new { }));
            response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
            var groups = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("groups").EnumerateArray()
                .Where(g => g.GetProperty("runIds").GetArrayLength() > 0)
                .ToDictionary(g => g.GetProperty("key").GetString()!, g => g.GetProperty("runIds").EnumerateArray().Select(id => id.GetString()!).ToArray());
            groups.Keys.Order(StringComparer.Ordinal).ShouldBe(["anyone", "me", "my-prs", "team:acme/s361-team"]);
            groups["me"].ShouldBe([ids[waitingOnMe]]);
            groups["my-prs"].ShouldBe([ids[atGate]]);
            groups["team:acme/s361-team"].ShouldBe([ids[teamPr]]);
            groups["anyone"].ShouldBe([ids[botPr]]);

            using var unknown = await client.SendAsync(Request(HttpMethod.Get, $"/api/review-runs?repo={repo}&q=authored:unknown", "dana", new { }));
            (await unknown.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("items").EnumerateArray()
                .Select(r => r.GetProperty("id").GetString()).ShouldBe([ids[botPr]]);
        }
        finally
        {
            settings.Owners = originalOwners;
            settings.Viewers.Remove("dana");
        }
    }

    /// <summary>The section tags of the queue section repo's runs, by PR number, as <c>GET /api/review-runs</c> lists them.</summary>
    private static async Task<Dictionary<int, string[]>> SectionTagsAsync(HttpClient client, string? viewer)
    {
        var body = await RunsAsync(client, viewer, "");
        return body.GetProperty("items").EnumerateArray().ToDictionary(r => r.GetProperty("subject").GetProperty("prNumber").GetInt32(),
            r => r.TryGetProperty("sections", out var keys) ? keys.EnumerateArray().Select(k => k.GetString()!).ToArray() : []);
    }

    /// <summary>The run ids in each section of <c>groupBy=sections</c>, by section key.</summary>
    private static async Task<Dictionary<string, string[]>> GroupsAsync(HttpClient client, string? viewer) =>
        (await RunsAsync(client, viewer, "&groupBy=sections")).GetProperty("groups").EnumerateArray().ToDictionary(g => g.GetProperty("key").GetString()!,
            g => g.GetProperty("runIds").EnumerateArray().Select(id => id.GetString()!).ToArray());

    private static async Task<bool> GroupHiddenAsync(HttpClient client, string viewer, string key) =>
        (await RunsAsync(client, viewer, "&groupBy=sections")).GetProperty("groups").EnumerateArray()
            .Single(g => g.GetProperty("key").GetString() == key).GetProperty("hidden").GetBoolean();

    private static async Task<JsonElement> RunsAsync(HttpClient client, string? viewer, string query)
    {
        var path = $"/api/review-runs?repo={QueueSectionRepo}{query}";
        using var response = viewer is null ? await client.GetAsync(path) : await client.SendAsync(Request(HttpMethod.Get, path, viewer, new { }));
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }
}
