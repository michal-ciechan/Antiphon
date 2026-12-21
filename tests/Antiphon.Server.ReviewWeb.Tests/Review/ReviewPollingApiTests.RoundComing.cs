using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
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
    /// CARD-2479 (GitHub #277): a push to a run parked at await-fixes resolves NewRound and is debounced. A review comment event
    /// for the same PR inside the debounce is an update-only refresh; it must not tell the author to comment /antiphon recheck,
    /// because the debounced refresh starts the round by itself.
    /// </summary>
    [Test]
    public async Task A_debounced_push_round_posts_no_recheck_notice_and_starts_by_itself()
    {
        const int number = 2479;
        factory.Host.ContainsPullRequest = (target, candidate) => target.Repo == Repo && candidate is number;
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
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
        await using var policyScope = scopes.CreateAsyncScope();
        var store = policyScope.ServiceProvider.GetRequiredService<IReviewTriggerStore>();
        string? id = null;
        try
        {
            await store.WriteRuleAsync(ReviewTriggerScope.Repo, DefaultIdentity.Key,
                new() { Updates = ReviewUpdateMode.Auto, UpdateDebounceSeconds = 120 }, "ops", clock.GetUtcNow(), default);
            snapshot.Identify(new ReviewPollingRepo { Repo = Repo }, DefaultIdentity.Key);
            (await dispatcher.HandleAsync(Synchronize(Repo, DefaultIdentity.Id, number, HeadSha, "card-2479-sync-1"), default)).ShouldBeTrue();
            id = (await RunsByPrAsync(client, number))[number];
            await WaitForAsync(client, id, "AwaitingFixes", iterations: 1);

            factory.Decisions.Yes("still_present_f1", 0.9);
            pr.Push(FixedHeadSha, FixFiles, FixDiff);
            // As the Kafka consumer sends it: the action with its webhook event, so the hint names the pushed head.
            await SendAsync("pull_request", "synchronize", "card-2479-sync-2");
            clock.Advance(TimeSpan.FromSeconds(10));
            // The author's thread reply: an update-only refresh while the push round is debounced.
            await SendAsync("pull_request_review_comment", "created", "card-2479-reply-1");
            clock.Advance(TimeSpan.FromSeconds(30));
            await SendAsync("pull_request_review_comment", "created", "card-2479-reply-2");

            BehindNotices().ShouldBe(0);
            var status = pr.Status(ReviewWalk.ApprovalStatusContext, FixedHeadSha).ShouldNotBeNull();
            status.State.ShouldBe(CodeHostStatusState.Pending);
            status.Description.ShouldNotBe(ReviewService.BehindDescription);
            status.Description.ShouldStartWith("New commits; the next review round");
            (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}")).GetProperty("iterations").GetArrayLength().ShouldBe(1);

            clock.Advance(TimeSpan.FromSeconds(90));
            var run = await WaitForAsync(client, id, "AwaitingFixes", iterations: 2);
            var second = Iteration(run, 2);
            (second.GetProperty("trigger").GetString(), second.GetProperty("round").GetInt32(), second.GetProperty("headSha").GetString())
                .ShouldBe(("push", 2, FixedHeadSha));
            await SendAsync("pull_request_review_comment", "created", "card-2479-reply-3");
            BehindNotices().ShouldBe(0);
        }
        finally
        {
            await store.WriteRuleAsync(ReviewTriggerScope.Repo, DefaultIdentity.Key, null, "ops", clock.GetUtcNow(), default);
            factory.Host.ContainsPullRequest = null;
            // The class shares one database: close the run so later passes in other tests do not refresh it.
            if (id is not null)
            {
                using var closed = await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" });
                closed.EnsureSuccessStatusCode();
            }
        }

        int BehindNotices() => pr.Read(x => x.ConversationReplies.Count(body => body.Contains("review is behind", StringComparison.Ordinal)
            || body.Contains("/antiphon recheck", StringComparison.Ordinal)));

        async Task SendAsync(string type, string action, string delivery)
        {
            var payload = new
            {
                action,
                repository = new { id = DefaultIdentity.Id, full_name = Repo },
                number,
                pull_request = new { number, state = "open", head = new { sha = FixedHeadSha } },
            };
            var evt = new ReviewWebhookEvent(type, action, JsonSerializer.SerializeToElement(payload), delivery, false);
            (await dispatcher.HandleAsync(ReviewWebhookEvents.Map(evt, "/antiphon"), default, evt)).ShouldBeTrue();
        }
    }
}
