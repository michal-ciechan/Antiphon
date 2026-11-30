using System.Net;
using System.Runtime.ExceptionServices;
using Antiphon.Resilience;
using Microsoft.Extensions.Time.Testing;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure.Resilience;

[Category("Unit")]
[NotInParallel("antiphon-resilience-meter")]
public class ResilienceBudgetTests
{
    [Test]
    public async Task Persistent_503_stops_at_the_configured_total_boundary()
    {
        var time = Clock();
        var settings = new ResilienceSettings
        {
            MaxRetryAttempts = 100,
            BaseDelayMilliseconds = 250,
            MaxDelayMilliseconds = 5_000,
            CircuitBreaker = new ResilienceCircuitBreakerSettings { MinimumThroughput = 1000, SamplingDurationSeconds = 30 },
        };
        var handler = new ScriptHandler((_, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(ResilienceTestHost.Status(HttpStatusCode.ServiceUnavailable));
        })
        { Clock = () => time.GetUtcNow() };
        await using var provider = ResilienceTestHost.Build(
            handler, ResilienceClientNames.RunnerRead, settings, time, new FixedResilienceJitter(0));
        using var client = ResilienceTestHost.Client(provider, ResilienceClientNames.RunnerRead);
        var started = time.GetUtcNow();
        var work = Send(client, ResilienceOperations.RunnerGet);
        // Stop one second before the total budget so observing cancellation cannot advance the clock.
        var realLimit = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (time.GetUtcNow() - started < TimeSpan.FromSeconds(119) && !work.IsCompleted)
        {
            if (DateTime.UtcNow >= realLimit)
                throw new TimeoutException("fake clock did not reach 119s before the real-time limit");
            time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(1);
        }

        work.IsCompleted.ShouldBeFalse("the read must still be running one second before the total budget");
        (time.GetUtcNow() - started).ShouldBe(TimeSpan.FromSeconds(119));
        time.Advance(TimeSpan.FromSeconds(1));
        await Should.ThrowAsync<TaskCanceledException>(() => work.WaitAsync(TimeSpan.FromSeconds(10)));
        var elapsed = time.GetUtcNow() - started;
        elapsed.ShouldBeGreaterThanOrEqualTo(TimeSpan.FromSeconds(120));
        elapsed.ShouldBeLessThanOrEqualTo(TimeSpan.FromSeconds(121));
        handler.Sends.ShouldBeGreaterThan(1);
        handler.ObservedAt[^1].ShouldBeLessThanOrEqualTo(started + TimeSpan.FromSeconds(120));
    }

    [Test]
    public async Task Streaming_body_uses_the_original_deadline_after_headers()
    {
        var time = new ControlledTimeProvider();
        var handler = new ScriptHandler((_, _) => Task.FromResult(ResilienceTestHost.Status(HttpStatusCode.OK, "body")));
        await using var provider = ResilienceTestHost.Build(handler, ResilienceClientNames.RunnerRead, time: time);
        using var client = ResilienceTestHost.Client(provider, ResilienceClientNames.RunnerRead);
        using var request = new HttpRequestMessage(HttpMethod.Get, "sessions/1/transcript");
        var budget = ResilienceBudget.Start(time, new(), profile: null, ownerDeadline: TimeSpan.FromSeconds(2));
        ResilienceTestHost.Stamp(request, ResilienceOperations.RunnerTranscript, budget);
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var work = AdmittedResponseStream.ReadAsync(client, request,
            async (_, ct) =>
            {
                opened.SetResult();
                await Task.Delay(Timeout.Infinite, ct);
                return "body";
            }, default);

        await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
        time.Advance(TimeSpan.FromSeconds(1));
        work.IsCompleted.ShouldBeFalse();
        time.Advance(TimeSpan.FromSeconds(1));
        await Should.ThrowAsync<TaskCanceledException>(() => work.WaitAsync(TimeSpan.FromSeconds(5)));
        handler.Sends.ShouldBe(1);
    }

