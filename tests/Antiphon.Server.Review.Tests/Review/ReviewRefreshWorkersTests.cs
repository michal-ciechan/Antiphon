using System.Reflection;
using System.Text.Json;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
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

    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(2);
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Test]
    [Arguments("check_run")]
    [Arguments("check_suite")]
    public async Task C2572_named_check_reaches_siblings(string kind)
    {
        using var f = new RefreshFixture();
        var seven = f.Seed(7);
        var eight = f.Seed(8, "ABC");
        f.Seed(9, "def");
        f.Seed(10, closed: true);
        f.Seed(11, repository: "foreign");
        var dispatcher = new ReviewTriggerDispatcher(f.Actions, f.Health, NullLogger<ReviewTriggerDispatcher>.Instance);
        ReviewWebhookEvent Check(Guid delivery, int pr = 7, string head = "abc")
        {
            var body = JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["action"] = "completed", ["repository"] = new { id = 1, full_name = "acme/widgets" },
                [kind] = new { head_sha = head, pull_requests = new[] { new { number = pr } } },
            });
            return ReviewWebhookEvents.Decode(null, new Dictionary<string, string>
                { ["X-GitHub-Event"] = kind, ["X-GitHub-Delivery"] = delivery.ToString("D") }, body, new()).Event!;
        }
        async Task<Task> Dispatch(ReviewWebhookEvent evt)
        {
            var receipt = new ReviewTriggerReceipt();
            using (receipt.Enter())
                (await dispatcher.HandleAsync(ReviewWebhookEvents.Map(evt, "/antiphon"), default, evt)).ShouldBeTrue("dispatch");
            return receipt.Completion;
        }

        var first = Guid.NewGuid();
        var named = ReviewWebhookEvents.Map(Check(first), "/antiphon");
        named.PrNumber.ShouldBe(7, "named hint");
        var snapshot = await f.Snapshot.GetAsync(default);
        int[] Match(int? hint) => snapshot.RelevantRuns(f.Id, hint, null, named.HeadSha).Select(r => r.Pr).Order().ToArray();
        Match(named.PrNumber).ShouldBe([7, 8], "named runs");
        Match(null).ShouldBe([7, 8], "status runs");
        snapshot.RelevantRuns(f.Id, 10, null).Single().Pr.ShouldBe(10, "reopen");
        snapshot.RelevantRuns(f.Id, 7, "main", "abc").Select(r => r.Pr).Order().ToArray().ShouldBe([7, 8, 9, 10], "branch");
        var readers = new List<int>();
        f.Host.BeforeGetPullRequest = (_, _) => { readers.Add(f.Gate.Peek().Readers); return Task.CompletedTask; };
        await (await Dispatch(Check(first))).WaitAsync(Guard);
        f.Saves.Count.ShouldBe(2, "first saves");
        readers.ShouldBe([1, 1], "lease readers");
        f.Saves.OrderBy(s => s.Pr).ToArray().ShouldBe([new RefreshFixture.Save(first, f.Id, 7, seven, "live 7", "abc"),
            new RefreshFixture.Save(first, f.Id, 8, eight, "live 8", "ABC")], "first recipients");

        f.Move(7, "B");
        snapshot = await f.Snapshot.GetAsync(default);
        Match(7).ShouldBe([7, 8], "moved hint");
        Match(null).ShouldBe([8], "moved status");
        var second = Guid.NewGuid();
        Task pending;
        using (await f.Gate.EnterAllAsync(default).WaitAsync(Guard))
        {
            pending = await Dispatch(Check(second)).WaitAsync(Guard);
            f.Move(8, "C");
        }
        await pending.WaitAsync(Guard);
        f.Saves.Skip(2).Select(s => s.Pr).ShouldBe([7], "current saves");
        f.Saves.Last().ShouldBe(new RefreshFixture.Save(second, f.Id, 7, seven, "live 7", "B"), "current recipient");
        await (await Dispatch(Check(Guid.NewGuid(), 99, "missing"))).WaitAsync(Guard);
        (f.Saves.Count, f.Queue.ToDto().Failed).ShouldBe((3, 0L), "unmatched check");
    }

    private static Task Send(ReviewRefreshQueue queue, int pr, string type, Func<Task> work)
    {
        var (priority, key) = ReviewPoller.RefreshLane(new(ReviewTriggerKind.RefreshPullRequest, type, "acme/widgets", 1, pr,
            null, type, Guid.NewGuid().ToString("D"), type == "pull_request" ? "opened" : null));
        return queue.EnqueueAsync(Run(pr), priority, type, key, _ => work());
    }

    [Test]
    public async Task C2572_mixed_burst_yields_to_opened()
    {
        var clock = new FakeTimeProvider();
        var settings = new ReviewTriggerSettings { RefreshConcurrency = 6, RefreshConcurrencyPerHost = 4 };
        using var queue = Queue(settings, clock);
        var health = new ReviewTriggerHealth(Options.Create(settings), Options.Create(new ReviewPollingSettings()), clock, queue);
        var four = Signal();
        var next = Signal();
        var releaseOne = Signal();
        var releaseAll = Signal();
        var log = new List<(int Pr, string Work)>();
        var active = new int[10];
        var most = 0;
        var tasks = new List<Task>();
        void Submit(int pr, string type, string work) => tasks.Add(Send(queue, pr, type, async () =>
        {
            InterlockedMax(ref most, Interlocked.Increment(ref active[pr]));
            lock (log)
            {
                log.Add((pr, work));
                if (log.Count == 4) four.TrySetResult();
                if (log.Count == 5) next.TrySetResult();
            }
            if (type == "push")
                await (pr == 1 && work == "base 1" ? releaseOne : releaseAll).Task;
            Interlocked.Decrement(ref active[pr]);
        }));

        try
        {
            Submit(1, "push", "base 1");
            Submit(1, "push", "base 2");
            var early = queue.ToDto();
            (early.Running, early.Waiting).ShouldBe((1, 1), "lane overlap");
            clock.Advance(TimeSpan.FromSeconds(3));
            for (var pr = 2; pr <= 4; pr++) Submit(pr, "push", "base 1");
            await four.Task.WaitAsync(Guard);
            for (var pr = 1; pr <= 8; pr++)
                for (var n = pr == 1 ? 3 : pr <= 4 ? 2 : 1; n <= 20; n++)
                    Submit(pr, "push", $"base {n}");
            for (var pr = 1; pr <= 8; pr++) Submit(pr, "status", "check");
            var status = health.ToDto().Refresh!;
            status.Running.ShouldBe(4, "host limit");
            status.Waiting.ShouldBe(8, "mixed depth");
            (status.Coalesced, status.Utilisation, status.OldestWaitingSeconds).ShouldBe((156L, 4d / 6, (double?)3), "burst health");
            tasks.Count(t => t.IsCompleted).ShouldBe(0, "pending arrivals");
            Submit(9, "pull_request", "opened");
            releaseOne.TrySetResult();
            await next.Task.WaitAsync(Guard);
            lock (log) log[4].ShouldBe((9, "opened"), "next slot");
        }
        finally
        {
            releaseOne.TrySetResult();
            releaseAll.TrySetResult();
            await Task.WhenAll(tasks).WaitAsync(Guard);
        }

        log.First(x => x.Pr == 5).Work.ShouldBe("base 20", "newest base");
        log.Count(x => x.Work == "check").ShouldBe(8, "checks received");
        for (var pr = 1; pr <= 8; pr++)
            log.Where(x => x.Pr == pr).Select(x => x.Work).ShouldBe(pr <= 4
                ? new[] { "base 1", "base 20", "check" } : ["base 20", "check"], $"PR {pr}");
        (tasks.Count, log.Count, most).ShouldBe((169, 21, 1), "burst drain");
        var end = queue.ToDto();
        (end.Done, end.Failed, end.Running, end.Waiting).ShouldBe((13L, 0L, 0, 0), "finished items");
        end.P50Seconds.ShouldNotBeNull();
        end.P95Seconds.ShouldNotBeNull();
    }

    private static async Task Idle(ReviewRefreshQueue queue)
    {
        using var guard = new CancellationTokenSource(Guard);
        while (queue.ToDto().Running > 0)
            await Task.Delay(1, guard.Token);
    }

    [Test]
    public async Task C2572_failed_base_and_waiting_checks_share_one_successor()
    {
        var settings = new ReviewTriggerSettings { RefreshConcurrency = 1, RefreshAttempts = 2 };
        foreach (var exhaust in new[] { false, true })
        {
            var clock = new FakeTimeProvider();
            using var queue = Queue(settings, clock);
            var fail = Signal();
            var entered = Signal();
            var marker = Signal();
            var retry = Signal();
            int bases = 0, checks = 0;
            var original = Send(queue, 1, "push", async () =>
            {
                if (++bases == 1)
                {
                    await fail.Task;
                    throw new InvalidOperationException();
                }
                await retry.Task;
                if (exhaust) throw new InvalidOperationException();
            });
            var check = Send(queue, 1, "status", () => { checks++; return Task.CompletedTask; });
            var other = Send(queue, 2, "pull_request", () => { entered.TrySetResult(); return marker.Task; });
            try
            {
                fail.SetResult();
                await entered.Task.WaitAsync(Guard);
                queue.ToDto().Waiting.ShouldBe(1, "retry depth");
                original.IsCompleted.ShouldBeFalse("base pending");
                marker.SetResult();
                await other.WaitAsync(Guard);
                await Idle(queue);
                checks.ShouldBe(1, "ready checks");
                check.IsCompleted.ShouldBeFalse("checks pending");
                (bases, original.IsCompleted).ShouldBe((1, false), "base backoff");
                clock.Advance(TimeSpan.FromSeconds(4));
                queue.ToDto().Running.ShouldBe(0, "retry clock");
                clock.Advance(TimeSpan.FromSeconds(1));
                queue.ToDto().Running.ShouldBe(1, "retry due");
                retry.SetResult();
                await Idle(queue);
                var after = queue.ToDto();
                checks.ShouldBe(1, "checks after retry");
                (after.Failed, after.Waiting).ShouldBe((exhaust ? 1L : 0L, 0), "retry exhaustion");
                (bases, after.Retried).ShouldBe((2, 1L), "base attempts");
                await Task.WhenAll(original, check).WaitAsync(Guard);
            }
            finally
            {
                marker.TrySetResult();
                retry.TrySetResult();
                await Idle(queue);
                clock.Advance(TimeSpan.FromSeconds(5));
                await Idle(queue);
            }
        }

        using var replacement = Queue(settings, new FakeTimeProvider());
        var release = Signal();
        var baseEntered = Signal();
        var finish = Signal();
        var order = new List<string>();
        var calls = 0;
        Task Record(string name) { order.Add(name); baseEntered.TrySetResult(); return finish.Task; }
        var old = Send(replacement, 1, "push", async () =>
        {
            if (++calls > 1) { await Record("old"); return; }
            await release.Task;
            throw new InvalidOperationException();
        });
        var waiting = Send(replacement, 1, "status", () => { order.Add("check"); return Task.CompletedTask; });
        var newer = Send(replacement, 1, "push", () => Record("newer"));
        var newest = Send(replacement, 1, "push", () => Record("newest"));
        try
        {
            release.SetResult();
            await baseEntered.Task.WaitAsync(Guard);
            order.ShouldBe(["check", "newest"], "replacement base");
            old.IsCompleted.ShouldBeFalse("replacement pending");
        }
        finally
        {
            finish.SetResult();
            await Idle(replacement);
        }
        await Task.WhenAll(old, waiting, newer, newest).WaitAsync(Guard);
        (calls, replacement.ToDto().Retried, replacement.ToDto().Failed).ShouldBe((1, 0L, 0L), "superseded");
    }

    [Test]
    public async Task C2572_mixed_retries_start_backoff_at_each_failure()
    {
        var clock = new FakeTimeProvider();
        using var queue = Queue(new ReviewTriggerSettings { RefreshConcurrency = 1, RefreshAttempts = 2 }, clock);
        var release = Signal();
        var blocker = Send(queue, 1, "pull_request", () => release.Task);
        int bases = 0, checks = 0;
        var baseReceipt = Send(queue, 1, "push", () =>
        {
            if (++bases == 1) throw new InvalidOperationException();
            return Task.CompletedTask;
        });
        var checkReceipt = Send(queue, 1, "status", () =>
        {
            if (++checks == 1)
            {
                clock.Advance(TimeSpan.FromSeconds(4));
                throw new InvalidOperationException();
            }
            return Task.CompletedTask;
        });

        // Both contributions are in the same waiting item before the lane opens.
        var start = clock.GetUtcNow();
        release.SetResult();
        await blocker.WaitAsync(Guard);
        await Idle(queue);
        var failed = queue.ToDto();
        async Task<(int Bases, int Checks, bool BaseDone, bool ChecksDone)> At(int milliseconds)
        {
            clock.SetUtcNow(start.AddMilliseconds(milliseconds));
            await Idle(queue);
            return (bases, checks, baseReceipt.IsCompleted, checkReceipt.IsCompleted);
        }

        var beforeBase = await At(4999);
        var atBase = await At(5000);
        var beforeChecks = await At(8999);
        var atChecks = await At(9000);
        (failed.Waiting, failed.Retried).ShouldBe((1, 2L), "one mixed retry");
        beforeBase.ShouldBe((1, 1, false, false), "before +5s");
        atBase.ShouldBe((2, 1, false, false), "base retry at +5s");
        beforeChecks.ShouldBe((2, 1, false, false), "before +9s");
        atChecks.ShouldBe((2, 2, true, true), "checks retry and settlement at +9s");
        await Task.WhenAll(baseReceipt, checkReceipt).WaitAsync(Guard);
    }

    [Test]
    public async Task C2572_background_retry_cannot_hide_a_command()
    {
        var clock = new FakeTimeProvider();
        using var queue = Queue(new ReviewTriggerSettings { RefreshConcurrency = 1 }, clock);
        var fail = Signal();
        var entered = Signal();
        var release = Signal();
        var log = new List<string>();
        int bases = 0, commands = 0;
        var background = Send(queue, 1, "push", async () =>
        {
            if (++bases == 1) { await fail.Task; throw new InvalidOperationException(); }
            log.Add("base retry");
        });
        clock.Advance(TimeSpan.FromSeconds(1));
        var command = Send(queue, 1, "issue_comment", () =>
        {
            log.Add(++commands == 1 ? "command" : "command retry");
            if (commands == 1) throw new InvalidOperationException();
            return Task.CompletedTask;
        });
        clock.Advance(TimeSpan.FromSeconds(1));
        var later = Send(queue, 1, "pull_request", () => { log.Add("later"); return Task.CompletedTask; });
        clock.Advance(TimeSpan.FromSeconds(1));
        var marker = Send(queue, 2, "pull_request", () => { log.Add("marker"); entered.TrySetResult(); return release.Task; });
        try
        {
            fail.SetResult();
            await entered.Task.WaitAsync(Guard);
            log.ShouldBe(["command", "marker"], "foreground order");
        }
        finally
        {
            release.SetResult();
            await Idle(queue);
            clock.Advance(TimeSpan.FromSeconds(5));
            await Idle(queue);
        }
        await Task.WhenAll(background, command, later, marker).WaitAsync(Guard);
        log.ShouldBe(["command", "marker", "command retry", "later", "base retry"], "retry order");
        queue.ToDto().Failed.ShouldBe(0L);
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

// In-process trigger recipient. Observe immutable saves, including the commit of a moved-head iteration.
internal sealed class RefreshFixture : IDisposable
{
    private const string Repo = "acme/widgets";
    private readonly ServiceProvider _services;
    private readonly InMemoryReviewStore _store = new();
    private readonly List<ReviewTrackedPr> _tracked = [];
    private readonly CodeHostRepositoryIdentity _identity = new(new Uri("https://api.github.com/"), 1);
    public string Id => _identity.Key;
    public ScriptedCodeHost Host { get; } = new();
    public ReviewTriggerSnapshot Snapshot => _services.GetRequiredService<ReviewTriggerSnapshot>();
    public ReviewTriggerHealth Health => _services.GetRequiredService<ReviewTriggerHealth>();
    public ReviewRefreshQueue Queue => _services.GetRequiredService<ReviewRefreshQueue>();
    public ReviewTriggerActions Actions => _services.GetRequiredService<ReviewTriggerActions>();
    public ReviewRepositoryLock Gate => _services.GetRequiredService<ReviewPollingState>().GateForIdentity(Id);
    public record Save(Guid Delivery, string Repository, int Pr, Guid Run, string Title, string Head, string? Iteration = null);
    public List<Save> Saves { get; } = [];

    public RefreshFixture()
    {
        Host.RepositoryIdentity = _ => _identity;
        _services = new ServiceCollection().AddLogging(b => b.AddConsole())
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build()).AddSingleton<TimeProvider>(new FakeTimeProvider())
            .Configure<ReviewCodeHostSettings>(o => o.ApplyDefaults())
            .AddSingleton(Options.Create(new ReviewTriggerSettings { RefreshConcurrency = 1, RefreshAttempts = 1, Kafka = new() { Enabled = true } }))
            .AddSingleton(Options.Create(new ReviewTriggerRuleSettings { Updates = ReviewUpdateMode.Auto, UpdateDebounceSeconds = 0 }))
            .AddSingleton<ICodeHost>(Host).AddSingleton<IReviewStore>(_store).AddSingleton<IEventBus, MockEventBus>()
            .AddSingleton(Port.For<IReviewTriggerStore>(Trigger)).AddSingleton(Port.For<IReviewTaskGateway>(Trigger))
            .AddScoped(_ => new Writes(this)).AddScoped(sp => Port.For<IUnitOfWork>(sp.GetRequiredService<Writes>().Call))
            .AddScoped(sp => Port.For<IReviewServiceStore>(sp.GetRequiredService<Writes>().Call))
            .AddScoped(sp => new ReviewPublications(Port.For<IReviewPollingStore>(), Port.For<IReviewFindingSyncStore>(),
                sp.GetRequiredService<IUnitOfWork>(), sp.GetRequiredService<CodeHostRouter>(), sp.GetRequiredService<TimeProvider>(),
                NullLogger<ReviewPublications>.Instance))
            .AddSingleton<CodeHostRouter>().AddSingleton<ReviewReadScope>().AddSingleton<ReviewIntake>()
            .AddSingleton<ReviewWorkflowService>().AddSingleton<ReviewExecutorSignal>().AddSingleton<ReviewCredentialKeys>()
            .AddSingleton<ReviewCredentialResolver>().AddSingleton<ReviewPollingState>().AddSingleton<ReviewTriggerSnapshot>()
            .AddSingleton<ReviewRefreshQueue>().AddSingleton<ReviewTriggerHealth>().AddSingleton<ReviewPoller>()
            .AddSingleton<ReviewTriggerActions>().BuildServiceProvider();
    }

    public Guid Seed(int pr, string head = "abc", Guid? run = null, bool closed = false, string? repository = null)
    {
        var id = run ?? Guid.NewGuid();
        var key = repository ?? Id;
        Host.Open(pr, $"live {pr}", "dev", "base", head, [], "");
        _tracked.Add(new(key, pr, closed ? ReviewTrackedState.ClosedWithPr : ReviewTrackedState.Open, id, Repo, "main", head, "dev"));
        _store.Runs.Add(new ReviewRun
        {
            Id = id, Status = closed ? ReviewRunStatus.Closed : ReviewRunStatus.Running, GitHubPrNumber = pr, GitHubRepositoryKey = key,
            Subject = new() { Host = ReviewHost.GitHub, Repo = Repo, ProviderRepositoryKey = key, PrNumber = pr, Title = "seed", HeadSha = head },
            Iterations = [new() { RunId = id, Iteration = 1, HeadSha = head }],
        });
        return id;
    }

    public void Move(int pr, string head)
    {
        var run = _store.Runs.Single(r => r.GitHubPrNumber == pr);
        run.Subject.HeadSha = run.Iterations.Single().HeadSha = Host.Pr(pr).HeadSha = head;
        run.Subject.Title = "moved";
        var index = _tracked.FindIndex(r => r.Pr == pr);
        _tracked[index] = _tracked[index] with { HeadSha = head };
        Snapshot.TrackingChanged();
    }

    public void Dispose() => _services.Dispose();

    private object Trigger(string method, object?[] args) => method switch
    {
        "RepositoriesAsync" => Task.FromResult<IReadOnlyList<ReviewTriggerRepository>>([new(ReviewHost.GitHub, Id, Repo, "acme", true)]),
        "RulesAsync" => Task.FromResult<IReadOnlyList<ReviewTriggerRule>>([]),
        "TrackedAsync" => Task.FromResult<IReadOnlyList<ReviewTrackedPr>>(_tracked.ToArray()),
        "ActiveOverridesAsync" => Task.FromResult<IReadOnlyList<ReviewTriggerOverride>>([]),
        "ReserveRoundAsync" => Task.FromResult<ReviewTriggerBudget?>(null),
        "RecordAsync" or "ReconcileSupersededAsync" => Task.CompletedTask,
        _ => throw new NotSupportedException(method),
    };

    private sealed class Writes(RefreshFixture fixture) : ITransactionScope
    {
        private Save? _pending;
        private ReviewIteration? _iteration;
        private bool _transaction;
        public bool Owned => true;

        public object? Call(string method, object?[] args)
        {
            switch (method)
            {
                case "get_OverlayStore": return Port.For<IReviewWorkflowOverlayStore>();
                case "BeginAsync":
                    _transaction = true;
                    return Task.FromResult<ITransactionScope>(this);
                case "LockRunWriteAsync" or "RetireAgentItemsBeforeAsync": return Task.CompletedTask;
                case "NewerIterationAsync": return Task.FromResult(false);
                case "OpenGatesTrackedAsync": return Task.FromResult(new List<ReviewGate>());
                case "OpenReviewersAsync": return Task.FromResult(new List<ReviewOpenReviewerRow>());
                case "AddIteration": _iteration = (ReviewIteration)args[0]!; return null;
                case "AddNodeExecution": return null;
                case "SaveAsync":
                    var context = CodeHostCallContext.Current;
                    var run = fixture._store.Runs.Single(r => r.Id == context.RunId);
                    var subject = run.Subject;
                    _pending = new(context.DeliveryId!.Value, subject.ProviderRepositoryKey!, subject.PrNumber!.Value, run.Id,
                        subject.Title, subject.HeadSha, _iteration?.HeadSha);
                    return _transaction ? Task.CompletedTask : CommitAsync(default);
                default: throw new NotSupportedException(method);
            }
        }

        public Task CommitAsync(CancellationToken ct)
        {
            if (_pending is not null)
                fixture.Saves.Add(_pending);
            _pending = null;
            return Task.CompletedTask;
        }

        public Task RollbackAsync(CancellationToken ct) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    public class Port : DispatchProxy
    {
        private Func<string, object?[], object?>? _call;
        public static T For<T>(Func<string, object?[], object?>? call = null) where T : class
        {
            var port = Create<T, Port>();
            ((Port)(object)port)._call = call;
            return port;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args) =>
            _call is null ? throw new NotSupportedException(method!.Name) : _call(method!.Name, args ?? []);
    }
}
