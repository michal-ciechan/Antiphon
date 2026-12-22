using System.Collections.Concurrent;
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

/// <summary>
/// CARD-2479 Review D-1: an update-only refresh inside the debounce posts only a "round starts in" status, trusting the
/// debounced round. When that round does not run, the head must still end with the recheck notice and the behind status.
/// </summary>
public partial class ReviewPollingApiTests
{
    /// <summary>The debounced refresh throws (a code host read fails): the poller announces the head as behind, once.</summary>
    [Test]
    public async Task A_failed_debounced_round_posts_one_recheck_notice_and_the_behind_status()
    {
        const int number = 2480;
        await RoundComingAsync(number, "card-2479-failed", async world =>
        {
            factory.Host.BeforeGetPullRequest = (target, _) => target.PrNumber == number
                ? throw new CodeHostException(CodeHostFailureKind.Unavailable, "GitHub is down for this read")
                : Task.CompletedTask;
            world.Clock.Advance(TimeSpan.FromSeconds(120));
            await world.WaitForRecheckAsync(ReviewService.BehindDescription);
            factory.Host.BeforeGetPullRequest = null;

            world.BehindNotices().ShouldBe(1);
            world.Pr.Status(ReviewWalk.ApprovalStatusContext, FixedHeadSha).ShouldNotBeNull()
                .Description.ShouldBe(ReviewService.BehindDescription);
            (await world.IterationsAsync()).ShouldBe(1);

            // Later events for the same head add nothing: the notice was posted once.
            await world.SendAsync("pull_request_review_comment", "created", "card-2479-failed-reply-2");
            world.BehindNotices().ShouldBe(1);
            world.Pr.Status(ReviewWalk.ApprovalStatusContext, FixedHeadSha).ShouldNotBeNull()
                .Description.ShouldBe(ReviewService.BehindDescription);
        });
    }

    /// <summary>
    /// The server stops inside the debounce: the cancelled refresh posts nothing, and the first pass of the restarted poller
    /// (the startup pass) starts the decided round by itself, still with no recheck notice. GitHub #308: the round's due time is kept on
    /// the run, so the pass after it has passed starts the round at once rather than debouncing the head again.
    /// </summary>
    [Test]
    public async Task A_debounced_round_cancelled_at_shutdown_posts_nothing_and_the_restarted_poller_starts_it()
    {
        const int number = 2481;
        await RoundComingAsync(number, "card-2479-shutdown", async world =>
        {
            world.Poller.Dispose();
            world.Clock.Advance(TimeSpan.FromSeconds(120));
            await Task.Delay(TimeSpan.FromMilliseconds(500));
            world.BehindNotices().ShouldBe(0);
            (await world.IterationsAsync()).ShouldBe(1);

            using var restarted = new ReviewPoller(world.Scopes, new ReviewPollingState(), world.Polling, world.Clock,
                NullLogger<ReviewPoller>.Instance, policy: world.Snapshot);
            // CARD-2588: the per-run poll reads of this run carry its run ID and keep the poll caller.
            var reads = new ConcurrentQueue<CodeHostCallContext>();
            factory.Host.BeforeGetPullRequest = (target, _) =>
            {
                if (target.PrNumber == number)
                    reads.Enqueue(CodeHostCallContext.Current);
                return Task.CompletedTask;
            };
            var pass = await restarted.PollRepositoryAsync(new ReviewPollingRepo { Repo = Repo }, "timer", default);
            factory.Host.BeforeGetPullRequest = null;
            pass.Error.ShouldBeNull();
            var polled = reads.Where(c => c.Caller == "poll").ToList();
            polled.ShouldNotBeEmpty();
            polled.ShouldAllBe(c => c.RunId == Guid.Parse(world.Id));
            var run = await WaitForAsync(world.Client, world.Id, "AwaitingFixes", iterations: 2);
            var second = Iteration(run, 2);
            (second.GetProperty("trigger").GetString(), second.GetProperty("headSha").GetString()).ShouldBe(("push", FixedHeadSha));
            world.BehindNotices().ShouldBe(0);
        });
    }