    [Test]
    public async Task Retried_streaming_body_still_cancels_at_the_original_owner_deadline()
    {
        var time = new ControlledTimeProvider();
        var deadline = time.GetUtcNow().AddSeconds(2);
        var settings = new ResilienceSettings { BaseDelayMilliseconds = 100 };
        var handler = new ScriptHandler((_, _) => Task.FromResult(ResilienceTestHost.Status(HttpStatusCode.OK, "body")));
        await using var provider = ResilienceTestHost.Build(handler, ResilienceClientNames.RunnerRead,
            settings, time, new FixedResilienceJitter(1));
        using var client = ResilienceTestHost.Client(provider, ResilienceClientNames.RunnerRead);
        using var request = new HttpRequestMessage(HttpMethod.Get, "sessions/1/transcript");
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        ResilienceTestHost.Stamp(request, ResilienceOperations.RunnerTranscript,
            ResilienceBudget.Start(time, settings, profile: null, ownerDeadline: TimeSpan.FromSeconds(2)));
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var work = AdmittedResponseStream.ReadAsync(client, request, async (stream, ct) =>
        {
            await stream.ReadExactlyAsync(new byte[1], ct);
            if (++calls == 1)
            {
                first.TrySetResult();
                await failFirst.Task.WaitAsync(ct);
                throw new IOException("partial body lost",
                    new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionReset));
            }
            second.TrySetResult(ct);
            await releaseSecond.Task.WaitAsync(ct);
            return "body";
        }, bound.Token);

