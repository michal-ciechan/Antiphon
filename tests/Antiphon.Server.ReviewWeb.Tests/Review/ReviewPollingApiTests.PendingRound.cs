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
/// GitHub #308: a long update debounce keeps its round on the run. The run, the runs list (<c>pending:true</c>) and the GitHub status show
/// when it starts; a second push moves it; <c>updateDebounceMaxSeconds</c> caps it; a manual round clears it so nothing fires at the old
/// time; and a restarted poller re-arms it at its original due time and starts exactly one round.
/// </summary>
public partial class ReviewPollingApiTests
{
    private static readonly string PendingSecondHead = "3080" + new string('e', 36);

    [Test]
    public async Task C308_a_push_shows_when_its_round_starts_a_second_push_moves_it_and_review_now_clears_it()
    {
        const int number = 3081;
        await PendingRoundAsync(number, "c308-moves", debounce: 14400, max: null, async world =>
        {
            var pushed = world.Clock.GetUtcNow().UtcDateTime;
            await world.PushAsync(FixedHeadSha, "c308-moves-sync-2");

            var pending = await PendingAsync(world);
            pending.GetProperty("latestHead").GetString().ShouldBe(FixedHeadSha);
            pending.GetProperty("reviewedHead").GetString().ShouldBe(HeadSha);
            Near(pending.GetProperty("dueAt").GetDateTime(), pushed.AddHours(4));
            pending.GetProperty("debounceSeconds").GetInt32().ShouldBe(14400);
            pending.GetProperty("updatesSinceReview").GetInt32().ShouldBe(1);
            pending.GetProperty("lastPushBy").GetString().ShouldBe("dana");
            pending.GetProperty("paused").GetBoolean().ShouldBeFalse();
            (!pending.TryGetProperty("maxDueAt", out var max) || max.ValueKind == JsonValueKind.Null).ShouldBeTrue("no maximum wait is set");
            var status = world.Pr.Status(ReviewWalk.ApprovalStatusContext, FixedHeadSha).ShouldNotBeNull();
            status.State.ShouldBe(CodeHostStatusState.Pending);
            status.Description.ShouldStartWith("New commits; the next review round starts at ");
            status.Description.ShouldEndWith("(in 4h)");
            (await world.IterationsAsync()).ShouldBe(1);

            // The runs list filters runs waiting for a round.
            var listed = (await world.Client.GetFromJsonAsync<JsonElement>($"/api/review-runs?q={Uri.EscapeDataString("pending:true")}"))
                .GetProperty("items").EnumerateArray().Select(r => r.GetProperty("id").GetString()).ToList();
            listed.ShouldContain(world.Id);

            world.Clock.Advance(TimeSpan.FromHours(1));
            await world.PushAsync(PendingSecondHead, "c308-moves-sync-3");
            pending = await PendingAsync(world);
            pending.GetProperty("latestHead").GetString().ShouldBe(PendingSecondHead);
            Near(pending.GetProperty("dueAt").GetDateTime(), pushed.AddHours(5));
            pending.GetProperty("updatesSinceReview").GetInt32().ShouldBe(2);
            world.Pr.Status(ReviewWalk.ApprovalStatusContext, PendingSecondHead).ShouldNotBeNull().Description.ShouldEndWith("(in 4h)");

            // Review now (the timer button, "Review latest changes"): one round, and the pending round is gone.
            using (var round = await world.Client.PostAsJsonAsync($"/api/review-runs/{world.Id}/rounds", new { }))
                round.EnsureSuccessStatusCode();
            await WaitForAsync(world.Client, world.Id, "AwaitingFixes", iterations: 2);
            (await world.RunAsync()).TryGetProperty("pendingRound", out _).ShouldBeFalse();

            // Nothing fires at the old due time.
            world.Clock.Advance(TimeSpan.FromHours(5));
            await Task.Delay(TimeSpan.FromMilliseconds(800));
            (await world.IterationsAsync()).ShouldBe(2);
            (await world.RunAsync()).TryGetProperty("pendingRound", out _).ShouldBeFalse();
        });
    }

