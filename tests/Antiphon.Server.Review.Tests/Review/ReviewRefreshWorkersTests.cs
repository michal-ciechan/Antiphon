using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #322: the trigger consumer hands each affected PR's refresh to workers. The repository lock lets PRs proceed in parallel
/// while one PR's work never interleaves and a pass still excludes them all; the queue runs runs in parallel up to the limit,
/// coalesces a burst into one waiting refresh per run, puts foreground work first, retries with backoff and shows its backlog; the
/// consumer commits an offset only past events whose work is done.
/// </summary>
[Category("Unit")]
public sealed class ReviewRefreshWorkersTests
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(10);

    private static ReviewRefreshKey Run(int pr) => new(ReviewHost.GitHub, "github:1", pr);

    private static ReviewRefreshQueue Queue(ReviewTriggerSettings settings, TimeProvider? time = null) =>
        new(Options.Create(settings), time ?? TimeProvider.System, NullLogger<ReviewRefreshQueue>.Instance);

    [Test]
    public async Task C322_the_repository_lock_runs_prs_in_parallel_and_one_pr_in_order()
    {
        var gate = new ReviewRepositoryLock();
        using var first = await gate.EnterPrAsync(1, default).WaitAsync(Soon);
        using var other = await gate.EnterPrAsync(2, default).WaitAsync(Soon);
        var same = gate.EnterPrAsync(1, default);
        await Task.Delay(50);
        same.IsCompleted.ShouldBeFalse("the same PR waits for its earlier work");

        first.Dispose();
        (await same.WaitAsync(Soon)).Dispose();
    }

    [Test]
    public async Task C322_a_pass_waits_for_pr_work_and_holds_new_pr_work_back_until_it_is_done()
    {
        var gate = new ReviewRepositoryLock();
        var running = await gate.EnterPrAsync(1, default).WaitAsync(Soon);
        var pass = gate.EnterAllAsync(default);
        await Task.Delay(50);
        pass.IsCompleted.ShouldBeFalse("a pass waits for the PR work under way");
        var later = gate.EnterPrAsync(2, default);
        await Task.Delay(50);
        later.IsCompleted.ShouldBeFalse("new PR work waits behind the waiting pass, so events cannot starve it");

        running.Dispose();
        var held = await pass.WaitAsync(Soon);
        later.IsCompleted.ShouldBeFalse("the pass holds the repository");
        held.Dispose();
        (await later.WaitAsync(Soon)).Dispose();

        // A waiting pass that is cancelled lets the PR work queued behind it in.
        var busy = await gate.EnterPrAsync(3, default).WaitAsync(Soon);
        using var cancel = new CancellationTokenSource();
        var cancelled = gate.EnterAllAsync(cancel.Token);
        var queued = gate.EnterPrAsync(4, default);
        await Task.Delay(50);
        queued.IsCompleted.ShouldBeFalse();
        await cancel.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => cancelled.WaitAsync(Soon));
        (await queued.WaitAsync(Soon)).Dispose();
        busy.Dispose();
        (await gate.EnterAllAsync(default).WaitAsync(Soon)).Dispose();
    }

    [Test]
    public async Task C322_a_burst_of_base_pushes_leaves_one_waiting_refresh_per_run_and_runs_refresh_in_parallel_up_to_the_limit()
    {
        using var queue = Queue(new ReviewTriggerSettings { RefreshConcurrency = 2 });
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new int[4];
        int running = 0, most = 0;
        async Task Refresh(int pr)
        {
            var now = Interlocked.Increment(ref running);
            InterlockedMax(ref most, now);
            Interlocked.Increment(ref calls[pr]);
            await release.Task;
            Interlocked.Decrement(ref running);
        }

        var done = new List<Task>();
        for (var push = 0; push < 20; push++)
        {
            for (var pr = 1; pr <= 3; pr++)
            {
                var number = pr;
                done.Add(queue.EnqueueAsync(Run(number), ReviewRefreshPriority.Background, "push", "base", _ => Refresh(number)));
            }
        }

        await WaitUntilAsync(() => Volatile.Read(ref running) == 2);
        var status = queue.ToDto();
        status.Running.ShouldBe(2);
        status.Waiting.ShouldBe(3, "the two running runs have one refresh waiting each and the third run one: 60 pushes coalesced to 3");
        status.Coalesced.ShouldBe(55);
        status.Utilisation.ShouldBe(1);

        release.SetResult();
        await Task.WhenAll(done).WaitAsync(Soon);
        most.ShouldBe(2, "never more than RefreshConcurrency at once");
        calls[1..].ShouldAllBe(n => n <= 2, "each run refreshed at most twice for 20 pushes");
        calls[1..].Sum().ShouldBe(5);
        var after = queue.ToDto();
        (after.Running, after.Waiting, after.Done).ShouldBe((0, 0, 5L));
    }

    [Test]
    public async Task C322_foreground_work_goes_ahead_of_background_work_and_one_prs_items_keep_their_order()
    {
        // A clock that moves a second per enqueue: equal priorities go oldest first.
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.Zero)) { AutoAdvanceAmount = TimeSpan.FromSeconds(1) };
        using var queue = Queue(new ReviewTriggerSettings { RefreshConcurrency = 1 }, clock);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new List<string>();
        Func<CancellationToken, Task> Note(string what, Task? wait = null) => async _ =>
        {
            lock (order)
                order.Add(what);
            if (wait is not null)
                await wait;
        };

        var blocking = queue.EnqueueAsync(Run(1), ReviewRefreshPriority.Foreground, "opened", null, Note("first", release.Task));
        await WaitUntilAsync(() => queue.ToDto().Running == 1);
        var tasks = new[]
        {
            queue.EnqueueAsync(Run(2), ReviewRefreshPriority.Background, "push", "base", Note("base moved on #2")),
            queue.EnqueueAsync(Run(3), ReviewRefreshPriority.Foreground, "opened", null, Note("new PR #3")),
            queue.EnqueueAsync(Run(1), ReviewRefreshPriority.Background, "status", "checks", Note("checks on #1")),
            queue.EnqueueAsync(Run(1), ReviewRefreshPriority.Foreground, "issue_comment.created", null, Note("command on #1")),
            queue.EnqueueAsync(Run(1), ReviewRefreshPriority.Foreground, "pull_request.synchronize", null, Note("push on #1")),
        };

        release.SetResult();
        await Task.WhenAll(tasks.Append(blocking)).WaitAsync(Soon);
        // #3's new PR was queued before #1's command, and #1's push keeps its place behind the command; background last, oldest first.
        order.ShouldBe(["first", "new PR #3", "command on #1", "push on #1", "base moved on #2", "checks on #1"]);
    }

    [Test]
    public async Task C322_a_failed_refresh_is_retried_with_backoff_then_counted_failed_and_its_task_still_completes()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.Zero));
        using var queue = Queue(new ReviewTriggerSettings { RefreshAttempts = 2, RefreshBacklogWarnSeconds = 60 }, clock);
        var tries = 0;
        var done = queue.EnqueueAsync(Run(7), ReviewRefreshPriority.Background, "status", "checks", _ =>
        {
            Interlocked.Increment(ref tries);
            throw new InvalidOperationException("GitHub said no");
        });

        await WaitUntilAsync(() => queue.ToDto().Retried == 1);
        var waiting = queue.ToDto();
        (waiting.Waiting, waiting.Failed, done.IsCompleted).ShouldBe((1, 0L, false), "the second try waits out its backoff");
        clock.Advance(TimeSpan.FromSeconds(4));
        await Task.Delay(50);
        Volatile.Read(ref tries).ShouldBe(1);

        clock.Advance(TimeSpan.FromSeconds(1));
        await done.WaitAsync(Soon);
        Volatile.Read(ref tries).ShouldBe(2);
        var after = queue.ToDto();
        (after.Done, after.Failed, after.Retried, after.Waiting).ShouldBe((0L, 1L, 1L, 0));
        after.P50Seconds.ShouldNotBeNull();
    }

    [Test]
    public async Task C322_the_status_shows_the_oldest_waiting_refresh_and_warns_past_the_backlog_time()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.Zero));
        using var queue = Queue(new ReviewTriggerSettings { RefreshConcurrency = 1, RefreshBacklogWarnSeconds = 120 }, clock);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = queue.EnqueueAsync(Run(1), ReviewRefreshPriority.Foreground, "opened", null, _ => release.Task);
        await WaitUntilAsync(() => queue.ToDto().Running == 1);
        var second = queue.EnqueueAsync(Run(2), ReviewRefreshPriority.Background, "push", "base", _ => Task.CompletedTask);

        clock.Advance(TimeSpan.FromSeconds(90));
        var early = queue.ToDto();
        (early.Waiting, early.OldestWaitingSeconds, early.Backlogged).ShouldBe((1, 90d, false));
        early.OldestWaitingSince.ShouldBe(new DateTime(2026, 12, 17, 9, 0, 0, DateTimeKind.Utc));
        clock.Advance(TimeSpan.FromSeconds(31));
        queue.ToDto().Backlogged.ShouldBeTrue();

        release.SetResult();
        await Task.WhenAll(first, second).WaitAsync(Soon);
        queue.ToDto().Backlogged.ShouldBeFalse();
    }

    [Test]
    public void C322_the_consumer_commits_only_past_events_whose_work_is_done()
    {
        var offsets = new ReviewKafkaOffsets();
        var slow = new TaskCompletionSource();
        offsets.Add(0, 10, slow.Task);
        offsets.Add(0, 11, Task.CompletedTask);
        offsets.Add(1, 5, Task.CompletedTask);
        offsets.Uncommitted.ShouldBe(3);

        offsets.Committable().ShouldBe([(1, 6L)], "partition 0 waits for offset 10's work, though 11 is done");
        offsets.Uncommitted.ShouldBe(2);
        offsets.Oldest().ShouldBe(slow.Task);

        slow.SetResult();
        offsets.Committable().ShouldBe([(0, 12L)]);
        (offsets.Uncommitted, offsets.Committable().Count, offsets.Oldest()).ShouldBe((0, 0, (Task?)null));

        offsets.Add(2, 1, new TaskCompletionSource().Task);
        offsets.Drop([2]);
        offsets.Uncommitted.ShouldBe(0, "a revoked partition's events are handled again by whoever holds it now");
    }

    [Test]
    public void C322_base_pushes_and_checks_are_coalesced_background_work_and_the_rest_goes_first()
    {
        static ReviewTriggerAction Action(string type, string? verb = null) =>
            new(ReviewTriggerKind.RefreshPullRequest, type, "acme/widgets", 1, 7, null, "test", Guid.NewGuid().ToString("N"), verb);

        ReviewPoller.RefreshLane(Action("push")).ShouldBe((ReviewRefreshPriority.Background, "base"));
        ReviewPoller.RefreshLane(Action("status")).ShouldBe((ReviewRefreshPriority.Background, "checks"));
        ReviewPoller.RefreshLane(Action("check_run", "completed")).ShouldBe((ReviewRefreshPriority.Background, "checks"));
        ReviewPoller.RefreshLane(Action("check_suite", "completed")).ShouldBe((ReviewRefreshPriority.Background, "checks"));
        ReviewPoller.RefreshLane(Action("pull_request", "opened")).ShouldBe((ReviewRefreshPriority.Foreground, (string?)null));
        ReviewPoller.RefreshLane(Action("issue_comment", "created")).ShouldBe((ReviewRefreshPriority.Foreground, (string?)null));
        ReviewPoller.RefreshLane(Action("pull_request", "review_requested")).ShouldBe((ReviewRefreshPriority.Foreground, (string?)null));
    }

    [Test]
    public async Task C322_a_receipt_collects_the_work_an_event_handed_over_and_restores_the_outer_one()
    {
        ReviewTriggerReceipt.Current.ShouldBeNull();
        var outer = new ReviewTriggerReceipt();
        var inner = new ReviewTriggerReceipt();
        var pending = new TaskCompletionSource();
        using (outer.Enter())
        {
            using (inner.Enter())
            {
                await Task.Yield();
                ReviewTriggerReceipt.Current.ShouldBeSameAs(inner);
                ReviewTriggerReceipt.Current!.Add(pending.Task);
            }

            ReviewTriggerReceipt.Current.ShouldBeSameAs(outer);
        }

        ReviewTriggerReceipt.Current.ShouldBeNull();
        outer.Completion.IsCompleted.ShouldBeTrue("an event that handed nothing over is done at once");
        var completion = inner.Completion;
        completion.IsCompleted.ShouldBeFalse();
        pending.SetResult();
        await completion.WaitAsync(Soon);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int seen;
        while ((seen = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, seen) != seen)
        {
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Soon;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("The condition was not met in time.");
            await Task.Delay(10);
        }
    }
}
