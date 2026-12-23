using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Antiphon.Checkpoints;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

[Category("Unit")]
[ParallelLimiter<CheckpointToolSpawnLimit>]
public sealed class BuildSlotClientTests
{
    [Test]
    public async Task probe_404_marks_unavailable_and_makes_no_lease_calls()
    {
        var handler = new ScriptedHttpHandler();
        handler.Enqueue(HttpStatusCode.NotFound, "");
        var (client, _) = Client(handler);
        var session = await client.ProbeAsync(CancellationToken.None);
        session.Mode.ShouldBe("unavailable");
        var lease = await client.AcquireAsync(session, "CP-1@tests", CancellationToken.None);
        lease.State.ShouldBe("unavailable");
        handler.Calls.ShouldNotContain(call => call.Method == "POST");
    }

    [Test]
    public async Task refused_becomes_unleased_after_grace()
    {
        var handler = new ScriptedHttpHandler();
        handler.EnqueueThrow();
        var (client, _) = Client(handler, grace: TimeSpan.FromSeconds(60));
        var session = await client.ProbeAsync(CancellationToken.None);
        session.Mode.ShouldBe("unleased");
        session.MaxCpuCount.ShouldBe(4);
        handler.Calls.ShouldAllBe(call => call.Method == "GET");
    }

    // The grace is for a broker that restarts. Only a guessed address (none configured, not Windows) that refuses the
    // connection twice skips it; every other unanswered probe keeps the whole 60 s.
    [Test]
    [Arguments("guessed refused refused", 1, 2)]
    [Arguments("configured refused refused", 60, 13)]
    [Arguments("guessed timeout refused refused", 60, 13)]
    [Arguments("guessed refused timeout refused", 60, 14)]
    [Arguments("guessed dns", 60, 13)]
    [Arguments("guessed plain", 60, 13)]
    public async Task only_a_guessed_address_that_refuses_twice_skips_the_grace(string scenario, int seconds, int probes)
    {
        var parts = scenario.Split(' ');
        var script = parts.Skip(1).ToArray();
        var asked = 0;
        var waited = TimeSpan.Zero;
        var handler = new FailingHandler(() => script[Math.Min(asked++, script.Length - 1)] switch
        {
            "refused" => new HttpRequestException("refused", new SocketException((int)SocketError.ConnectionRefused)),
            "dns" => new HttpRequestException("no such host", new SocketException((int)SocketError.HostNotFound)),
            "timeout" => new TaskCanceledException("timed out"),
            _ => new HttpRequestException("no answer"),
        });
        var time = new ControlledTimeProvider(DateTimeOffset.UtcNow);
        var client = new BuildSlotClient(handler, "http://127.0.0.1:8080/build-slots", timeProvider: time,
            delay: (span, _) => { waited += span; time.Advance(span); return Task.CompletedTask; }, guessedAddress: parts[0] == "guessed");

        var session = await client.ProbeAsync(CancellationToken.None);

        (session.Mode, session.MaxCpuCount, session.SlotReason, session.ExitCode).ShouldBe(("unleased", 4, "runner_unreachable", 0), scenario);
        waited.ShouldBe(TimeSpan.FromSeconds(seconds), scenario);
        asked.ShouldBe(probes, scenario);
    }

    [Test]
    public async Task a_guessed_address_that_refuses_then_answers_503_is_still_refused_after_the_grace()
    {
        var asked = 0;
        var time = new ControlledTimeProvider(DateTimeOffset.UtcNow);
        var started = time.GetUtcNow();
        var client = new BuildSlotClient(new FailingHandler(() => asked++ == 0
                ? new HttpRequestException("refused", new SocketException((int)SocketError.ConnectionRefused)) : null),
            "http://127.0.0.1:8080/build-slots", timeProvider: time,
            delay: (span, _) => { time.Advance(span); return Task.CompletedTask; }, guessedAddress: true);

        var session = await client.ProbeAsync(CancellationToken.None);

        (session.Mode, session.ExitCode).ShouldBe(("refused", ExitCodes.Invalid));
        (time.GetUtcNow() - started).ShouldBe(TimeSpan.FromSeconds(60));
    }

    [Test]
    public void an_address_is_guessed_only_off_windows_with_nothing_configured()
    {
        BuildSlotClient.IsGuessedAddress(isWindows: false, configured: null).ShouldBeTrue();
        BuildSlotClient.IsGuessedAddress(isWindows: false, configured: " ").ShouldBeTrue();
        BuildSlotClient.IsGuessedAddress(isWindows: false, configured: "http://build-slots:8080/build-slots").ShouldBeFalse();
        BuildSlotClient.IsGuessedAddress(isWindows: true, configured: null).ShouldBeFalse();
    }