    /// <summary>
    /// Review A-1: at expiry the debounced refresh no longer starts the round (updates were paused on the PR inside the window).
    /// The refused round posts the recheck notice and the behind status, once; GitHub #297: on the paused PR that status says who paused it.
    /// </summary>
    [Test]
    public async Task A_debounced_round_refused_at_expiry_posts_the_recheck_notice()
    {
        const int number = 2482;
        await RoundComingAsync(number, "card-2479-refused", async world =>
        {
            var origin = new ReviewRuleOrigin(ReviewTriggerScope.Repo, DefaultIdentity.Key, "rule");
            await world.Store.ChangePrOverrideAsync(DefaultIdentity.Key, number, "updates",
                new ReviewTriggerOverride(Guid.NewGuid(), DefaultIdentity.Key, Repo, number, null, origin, ["updates"],
                    "Updates paused by PR command", "dana", world.Clock.GetUtcNow()), "dana", world.Clock.GetUtcNow(), default);
            try
            {
                world.Clock.Advance(TimeSpan.FromSeconds(120));
                await world.WaitForRecheckAsync(ReviewPause.StatusDescription("dana"));

                world.BehindNotices().ShouldBe(1);
                world.Pr.Status(ReviewWalk.ApprovalStatusContext, FixedHeadSha).ShouldNotBeNull()
                    .Description.ShouldBe(ReviewPause.StatusDescription("dana"));
                (await world.IterationsAsync()).ShouldBe(1);
            }
            finally
            {
                await world.Store.ChangePrOverrideAsync(DefaultIdentity.Key, number, "updates", null, "dana", world.Clock.GetUtcNow(), default);
            }
        });
    }

    /// <summary>
    /// CARD-2588: a same-head push inside the debounce replaces the pending refresh. Its reads and its failure fallback run under the
    /// replacing delivery's correlation, not the first delivery's.
    /// </summary>
    [Test]
    public async Task C2588_a_replaced_debounced_refresh_reads_and_falls_back_under_the_replacement_delivery()
    {
        const int number = 2483;
        await RoundComingAsync(number, "card-2588-replaced", async world =>
        {
            var run = Guid.Parse(world.Id);
            var replacement = Guid.NewGuid();
            await world.SendAsync("pull_request", "synchronize", replacement.ToString());
            var reads = new ConcurrentQueue<CodeHostCallContext>();
            var notices = new ConcurrentQueue<CodeHostCallContext>();
            factory.Host.BeforeGetPullRequest = (target, _) =>
            {
                if (target.PrNumber != number)
                    return Task.CompletedTask;
                reads.Enqueue(CodeHostCallContext.Current);
                throw new CodeHostException(CodeHostFailureKind.Unavailable, "GitHub is down for this read");
            };
            factory.Host.BeforeConversationReply = (target, _) =>
            {
                if (target.PrNumber == number)
                    notices.Enqueue(CodeHostCallContext.Current);
                return Task.CompletedTask;
            };
            try
            {
                world.Clock.Advance(TimeSpan.FromSeconds(130));
                await UntilAsync(() => world.BehindNotices() > 0, "the recheck notice after the replaced debounced refresh failed");
            }
            finally
            {
                factory.Host.BeforeGetPullRequest = null;
                factory.Host.BeforeConversationReply = null;
            }

            reads.ShouldNotBeEmpty();
            reads.ShouldAllBe(c => c.Caller == "trigger" && c.RunId == run && c.EventType == "pull_request" && c.DeliveryId == replacement);
            var notice = notices.ShouldHaveSingleItem();
            (notice.Caller, notice.RunId, notice.DeliveryId).ShouldBe(("trigger", (Guid?)run, (Guid?)replacement));
            world.BehindNotices().ShouldBe(1);
            (await world.IterationsAsync()).ShouldBe(1);
        });
    }

