using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Stats;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>
    /// GitHub #298: a reviewed PR owned by a team shows on the team's and its author's stats pages with the #276 cost report's numbers. On
    /// schedule the team's channel gets the weekly team digest and the author (once opted in) the personal one, each the message the preview
    /// showed, with a link to the stats page over the same period, plus a <c>review.stats.digest</c> event carrying the numbers. A slot goes out
    /// once, an excluded author leaves an empty period that sends nothing, a slot found more than 90 minutes late is missed, and stats
    /// digests are off until <c>Review:Policy:StatsDigests</c> is set.
    /// </summary>
    [Test]
    public async Task C298_stats_digests_send_the_previewed_team_and_personal_numbers_on_schedule_matching_the_stats_pages_and_cost_report()
    {
        const int number = 2981;
        const string author = "stats-author";
        const string team = "acme/stats-team";
        var settings = factory.Services.GetRequiredService<IOptions<ReviewSettings>>().Value;
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        var kafka = factory.Services.GetRequiredService<IOptions<ReviewKafkaEventSettings>>().Value;
        var originalOwners = settings.Owners;
        // The tests drive each pass at a chosen time; the timer would race them.
        await factory.Services.GetServices<IHostedService>().OfType<ReviewStatsDigestScheduler>().Single().StopAsync(CancellationToken.None);
        factory.Host.Open(number, "Count the ledger", author, BaseSha, HeadSha, Files, Diff);
        factory.Decisions.OfflineButCategorise();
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

            await WaitForGateAsync(client, id, "MergeGate");

            var off = await StatsPreviewAsync(client, $"team={team}");
            (off.GetProperty("on").GetBoolean(), off.GetProperty("wouldSend").GetBoolean()).ShouldBe((false, false));
            off.GetProperty("reason").GetString()!.ShouldContain("Review:Policy:StatsDigests is not set");

            policy.StatsDigests = new ReviewStatsDigestsSettings
            {
                Team = new ReviewStatsTeamDigestSettings
                {
                    Daily = new ReviewStatsDigestScheduleSettings { Enabled = false },
                    Weekly = new ReviewStatsDigestScheduleSettings { Times = ["09:30"], Days = "Daily", CostCapUsd = 25 },
                    Channels = new() { [team] = "slack:CSTATS" },
                },
                Personal = new ReviewStatsPersonalDigestSettings { Weekly = new ReviewStatsDigestScheduleSettings { Times = ["09:30"], Days = "Daily", CostCapUsd = 0 } },
            };
            await LinkSlackAsync(author, conversation: "DSTATS", providerUserId: "USTATS");

            var teamPreview = await StatsPreviewAsync(client, $"team={team}&period=weekly");
            (teamPreview.GetProperty("on").GetBoolean(), teamPreview.GetProperty("wouldSend").GetBoolean()).ShouldBe((true, true),
                teamPreview.GetProperty("reason").ToString());
            teamPreview.GetProperty("sendsTo").EnumerateArray().Select(s => s.GetString()).ShouldBe(["slack:CSTATS"]);
            var nextAt = teamPreview.GetProperty("nextAt").GetDateTime().ToUniversalTime();
            var current = teamPreview.GetProperty("stats").GetProperty("current");
            current.GetProperty("volume").GetProperty("pullRequests").GetInt32().ShouldBe(1);
            current.GetProperty("volume").GetProperty("approvedByBot").GetInt32().ShouldBe(1);
            current.GetProperty("cost").GetProperty("capUsd").GetDecimal().ShouldBe(25);
            // GitHub #298: the week's trend for the page's charts, a day per bucket, adds up to the week; a team report has no profile.
            var series = teamPreview.GetProperty("stats").GetProperty("series").EnumerateArray().ToList();
            series.Count.ShouldBe(7);
            series.Sum(p => p.GetProperty("pullRequests").GetInt32()).ShouldBe(1);
            teamPreview.GetProperty("stats").GetProperty("profile").ValueKind.ShouldBe(JsonValueKind.Null);
            var text = teamPreview.GetProperty("text").GetString()!;
            var link = teamPreview.GetProperty("stats").GetProperty("link").GetString()!;
            link.ShouldEndWith($"/reviews/stats/teams/acme/stats-team?since={Uri.EscapeDataString(ReviewStats.Iso(nextAt.AddDays(-7)))}" +
                               $"&until={Uri.EscapeDataString(ReviewStats.Iso(nextAt))}");
            text.ShouldStartWith($"**Review stats for {team}, the week to ");
            text.ShouldContain($"([stats]({link}))");
            text.ShouldContain("\n**Volume:** 1 PR (+1) reviewed");

            // The team's stats page over the digest's period shows the same numbers, and the cost report the same PRs and cost.
            var since = Uri.EscapeDataString(ReviewStats.Iso(nextAt.AddDays(-7)));
            var page = await GetJsonAsync(client, $"/api/review-stats/teams/acme/stats-team?since={since}&until={Uri.EscapeDataString(ReviewStats.Iso(nextAt))}");
            page.GetProperty("current").GetRawText().ShouldBe(current.GetRawText());
            var costs = await GetJsonAsync(client, $"/api/review-costs/teams?teamBy=owner&since={since}");
            var row = costs.GetProperty("rows").EnumerateArray()
                .Single(r => ReviewTriggerSnapshot.NormalizeTeam(r.GetProperty("key").GetString()!) == team);
            (row.GetProperty("pullRequests").GetInt32(), row.GetProperty("rounds").GetInt32(), row.GetProperty("costUsd").GetDecimal())
                .ShouldBe((current.GetProperty("volume").GetProperty("pullRequests").GetInt32(), current.GetProperty("volume").GetProperty("rounds").GetInt32(),
                    current.GetProperty("cost").GetProperty("costUsd").GetDecimal()));

            // The personal digest is opt-in: the author opts in.
            (await StatsPreviewAsync(client, $"login={author}")).GetProperty("reason").GetString()!.ShouldContain("opt-in");
            using (var optIn = Request(HttpMethod.Put, "/api/asks/preferences", author, new { statsDigests = true }))
            using (var saved = await client.SendAsync(optIn))
            {
                saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
                (await saved.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("statsDigests").GetBoolean().ShouldBeTrue();
            }

            var personalPreview = await StatsPreviewAsync(client, $"login={author}");
            personalPreview.GetProperty("wouldSend").GetBoolean().ShouldBeTrue(personalPreview.GetProperty("reason").ToString());
            personalPreview.GetProperty("sendsTo").EnumerateArray().Select(s => s.GetString()).ShouldBe(["slack:DSTATS"]);
            personalPreview.GetProperty("text").GetString()!.ShouldStartWith("**Review stats for you, the week to ");
            personalPreview.GetProperty("text").GetString()!.ShouldContain("spent against the $0.00 cap");
            var personalPage = await GetJsonAsync(client, $"/api/review-stats/people/{author}?since={since}&until={Uri.EscapeDataString(ReviewStats.Iso(nextAt))}");
            personalPage.GetProperty("current").GetRawText().ShouldBe(personalPreview.GetProperty("stats").GetProperty("current").GetRawText());
            personalPreview.GetProperty("stats").GetProperty("link").GetString()!.ShouldContain($"/reviews/stats/people/{author}?since=");
            // GitHub #298 (#289): the personal digest links the person's profile next to their stats page.
            var profile = personalPreview.GetProperty("stats").GetProperty("profile").GetString()!;
            profile.ShouldEndWith($"/people/{author}");
            personalPreview.GetProperty("text").GetString()!.ShouldContain($" · [profile]({profile}))");

            // At the next slot both go out, each the message its preview showed.
            var mark = factory.Messaging.SentReplies.Count;
            var results = await StatsTickAsync(nextAt.AddMinutes(1));
            StatsOutcome(results, ReviewStats.TeamKind, team).ShouldBe(("sent", "slack:CSTATS"));
            StatsOutcome(results, ReviewStats.PersonalKind, author).ShouldBe(("sent", "slack:DSTATS"));
            var sent = factory.Messaging.SentReplies.Skip(mark).ToList();
            sent.Single(r => r.ConversationId == "CSTATS").Text.ShouldBe(text);
            sent.Single(r => r.ConversationId == "DSTATS").Text.ShouldBe(personalPreview.GetProperty("text").GetString());
            (await StatsTickAsync(nextAt.AddMinutes(2))).Where(r => r.Target is team or author).ShouldBeEmpty("the slot went out already");

            // The author's PRs are excluded: the team's period is empty and sends nothing, and the author gets no digest.
            policy.StatsDigests.ExcludeAuthors = [author];
            mark = factory.Messaging.SentReplies.Count;
            var quiet = await StatsTickAsync(nextAt.AddDays(1).AddMinutes(1));
            StatsOutcome(quiet, ReviewStats.TeamKind, team).ShouldBe(("empty", ""));
            quiet.ShouldNotContain(r => r.Target == author);
            factory.Messaging.SentReplies.Skip(mark).ShouldNotContain(r => r.ConversationId == "CSTATS" || r.ConversationId == "DSTATS");

            // With review events on, the digest is also a review.stats.digest event with the numbers.
            policy.StatsDigests.ExcludeAuthors = null;
            kafka.Enabled = true;
            StatsOutcome(await StatsTickAsync(nextAt.AddDays(2).AddMinutes(1)), ReviewStats.TeamKind, team).ShouldBe(("sent", "slack:CSTATS"));
            kafka.Enabled = false;
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var runId = Guid.Parse(id);
                var approval = await db.ReviewNodeExecutions.SingleAsync(n => n.RunId == runId && n.NodeId == "bot-approve");
                using var output = JsonDocument.Parse(approval.OutputJson!);
                output.RootElement.GetProperty("botApproval").GetString().ShouldBe("posted");
                var digest = await db.ReviewOutboxEvents
                    .Where(e => e.Type == ReviewStats.DigestEvent && e.PartitionKey == $"chaser:{ReviewStatsService.StateKind(ReviewStats.TeamKind, ReviewStats.Weekly)}:{team}")
                    .SingleAsync();
                using var data = JsonDocument.Parse(digest.Data);
                data.RootElement.GetProperty("period").GetString().ShouldBe(ReviewStats.Weekly);
                data.RootElement.GetProperty("current").GetProperty("volume").GetProperty("pullRequests").GetInt32().ShouldBe(1);
                data.RootElement.GetProperty("sentTo").EnumerateArray().Select(s => s.GetString()).ShouldBe(["slack:CSTATS"]);
                db.ReviewOutboxEvents.Remove(digest);
                await db.SaveChangesAsync();
            }

            // A pass more than 90 minutes after a slot records it as missed and sends nothing.
            mark = factory.Messaging.SentReplies.Count;
            StatsOutcome(await StatsTickAsync(nextAt.AddDays(3).AddHours(3)), ReviewStats.TeamKind, team).ShouldBe(("missed", ""));
            factory.Messaging.SentReplies.Skip(mark).ShouldNotContain(r => r.ConversationId == "CSTATS");
        }
        finally
        {
            kafka.Enabled = false;
            policy.StatsDigests = null;
            settings.Owners = originalOwners;
            await UnlinkChatAsync(author);
            if (id is not null)
                (await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" })).EnsureSuccessStatusCode();
        }
    }

    private static async Task<JsonElement> StatsPreviewAsync(HttpClient client, string query) =>
        await GetJsonAsync(client, $"/api/review-stats-digests/preview?{query}");

    private static async Task<JsonElement> GetJsonAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private async Task<IReadOnlyList<ReviewStatsDigestTickResult>> StatsTickAsync(DateTime now)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ReviewStatsService>().TickAsync(now, CancellationToken.None);
    }

    private static (string Outcome, string SentTo) StatsOutcome(IReadOnlyList<ReviewStatsDigestTickResult> results, string kind, string target) =>
        results.Where(r => r.Kind == kind && r.Target == target && r.Period == ReviewStats.Weekly).Select(r => (r.Outcome, string.Join(",", r.SentTo)))
            .ShouldHaveSingleItem();
}