    // Throws what the script returns; null answers 503.
    private sealed class FailingHandler(Func<Exception?> next) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            next() is { } failure ? Task.FromException<HttpResponseMessage>(failure)
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
    }

    [Test]
    public async Task busy_waits_then_grants()
    {
        var handler = ScriptProbe();
        handler.Enqueue(HttpStatusCode.Conflict, """{"type":"build_slot_busy","queuePosition":1,"occupied":1,"budget":1,"retryAfterMs":5}""");
        handler.Enqueue(HttpStatusCode.OK, """{"leaseId":"L1","maxCpuCount":2}""");
        var (client, _) = Client(handler);
        var session = await client.ProbeAsync(CancellationToken.None);
        var lease = await client.AcquireAsync(session, "CP-1", CancellationToken.None);
        lease.State.ShouldBe("granted");
        lease.LeaseId.ShouldBe("L1");
        lease.MaxCpuCount.ShouldBe(2);
        handler.Calls.Count(call => call.Method == "POST").ShouldBeGreaterThanOrEqualTo(2);
    }

    [Test]
    public async Task memory_floor_waits()
    {
        var handler = ScriptProbe();
        handler.Enqueue(HttpStatusCode.Conflict, """{"type":"build_slot_memory_floor","availableMb":100,"floorMb":512,"queuePosition":0,"retryAfterMs":5}""");
        handler.Enqueue(HttpStatusCode.OK, """{"leaseId":"L2","maxCpuCount":1}""");
        var (client, _) = Client(handler);
        var session = await client.ProbeAsync(CancellationToken.None);
        var lease = await client.AcquireAsync(session, "build:bin-a", CancellationToken.None);
        lease.State.ShouldBe("granted");
        lease.LeaseId.ShouldBe("L2");
    }

    [Test]
    public async Task timeout_is_exit_4()
    {
        var handler = ScriptProbe();
        handler.Enqueue(HttpStatusCode.Conflict, """{"type":"build_slot_busy","queuePosition":2,"occupied":1,"budget":1,"retryAfterMs":5000}""");
        handler.Enqueue(HttpStatusCode.Conflict, """{"type":"build_slot_busy","queuePosition":2,"occupied":1,"budget":1,"retryAfterMs":5000}""");
        var (client, _) = Client(handler, wait: TimeSpan.FromMilliseconds(1));
        var session = await client.ProbeAsync(CancellationToken.None);
        var lease = await client.AcquireAsync(session, "CP-9", CancellationToken.None);
        lease.ExitCode.ShouldBe(4);
        lease.State.ShouldBe("timeout");
    }

    [Test]
    public async Task release_on_dispose()
    {
        var handler = ScriptProbe();
        handler.Enqueue(HttpStatusCode.OK, """{"leaseId":"L3","maxCpuCount":4}""");
        handler.Enqueue(HttpStatusCode.NoContent, "");
        var (client, _) = Client(handler);
        var session = await client.ProbeAsync(CancellationToken.None);
        var lease = await client.AcquireAsync(session, "CP-1", CancellationToken.None);
        await lease.DisposeAsync();
        handler.Calls.ShouldContain(call => call.Method == "DELETE" && call.Uri.Contains("L3", StringComparison.Ordinal));
    }

    [Test]
    public async Task lease_posts_the_pinned_manifest_owner()
    {
        var taskId = Guid.NewGuid().ToString("D");
        var sessionId = Guid.NewGuid().ToString("D");
        using var handler = new OwnerCaptureHandler();
        var client = new BuildSlotClient(handler, "http://slots.test/build-slots",
            processStartUtc: "2026-09-30T00:00:00.0000000Z", owner: (taskId, sessionId));
        await using var lease = await client.AcquireAsync(new SlotSession("enabled", 4), "CP-1", CancellationToken.None);
        lease.State.ShouldBe("granted");
        handler.Owner.ShouldBe((taskId, sessionId));
    }

    private sealed class OwnerCaptureHandler : HttpMessageHandler
    {
        public (string? TaskId, string? SessionId) Owner { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Delete)
                return new(HttpStatusCode.NoContent);
            request.Method.ShouldBe(HttpMethod.Post);
            request.Headers.Contains("X-Antiphon-Task-Token").ShouldBeFalse();
            using var body = System.Text.Json.JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            Owner = (body.RootElement.GetProperty("taskId").GetString(), body.RootElement.GetProperty("sessionId").GetString());
            return new(HttpStatusCode.OK) { Content = new StringContent("""{"leaseId":"L-owner","maxCpuCount":4}""") };
        }
    }

    [Test]
    public async Task pid_liveness_grant_with_null_renewal_is_granted_without_renewing()
    {
        // The Windows desktop runner's pid-liveness broker serialises renewEverySeconds as null.
        var handler = ScriptProbe();
        handler.Enqueue(HttpStatusCode.OK, """{"leaseId":"L-pid","maxCpuCount":3,"renewEverySeconds":null}""");
        handler.Enqueue(HttpStatusCode.NoContent, "");
        var renewalDelays = 0;
        var (client, _) = Client(handler, renewalDelay: (_, token) =>
        {
            Interlocked.Increment(ref renewalDelays);
            return Task.Delay(Timeout.InfiniteTimeSpan, token);
        });
        var session = await client.ProbeAsync(CancellationToken.None);
        var lease = await client.AcquireAsync(session, "CP-9@bin-pdf", CancellationToken.None);
        await new CheckpointLeaseOwner(lease).VerifyAsync(() =>
        {
            lease.State.ShouldBe("granted");
            lease.LeaseId.ShouldBe("L-pid");
            lease.MaxCpuCount.ShouldBe(3);
            return Task.CompletedTask;
        });
        Volatile.Read(ref renewalDelays).ShouldBe(0, "null-renewal-no-delay");
        handler.Calls.ShouldNotContain(call => call.Uri.EndsWith("/renew", StringComparison.Ordinal));
        handler.Calls.ShouldContain(call => call.Method == "DELETE"
            && call.Uri.EndsWith("/L-pid", StringComparison.Ordinal));
    }

    [Test]
    public async Task null_renewal_interval_is_granted_without_renewal()
    {
        // The Windows broker sends renewEverySeconds:null (commit 1546dc44); a null is "no renewal".
        var handler = ScriptProbe();
        handler.Enqueue(HttpStatusCode.OK, """{"leaseId":"L5","maxCpuCount":2,"renewEverySeconds":null}""");
        handler.Enqueue(HttpStatusCode.NoContent, "");
        var (client, _) = Client(handler);
        var session = await client.ProbeAsync(CancellationToken.None);
        var lease = await client.AcquireAsync(session, "CP-null-renew", CancellationToken.None);
        await new CheckpointLeaseOwner(lease).VerifyAsync(() =>
        {
            lease.State.ShouldBe("granted");
            lease.LeaseId.ShouldBe("L5");
            lease.MaxCpuCount.ShouldBe(2);
            return Task.CompletedTask;
        });
        handler.Calls.ShouldNotContain(call => call.Uri.EndsWith("/renew", StringComparison.Ordinal));
        handler.Calls.ShouldContain(call => call.Method == "DELETE" && call.Uri.EndsWith("/L5", StringComparison.Ordinal));
    }

    [Test]
    public async Task renewable_grant_is_renewed_until_the_checkpoint_releases_it(CancellationToken cancellationToken)
    {
        using var timing = new CheckpointTimingHarness(nameof(renewable_grant_is_renewed_until_the_checkpoint_releases_it),
            "L-renew/CP-renew", cancellationToken);
        var clock = new CheckpointStepClock();
        var handler = new RenewableSlotHandler();
        var (client, _) = Client(handler, renewalDelay: clock.Delay);
        var session = await client.ProbeAsync(timing.Token);
        var lease = await client.AcquireAsync(session, "CP-renew", timing.Token);
        CheckpointStepClock.DelayRequest? held = null;
        var owner = new CheckpointLeaseOwner(lease, () => held?.Advance());
        await owner.VerifyAsync(async () =>
        {
            var first = clock.NextAsync(timing.Token);
            await timing.PhaseAsync("renew-delay", first);
            held = first.Result;
            handler.RenewCount.ShouldBe(0, "renewal waits for its first permit");
            first.Result.Span.ShouldBe(TimeSpan.FromSeconds(1));
            first.Result.Advance();
            await timing.PhaseAsync("renew-http", handler.Renewed.Task);
            handler.Calls.ShouldContain(call => call.Method == "POST"
                && call.Uri.EndsWith("/L-renew/renew", StringComparison.Ordinal));
            var next = clock.NextAsync(timing.Token);
            await timing.PhaseAsync("renew-next-delay", next);
            held = next.Result;
            next.Result.Completed.Task.IsCompleted.ShouldBeFalse();
            var disposal = owner.ReleaseAsync();
            await timing.PhaseAsync("renew-stop", next.Result.Canceled.Task, disposal);
            await timing.PhaseAsync("lease-disposed", disposal);
            next.Result.Finished.Task.IsCompletedSuccessfully.ShouldBeTrue("renewal delay finished before disposal");
            handler.RenewCount.ShouldBe(1, "one permit invokes exactly one renewal");
            handler.Calls.Count(call => call.Method == "DELETE"
                && call.Uri.EndsWith("/L-renew", StringComparison.Ordinal)).ShouldBe(1);
        });
    }

    [Test]
    public async Task renewal_delay_is_separate_from_acquisition_delay(CancellationToken cancellationToken)
    {
        using var timing = new CheckpointTimingHarness(nameof(renewal_delay_is_separate_from_acquisition_delay),
            "L-renew/CP-separated", cancellationToken);
        var clock = new CheckpointStepClock();
        var acquisitionDelays = 0;
        var acquisitionElapsed = TimeSpan.Zero;
        var handler = new RenewableSlotHandler(busyFirst: true);
        var (client, _) = Client(handler, acquisitionDelay: (span, _) =>
        {
            acquisitionDelays++;
            acquisitionElapsed += span;
            return Task.CompletedTask;
        }, renewalDelay: clock.Delay);
        var session = await client.ProbeAsync(timing.Token);
        var lease = await client.AcquireAsync(session, "CP-separated", timing.Token);
        CheckpointStepClock.DelayRequest? held = null;
        var owner = new CheckpointLeaseOwner(lease, () => held?.Advance());
        await owner.VerifyAsync(async () =>
        {
            acquisitionDelays.ShouldBe(1, "renewal-clock-separated: only the busy retry uses acquisition delay");
            acquisitionElapsed.ShouldBe(TimeSpan.FromMilliseconds(5));
            handler.RenewCount.ShouldBe(0, "renewal-clock-separated: no renewal without a permit");
            var first = clock.NextAsync(timing.Token);
            await timing.PhaseAsync("renew-delay", first);
            held = first.Result;
            first.Result.Advance();
            await timing.PhaseAsync("renew-http", handler.Renewed.Task);
            var next = clock.NextAsync(timing.Token);
            await timing.PhaseAsync("renew-next-delay", next);
            held = next.Result;
            var disposal = owner.ReleaseAsync();
            await timing.PhaseAsync("renew-stop", next.Result.Canceled.Task, disposal);
            await timing.PhaseAsync("lease-disposed", disposal);
            acquisitionDelays.ShouldBe(1, "renewal-clock-separated: renewal never uses acquisition delay");
            handler.RenewCount.ShouldBe(1);
            handler.Calls.Count(call => call.Method == "DELETE").ShouldBe(1);
        });
    }

    [Test]
    public async Task pid_idempotent_broker_grants_distinct_leases_and_one_release_keeps_the_other()
    {
        var handler = new PidIdempotentSlotHandler();
        var (client, _) = Client(handler, holders: new QueueHolders(101, 202));
        var session = await client.ProbeAsync(CancellationToken.None);
        var firstTask = client.AcquireAsync(session, "build:bin-a", CancellationToken.None);
        var secondTask = client.AcquireAsync(session, "CP-7@command", CancellationToken.None);
        var leases = await Task.WhenAll(firstTask, secondTask);
        leases[0].State.ShouldBe("granted");
        leases[1].State.ShouldBe("granted");
        leases[0].LeaseId.ShouldNotBeNullOrWhiteSpace();
        leases[0].LeaseId.ShouldNotBe(leases[1].LeaseId);
        handler.LiveCount.ShouldBe(2);
        await leases[0].DisposeAsync();
        handler.IsLive(leases[0].LeaseId!).ShouldBeFalse();
        handler.IsLive(leases[1].LeaseId!).ShouldBeTrue();
        await leases[1].DisposeAsync();
        handler.LiveCount.ShouldBe(0);
    }

    [Test]
    public async Task a_shared_pid_lease_is_not_claimed_by_the_second_driver()
    {
        var handler = new PidIdempotentSlotHandler();
        var (client, _) = Client(handler, pid: 50);
        var session = await client.ProbeAsync(CancellationToken.None);
        var leases = await Task.WhenAll(
            client.AcquireAsync(session, "CP-1", CancellationToken.None),
            client.AcquireAsync(session, "CP-2", CancellationToken.None));
        leases.Count(lease => lease.State == "granted").ShouldBe(1);
        leases.Count(lease => lease.State == "refused" && lease.ExitCode == ExitCodes.Invalid).ShouldBe(1);
        handler.LiveCount.ShouldBe(1);
        await leases.Single(lease => lease.State == "granted").DisposeAsync();
        handler.LiveCount.ShouldBe(0);
    }

    [Test]
    public async Task holder_process_stays_alive_until_the_lease_is_released()
    {
        var dll = Path.Combine(AppContext.BaseDirectory, "Antiphon.Checkpoints.dll");
        File.Exists(dll).ShouldBeTrue(dll);
        var holder = ProcessLeaseHolder.Start(Environment.ProcessId);
        var pid = holder.Pid;
        pid.ShouldBeGreaterThan(0);
        ProcessAlive(pid).ShouldBeTrue();
        await holder.DisposeAsync();
        ProcessAlive(pid).ShouldBeFalse();
    }

    private static ScriptedHttpHandler ScriptProbe()
    {
        var handler = new ScriptedHttpHandler();
        handler.Enqueue(HttpStatusCode.OK, """{"enabled":true,"budget":4,"maxCpuCount":4}""");
        return handler;
    }

    private static (BuildSlotClient Client, DateTimeOffset Now) Client(
        HttpMessageHandler handler,
        TimeSpan? grace = null,
        TimeSpan? wait = null,
        int? pid = null,
        ILeaseHolderSource? holders = null,
        Func<TimeSpan, CancellationToken, Task>? renewalDelay = null,
        Func<TimeSpan, CancellationToken, Task>? acquisitionDelay = null)
    {
        // The admission deadline shares the controlled clock the acquisition delay advances, so a
        // finite wait expires only on controlled time, never on a loaded host's real time (CARD-2072).
        var time = new ControlledTimeProvider(DateTimeOffset.UtcNow);
        Task Delay(TimeSpan span, CancellationToken _)
        {
            time.Advance(span);
            return acquisitionDelay?.Invoke(span, _) ?? Task.CompletedTask;
        }

        var client = new BuildSlotClient(
            handler,
            "http://slots.test/build-slots",
            grace,
            wait,
            delay: Delay,
            pid: pid,
            processStartUtc: "2026-09-30T00:00:00.0000000Z",
            holders: holders,
            renewalDelay: renewalDelay,
            timeProvider: time);
        return (client, time.GetUtcNow());
    }

    private static bool ProcessAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    private sealed class QueueHolders(params int[] pids) : ILeaseHolderSource
    {
        private readonly Queue<int> _pids = new(pids);

        public ILeaseHolder Open() => new Holder(_pids.Dequeue());

        private sealed class Holder(int pid) : ILeaseHolder
        {
            public int Pid { get; } = pid;

            public string? ProcessStartUtc => "2026-09-30T00:00:00.0000000Z";

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class RenewableSlotHandler(bool busyFirst = false) : HttpMessageHandler
    {
        private int _acquires;
        private int _renews;
        public int RenewCount => Volatile.Read(ref _renews);
        public System.Collections.Concurrent.ConcurrentQueue<(string Method, string Uri)> Calls { get; } = new();
        public TaskCompletionSource Renewed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!.ToString();
            Calls.Enqueue((request.Method.Method, uri));
            if (uri.EndsWith("/renew", StringComparison.Ordinal))
            {
                // Cap an incorrect immediately completing renewal delay without hiding its count.
                var count = Interlocked.Increment(ref _renews);
                Renewed.TrySetResult();
                return Task.FromResult(new HttpResponseMessage(count >= 2
                    ? HttpStatusCode.NotFound : HttpStatusCode.NoContent)
                    { Content = new StringContent("{}") });
            }
            if (request.Method == HttpMethod.Delete)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            if (request.Method == HttpMethod.Post && Interlocked.Increment(ref _acquires) == 1 && busyFirst)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Conflict)
                { Content = new StringContent("""{"type":"build_slot_busy","retryAfterMs":5}""") });
            var body = request.Method == HttpMethod.Get
                ? "{\"enabled\":true,\"budget\":2,\"maxCpuCount\":2}"
                : "{\"leaseId\":\"L-renew\",\"maxCpuCount\":2,\"renewEverySeconds\":1}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body),
            });
        }
    }
}