    private sealed class RoundComingWorld
    {
        public required HttpClient Client { get; init; }
        public required FakeTimeProvider Clock { get; init; }
        public required ScriptedPr Pr { get; init; }
        public required string Id { get; init; }
        public required IServiceScopeFactory Scopes { get; init; }
        public required IOptions<ReviewPollingSettings> Polling { get; init; }
        public required ReviewTriggerSnapshot Snapshot { get; init; }
        public required ReviewPoller Poller { get; init; }
        public required IReviewTriggerStore Store { get; init; }
        public required Func<string, string, string, Task> SendAsync { get; init; }

        public int BehindNotices() => Pr.Read(x => x.ConversationReplies.Count(body => body.Contains("review is behind", StringComparison.Ordinal)
            || body.Contains("/antiphon recheck", StringComparison.Ordinal)));

        // The poller can post the notice under the PR lease. The status drains after the lease is released.
        public Task WaitForRecheckAsync(string description) => UntilAsync(() => BehindNotices() > 0
            && Pr.Status(ReviewWalk.ApprovalStatusContext, FixedHeadSha) is { State: CodeHostStatusState.Pending } status
            && status.Description == description, $"the recheck notice and pending status '{description}'");

        public async Task<int> IterationsAsync() =>
            (await Client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{Id}")).GetProperty("iterations").GetArrayLength();
    }

    /// <summary>
    /// A webhook-driven run parked at await-fixes, a debounced push (120 s) and an author reply inside the window, which leaves
    /// the pushed head with the "round starts in" status and no notice. Then <paramref name="act"/>; the run is closed after.
    /// </summary>
    private async Task RoundComingAsync(int number, string tag, Func<RoundComingWorld, Task> act)
    {
        factory.Host.ContainsPullRequest = (target, candidate) => target.Repo == Repo && candidate == number;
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
        var poller = new ReviewPoller(scopes, new ReviewPollingState(), polling, clock, NullLogger<ReviewPoller>.Instance, policy: snapshot);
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
            (await dispatcher.HandleAsync(Synchronize(Repo, DefaultIdentity.Id, number, HeadSha, $"{tag}-sync-1"), default)).ShouldBeTrue();
            id = (await RunsByPrAsync(client, number))[number];
            await WaitForAsync(client, id, "AwaitingFixes", iterations: 1);

            factory.Decisions.Yes("still_present_f1", 0.9);
            pr.Push(FixedHeadSha, FixFiles, FixDiff);
            await SendAsync("pull_request", "synchronize", $"{tag}-sync-2");
            clock.Advance(TimeSpan.FromSeconds(10));
            await SendAsync("pull_request_review_comment", "created", $"{tag}-reply-1");

            var world = new RoundComingWorld
            {
                Client = client, Clock = clock, Pr = pr, Id = id, Scopes = scopes, Polling = polling, Snapshot = snapshot,
                Poller = poller, Store = store, SendAsync = SendAsync,
            };
            world.BehindNotices().ShouldBe(0);
            pr.Status(ReviewWalk.ApprovalStatusContext, FixedHeadSha).ShouldNotBeNull()
                .Description.ShouldStartWith("New commits; the next review round");
            await act(world);
        }
        finally
        {
            factory.Host.BeforeGetPullRequest = null;
            poller.Dispose();
            await store.WriteRuleAsync(ReviewTriggerScope.Repo, DefaultIdentity.Key, null, "ops", clock.GetUtcNow(), default);
            factory.Host.ContainsPullRequest = null;
            // The class shares one database: close the run so later passes in other tests do not refresh it.
            if (id is not null)
            {
                using var closed = await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" });
                closed.EnsureSuccessStatusCode();
            }
        }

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

    private static async Task UntilAsync(Func<bool> done, string what)
    {
        var deadline = DateTime.UtcNow + StepTimeout;
        while (!done())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"Timed out waiting for {what}.");
            await Task.Delay(TimeSpan.FromMilliseconds(50));
        }
    }
}
