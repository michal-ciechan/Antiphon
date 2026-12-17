using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Messaging.Client;
using Antiphon.Messaging.Client.Testing;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Caps;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewPollingApiTests
{
    /// <summary>
    /// GitHub #303: hitting an org rule's maxRunsPerDay publishes exactly one review.cap.reached for that scope and day (limit, used and
    /// reset time), and later refusals count on it; the caps API lists it with the skipped PRs; a pass opens the 100% warning once and
    /// tells the rule's notify channel; "run them now" reviews the skipped PRs; the next day's pass closes it with review.cap.reset
    /// listing them.
    /// </summary>
    [Test]
    public async Task A_reached_daily_budget_publishes_one_cap_event_lists_the_skipped_prs_and_resets_the_next_day()
    {
        const int first = 8491, second = 8492, third = 8493;
        const string repo = "cap-org/widgets";
        var identity = new CodeHostRepositoryIdentity(DefaultIdentity.Issuer, first);
        var originalIdentity = factory.Host.RepositoryIdentity;
        factory.Host.RepositoryIdentity = target => target.Repo == repo ? identity : originalIdentity!(target);
        factory.Host.ContainsPullRequest = (target, number) => target.Repo == repo && number is >= first and <= third;
        foreach (var number in new[] { first, second, third })
            factory.Host.Open(number, "Cap notice test", "dana", BaseSha, HeadSha, Files, Diff);
        using var client = factory.CreateClient();
        var services = factory.Services;
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var polling = services.GetRequiredService<IOptions<ReviewPollingSettings>>();
        var kafka = services.GetRequiredService<IOptions<ReviewKafkaEventSettings>>().Value;
        var messaging = (FakeAntiphonMessagingClient)services.GetRequiredService<IAntiphonMessagingProducer>();
        var clock = new FakeTimeProvider(new DateTimeOffset(DateTime.UtcNow.Date.AddHours(12)));
        var day = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        using var snapshot = new ReviewTriggerSnapshot(scopes, polling, Options.Create(new ReviewTriggerRuleSettings()),
            clock, NullLogger<ReviewTriggerSnapshot>.Instance);
        using var poller = new ReviewPoller(scopes, new ReviewPollingState(), polling, clock, NullLogger<ReviewPoller>.Instance, policy: snapshot);
        var dispatcher = new ReviewTriggerDispatcher(new ReviewTriggerActions(poller, snapshot,
            services.GetRequiredService<IOptions<ReviewCodeHostSettings>>()), services.GetRequiredService<ReviewTriggerHealth>(),
            NullLogger<ReviewTriggerDispatcher>.Instance);
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IReviewTriggerStore>();
        var row = new ReviewTriggerRepository(ReviewHost.GitHub, identity.Key, repo, "cap-org", true, "ops", clock.GetUtcNow());
        try
        {
            kafka.Enabled = true;
            await store.SetEnrollmentAsync(row, default);
            await store.WriteRuleAsync(ReviewTriggerScope.Org, row.Owner, new()
            {
                MaxRunsPerDay = 1, NotifyAtPercent = [100], Notify = new() { Channel = "slack:CCAPS" },
            }, "ops", clock.GetUtcNow(), default);
            await SendPr(first);
            await SendPr(second);
            // The skipped list is chronological. Give the two refusals distinct instants so
            // equal CreatedAt values cannot leave their order to the database query plan.
            clock.Advance(TimeSpan.FromSeconds(1));
            await SendPr(third);
            (await RunsByPrInRepoAsync(client, repo, first, second, third)).Keys.ShouldBe([first]);

            var reached = (await CapEventsAsync("review.cap.reached")).ShouldHaveSingleItem("one event per scope and day");
            using (var data = JsonDocument.Parse(reached))
            {
                var root = data.RootElement;
                (root.GetProperty("capKind").GetString(), root.GetProperty("scope").GetString(), root.GetProperty("key").GetString())
                    .ShouldBe(("runs", "Org", "cap-org"));
                (root.GetProperty("limit").GetDecimal(), root.GetProperty("used").GetDecimal()).ShouldBe((1m, 1m));
                root.GetProperty("resetsAt").GetDateTime().ShouldBe(day.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
                root.GetProperty("firstBlocked").GetProperty("pr").GetInt32().ShouldBe(second);
            }

            var caps = await client.GetFromJsonAsync<JsonElement>("/api/review-triggers/caps");
            var notice = caps.EnumerateArray().Single(n => n.GetProperty("key").GetString() == "cap-org");
            (notice.GetProperty("event").GetString(), notice.GetProperty("blocked").GetInt32()).ShouldBe(("reached", 2));
            notice.GetProperty("skipped").EnumerateArray().Select(s => s.GetProperty("pr").GetInt32()).ShouldBe([second, third]);
            notice.GetProperty("skipped")[1].GetProperty("at").GetDateTimeOffset()
                .ShouldBeGreaterThan(notice.GetProperty("skipped")[0].GetProperty("at").GetDateTimeOffset());
            notice.GetProperty("text").GetString()!.ShouldStartWith("Review cap reached: org cap-org used 1 of its 1 automatic runs today (UTC).");

            var mark = messaging.SentReplies.Count;
            // Other tests in the class leave notices of their own in the shared database, so the pass counts are not checked:
            // only this scope's notices and events are.
            await TickAsync(clock.GetUtcNow().UtcDateTime);
            await TickAsync(clock.GetUtcNow().UtcDateTime);
            (await OpenCapOrgAsync()).Order().ToList().ShouldBe(["reached", "warning"], "today's runs are at 100% of the limit");
            using (var warning = JsonDocument.Parse((await CapEventsAsync("review.cap.warning")).ShouldHaveSingleItem()))
                warning.RootElement.GetProperty("threshold").GetString().ShouldBe("100%");
            messaging.SentReplies.Skip(mark).Where(r => r.ConversationId == "CCAPS").Select(r => r.Text[..19]).Order().ToList()
                .ShouldBe(["Review cap reached:", "Review cap warning:"], "each notice told the rule's channel once");

            using var run = await client.PostAsJsonAsync($"/api/review-triggers/caps/{notice.GetProperty("id").GetString()}/run-skipped", new { });
            run.EnsureSuccessStatusCode();
            var result = (await run.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("started").EnumerateArray().ToList();
            result.Select(r => r.GetProperty("pr").GetInt32()).ShouldBe([second, third]);
            result.ShouldAllBe(r => r.GetProperty("runId").ValueKind == JsonValueKind.String);
            (await RunsByPrInRepoAsync(client, repo, second, third)).Keys.Order().ShouldBe([second, third]);

            mark = messaging.SentReplies.Count;
            await TickAsync(clock.GetUtcNow().UtcDateTime.AddDays(1));
            (await OpenCapOrgAsync()).ShouldBeEmpty("the day's reached notice and its warning close");
            using (var data = JsonDocument.Parse((await CapEventsAsync("review.cap.reset")).ShouldHaveSingleItem()))
                data.RootElement.GetProperty("skippedPrs").EnumerateArray().Select(p => p.GetProperty("pr").GetInt32()).ShouldBe([second, third]);
            messaging.SentReplies.Skip(mark).ShouldContain(r => r.ConversationId == "CCAPS"
                && r.Text.StartsWith("Review cap reset: org cap-org's daily automatic runs budget starts again; 2 PRs were skipped"));
            (await client.GetFromJsonAsync<JsonElement>("/api/review-triggers/caps")).EnumerateArray()
                .ShouldNotContain(n => n.GetProperty("key").GetString() == "cap-org");
        }
        finally
        {
            kafka.Enabled = false;
            factory.Host.RepositoryIdentity = originalIdentity;
            factory.Host.ContainsPullRequest = null;
            await store.SetEnrollmentAsync(row with { Enrolled = false }, default);
            await store.WriteRuleAsync(ReviewTriggerScope.Org, row.Owner, null, "ops", clock.GetUtcNow(), default);
            foreach (var id in (await RunsByPrInRepoAsync(client, repo, first, second, third)).Values)
                (await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" })).EnsureSuccessStatusCode();
            await using var cleanup = scopes.CreateAsyncScope();
            var db = cleanup.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.ReviewCapNotices.Where(n => n.Key == "cap-org").ExecuteDeleteAsync();
            await db.ReviewOutboxEvents.Where(e => e.PartitionKey == "cap:Org:cap-org").ExecuteDeleteAsync();
        }

        async Task<ReviewCapTickResult> TickAsync(DateTime now)
        {
            await using var tickScope = scopes.CreateAsyncScope();
            return await tickScope.ServiceProvider.GetRequiredService<ReviewCapService>().TickAsync(now, default);
        }

        async Task<List<string>> OpenCapOrgAsync()
        {
            await using var noticeScope = scopes.CreateAsyncScope();
            return await noticeScope.ServiceProvider.GetRequiredService<AppDbContext>().ReviewCapNotices.AsNoTracking()
                .Where(n => n.Key == "cap-org" && n.ClosedAt == null).Select(n => n.Event).ToListAsync();
        }

        async Task<List<string>> CapEventsAsync(string type)
        {
            await using var eventScope = scopes.CreateAsyncScope();
            return await eventScope.ServiceProvider.GetRequiredService<AppDbContext>().ReviewOutboxEvents.AsNoTracking()
                .Where(e => e.Type == type && e.PartitionKey == "cap:Org:cap-org").OrderBy(e => e.Sequence).Select(e => e.Data).ToListAsync();
        }

        Task SendPr(int number) => Send("pull_request", "opened", new
        {
            number, repository = new { id = identity.Id, full_name = repo },
            pull_request = new { draft = false, labels = Array.Empty<object>(), user = new { login = "dana" },
                @base = new { @ref = "main" }, head = new { sha = HeadSha } },
        });

        async Task Send(string type, string action, object payload)
        {
            var evt = new ReviewWebhookEvent(type, action, JsonSerializer.SerializeToElement(payload), Guid.NewGuid().ToString(), false);
            (await dispatcher.HandleAsync(ReviewWebhookEvents.Map(evt, "/antiphon"), default, evt)).ShouldBeTrue();
        }
    }
}
