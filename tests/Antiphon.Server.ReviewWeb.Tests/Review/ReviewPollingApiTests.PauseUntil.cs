using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #297, on top of CARD-2540: a pause from the run page may carry an auto-resume time. The run JSON and the PR comment say until
/// when; a push meanwhile gets the "paused" status on its head and the run counts the commits since the last review; the runs list
/// filters with <c>paused:true</c>; and once the time has come the auto-resume pass ends the pause as Resume would (indicators cleared,
/// a PR comment, the head's status back to plain "behind"). A time in the past or more than 30 days ahead is refused.
/// </summary>
public partial class ReviewPollingApiTests
{
    [Test]
    public async Task C297_a_pause_with_an_auto_resume_time_ends_by_itself_and_counts_the_new_commits()
    {
        const int number = 2970;
        factory.Host.ContainsPullRequest = (target, candidate) => target.Repo == Repo && candidate is number;
        var pr = factory.Host.Open(number, "Pause until tomorrow", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.2);
        factory.Decisions.Yes("applies_seed_0001", 0.9).Yes("applies_seed_0002", 0.6).Yes("applies_seed_0003", 0.05)
            .Yes("applies_seed_0004", 0.8).Yes("applies_seed_0005", 0.2).Yes("applies_seed_0006", 0.7).Yes("applies_seed_0007", 0.1);
        factory.Reviewer.Script(number, 1, MixedGroup,
            new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, "The lock is released before the flush completes",
                "The release runs while the save's flush is still pending."));
        factory.Host.PrComparisons[(Repo, HeadSha, FixedHeadSha)] = new CodeHostComparison(HeadSha, FixedHeadSha, HeadSha, 3, 0, []);
        using var client = factory.CreateClient();
        var services = factory.Services;
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var polling = services.GetRequiredService<IOptions<ReviewPollingSettings>>();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var snapshot = new ReviewTriggerSnapshot(scopes, polling, Options.Create(new ReviewTriggerRuleSettings()),
            clock, NullLogger<ReviewTriggerSnapshot>.Instance);
        using var poller = new ReviewPoller(scopes, new ReviewPollingState(), polling, clock, NullLogger<ReviewPoller>.Instance, policy: snapshot);
        var actions = new ReviewTriggerActions(poller, snapshot, services.GetRequiredService<IOptions<ReviewCodeHostSettings>>());
        var dispatcher = new ReviewTriggerDispatcher(actions, services.GetRequiredService<ReviewTriggerHealth>(),
            NullLogger<ReviewTriggerDispatcher>.Instance);
        string[] Comments(string text) => pr.Read(x => x.ConversationReplies.Where(body => body.Contains(text)).ToArray());
        string? id = null;
        try
        {
            snapshot.Identify(new ReviewPollingRepo { Repo = Repo }, DefaultIdentity.Key);
            (await dispatcher.HandleAsync(Synchronize(Repo, DefaultIdentity.Id, number, HeadSha, "c297-sync-1"), default)).ShouldBeTrue();
            id = (await RunsByPrAsync(client, number))[number];
            await WaitForAsync(client, id, "AwaitingFixes", iterations: 1);

            // A time in the past, or more than 30 days ahead, is refused.
            foreach (var bad in new[] { DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(31) })
                (await client.PostAsJsonAsync($"/api/review-runs/{id}/pause", new { reason = "x", until = bad })).StatusCode
                    .ShouldBe(HttpStatusCode.BadRequest);

            // Pause until a time: the run JSON and the PR comment say until when.
            var now = DateTimeOffset.UtcNow;
            var until = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, TimeSpan.Zero).AddHours(2);
            using (var paused = await client.PostAsJsonAsync($"/api/review-runs/{id}/pause", new { reason = "release freeze", until }))
            {
                paused.StatusCode.ShouldBe(HttpStatusCode.OK, await paused.Content.ReadAsStringAsync());
                var pause = (await paused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("paused");
                pause.GetProperty("until").GetDateTimeOffset().ShouldBe(until);
                pause.GetProperty("reason").GetString().ShouldBe("release freeze");
            }
            Comments("Automatic review rounds are paused by ops").ShouldHaveSingleItem()
                .ShouldContain($"until {ReviewPause.When(until)}, when automatic rounds resume by themselves");

            // The runs list filters paused runs.
            async Task<bool> ListedAsync(string query) =>
                (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs?repo={Uri.EscapeDataString(Repo)}&q={Uri.EscapeDataString(query)}"))
                .GetProperty("items").EnumerateArray().Any(item => item.GetProperty("id").GetString() == id);
            (await ListedAsync("paused:true")).ShouldBeTrue();
            (await ListedAsync("paused:false")).ShouldBeFalse();

            // A push while paused: the head's status says paused, the run counts the new commits, and the notice names the time.
            pr.Push(FixedHeadSha, FixFiles, FixDiff);
            (await dispatcher.HandleAsync(Synchronize(Repo, DefaultIdentity.Id, number, FixedHeadSha, "c297-sync-2"), default)).ShouldBeTrue();
            pr.Status(ReviewWalk.ApprovalStatusContext, FixedHeadSha).ShouldNotBeNull().Description.ShouldBe(ReviewPause.StatusDescription("ops"));
            Comments("Antiphon review is behind").ShouldHaveSingleItem().ShouldContain($"(until {ReviewPause.When(until)})");
            var run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
            run.GetProperty("behindHeadSha").GetString().ShouldBe(FixedHeadSha);
            run.GetProperty("behindCommits").GetInt32().ShouldBe(3);

            // Before the time nothing ends; once it has come, the pass resumes the PR as Resume would.
            (await poller.ResumeExpiredPausesAsync(default)).ShouldBe(0);
            clock.SetUtcNow(until.AddMinutes(1));
            (await poller.ResumeExpiredPausesAsync(default)).ShouldBe(1);
            run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
            run.GetProperty("paused").ValueKind.ShouldBe(JsonValueKind.Null);
            run.GetProperty("triggerPolicyReason").ValueKind.ShouldBe(JsonValueKind.Null);
            Comments("Automatic review rounds resumed").ShouldHaveSingleItem()
                .ShouldContain($"The pause by ops ended at {ReviewPause.When(until)}");
            pr.Status(ReviewWalk.ApprovalStatusContext, FixedHeadSha).ShouldNotBeNull().Description.ShouldBe(ReviewService.BehindDescription);
            (await ListedAsync("paused:true")).ShouldBeFalse();
            (await poller.ResumeExpiredPausesAsync(default)).ShouldBe(0, "the pause already ended");
        }
        finally
        {
            poller.Dispose();
            factory.Host.ContainsPullRequest = null;
            factory.Host.PrComparisons.Clear();
            await using (var scope = scopes.CreateAsyncScope())
                await scope.ServiceProvider.GetRequiredService<IReviewTriggerStore>()
                    .ChangePrOverrideAsync(DefaultIdentity.Key, number, "updates", null, "ops", DateTimeOffset.UtcNow, default);
            if (id is not null)
            {
                using var closed = await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" });
                closed.EnsureSuccessStatusCode();
            }
        }
    }
}
