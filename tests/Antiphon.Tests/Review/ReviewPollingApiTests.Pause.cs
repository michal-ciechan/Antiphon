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
/// CARD-2540 (GitHub #297): pausing automatic re-review from the run page. The pause is the PR's <c>updates</c> override, as
/// <c>/antiphon pause</c> records it, with who, when and why on the run JSON and the runs list, and a PR comment that says how to
/// resume. A push while paused starts no round and the "behind" notice names the pause. "Review latest changes" (a manual round)
/// reviews the new head and leaves the PR paused. Resume clears every indicator, and the next push starts a round again.
/// </summary>
public partial class ReviewPollingApiTests
{
    [Test]
    public async Task C2540_pause_from_the_run_page_holds_pushes_until_resume_and_a_manual_round_keeps_it_paused()
    {
        const int number = 2540;
        var thirdHead = new string('e', 40);
        factory.Host.ContainsPullRequest = (target, candidate) => target.Repo == Repo && candidate is number;
        var pr = factory.Host.Open(number, "Pause while pairing", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.2);
        factory.Decisions.Yes("applies_seed_0001", 0.9).Yes("applies_seed_0002", 0.6).Yes("applies_seed_0003", 0.05)
            .Yes("applies_seed_0004", 0.8).Yes("applies_seed_0005", 0.2).Yes("applies_seed_0006", 0.7).Yes("applies_seed_0007", 0.1);
        factory.Reviewer.Script(number, 1, MixedGroup,
            new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, "The lock is released before the flush completes",
                "The release runs while the save's flush is still pending."));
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
        string[] Notices() => pr.Read(x => x.ConversationReplies.Where(body => body.Contains("Antiphon review is behind")).ToArray());
        string[] Comments(string text) => pr.Read(x => x.ConversationReplies.Where(body => body.Contains(text)).ToArray());
        string? id = null;
        try
        {
            snapshot.Identify(new ReviewPollingRepo { Repo = Repo }, DefaultIdentity.Key);
            (await dispatcher.HandleAsync(Synchronize(Repo, DefaultIdentity.Id, number, HeadSha, "c2540-sync-1"), default)).ShouldBeTrue();
            id = (await RunsByPrAsync(client, number))[number];
            var run = await WaitForAsync(client, id, "AwaitingFixes", iterations: 1);
            run.GetProperty("paused").ValueKind.ShouldBe(JsonValueKind.Null);

            // Pause from the run page, with a reason: the run, the runs list and the PR say who paused it and why.
            using (var paused = await client.PostAsJsonAsync($"/api/review-runs/{id}/pause", new { reason = "pairing on it" }))
            {
                paused.StatusCode.ShouldBe(HttpStatusCode.OK, await paused.Content.ReadAsStringAsync());
                var pause = (await paused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("paused");
                pause.GetProperty("by").GetString().ShouldBe("ops");
                pause.GetProperty("reason").GetString().ShouldBe("pairing on it");
                pause.GetProperty("at").GetDateTimeOffset().ShouldBeGreaterThan(DateTimeOffset.UtcNow.AddMinutes(-5));
            }
            run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
            run.GetProperty("paused").GetProperty("by").GetString().ShouldBe("ops");
            run.GetProperty("triggerPolicyReason").GetString()!.ShouldContain("Review updates paused by ops: pairing on it");
            var listed = (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs?repo={Uri.EscapeDataString(Repo)}"))
                .GetProperty("items").EnumerateArray().Single(item => item.GetProperty("id").GetString() == id);
            listed.GetProperty("paused").GetProperty("reason").GetString().ShouldBe("pairing on it");
            Comments("Automatic review rounds are paused by ops: pairing on it").ShouldHaveSingleItem()
                .ShouldContain("/antiphon resume");

            // A push while paused starts no round; the one "behind" notice names the pause as the reason.
            pr.Push(FixedHeadSha, FixFiles, FixDiff);
            await SendAsync("pull_request", "synchronize", "c2540-sync-2", FixedHeadSha);
            Notices().ShouldHaveSingleItem()
                .ShouldContain("No round starts by itself: Automatic rounds paused by ops: pairing on it. Comment `/antiphon recheck`");
            pr.Status(ReviewWalk.ApprovalStatusContext, FixedHeadSha).ShouldNotBeNull().Description.ShouldBe(ReviewService.BehindDescription);
            run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
            run.GetProperty("iterations").GetArrayLength().ShouldBe(1);
            run.GetProperty("behindHeadSha").GetString().ShouldBe(FixedHeadSha);

            // "Review latest changes" is a manual round on the current head: it reviews the new commits and the PR stays paused.
            factory.Decisions.Yes("still_present_f1", 0.9);
            (await client.PostAsJsonAsync($"/api/review-runs/{id}/rounds", new { })).EnsureSuccessStatusCode();
            run = await WaitForAsync(client, id, "AwaitingFixes", iterations: 2);
            run.GetProperty("iterations")[1].GetProperty("headSha").GetString().ShouldBe(FixedHeadSha);
            run.GetProperty("paused").GetProperty("by").GetString().ShouldBe("ops");

            // Resume: every indicator clears, the PR says so, and the next push starts a round again.
            using (var resumed = await client.PostAsJsonAsync($"/api/review-runs/{id}/resume", new { }))
            {
                resumed.StatusCode.ShouldBe(HttpStatusCode.OK, await resumed.Content.ReadAsStringAsync());
                (await resumed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("paused").ValueKind.ShouldBe(JsonValueKind.Null);
            }
            run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
            run.GetProperty("paused").ValueKind.ShouldBe(JsonValueKind.Null);
            run.GetProperty("triggerPolicyReason").ValueKind.ShouldBe(JsonValueKind.Null);
            Comments("Automatic review rounds resumed by ops").ShouldHaveSingleItem();
            pr.Push(thirdHead, FixFiles, FixDiff);
            await SendAsync("pull_request", "synchronize", "c2540-sync-3", thirdHead);
            clock.Advance(TimeSpan.FromSeconds(120));
            run = await WaitForAsync(client, id, "AwaitingFixes", iterations: 3);
            var third = run.GetProperty("iterations")[2];
            (third.GetProperty("trigger").GetString(), third.GetProperty("headSha").GetString()).ShouldBe(("push", thirdHead));
            Notices().ShouldHaveSingleItem();

            // Pause and resume refuse a run outside a pull request's automatic rounds: an unknown run is 404.
            (await client.PostAsJsonAsync($"/api/review-runs/{Guid.NewGuid()}/pause", new { })).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }
        finally
        {
            poller.Dispose();
            factory.Host.ContainsPullRequest = null;
            await using (var scope = scopes.CreateAsyncScope())
                await scope.ServiceProvider.GetRequiredService<IReviewTriggerStore>()
                    .ChangePrOverrideAsync(DefaultIdentity.Key, number, "updates", null, "ops", DateTimeOffset.UtcNow, default);
            if (id is not null)
            {
                using var closed = await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" });
                closed.EnsureSuccessStatusCode();
            }
        }

        async Task SendAsync(string type, string action, string delivery, string head)
        {
            var payload = new
            {
                action,
                repository = new { id = DefaultIdentity.Id, full_name = Repo },
                number,
                pull_request = new { number, state = "open", head = new { sha = head } },
            };
            var evt = new ReviewWebhookEvent(type, action, JsonSerializer.SerializeToElement(payload), delivery, false);
            (await dispatcher.HandleAsync(ReviewWebhookEvents.Map(evt, "/antiphon"), default, evt)).ShouldBeTrue();
        }
    }
}