        try
        {
            await first.Task.WaitAsync(bound.Token);
            var after = time.Events[^1].Sequence;
            time.Advance(TimeSpan.FromSeconds(1));
            failFirst.TrySetResult();
            var retry = await time.WaitForTimerAsync(e => e.Action == "create" && e.Deadline < deadline,
                afterSequence: after, ct: bound.Token);
            time.AdvanceTo(retry.Deadline);
            var retryToken = await second.Task.WaitAsync(bound.Token);
            handler.Sends.ShouldBe(2);
            time.AdvanceTo(deadline.AddMilliseconds(-1));
            retryToken.IsCancellationRequested.ShouldBeFalse();
            time.AdvanceTo(deadline);
            retryToken.IsCancellationRequested.ShouldBeTrue("the retry body uses the original request deadline");
            await Should.ThrowAsync<TaskCanceledException>(() => work.WaitAsync(bound.Token));
        }
        finally
        {
            failFirst.TrySetResult();
            releaseSecond.TrySetResult();
            await ((Task)work).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    public async Task Slow_first_attempt_consumes_the_same_budget()
    {
        var time = new ControlledTimeProvider();
        var settings = new ResilienceSettings
        {
            TotalTimeoutSeconds = 30,
            AttemptTimeoutSeconds = 10,
            MaxRetryAttempts = 20,
            CircuitBreaker = new ResilienceCircuitBreakerSettings { SamplingDurationSeconds = 20, MinimumThroughput = 10 },
        };
        settings.CircuitBreaker.MinimumThroughput = 1000;
        var step = 0;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource<(int Phase, DateTimeOffset At, bool TokenCancelled)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePhase = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var firstCancellation = new RetainedCancellationRegistration();
        CancellationToken firstToken = default;
        var handler = new ScriptHandler(async (_, ct) =>
        {
            if (Interlocked.Increment(ref step) == 1)
            {
                firstToken = ct;
                firstCancellation.Register(ct, () => cancelled.TrySetResult(
                    (1, time.GetUtcNow(), ct.IsCancellationRequested)));
                entered.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, ct); }
                catch (OperationCanceledException) { }
                await releaseFirst.Task;
                ct.ThrowIfCancellationRequested();
            }
            secondEntered.TrySetResult();
            return ResilienceTestHost.Status(HttpStatusCode.ServiceUnavailable);
        });
        Action<ResilienceLogLine>? observe = null;
        var logs = new CollectingLoggerProvider(line => observe?.Invoke(line));
        await using var provider = ResilienceTestHost.Build(
            handler, ResilienceClientNames.RunnerRead, settings, time, new FixedResilienceJitter(1), logs);
        using var client = ResilienceTestHost.Client(provider, ResilienceClientNames.RunnerRead);
        var budget = ResilienceBudget.Start(time, settings, profile: null);
        var started = time.GetUtcNow();
        var first = new HttpRequestMessage(HttpMethod.Get, "sessions/1");
        HttpRequestMessage? second = null;
        Task? driver = null;
        Task<HttpResponseMessage>? firstSend = null;
        Task<HttpResponseMessage>? secondSend = null;
        Exception? primary = null;
        try
        {
            ResilienceTestHost.Stamp(first, ResilienceOperations.RunnerGet, budget);
            firstSend = client.SendAsync(first);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var attemptTimer = time.Events
                .Where(e => e.DueTime > TimeSpan.Zero && e.Deadline < started + TimeSpan.FromSeconds(30))
                .OrderBy(e => e.Deadline).FirstOrDefault();
            (attemptTimer?.Deadline == started + TimeSpan.FromSeconds(10))
                .ShouldBeTrue("attempt-cancel-at-10");
            time.AdvanceTo(started + TimeSpan.FromSeconds(10) - TimeSpan.FromTicks(1));
            firstToken.IsCancellationRequested.ShouldBeFalse("attempt-cancel-at-10");

            var phase = Task.WhenAll(cancelled.Task, releasePhase.Task);
            var stepSeen = new TaskCompletionSource<ResilienceTestHost.BoundaryStep>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            driver = ResilienceTestHost.AdvanceAfterAsync(
                time, attemptTimer!, phase, started + TimeSpan.FromSeconds(10),
                record => stepSeen.TrySetResult(record), firstToken);
            await Task.WhenAny(stepSeen.Task, driver).WaitAsync(TimeSpan.FromSeconds(5));
            stepSeen.Task.IsCompleted.ShouldBeTrue("held-completion-keeps-time-at-10");
            var observed = stepSeen.Task.Result;
            observed.PhasePending.ShouldBeTrue("held-completion-keeps-time-at-10");
            observed.Error.ShouldBeNull("held-completion-keeps-time-at-10");
            driver.IsFaulted.ShouldBeFalse("held-completion-keeps-time-at-10");
            observed.Now.ShouldBe(started + TimeSpan.FromSeconds(10), "held-completion-keeps-time-at-10");
            time.GetUtcNow().ShouldBe(started + TimeSpan.FromSeconds(10),
                "held-completion-keeps-time-at-10");
            var firstCancel = await cancelled.Task;
            firstCancel.Phase.ShouldBe(1, "attempt-cancel-at-10");
            firstCancel.At.ShouldBe(started + TimeSpan.FromSeconds(10), "attempt-cancel-at-10");
            firstCancel.TokenCancelled.ShouldBeTrue("attempt-cancel-at-10");
            handler.Sends.ShouldBe(1, "cancelled-attempt-is-terminal");

            releasePhase.TrySetResult();
            await driver;

            var retrySeen = new TaskCompletionSource<ResilienceLogLine>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            observe = line =>
            {
                if (IsRunnerGetRetry(line))
                    retrySeen.TrySetResult(line);
            };
            releaseFirst.TrySetResult();
            await Task.WhenAny(firstSend, retrySeen.Task, secondEntered.Task)
                .WaitAsync(TimeSpan.FromSeconds(5));
            retrySeen.Task.IsCompleted.ShouldBeFalse("cancelled-attempt-is-terminal");
            secondEntered.Task.IsCompleted.ShouldBeFalse("cancelled-attempt-is-terminal");
            handler.Sends.ShouldBe(1, "cancelled-attempt-is-terminal");
            firstSend.IsCompleted.ShouldBeTrue("cancelled-attempt-is-terminal");
            await Should.ThrowAsync<TaskCanceledException>(() => firstSend);
            observe = null;

            second = new HttpRequestMessage(HttpMethod.Get, "sessions/1");
            ResilienceTestHost.Stamp(second, ResilienceOperations.RunnerGet, budget);
            var beforeSecond = time.Events.Count;
            secondSend = client.SendAsync(second);
            await secondEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var secondTotal = time.Events
                .Where(e => e.Sequence > beforeSecond && e.DueTime > TimeSpan.Zero)
                .OrderByDescending(e => e.Deadline).FirstOrDefault();
            (secondTotal?.Deadline == started + TimeSpan.FromSeconds(30))
                .ShouldBeTrue("second-request-original-total-deadline");
            time.AdvanceTo(started + TimeSpan.FromSeconds(30) - TimeSpan.FromTicks(1));
            secondSend.IsCompleted.ShouldBeFalse("second-request-original-total-deadline");
            time.AdvanceTo(started + TimeSpan.FromSeconds(30));
            await Should.ThrowAsync<TaskCanceledException>(() => secondSend.WaitAsync(TimeSpan.FromSeconds(5)));
            (time.GetUtcNow() - started).ShouldBe(TimeSpan.FromSeconds(30));
        }
        catch (Exception ex)
        {
            primary = ex;
        }
        finally
        {
            observe = null;
            releasePhase.TrySetResult();
            releaseFirst.TrySetResult();
            var cleanup = await CleanupBudgetAttemptAsync(driver, firstSend, secondSend);
            first.Dispose();
            second?.Dispose();
            if (primary is not null && cleanup is not null)
                throw new AggregateException(primary, cleanup);
            if (primary is not null)
                ExceptionDispatchInfo.Capture(primary).Throw();
            if (cleanup is not null)
                ExceptionDispatchInfo.Capture(cleanup).Throw();
        }
    }

    private static bool IsRunnerGetRetry(ResilienceLogLine line)
    {
        var message = line.Message.Contains("Resilience retry", StringComparison.Ordinal)
            && line.Message.Contains(ResilienceOperations.RunnerGet, StringComparison.Ordinal);
        var structured = line.Properties.TryGetValue("Operation", out var operation)
            && operation == ResilienceOperations.RunnerGet
            && line.Properties.ContainsKey("Dependency")
            && line.Properties.ContainsKey("RetryNumber");
        return message || structured;
    }

    private static async Task<Exception?> CleanupBudgetAttemptAsync(
        Task? driver,
        Task<HttpResponseMessage>? firstSend,
        Task<HttpResponseMessage>? secondSend)
    {
        try
        {
            if (driver is not null)
            {
                try { await driver.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (Exception) when (driver.IsCompleted) { }
            }

            await DrainSendAsync(firstSend);
            await DrainSendAsync(secondSend);
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    private static async Task DrainSendAsync(Task<HttpResponseMessage>? send)
    {
        if (send is null)
            return;
        try
        {
            using var response = await send.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception) when (send.IsCompleted)
        {
        }
    }

    [Test]
    public async Task Body_read_is_inside_the_attempt_timeout()
    {
        var time = Clock();
        var settings = Fast(attemptSeconds: 2, totalSeconds: 10);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new ScriptHandler((_, ct) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new BlockingContent(release.Task, ct),
            };
            return Task.FromResult(response);
        });
        await using var provider = ResilienceTestHost.Build(handler, ResilienceClientNames.GitHubRead, settings, time);
        using var client = ResilienceTestHost.Client(provider, ResilienceClientNames.GitHubRead);
        var work = Send(client, ResilienceOperations.GitHubUser);
        await Should.ThrowAsync<TaskCanceledException>(() =>
            ResilienceTestHost.Pump(time, work, TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(8)));
        handler.Sends.ShouldBe(1);
        release.TrySetResult();
    }

    [Test]
    public async Task Caller_cancellation_during_delay_sends_no_further_request()
    {
        var time = Clock();
        var handler = new ScriptHandler((_, _) => Task.FromResult(ResilienceTestHost.Status(HttpStatusCode.ServiceUnavailable)));
        await using var provider = ResilienceTestHost.Build(
            handler, ResilienceClientNames.GitHubRead, time: time, jitter: new FixedResilienceJitter(1));
        using var client = ResilienceTestHost.Client(provider, ResilienceClientNames.GitHubRead);
        using var cts = new CancellationTokenSource();
        var request = new HttpRequestMessage(HttpMethod.Get, "user");
        ResilienceTestHost.Stamp(request, ResilienceOperations.GitHubUser);
        var work = client.SendAsync(request, cts.Token);
        await Task.Delay(30);
        handler.Sends.ShouldBe(1);
        cts.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => work);
        time.Advance(TimeSpan.FromSeconds(5));
        await Task.Delay(30);
        handler.Sends.ShouldBe(1);
    }

    [Test]
    public async Task Narrower_parent_deadlines_win()
    {
        foreach (var seconds in new[] { 3, 5, 10 })
        {
            var time = Clock();
            var settings = new ResilienceSettings
            {
                TotalTimeoutSeconds = 120,
                AttemptTimeoutSeconds = 1,
                MaxRetryAttempts = 50,
                CircuitBreaker = new ResilienceCircuitBreakerSettings { SamplingDurationSeconds = 30 },
            };
            var handler = new ScriptHandler((_, _) => Task.FromResult(ResilienceTestHost.Status(HttpStatusCode.ServiceUnavailable)))
            { Clock = () => time.GetUtcNow() };
            await using var provider = ResilienceTestHost.Build(handler, ResilienceClientNames.RunnerRead, settings, time, new FixedResilienceJitter(0));
            using var client = ResilienceTestHost.Client(provider, ResilienceClientNames.RunnerRead);
            var budget = ResilienceBudget.Start(time, settings, profile: null, TimeSpan.FromSeconds(seconds));
            var request = new HttpRequestMessage(HttpMethod.Get, "sessions");
            ResilienceTestHost.Stamp(request, ResilienceOperations.RunnerList, budget);
            var started = time.GetUtcNow();
            await Should.ThrowAsync<TaskCanceledException>(() =>
                ResilienceTestHost.Pump(
                    time, client.SendAsync(request), TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(8), started.AddSeconds(seconds)));
            var elapsed = time.GetUtcNow() - started;
            elapsed.ShouldBeGreaterThanOrEqualTo(TimeSpan.FromSeconds(seconds));
            elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(seconds + 2));
        }
    }

    [Test]
    [Arguments(200)]
    [Arguments(700)]
    public async Task Pump_stops_at_the_owner_deadline_when_the_continuation_is_gated(int stepMilliseconds)
    {
        var time = Clock();
        var started = time.GetUtcNow();
        var deadline = started.AddSeconds(5);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var due = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timer = time.CreateTimer(_ => due.TrySetResult(), null, TimeSpan.FromSeconds(5), Timeout.InfiniteTimeSpan);
        async Task<TimeSpan> CompleteAfterRelease()
        {
            await release.Task;
            return time.GetUtcNow() - started;
        }

        var pump = ResilienceTestHost.Pump(
            time, CompleteAfterRelease(), TimeSpan.FromMilliseconds(stepMilliseconds), TimeSpan.FromSeconds(8), deadline);
        try
        {
            await due.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // Keep the continuation pending after its owner timer fires, independently of fake time.
            await Task.Delay(100);
        }
        finally
        {
            release.TrySetResult();
            await pump;
        }

        (await pump).ShouldBe(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task Nested_pages_share_one_deadline()
    {
        var time = Clock();
        var settings = new ResilienceSettings
        {
            TotalTimeoutSeconds = 20,
            AttemptTimeoutSeconds = 19,
            MaxRetryAttempts = 1,
            CircuitBreaker = new ResilienceCircuitBreakerSettings { MinimumThroughput = 1000, SamplingDurationSeconds = 40 },
        };
        var step = 0;
        var handler = new ScriptHandler(async (_, ct) =>
        {
            if (Interlocked.Increment(ref step) == 2)
                await Task.Delay(Timeout.Infinite, ct);
            return ResilienceTestHost.Status(HttpStatusCode.OK);
        });
        await using var provider = ResilienceTestHost.Build(handler, ResilienceClientNames.GitHubRead, settings, time);
        using var client = ResilienceTestHost.Client(provider, ResilienceClientNames.GitHubRead);
        var budget = ResilienceBudget.Start(time, settings, profile: null);
        using var first = new HttpRequestMessage(HttpMethod.Get, "user/repos?page=1");
        ResilienceTestHost.Stamp(first, ResilienceOperations.GitHubRepositories, budget);
        (await client.SendAsync(first)).StatusCode.ShouldBe(HttpStatusCode.OK);
        time.Advance(TimeSpan.FromSeconds(15));
        budget.AttemptTimeout(settings).ShouldBe(TimeSpan.FromSeconds(5),
            "the second page must inherit the original 20-second deadline");
        using var second = new HttpRequestMessage(HttpMethod.Get, "user/repos?page=2");
        ResilienceTestHost.Stamp(second, ResilienceOperations.GitHubRepositories, budget);
        await Should.ThrowAsync<TaskCanceledException>(() =>
            ResilienceTestHost.Pump(time, client.SendAsync(second), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(8)));
        var elapsed = time.GetUtcNow() - DateTimeOffset.Parse("2026-09-25T00:00:00Z");
        elapsed.ShouldBeGreaterThanOrEqualTo(TimeSpan.FromSeconds(20));
        budget.Expired.ShouldBeTrue();
        handler.Sends.ShouldBe(2);
    }

    [Test]
    public async Task Hanging_attempt_honors_the_attempt_timeout_without_overlapping_work()
    {
        var time = Clock();
        var settings = Fast(attemptSeconds: 2, totalSeconds: 30);
        var inFlight = 0;
        var maxInFlight = 0;
        var handler = new ScriptHandler(async (_, ct) =>
        {
            var now = Interlocked.Increment(ref inFlight);
            maxInFlight = Math.Max(maxInFlight, now);
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
                return ResilienceTestHost.Status(HttpStatusCode.OK);
            }
            finally
            {
                Interlocked.Decrement(ref inFlight);
            }
        });
        await using var provider = ResilienceTestHost.Build(handler, ResilienceClientNames.GitHubRead, settings, time);
        using var client = ResilienceTestHost.Client(provider, ResilienceClientNames.GitHubRead);
        await Should.ThrowAsync<TaskCanceledException>(() =>
            ResilienceTestHost.Pump(time, Send(client, ResilienceOperations.GitHubUser), TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(8)));
        handler.Sends.ShouldBe(1);
        maxInFlight.ShouldBe(1);
        inFlight.ShouldBe(0);
    }

    private static FakeTimeProvider Clock() => new(DateTimeOffset.Parse("2026-09-25T00:00:00Z"));

    private static ResilienceSettings Fast(int attemptSeconds, int totalSeconds) => new()
    {
        TotalTimeoutSeconds = totalSeconds,
        AttemptTimeoutSeconds = attemptSeconds,
        MaxRetryAttempts = 6,
        CircuitBreaker = new ResilienceCircuitBreakerSettings
        {
            SamplingDurationSeconds = Math.Max(attemptSeconds * 2, 2),
            MinimumThroughput = 10,
        },
    };

    private static Task<HttpResponseMessage> Send(HttpClient client, string operation)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "sessions/1");
        ResilienceTestHost.Stamp(request, operation);
        return client.SendAsync(request);
    }

    private sealed class BlockingContent : HttpContent
    {
        private readonly Task _gate;
        private readonly CancellationToken _cancellation;

        public BlockingContent(Task gate, CancellationToken cancellation)
        {
            _gate = gate;
            _cancellation = cancellation;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            Wait(_cancellation);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            var linked = CancellationTokenSource.CreateLinkedTokenSource(_cancellation, cancellationToken);
            return Wait(linked.Token);
        }

        private async Task Wait(CancellationToken cancellationToken) =>
            await _gate.WaitAsync(cancellationToken);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
