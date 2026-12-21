using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Chasers;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>
    /// GitHub #288: the author's own PR at a gate is under the queue's My PRs and never under Mine or My teams (All keeps it). From there
    /// the author nudges whoever the gate waits on: the gate team's chaser channel while nobody is assigned, the assignee's linked chat
    /// account once someone is, with a <c>review.nudge.sent</c> event. Only the author may nudge, once per gate per half hour.
    /// </summary>
    [Test]
    public async Task C288_my_prs_holds_the_authors_own_gates_and_the_author_nudges_the_team_then_the_assignee()
    {
        const int number = 2881;
        const string author = "myprs-author";
        const string reviewer = "myprs-reviewer";
        const string team = "acme/myprs-team";
        var settings = factory.Services.GetRequiredService<IOptions<ReviewSettings>>().Value;
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        var kafka = factory.Services.GetRequiredService<IOptions<ReviewKafkaEventSettings>>().Value;
        var originalOwners = settings.Owners;
        // CARD-2577: the nudge names the author and the assignee by full name, so both have one.
        factory.Host.Open(number, "Settle the ledger", author, BaseSha, HeadSha, Files, Diff).AuthorDisplayName = "Myprs Author";
        var addedViewer = false;
        factory.Decisions.OfflineButCategorise();
        using var client = factory.CreateClient();
        string? id = null;
        string? gate = null;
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
            gate = run.GetProperty("gates").EnumerateArray().Single(g => IsOpen(g, "MergeGate")).GetProperty("id").GetString()!;

            // The author has no team, so My teams is every team-owned gate: without the #288 rule it would list this one too.
            (await QueueGatesAsync(client, "MyPrs", author)).ShouldContain(gate);
            (await QueueGatesAsync(client, "All", author)).ShouldContain(gate);
            (await QueueGatesAsync(client, "Teams", author)).ShouldNotContain(gate);
            (await QueueGatesAsync(client, "Mine", author)).ShouldNotContain(gate);
            (await QueueGatesAsync(client, "MyPrs", "ops")).ShouldNotContain(gate, "ops is not the author");
            (await QueueGatesAsync(client, "Teams", "ops")).ShouldContain(gate);

            // Only the author nudges.
            using (var notAuthor = await client.SendAsync(Request(HttpMethod.Post, $"/api/review-gates/{gate}/nudge", "ops", new { })))
            {
                notAuthor.StatusCode.ShouldBe(HttpStatusCode.Conflict);
                (await notAuthor.Content.ReadAsStringAsync()).ShouldContain("review_nudge_not_author");
            }

            // Unassigned: the team's chaser channel gets it, and with review events on a review.nudge.sent event records it.
            policy.Chasers = new ReviewChasersSettings { Team = new ReviewChaserSettings { Times = ["09:30"], Days = "Daily", Channel = "slack:CNUDGE" } };
            kafka.Enabled = true;
            var mark = factory.Messaging.SentReplies.Count;
            var toTeam = await NudgeAsync(client, gate, author);
            kafka.Enabled = false;
            toTeam.GetProperty("to").GetString().ShouldBe("@" + team);
            toTeam.GetProperty("sentTo").EnumerateArray().Select(s => s.GetString()).ShouldBe(["slack:CNUDGE"]);
            var posted = factory.Messaging.SentReplies.Skip(mark).Single(r => r.ConversationId == "CNUDGE");
            posted.Text.ShouldStartWith($"Myprs Author (@{author}) asks @{team} to look at ");
            posted.Text.ShouldContain($"acme/widgets#{number}");
            posted.Text.ShouldContain($"/reviews/{id})");
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var evt = await db.ReviewOutboxEvents.SingleAsync(e => e.Type == ReviewChaserService.NudgeEvent && e.PartitionKey == $"chaser:nudge:{gate}");
                using var data = JsonDocument.Parse(evt.Data);
                (data.RootElement.GetProperty("by").GetString(), data.RootElement.GetProperty("to").GetString()).ShouldBe((author, "@" + team));
                db.ReviewOutboxEvents.Remove(evt);
                await db.SaveChangesAsync();
            }

            using (var again = await client.SendAsync(Request(HttpMethod.Post, $"/api/review-gates/{gate}/nudge", author, new { })))
            {
                again.StatusCode.ShouldBe(HttpStatusCode.Conflict);
                (await again.Content.ReadAsStringAsync()).ShouldContain("review_nudge_too_soon");
            }

            // Assigned: the assignee's linked chat account gets the next one (the half hour is over).
            await ForgetNudgeAsync(gate);
            await LinkSlackAsync(reviewer, conversation: "DNUDGE", providerUserId: "UNUDGE");
            addedViewer = settings.Viewers.TryAdd(reviewer, new ReviewViewerSettings { DisplayName = "Myprs Reviewer" });
            (await client.PostAsJsonAsync($"/api/review-gates/{gate}/assign", new { login = reviewer })).EnsureSuccessStatusCode();
            mark = factory.Messaging.SentReplies.Count;
            var toReviewer = await NudgeAsync(client, gate, author);
            (toReviewer.GetProperty("to").GetString(), string.Join(",", toReviewer.GetProperty("sentTo").EnumerateArray().Select(s => s.GetString())))
                .ShouldBe(("@" + reviewer, "slack:DNUDGE"));
            factory.Messaging.SentReplies.Skip(mark).Single(r => r.ConversationId == "DNUDGE").Text.ShouldStartWith(
                $"Myprs Author (@{author}) asks Myprs Reviewer (@{reviewer}) to look at ");

            // Even assigned to its author, the PR stays out of the author's Mine.
            (await client.PostAsJsonAsync($"/api/review-gates/{gate}/assign", new { login = author })).EnsureSuccessStatusCode();
            (await QueueGatesAsync(client, "Mine", author)).ShouldNotContain(gate);
            (await QueueGatesAsync(client, "MyPrs", author)).ShouldContain(gate);
        }
        finally
        {
            kafka.Enabled = false;
            policy.Chasers = null;
            settings.Owners = originalOwners;
            if (addedViewer)
                settings.Viewers.Remove(reviewer);
            await UnlinkChatAsync(reviewer);
            if (gate is not null)
                await ForgetNudgeAsync(gate);
            if (id is not null)
                (await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" })).EnsureSuccessStatusCode();
        }
    }

    private static async Task<IReadOnlyList<string>> QueueGatesAsync(HttpClient client, string scope, string viewer)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/review-queue?scope={scope}");
        request.Headers.Add(ReviewViewer.HeaderName, viewer);
        using var response = await client.SendAsync(request);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var items = body.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("gate").GetProperty("id").GetString()!).ToList();
        body.GetProperty("total").GetInt32().ShouldBe(items.Count, "the tab count is its rows");
        return items;
    }

    private static async Task<JsonElement> NudgeAsync(HttpClient client, string gate, string viewer)
    {
        using var response = await client.SendAsync(Request(HttpMethod.Post, $"/api/review-gates/{gate}/nudge", viewer, new { }));
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private async Task ForgetNudgeAsync(string gate)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.ReviewChaserStates.Where(s => s.Kind == ReviewChaserService.NudgeKind && s.Target == gate).ExecuteDeleteAsync();
    }
}