    [Test]
    public async Task C308_the_maximum_wait_starts_the_round_while_pushes_keep_coming()
    {
        const int number = 3082;
        await PendingRoundAsync(number, "c308-max", debounce: 14400, max: 7200, async world =>
        {
            var first = world.Clock.GetUtcNow().UtcDateTime;
            await world.PushAsync(FixedHeadSha, "c308-max-sync-2");
            var pending = await PendingAsync(world);
            Near(pending.GetProperty("dueAt").GetDateTime(), first.AddHours(2));
            Near(pending.GetProperty("maxDueAt").GetDateTime(), first.AddHours(2));

            world.Clock.Advance(TimeSpan.FromHours(1));
            await world.PushAsync(PendingSecondHead, "c308-max-sync-3");
            Near((await PendingAsync(world)).GetProperty("dueAt").GetDateTime(), first.AddHours(2));
            (await world.IterationsAsync()).ShouldBe(1);

            world.Clock.Advance(TimeSpan.FromHours(1));
            var run = await WaitForAsync(world.Client, world.Id, "AwaitingFixes", iterations: 2);
            var second = Iteration(run, 2);
            (second.GetProperty("trigger").GetString(), second.GetProperty("headSha").GetString()).ShouldBe(("push", PendingSecondHead));
            run.TryGetProperty("pendingRound", out _).ShouldBeFalse();
        });
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Claimed_callback_cannot_spend_or_clear_a_later_admission_of_the_same_head(bool atMaximum)
    {
        var number = atMaximum ? 23170 : 2317;
        int? maximum = atMaximum ? 3600 : null;
        await PendingRoundAsync(number, $"c{number}", debounce: 3600, max: maximum, async world =>
        {
            await world.PushAsync(FixedHeadSha, $"c{number}-a");
            world.Poller.Dispose();
            world.Clock.Advance(TimeSpan.FromHours(1));
            var state = new ReviewPollingState();
            using var restarted = new ReviewPoller(world.Scopes, state, world.Polling, world.Clock,
                NullLogger<ReviewPoller>.Instance, policy: world.Snapshot);
            var gate = state.GateForIdentity(DefaultIdentity.Key);
            var now = world.Clock.GetUtcNow().UtcDateTime;
            using (await gate.EnterPrAsync(number, default))
            {
                // An overdue timer claims A synchronously, then waits for the PR while B and A are admitted.
                await restarted.RearmPendingRoundsAsync(default);
                gate.Peek().Readers.ShouldBe(2);
                await using var scope = world.Scopes.CreateAsyncScope();
                var service = ActivatorUtilities.CreateInstance<ReviewService>(scope.ServiceProvider, new ReviewViewer("ops", null, []));
                var id = Guid.Parse(world.Id);
                var claimed = (await service.PendingRoundsAsync(default)).Single(r => r.RunId == id);
                await service.HoldRoundAsync(id, PendingSecondHead, now, "dana", 3600, maximum, default);
                await service.HoldRoundAsync(id, FixedHeadSha, now, "dana", 3600, maximum, default);
                // Cleanup for the old admission must also leave the replacement alone.
                await service.ReleaseRoundAsync(claimed, default);
            }

            // The writer joins the claimed callback, including its finally block.
            using (await gate.EnterAllAsync(default))
            {
                var pending = await PendingAsync(world);
                pending.GetProperty("updatesSinceReview").GetInt32().ShouldBe(3);
                Near(pending.GetProperty("dueAt").GetDateTime(), atMaximum ? now : now.AddHours(1));
                (await world.IterationsAsync()).ShouldBe(1);
            }
            await restarted.RearmPendingRoundsAsync(default);
            world.Clock.Advance(TimeSpan.FromHours(1));
            var run = await WaitForAsync(world.Client, world.Id, "AwaitingFixes", iterations: 2);
            Iteration(run, 2).GetProperty("headSha").GetString().ShouldBe(FixedHeadSha);
            run.TryGetProperty("pendingRound", out _).ShouldBeFalse();
        });
    }

    [Test]
    public async Task C308_a_restarted_poller_keeps_the_original_due_time_and_starts_exactly_one_round()
    {
        const int number = 3083;
        await PendingRoundAsync(number, "c308-restart", debounce: 14400, max: null, async world =>
        {
            var pushed = world.Clock.GetUtcNow().UtcDateTime;
            await world.PushAsync(FixedHeadSha, "c308-restart-sync-2");
            world.Poller.Dispose();

            world.Clock.Advance(TimeSpan.FromHours(1));
            using var restarted = new ReviewPoller(world.Scopes, new ReviewPollingState(), world.Polling, world.Clock,
                NullLogger<ReviewPoller>.Instance, policy: world.Snapshot);
            await restarted.RearmPendingRoundsAsync(default);
            // A pass inside the window neither starts the round early nor moves its time.
            (await restarted.PollRepositoryAsync(new ReviewPollingRepo { Repo = Repo }, "timer", default)).Error.ShouldBeNull();
            await Task.Delay(TimeSpan.FromMilliseconds(500));
            (await world.IterationsAsync()).ShouldBe(1);
            Near((await PendingAsync(world)).GetProperty("dueAt").GetDateTime(), pushed.AddHours(4));

            world.Clock.Advance(TimeSpan.FromHours(3));
            var run = await WaitForAsync(world.Client, world.Id, "AwaitingFixes", iterations: 2);
            var second = Iteration(run, 2);
            (second.GetProperty("trigger").GetString(), second.GetProperty("headSha").GetString()).ShouldBe(("push", FixedHeadSha));

            // Exactly one: another pass and more time start nothing more.
            (await restarted.PollRepositoryAsync(new ReviewPollingRepo { Repo = Repo }, "timer", default)).Error.ShouldBeNull();
            world.Clock.Advance(TimeSpan.FromHours(4));
            await Task.Delay(TimeSpan.FromMilliseconds(800));
            (await world.IterationsAsync()).ShouldBe(2);
            (await world.RunAsync()).TryGetProperty("pendingRound", out _).ShouldBeFalse();
        });
    }

    private static void Near(DateTime actual, DateTime expected) =>
        (actual.ToUniversalTime() - expected).Duration().ShouldBeLessThan(TimeSpan.FromSeconds(1), $"{actual:O} vs {expected:O}");

    private static async Task<JsonElement> PendingAsync(PendingRoundWorld world)
    {
        var run = await world.RunAsync();
        run.TryGetProperty("pendingRound", out var pending).ShouldBeTrue($"the run has no pending round: {run}");
        return pending;
    }

    private sealed class PendingRoundWorld
    {
        public required HttpClient Client { get; init; }
        public required FakeTimeProvider Clock { get; init; }
        public required ScriptedPr Pr { get; init; }
        public required string Id { get; init; }
        public required IServiceScopeFactory Scopes { get; init; }
        public required IOptions<ReviewPollingSettings> Polling { get; init; }
        public required ReviewTriggerSnapshot Snapshot { get; init; }
        public required ReviewPoller Poller { get; init; }
        public required Func<string, string, Task> PushAsync { get; init; }

        public Task<JsonElement> RunAsync() => Client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{Id}");

        public async Task<int> IterationsAsync() => (await RunAsync()).GetProperty("iterations").GetArrayLength();
    }

    /// <summary>
    /// A webhook-driven run parked at await-fixes on <see cref="HeadSha"/>, with the repo rule's <paramref name="debounce"/> and
    /// <paramref name="max"/>. <c>PushAsync(head, delivery)</c> pushes a head and sends its synchronize event (pushed by dana). The run is
    /// closed and the rule removed after <paramref name="act"/>.
    /// </summary>
    private async Task PendingRoundAsync(int number, string tag, int debounce, int? max, Func<PendingRoundWorld, Task> act)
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
                new() { Updates = ReviewUpdateMode.Auto, UpdateDebounceSeconds = debounce, UpdateDebounceMaxSeconds = max }, "ops",
                clock.GetUtcNow(), default);
            snapshot.Identify(new ReviewPollingRepo { Repo = Repo }, DefaultIdentity.Key);
            (await dispatcher.HandleAsync(Synchronize(Repo, DefaultIdentity.Id, number, HeadSha, $"{tag}-sync-1"), default)).ShouldBeTrue();
            id = (await RunsByPrAsync(client, number))[number];
            await WaitForAsync(client, id, "AwaitingFixes", iterations: 1);
            factory.Decisions.Yes("still_present_f1", 0.9);

            await act(new PendingRoundWorld
            {
                Client = client, Clock = clock, Pr = pr, Id = id, Scopes = scopes, Polling = polling, Snapshot = snapshot, Poller = poller,
                PushAsync = async (head, delivery) =>
                {
                    pr.Push(head, FixFiles, FixDiff);
                    var payload = new
                    {
                        action = "synchronize",
                        repository = new { id = DefaultIdentity.Id, full_name = Repo },
                        number,
                        sender = new { login = "dana" },
                        pull_request = new { number, state = "open", head = new { sha = head } },
                    };
                    var evt = new ReviewWebhookEvent("pull_request", "synchronize", JsonSerializer.SerializeToElement(payload), delivery, false);
                    (await dispatcher.HandleAsync(ReviewWebhookEvents.Map(evt, "/antiphon"), default, evt)).ShouldBeTrue();
                },
            });
        }
        finally
        {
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
    }
}
