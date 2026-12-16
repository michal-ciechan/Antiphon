using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Chasers;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    [Test]
    public async Task C304_personal_chasers_follow_synced_membership_in_any_selected_team_for_preview_chat_and_events()
    {
        const string author = "chaser-304";
        const string partition = "chaser:personal:" + author;
        const string org = "digest-org";
        const int number = 3041;
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        var kafka = factory.Services.GetRequiredService<IOptions<ReviewKafkaEventSettings>>().Value;
        await factory.Services.GetServices<IHostedService>().OfType<ReviewChaserScheduler>().Single().StopAsync(CancellationToken.None);
        factory.Host.Open(number, "Shared deployment", author, BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Offline = true;
        using var client = factory.CreateClient();
        await using var scope = factory.Services.CreateAsyncScope();
        var teams = scope.ServiceProvider.GetRequiredService<ITeamHomeStore>();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var events = db.ReviewOutboxEvents.Where(e => e.Type == ReviewChasers.DigestEvent && e.PartitionKey == partition);
        var now = DateTime.UtcNow;
        var morning = now.Date.AddDays(1).AddHours(9).AddMinutes(35);
        string? id = null;
        try
        {
            id = await StartRunAsync(client, number);
            await WaitForGateAsync(client, id, "MergeGate");
            await LinkSlackAsync(author, conversation: "D304", providerUserId: "U304");
            await teams.ApplyOrgSyncAsync(org, [
                new("digest-a", "A", null, [new(author, "member")]),
                new("digest-b", "B", null, [new(author.ToUpperInvariant(), "member")]),
            ], now, CancellationToken.None);
            await teams.SetOverrideAsync("digest-b", author, TeamMembership.OverrideExclude, "ops", null, now, CancellationToken.None);
            policy.Chasers = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Team:Enabled"] = "false",
                ["Personal:Days"] = "Daily",
                ["Personal:MinWaitHours"] = "0",
                ["Personal:Teams:0"] = "other-org/digest-a",
                ["Personal:Teams:1"] = "@Digest-Org/DIGEST-B",
            }).Build().Get<ReviewChasersSettings>()!;

            // A's slug matches in the wrong org. B's manual exclusion overrides the sync.
            var outside = await ChaserPreviewAsync(client, $"login={author}");
            var mark = factory.Messaging.SentReplies.Count;
            kafka.Enabled = true;
            (await ChaserTickAsync(morning)).ShouldNotContain(r => r.Target == author, "no personal slot for a non-member");
            factory.Messaging.SentReplies.Skip(mark).ShouldNotContain(r => r.ConversationId == "D304");
            (await events.AnyAsync()).ShouldBeFalse();
            (outside.GetProperty("on").GetBoolean(), outside.GetProperty("wouldSend").GetBoolean()).ShouldBe((false, false));
            outside.GetProperty("nextAt").ValueKind.ShouldBe(JsonValueKind.Null);
            outside.GetProperty("reason").GetString()!.ShouldContain("Personal:Teams");

            // Restoring B's membership admits this author in the same slot, even on another team's repo.
            await teams.SetOverrideAsync("digest-b", author, null, "ops", null, now, CancellationToken.None);
            var inside = await ChaserPreviewAsync(client, $"login={author}");
            inside.GetProperty("wouldSend").GetBoolean().ShouldBeTrue();
            inside.GetProperty("items").EnumerateArray().Single().GetProperty("runId").GetString().ShouldBe(id);
            Outcome(await ChaserTickAsync(morning.AddMinutes(1)), ReviewChasers.PersonalKind, author).ShouldBe(("sent", "slack:D304"));
            factory.Messaging.SentReplies.Skip(mark).Single(r => r.ConversationId == "D304").Text.ShouldBe(inside.GetProperty("text").GetString());
            (await events.CountAsync()).ShouldBe(1);
            policy.Chasers.Personal!.ExcludeAuthors = ["chaser-*"];
            (await ChaserTickAsync(morning.AddDays(1))).ShouldNotContain(r => r.Target == author);
        }
        finally
        {
            kafka.Enabled = false;
            policy.Chasers = null;
            await events.ExecuteDeleteAsync();
            await db.ReviewChaserStates.Where(s => s.Kind == ReviewChasers.PersonalKind && s.Target == author).ExecuteDeleteAsync();
            await db.Set<TeamMembership>().Where(m => m.TeamKey == "digest-a" || m.TeamKey == "digest-b").ExecuteDeleteAsync();
            await db.Set<Team>().Where(t => t.Organization == org).ExecuteDeleteAsync();
            await UnlinkChatAsync(author);
            if (id is not null)
                (await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" })).EnsureSuccessStatusCode();
        }
    }

    /// <summary>
    /// GitHub #284: a clean PR at the merge gate is chased on schedule: its owner team's channel gets the team digest and its author (a
    /// linked Slack account) the personal one, each the message the preview showed, plus a <c>review.digest.ready</c> event with the same
    /// items. A slot goes out once, the same list is not repeated within RepeatAfterHours, an author who opted out gets nothing, and a team
    /// whose list is empty (the author excluded) stays quiet. Chasers are off until <c>Review:Policy:Chasers</c> is set.
    /// </summary>
    [Test]
    public async Task C284_chasers_send_the_team_and_personal_digests_on_schedule_as_previewed_and_respect_the_opt_outs()
    {
        const int number = 2841;
        const string author = "chaser-author";
        const string team = "acme/chaser-team";
        // Other tests of this class leave runs owned by other teams (RunSections: sections-team, deploy-team) on the shared
        // factory, and their digests go to the same channel once chasers are on: pick this team's by its header.
        const string teamHeader = $"Review chaser for {team}:";
        var settings = factory.Services.GetRequiredService<IOptions<ReviewSettings>>().Value;
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        var kafka = factory.Services.GetRequiredService<IOptions<ReviewKafkaEventSettings>>().Value;
        var originalOwners = settings.Owners;
        // The tests drive each pass at a chosen time; the minute timer would race them.
        await factory.Services.GetServices<IHostedService>().OfType<ReviewChaserScheduler>().Single().StopAsync(CancellationToken.None);
        factory.Host.Open(number, "Chase the ledger", author, BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Offline = true;
        using var client = factory.CreateClient();
        string? id = null;
        try
        {
            settings.Owners = new ReviewOwnerSettings
            {
                Fallbacks = [ReviewOwnerSettings.Fixed],
                Repos = { ["acme/widgets"] = new() { Owners = ["@" + team] } },
            };
            using (var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number }))
            {
                created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
                id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            }

            var run = await WaitForGateAsync(client, id, "MergeGate");
            run.GetProperty("clean").GetBoolean().ShouldBeTrue("no open finding, and the host reports no checks to wait for (the run detail carries them too)");

            var off = await ChaserPreviewAsync(client, $"team={team}");
            (off.GetProperty("on").GetBoolean(), off.GetProperty("wouldSend").GetBoolean()).ShouldBe((false, false));
            off.GetProperty("reason").GetString()!.ShouldContain("Review:Policy:Chasers is not set");

            policy.Chasers = new ReviewChasersSettings
            {
                Team = new ReviewChaserSettings { Times = ["09:30", "15:30"], Days = "Daily", Channel = "slack:CCHASE", MinWaitHours = 0 },
                Personal = new ReviewChaserSettings { Times = ["09:30", "15:30"], Days = "Daily", MinWaitHours = 0 },
            };
            await LinkSlackAsync(author, conversation: "DCHASE", providerUserId: "UCHASE");

            var teamPreview = await ChaserPreviewAsync(client, $"team={team}");
            (teamPreview.GetProperty("on").GetBoolean(), teamPreview.GetProperty("wouldSend").GetBoolean()).ShouldBe((true, true));
            teamPreview.GetProperty("sendsTo").EnumerateArray().Select(s => s.GetString()).ShouldBe(["slack:CCHASE"]);
            var teamItem = teamPreview.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("runId").GetString() == id);
            teamItem.GetProperty("action").GetString().ShouldBe("ready to merge (approved: a person confirms the merge here, or merges on the code host)");
            var personalPreview = await ChaserPreviewAsync(client, $"login={author}");
            personalPreview.GetProperty("sendsTo").EnumerateArray().Select(s => s.GetString()).ShouldBe(["slack:DCHASE"]);
            personalPreview.GetProperty("items").EnumerateArray().Select(i => (i.GetProperty("runId").GetString(), i.GetProperty("action").GetString()))
                .ShouldBe([(id, "ready for you to merge")]);
            personalPreview.GetProperty("link").GetString()!.ShouldEndWith("/reviews?q=" + Uri.EscapeDataString(
                "author:@me (waiting:me OR checks:failed OR gate:merge OR behind:true)"));

            // Tomorrow 09:35 (UTC): both digests go out, each the message the preview showed (a team line's wait has grown since).
            var morning = DateTime.UtcNow.Date.AddDays(1).AddHours(9).AddMinutes(35);
            var mark = factory.Messaging.SentReplies.Count;
            var results = await ChaserTickAsync(morning);
            Outcome(results, ReviewChasers.TeamKind, team).ShouldBe(("sent", "slack:CCHASE"));
            Outcome(results, ReviewChasers.PersonalKind, author).ShouldBe(("sent", "slack:DCHASE"));
            var sent = factory.Messaging.SentReplies.Skip(mark).ToList();
            sent.Single(r => r.ConversationId == "DCHASE").Text.ShouldBe(personalPreview.GetProperty("text").GetString());
            var teamText = sent.Single(r => r.ConversationId == "CCHASE" && r.Text.Contains(teamHeader)).Text;
            Waits(teamText).ShouldBe(Waits(teamPreview.GetProperty("text").GetString()!));
            teamText.ShouldContain($"acme/widgets#{number} · Chase the ledger · waiting ");

            (await ChaserTickAsync(morning.AddMinutes(1))).Where(r => r.Target is team or author).ShouldBeEmpty("09:30 went out already");
            var afternoon = await ChaserTickAsync(morning.Date.AddHours(15).AddMinutes(31));
            Outcome(afternoon, ReviewChasers.TeamKind, team).ShouldBe(("unchanged", ""), "the same list within RepeatAfterHours (20)");
            Outcome(afternoon, ReviewChasers.PersonalKind, author).ShouldBe(("unchanged", ""));

            // The author opts out; the team leaves the author's PRs out: the next morning sends neither (the team's empty list is quiet).
            using (var optOut = Request(HttpMethod.Put, "/api/asks/preferences", author, new { chasers = false }))
            using (var saved = await client.SendAsync(optOut))
            {
                saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
                (await saved.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("chasers").GetBoolean().ShouldBeFalse();
            }

            policy.Chasers.Team.ExcludeAuthors = [author];
            mark = factory.Messaging.SentReplies.Count;
            var quiet = await ChaserTickAsync(morning.AddDays(1));
            Outcome(quiet, ReviewChasers.TeamKind, team).ShouldBe(("empty", ""));
            quiet.ShouldNotContain(r => r.Target == author, "the author opted out");
            factory.Messaging.SentReplies.Skip(mark).ShouldNotContain(r => r.ConversationId == "CCHASE" && r.Text.Contains(teamHeader)
                || r.ConversationId == "DCHASE");
            (await ChaserPreviewAsync(client, $"login={author}")).GetProperty("reason").GetString()!.ShouldContain("opted out");

            // With review events on, the digest is also a review.digest.ready event carrying the same items.
            policy.Chasers.Team.ExcludeAuthors = null;
            kafka.Enabled = true;
            Outcome(await ChaserTickAsync(morning.AddDays(2)), ReviewChasers.TeamKind, team).ShouldBe(("sent", "slack:CCHASE"));
            kafka.Enabled = false;
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var digest = await db.ReviewOutboxEvents.Where(e => e.Type == ReviewChasers.DigestEvent && e.PartitionKey == $"chaser:team:{team}")
                    .SingleAsync();
                using var data = JsonDocument.Parse(digest.Data);
                data.RootElement.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("runId").GetString()).ShouldContain(id);
                data.RootElement.GetProperty("sentTo").EnumerateArray().Select(s => s.GetString()).ShouldBe(["slack:CCHASE"]);
                db.ReviewOutboxEvents.Remove(digest);
                await db.SaveChangesAsync();
            }
        }
        finally
        {
            kafka.Enabled = false;
            policy.Chasers = null;
            settings.Owners = originalOwners;
            await UnlinkChatAsync(author);
            if (id is not null)
                (await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" })).EnsureSuccessStatusCode();
        }

        static string Waits(string text) => Regex.Replace(text, @"waiting \d+[mhd]", "waiting N");
    }

    private async Task<JsonElement> ChaserPreviewAsync(HttpClient client, string query)
    {
        using var response = await client.GetAsync($"/api/review-chasers/preview?{query}");
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private async Task<IReadOnlyList<ReviewChaserTickResult>> ChaserTickAsync(DateTime now)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ReviewChaserService>().TickAsync(now, CancellationToken.None);
    }

    private static (string Outcome, string SentTo) Outcome(IReadOnlyList<ReviewChaserTickResult> results, string kind, string target) =>
        results.Where(r => r.Kind == kind && r.Target == target).Select(r => (r.Outcome, string.Join(",", r.SentTo))).ShouldHaveSingleItem();
}
