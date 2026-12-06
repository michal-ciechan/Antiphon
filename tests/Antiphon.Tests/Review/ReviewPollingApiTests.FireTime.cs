using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewPollingApiTests
{
    [Test]
    public Task Fire_time_poll_drops_the_queued_head_after_a_return_to_the_persisted_gate() =>
        WithDebouncedRunAsync(342, async (client, id, poller, actions, _, clock, pr, ct) =>
        {
            var before = await ReadRunAsync(client, id, ct);
            var gate = before.GetProperty("gates").EnumerateArray().Single(g => g.GetProperty("status").GetString() != "Done");
            pr.Push(FixedHeadSha, FixFiles, FixDiff);
            pr.UpdatedAt = clock.GetUtcNow().UtcDateTime;
            (await PollHeadAsync(actions, ct)).RunsRefreshed.ShouldBe(1);
            (await clock.Timers.Reader.ReadAsync(ct)).ShouldBe(TimeSpan.FromSeconds(10));

            pr.Push(HeadSha, Files, Diff);
            (await PollHeadAsync(actions, ct)).RunsRefreshed.ShouldBe(0, "the stored head takes the poll fast path");
            clock.Advance(TimeSpan.FromSeconds(11));
            await WaitForDebounceAsync(() => !poller.HasRefreshWorker(Guid.Parse(id)), ct);

            var after = await ReadRunAsync(client, id, ct);
            AssertPersistedHead(after, HeadSha, 1, "a queued head must not create an iteration after the PR returns to the persisted head");
            var original = after.GetProperty("gates").EnumerateArray().Single(g =>
                g.GetProperty("id").GetString() == gate.GetProperty("id").GetString());
            original.GetProperty("status").GetString().ShouldBe(gate.GetProperty("status").GetString());
            after.GetProperty("status").GetString().ShouldBe("AtGate");
        }, atGate: true);

    [Test]
    public Task Fire_time_claimed_webhook_does_not_refresh_the_replacement_before_its_deadline() =>
        WithDebouncedRunAsync(344, async (client, id, poller, _, dispatcher, clock, pr, ct) =>
        {
            const int number = 344;
            var claimedHead = new string('d', 40);
            pr.Push(claimedHead, FixFiles, FixDiff);
            await DispatchHeadAsync(dispatcher, number, claimedHead, "claimed", ct);
            (await clock.Timers.Reader.ReadAsync(ct)).ShouldBe(TimeSpan.FromSeconds(11));

            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            factory.Host.BeforeGetPullRequest = (target, token) =>
                target.PrNumber == number && entered.TrySetResult() ? release.Task.WaitAsync(token) : Task.CompletedTask;
            pr.Push(FixedHeadSha, FixFiles, FixDiff);
            var replacement = DispatchHeadAsync(dispatcher, number, FixedHeadSha, "replacement", ct);
            try
            {
                await entered.Task.WaitAsync(ct); // The replacement handler holds the repository gate.
                clock.Advance(TimeSpan.FromSeconds(11));
                await WaitForDebounceAsync(() => poller.HasRefreshWorker(Guid.Parse(id), claimedHead), ct);
            }
            finally
            {
                release.TrySetResult();
                try { await replacement; }
                finally { factory.Host.BeforeGetPullRequest = null; }
            }

            // The shared worker can arm B only once A's callback returns.
            (await clock.Timers.Reader.ReadAsync(ct)).ShouldBe(TimeSpan.FromSeconds(11));
            clock.Advance(TimeSpan.FromSeconds(10));
            var beforeDeadline = await ReadRunAsync(client, id, ct);
            AssertPersistedHead(beforeDeadline, HeadSha, 1,
                "the claimed webhook must not create a round for the replacement before its own deadline");
            beforeDeadline.GetProperty("status").GetString().ShouldBe("AtGate");
            clock.Advance(TimeSpan.FromSeconds(1));
            await WaitForDebounceAsync(() => !poller.HasRefreshWorker(Guid.Parse(id)), ct);
            AssertPersistedHead(await ReadRunAsync(client, id, ct), FixedHeadSha, 2, "the replacement owns one round at its own deadline");
            await WaitForAsync(client, id, "AtGate", iterations: 2);
        }, rule: new()
        {
            Updates = ReviewUpdateMode.Auto,
            UpdateDebounceSeconds = 11,
            Paths = [new() { Match = ["src/**"], Updates = ReviewUpdateMode.Auto, UpdateDebounceSeconds = 11 }],
        }, atGate: true);

    [Test]
    [Arguments(345, false, true)]
    [Arguments(346, true, true)]
    [Arguments(347, true, false)]
    public Task Fire_time_failed_reads_back_off_and_never_refresh_blind(int number, bool webhook, bool recovers) =>
        WithDebouncedRunAsync(number, async (client, id, poller, actions, dispatcher, clock, pr, ct) =>
        {
            var validationScope = new AsyncLocal<bool>();
            pr.Push(FixedHeadSha, FixFiles, FixDiff);
            pr.UpdatedAt = clock.GetUtcNow().UtcDateTime;
            validationScope.Value = true;
            if (webhook)
                await DispatchHeadAsync(dispatcher, number, FixedHeadSha, "validate", ct);
            else
                (await PollHeadAsync(actions, ct)).RunsRefreshed.ShouldBe(1);
            validationScope.Value = false;
            (await clock.Timers.Reader.ReadAsync(ct)).ShouldBe(TimeSpan.FromSeconds(10));

            var reads = 0;
            var first = 0L;
            var retry = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            factory.Host.BeforeGetPullRequest = (target, token) =>
            {
                if (target.PrNumber != number || !validationScope.Value)
                    return Task.CompletedTask;
                if (Interlocked.Increment(ref reads) == 1)
                    first = Stopwatch.GetTimestamp();
                else
                {
                    retry.TrySetResult(Stopwatch.GetElapsedTime(first));
                    if (recovers)
                        return release.Task.WaitAsync(token);
                }
                throw new CodeHostException(CodeHostFailureKind.Unavailable, "The live PR read failed.");
            };

            try
            {
                clock.Advance(TimeSpan.FromSeconds(10));
                var settled = WaitForDebounceAsync(() => !poller.HasRefreshWorker(Guid.Parse(id)), ct);
                await Task.WhenAny(retry.Task, settled);
                var beforeRetry = await ReadRunAsync(client, id, ct);
                AssertPersistedHead(beforeRetry, HeadSha, 1, "a failed validation read cannot create a round");
                beforeRetry.GetProperty("status").GetString().ShouldBe("AtGate");
                Volatile.Read(ref reads).ShouldBe(2, "the worker must retain the request for one validation retry");
                (await retry.Task.WaitAsync(ct)).ShouldBeGreaterThanOrEqualTo(TimeSpan.FromSeconds(1));
                release.TrySetResult();
                await settled;
                Volatile.Read(ref reads).ShouldBe(2, "persistent read failure must not retain a worker indefinitely");
                AssertPersistedHead(await ReadRunAsync(client, id, ct), recovers ? FixedHeadSha : HeadSha, recovers ? 2 : 1,
                    "only a successful live read may create a round");
                if (recovers)
                    await WaitForAsync(client, id, "AtGate", iterations: 2);
            }
            finally
            {
                release.TrySetResult();
                factory.Host.BeforeGetPullRequest = null;
            }
        }, atGate: true);

    [Test]
    [Arguments(348, false)]
    [Arguments(349, true)]
    public Task Fire_time_matching_heads_refresh_once_even_after_a_return_and_second_push(int number, bool changesTwice) =>
        WithDebouncedRunAsync(number, async (client, id, poller, actions, _, clock, pr, ct) =>
        {
            factory.Decisions.Yes("still_present_f1", 0.9);
            pr.Push(FixedHeadSha, FixFiles, FixDiff);
            pr.UpdatedAt = clock.GetUtcNow().UtcDateTime;
            (await PollHeadAsync(actions, ct)).RunsRefreshed.ShouldBe(1);
            (await clock.Timers.Reader.ReadAsync(ct)).ShouldBe(TimeSpan.FromSeconds(10));

            if (changesTwice)
            {
                clock.Advance(TimeSpan.FromSeconds(2));
                pr.Push(HeadSha, Files, Diff);
                (await PollHeadAsync(actions, ct)).RunsRefreshed.ShouldBe(0);
                clock.Advance(TimeSpan.FromSeconds(2));
                pr.Push(FixedHeadSha, FixFiles, FixDiff);
                pr.UpdatedAt = clock.GetUtcNow().UtcDateTime;
                (await PollHeadAsync(actions, ct)).RunsRefreshed.ShouldBe(1);
            }

            clock.Advance(TimeSpan.FromSeconds(changesTwice ? 5 : 9));
            AssertPersistedHead(await ReadRunAsync(client, id, ct), HeadSha, 1, "a matching head still waits for its deadline");
            clock.Advance(TimeSpan.FromSeconds(1));
            await WaitForDebounceAsync(() => !poller.HasRefreshWorker(Guid.Parse(id)), ct);
            clock.Advance(TimeSpan.FromSeconds(10));
            AssertPersistedHead(await WaitForAsync(client, id, "AwaitingFixes", iterations: 2), FixedHeadSha, 2,
                "the final matching head must create exactly one round");
        });

    private static async Task DispatchHeadAsync(ReviewTriggerDispatcher dispatcher, int number, string head, string delivery, CancellationToken ct)
    {
        var payload = JsonSerializer.SerializeToElement(new
        {
            number,
            pull_request = new { number, state = "open", head = new { sha = head } },
            repository = new { id = DefaultIdentity.Id, full_name = Repo },
        });
        var evt = new ReviewWebhookEvent("pull_request", "synchronize", payload, delivery, Redacted: false);
        (await dispatcher.HandleAsync(ReviewWebhookEvents.Map(evt, "/antiphon"), ct, evt)).ShouldBeTrue();
    }

    private static async Task<ReviewPollingRepoPassDto> PollHeadAsync(ReviewTriggerActions actions, CancellationToken ct)
    {
        var pass = await actions.PollFallbackAsync(new ReviewPollingRepo { Repo = Repo }, ct);
        pass.Error.ShouldBeNull();
        return pass;
    }

    private static Task<JsonElement> ReadRunAsync(HttpClient client, string id, CancellationToken ct) =>
        client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}", ct);

    private static void AssertPersistedHead(JsonElement run, string head, int count, string reason)
    {
        run.GetProperty("iterations").GetArrayLength().ShouldBe(count, reason);
        run.GetProperty("subject").GetProperty("headSha").GetString().ShouldBe(head, reason);
        Iteration(run, count).GetProperty("headSha").GetString().ShouldBe(head, reason);
    }

    private static async Task WaitForDebounceAsync(Func<bool> condition, CancellationToken ct)
    {
        while (!condition())
            await Task.Delay(10, ct);
    }
}
