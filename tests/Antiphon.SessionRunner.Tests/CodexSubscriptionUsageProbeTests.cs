using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;
using Win32Exception = System.ComponentModel.Win32Exception;

namespace Antiphon.SessionRunner.Tests;

[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
[Timeout(20_000)]
public sealed partial class CodexSubscriptionUsageProbeTests
{
    [Test]
    [Arguments("verified", CodexQuotaReadStatus.Observed)]
    [Arguments("other-workspace", CodexQuotaReadStatus.AccountUnverified)]
    [Arguments("other-user", CodexQuotaReadStatus.AccountUnverified)]
    [Arguments("changed-workspace", CodexQuotaReadStatus.AccountUnverified)]
    [Arguments("wrong-limits-owner", CodexQuotaReadStatus.AccountUnverified)]
    [Arguments("no-owner-proof", CodexQuotaReadStatus.AccountUnverified)]
    [Arguments("auth-update", CodexQuotaReadStatus.AccountUnverified)]
    [Arguments("startup-then-auth-update", CodexQuotaReadStatus.AccountUnverified)]
    [Arguments("rotated-generation", CodexQuotaReadStatus.BindingSuperseded)]
    [Arguments("oversize", CodexQuotaReadStatus.Unavailable)]
    [Arguments("invalid-window", CodexQuotaReadStatus.InvalidReading)]
    [Arguments("timeout", CodexQuotaReadStatus.TimedOut)]
    public async Task Pinned_stdio_replay_requires_the_same_verified_owner_and_reaps_the_child(
        string scenario, CodexQuotaReadStatus expected, CancellationToken ct)
    {
        using var replay = TestTrace.ChunkSpan("standing Codex stdio exchange");
        await using var fixture = new Replay(scenario);
        var answer = await fixture.DispatchAsync(fixture.Request, ct);

        answer.Request.ShouldBe(fixture.Request);
        answer.Status.ShouldBe(expected);
        fixture.Child.ShouldNotBeNull().HasExited.ShouldBeTrue();
        if (scenario == "timeout")
            File.Exists(Path.Combine(fixture.Home, "limits-read")).ShouldBeTrue();

        if (expected == CodexQuotaReadStatus.Observed)
        {
            answer.HasValidReadings.ShouldBeTrue();
            answer.Primary.ShouldBe(new CodexQuotaWindow(300, 73, DateTimeOffset.FromUnixTimeSeconds(1796304600)));
            answer.Secondary.ShouldBe(new CodexQuotaWindow(10080, 45, null));
        }
        else
        {
            answer.Primary.ShouldBeNull();
            answer.Secondary.ShouldBeNull();
        }
    }

    [Test]
    public async Task Dispatcher_refuses_a_foreign_runner_store_before_starting_a_child(CancellationToken ct)
    {
        await using var fixture = new Replay("verified");
        var foreign = fixture.Request with { RunnerStoreId = Guid.NewGuid() };
        var answer = await fixture.DispatchAsync(foreign, ct);

        answer.Status.ShouldBe(CodexQuotaReadStatus.BindingSuperseded);
        answer.Primary.ShouldBeNull();
        fixture.Child.ShouldBeNull();
    }

    [Test]
    public async Task Dedicated_home_cannot_overlap_the_interactive_home(CancellationToken ct)
    {
        await using var fixture = new Replay("verified");
        fixture.Settings.CodexHome = fixture.Home;

        var answer = await fixture.DispatchAsync(fixture.Request, ct);

        answer.Status.ShouldBe(CodexQuotaReadStatus.Unavailable);
        answer.Primary.ShouldBeNull();
        fixture.Child.ShouldBeNull();
    }

    [Test]
    public async Task Next_probe_reaps_child_retained_after_failed_termination(CancellationToken ct)
    {
        var killAttempts = 0;
        await using var fixture = new Replay("timeout", child =>
        {
            if (++killAttempts == 1)
                throw new System.ComponentModel.Win32Exception("synthetic termination failure");
            child.Kill(entireProcessTree: true);
        });
        var first = await fixture.DispatchAsync(fixture.Request, ct);
        first.Status.ShouldBe(CodexQuotaReadStatus.Unavailable);
        killAttempts.ShouldBe(1);
        var firstChild = fixture.Child.ShouldNotBeNull();
        firstChild.HasExited.ShouldBeFalse();

        fixture.Scenario = "verified";
        var next = await fixture.DispatchAsync(fixture.Request, ct);

        killAttempts.ShouldBe(2, "the next probe must retry termination with the retained process handle");
        firstChild.HasExited.ShouldBeTrue(
            $"C2737 retained child after the next probe killAttempts={killAttempts} logs={ProbeTail(fixture)}");
        next.Status.ShouldBe(CodexQuotaReadStatus.Observed,
            $"C2737 next probe status={next.Status} killAttempts={killAttempts} firstExited={firstChild.HasExited} logs={ProbeTail(fixture)}");
        fixture.Child.ShouldNotBeSameAs(firstChild);
    }

    [Test]
    public async Task Rotation_reaps_retained_children_before_serving_the_new_home(CancellationToken ct)
    {
        var killAttempts = 0;
        await using var fixture = new Replay("timeout", child =>
        {
            if (++killAttempts % 2 == 1)
                throw new System.ComponentModel.Win32Exception("synthetic termination failure");
            child.Kill(entireProcessTree: true);
        });
        var request = fixture.Request;
        for (var generation = 1; generation <= 2; generation++)
        {
            fixture.Scenario = "timeout";
            var first = await fixture.DispatchAsync(request, ct);
            first.Status.ShouldBe(CodexQuotaReadStatus.Unavailable);
            var retained = fixture.Child.ShouldNotBeNull();
            retained.HasExited.ShouldBeFalse();

            request = fixture.RotateBinding(request);
            fixture.Scenario = "verified";
            var next = await fixture.DispatchAsync(request, ct);

            retained.HasExited.ShouldBeTrue(
                $"C2737 generation {generation} retained child killAttempts={killAttempts} logs={ProbeTail(fixture)}");
            next.Status.ShouldBe(CodexQuotaReadStatus.Observed,
                $"C2737 generation {generation} status={next.Status} killAttempts={killAttempts} retainedExited={retained.HasExited} logs={ProbeTail(fixture)}");
            killAttempts.ShouldBe(2 * generation);
        }
    }

    // CARD-2737 D-3: only a canceled join may count a child that has already exited as stopped. Any other
    // failure (a kill that threw for a surviving descendant) keeps the child retained, so the read is Unavailable.
    [Test]
    [Arguments(true, CodexQuotaReadStatus.TimedOut)]
    [Arguments(false, CodexQuotaReadStatus.Unavailable)]
    public async Task C2737_Only_a_canceled_join_releases_an_exited_child(bool canceled, CodexQuotaReadStatus expected,
        CancellationToken ct)
    {
        var killAttempts = 0;
        await using var fixture = new Replay("timeout", child =>
        {
            ++killAttempts;
            child.Kill(entireProcessTree: true);
            child.WaitForExit();
            throw canceled
                ? new OperationCanceledException("synthetic late join")
                : new AggregateException(new System.ComponentModel.Win32Exception("synthetic descendant survived"));
        });

        var answer = await fixture.DispatchAsync(fixture.Request, ct);

        killAttempts.ShouldBe(1);
        fixture.Child.ShouldNotBeNull().HasExited.ShouldBeTrue();
        answer.Status.ShouldBe(expected, $"C2737 canceled={canceled} logs={ProbeTail(fixture)}");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Opted_out_probe_reaps_a_retained_child_without_another_request(bool dispose, CancellationToken ct)
    {
        var terminated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var killAttempts = 0;
        await using var fixture = new Replay("timeout", child =>
        {
            if (++killAttempts == 1)
                throw new System.ComponentModel.Win32Exception("synthetic termination failure");
            child.Kill(entireProcessTree: true);
            terminated.SetResult();
        });
        var unavailable = await fixture.DispatchAsync(fixture.Request, ct);
        unavailable.Status.ShouldBe(CodexQuotaReadStatus.Unavailable);
        var retained = fixture.Child.ShouldNotBeNull();
        retained.HasExited.ShouldBeFalse();

        fixture.Settings.CodexQuota.Enabled = false;
        if (dispose)
            await fixture.Probe.DisposeAsync();
        else
            fixture.Clock.Advance(TimeSpan.FromMinutes(1));

        await terminated.Task.WaitAsync(ct);
        await retained.WaitForExitAsync(ct);
        retained.HasExited.ShouldBeTrue();
        fixture.ChildCount.ShouldBe(1);
        killAttempts.ShouldBe(2);
    }

    [Test]
    public async Task Startup_account_update_after_first_read_preserves_the_verified_owner(CancellationToken ct)
    {
        await using var fixture = new Replay("startup-update");
        var answer = await fixture.DispatchAsync(fixture.Request, ct);

        answer.Status.ShouldBe(CodexQuotaReadStatus.Observed);
        answer.Primary!.RemainingPercent.ShouldBe(73);
        fixture.Child.ShouldNotBeNull().HasExited.ShouldBeTrue();
    }

    [Test]
    public async Task Overlapping_requests_for_one_home_start_only_one_child(CancellationToken ct)
    {
        await using var fixture = new Replay("timeout");
        using var firstCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var first = fixture.DispatchAsync(fixture.Request, firstCancellation.Token);
        try
        {
            var child = fixture.Child.ShouldNotBeNull();
            first.IsCompleted.ShouldBeFalse();
            child.HasExited.ShouldBeFalse();

            fixture.Scenario = "verified";
            var second = await fixture.DispatchAsync(fixture.Request with { RequestId = Guid.NewGuid() }, ct);

            fixture.ChildCount.ShouldBe(1, "one physical home must admit only one child at a time");
            second.Status.ShouldBe(CodexQuotaReadStatus.Unavailable);
            second.Primary.ShouldBeNull();
        }
        finally
        {
            firstCancellation.Cancel();
            try { await first; }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
    }

    [Test]
    public async Task Independent_home_is_served_while_another_home_retains_a_child(CancellationToken ct)
    {
        var killAttempts = 0;
        await using var fixture = new Replay("timeout", _ =>
        {
            ++killAttempts;
            throw new System.ComponentModel.Win32Exception("synthetic termination failure");
        });
        var independent = fixture.AddBinding();
        var first = await fixture.DispatchAsync(fixture.Request, ct);
        first.Status.ShouldBe(CodexQuotaReadStatus.Unavailable);
        var retained = fixture.Child.ShouldNotBeNull();
        retained.HasExited.ShouldBeFalse();

        fixture.Scenario = "verified";
        var next = await fixture.DispatchAsync(independent, ct);

        next.Status.ShouldBe(CodexQuotaReadStatus.Observed, "a retained child owns only its own home");
        next.Primary!.RemainingPercent.ShouldBe(73);
        fixture.Child.ShouldNotBeSameAs(retained);
        fixture.Child.ShouldNotBeNull().HasExited.ShouldBeTrue();
        retained.HasExited.ShouldBeFalse();
        killAttempts.ShouldBe(2, "a cleanup attempt must leave another home available even when termination fails");
        fixture.Logs.Count(line => line.StartsWith("[Warning]", StringComparison.Ordinal)
            && line.Contains("child exit could not be confirmed", StringComparison.Ordinal)).ShouldBe(2);
    }

    [Test]
    [Arguments("late-startup-unchanged", CodexQuotaReadStatus.Observed)]
    [Arguments("late-startup-crossed-workspace", CodexQuotaReadStatus.AccountUnverified)]
    [Arguments("late-startup-crossed-user", CodexQuotaReadStatus.AccountUnverified)]
    public async Task Startup_update_after_second_read_requires_confirmation_of_both_ids(
        string scenario, CodexQuotaReadStatus expected, CancellationToken ct)
    {
        await using var fixture = new Replay(scenario);
        var answer = await fixture.DispatchAsync(fixture.Request, ct);

        answer.Status.ShouldBe(expected);
        fixture.Child.ShouldNotBeNull().HasExited.ShouldBeTrue();
        if (expected == CodexQuotaReadStatus.Observed)
            answer.Primary!.RemainingPercent.ShouldBe(73);
        else
            answer.Primary.ShouldBeNull();
        File.Exists(Path.Combine(fixture.Home, "limits-read")).ShouldBe(expected == CodexQuotaReadStatus.Observed,
            "an identity crossed during startup must be refused before reading quota");
    }

    [Test]
    [Arguments("startup-during-limits-unchanged", CodexQuotaReadStatus.Observed)]
    [Arguments("startup-during-limits-crossed-workspace", CodexQuotaReadStatus.AccountUnverified)]
    [Arguments("startup-during-limits-crossed-user", CodexQuotaReadStatus.AccountUnverified)]
    public async Task Startup_update_during_limits_requires_a_fresh_exchange_for_the_same_owner(
        string scenario, CodexQuotaReadStatus expected, CancellationToken ct)
    {
        await using var fixture = new Replay(scenario);
        var answer = await fixture.DispatchAsync(fixture.Request, ct);

        answer.Status.ShouldBe(expected);
        fixture.ChildCount.ShouldBe(1);
        fixture.Child.ShouldNotBeNull().HasExited.ShouldBeTrue();
        if (expected == CodexQuotaReadStatus.Observed)
        {
            answer.Primary.ShouldBe(new CodexQuotaWindow(300, 73, DateTimeOffset.FromUnixTimeSeconds(1796304600)));
            answer.Secondary.ShouldBe(new CodexQuotaWindow(10080, 45, null));
        }
        else
        {
            answer.Primary.ShouldBeNull();
            answer.Secondary.ShouldBeNull();
        }
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("synthetic-system-root")]
    public async Task Process_environment_handles_absent_empty_and_populated_system_root(string? systemRoot)
    {
        await using var fixture = new Replay("verified");
        var start = CodexSubscriptionUsageProbe.CreateStartInfo(
            fixture.Settings, fixture.Settings.CodexQuota.Bindings.Single(), systemRoot, out _, fixture.AdditionalInteractiveHomes);

        start.Environment["CODEX_HOME"].ShouldBe(fixture.Home);
        if (string.IsNullOrEmpty(systemRoot))
            start.Environment.ContainsKey("SystemRoot").ShouldBeFalse();
        else
            start.Environment["SystemRoot"].ShouldBe(systemRoot);
    }

    [Test]
    public async Task C2264_Rotation_preserves_capacity(CancellationToken ct)
    {
        var attempts = 0;
        var allowKill = false;
        await using var fixture = new Replay("init-error", child =>
        {
            attempts++;
            if (!allowKill)
                throw new Win32Exception("synthetic termination failure");
            child.Kill(entireProcessTree: true);
        });
        var a = fixture.Request;
        var b = fixture.AddBinding();
        int StartsFor(Guid id) => fixture.Starts.Count(start => start.BindingId == id);

        (await fixture.DispatchAsync(a, ct)).Status.ShouldBe(CodexQuotaReadStatus.Unavailable);
        var first = fixture.Child.ShouldNotBeNull();
        first.HasExited.ShouldBeFalse();
        attempts.ShouldBe(1);
        (await fixture.DispatchAsync(a with { RequestId = Guid.NewGuid() }, ct)).Status
            .ShouldBe(CodexQuotaReadStatus.Unavailable);
        attempts.ShouldBe(2);
        StartsFor(a.BindingId).ShouldBe(1);
        for (var generation = 2; generation <= 24; generation++)
        {
            a = fixture.RotateBinding(a);
            var refusal = await fixture.DispatchAsync(a, ct);
            StartsFor(a.BindingId).ShouldBe(1, $"A{generation} must not start while A1 is alive");
            refusal.Status.ShouldBe(CodexQuotaReadStatus.Unavailable);
        }

        fixture.Scenario = "verified";
        var independent = await fixture.DispatchAsync(b, ct);
        independent.Status.ShouldBe(CodexQuotaReadStatus.Observed);
        independent.Primary!.RemainingPercent.ShouldBe(73);
        first.HasExited.ShouldBeFalse();
        StartsFor(b.BindingId).ShouldBe(1);

        allowKill = true;
        var exitedBeforeStart = false;
        fixture.BeforeStart = () => exitedBeforeStart = first.HasExited;
        var latest = await fixture.DispatchAsync(a with { RequestId = Guid.NewGuid() }, ct);
        latest.Status.ShouldBe(CodexQuotaReadStatus.Observed);
        latest.Primary!.RemainingPercent.ShouldBe(73);
        exitedBeforeStart.ShouldBeTrue();
        StartsFor(a.BindingId).ShouldBe(2);
        StartsFor(b.BindingId).ShouldBe(1);
        fixture.Starts.Last().Generation.ShouldBe(24);
    }

    [Test]
    public async Task C2264_Disposal_keeps_ownership(CancellationToken ct)
    {
        const string marker = "c2264-private-stop-detail";
        var attempts = new List<Process>();
        var active = 0;
        var peak = 0;
        var third = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fourth = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = new Replay("init-error", child =>
        {
            var concurrent = Interlocked.Increment(ref active);
            try
            {
                int number;
                lock (attempts)
                {
                    peak = Math.Max(peak, concurrent);
                    attempts.Add(child);
                    number = attempts.Count;
                }
                if (number == 3)
                    third.TrySetResult();
                if (number <= 3)
                    throw new Win32Exception(marker);
                fourth.TrySetResult();
                child.Kill(entireProcessTree: true);
            }
            finally { Interlocked.Decrement(ref active); }
        });

        (await fixture.DispatchAsync(fixture.Request, ct)).Status.ShouldBe(CodexQuotaReadStatus.Unavailable);
        var handle = attempts.Single();
        var observed = fixture.Child.ShouldNotBeNull();
        handle.Id.ShouldBe(observed.Id);
        var warning = fixture.Logs.Single(line => line.StartsWith("[Warning]", StringComparison.Ordinal));
        warning.ShouldContain(nameof(Win32Exception));
        warning.ShouldNotContain(marker);
        fixture.Settings.CodexQuota.Enabled = false;
        await fixture.Probe.DisposeAsync();
        attempts.Count.ShouldBe(2);
        observed.HasExited.ShouldBeFalse();
        await fixture.Probe.DisposeAsync();
        attempts.Count.ShouldBe(2);
        var refused = await fixture.Probe.ReadAsync(fixture.Request with { RequestId = Guid.NewGuid() }, ct);
        refused.Status.ShouldBe(CodexQuotaReadStatus.Unavailable);
        refused.Primary.ShouldBeNull();
        refused.Secondary.ShouldBeNull();
        attempts.Count.ShouldBe(2);
        fixture.ChildCount.ShouldBe(1);

        var retired = fixture.Clock.Retired;
        var firstEvent = Task.WhenAny(fourth.Task, retired);
        var tick = TimeSpan.FromSeconds(5);
        fixture.Clock.Advance(tick);
        fixture.Clock.Callbacks.ShouldBe(1);
        await third.Task.WaitAsync(ct);
        attempts.Count.ShouldBe(3);
        attempts[2].ShouldBeSameAs(handle);
        observed.HasExited.ShouldBeFalse();
        fixture.Clock.Advance(tick);
        (await firstEvent.WaitAsync(ct)).ShouldBeSameAs(fourth.Task);
        using (TestTrace.Span("quota retained child exit and drain"))
        {
            await observed.WaitForExitAsync(ct);
            await retired.WaitAsync(ct);
        }
        fixture.Clock.Advance(tick);
        fixture.Clock.Callbacks.ShouldBe(2);
        attempts.Count.ShouldBe(4);
        foreach (var attempt in attempts)
            attempt.ShouldBeSameAs(handle);
        peak.ShouldBe(1);
        fixture.ChildCount.ShouldBe(1);
        observed.HasExited.ShouldBeTrue();
    }

    [Test]
    [Arguments("same")]
    [Arguments("user5")]
    [Arguments("workspace5")]
    public async Task C2264_Interrupted_quota_read(string scenario, CancellationToken ct)
    {
        await using var fixture = new Replay("rpc-" + scenario);
        var answer = await fixture.DispatchAsync(fixture.Request, ct);
        fixture.AssertExchange(scenario == "same" ? 9 : 5);
        if (scenario == "same")
        {
            answer.Status.ShouldBe(CodexQuotaReadStatus.Observed);
            answer.HasValidReadings.ShouldBeTrue();
            answer.Primary.ShouldBe(new CodexQuotaWindow(300, 73, DateTimeOffset.FromUnixTimeSeconds(1796304600)));
            answer.Secondary.ShouldBe(new CodexQuotaWindow(10080, 45, null));
        }
        else
            answer.Status.ShouldBe(CodexQuotaReadStatus.AccountUnverified);
    }

    [Test]
    [Arguments("wrong-id")]
    [Arguments("mixed")]
    [Arguments("malformed")]
    [Arguments("second")]
    [Arguments("login")]
    [Arguments("early")]
    [Arguments("account5")]
    public async Task C2264_Error_frames(string scenario, CancellationToken ct)
    {
        const string update = """{"method":"account/updated","params":{"authMode":"chatgpt"}}""";
        const string interrupted = """{"id":4,"error":{"code":-32603,"message":"different"}}""";
        const string account = """{"id":5,"result":{"account":{"type":"chatgpt"}}}""";
        static StreamReader Frames(params string[] lines) =>
            new(new MemoryStream(Encoding.UTF8.GetBytes(string.Join('\n', lines) + "\n")));

        CodexSubscriptionUsageProbe.AppServerReader Established(StreamReader input) =>
            new(input, ct) { IdentityEstablished = true };

        async Task RejectAsync(params string[] lines)
        {
            using var input = Frames(lines);
            var reader = Established(input);
            await Should.ThrowAsync<InvalidDataException>(() => reader.ReplyOrInterruptionAsync(4));
        }

        switch (scenario)
        {
            case "wrong-id":
                await RejectAsync(update, """{"id":40,"error":{"code":-32603,"message":"different"}}""");
                await RejectAsync(update, """{"id":"4","error":{"code":-32603,"message":"different"}}""");
                break;
            case "mixed":
                await RejectAsync(update, """{"id":4,"result":{},"error":{"code":-32603,"message":"different"}}""");
                await RejectAsync(update, """{"id":4,"method":"account/read","error":{"code":-32603,"message":"different"}}""");
                await RejectAsync("""{"method":"account/updated","error":{"code":-32603,"message":"different"}}""", interrupted);
                await RejectAsync("""{"method":"account/updated","result":{}}""", interrupted);
                break;
            case "malformed":
            {
                await RejectAsync(update, """{"id":4,"error":{"code":1.5,"message":"different"}}""");
                await RejectAsync(update, """{"id":4,"error":{"code":-32603,"message":42}}""");
                await RejectAsync(update, """{"id":4,"error":"different"}""");
                using var input = Frames(update);
                var reader = Established(input);
                await Should.ThrowAsync<EndOfStreamException>(() => reader.ReplyOrInterruptionAsync(4));
                break;
            }
            case "second":
            {
                // Confirm that interruption alone leaves the retry for the caller.
                using var control = Frames(update, interrupted, account);
                var valid = Established(control);
                (await valid.ReplyOrInterruptionAsync(4)).ShouldBeNull();
                valid.IdentityChanged.ShouldBeTrue();
                await valid.ReplyAsync(5);
                valid.TryRetryStartupUpdate().ShouldBeTrue();
                valid.IdentityChanged.ShouldBeFalse();

                await RejectAsync(update, update, interrupted);
                using var input = Frames(update, interrupted, update, account);
                var reader = Established(input);
                (await reader.ReplyOrInterruptionAsync(4)).ShouldBeNull();
                await reader.ReplyAsync(5);
                reader.TryRetryStartupUpdate().ShouldBeFalse();
                reader.IdentityChanged.ShouldBeTrue();
                break;
            }
            case "login":
                await RejectAsync(update, """{"method":"account/login/completed","params":{"success":true}}""", interrupted);
                break;
            case "early":
            {
                using var input = Frames(update, """{"id":3,"result":{}}""", update, interrupted);
                var reader = new CodexSubscriptionUsageProbe.AppServerReader(input, ct);
                await reader.ReplyAsync(3);
                reader.IdentityEstablished = true;
                await Should.ThrowAsync<InvalidDataException>(() => reader.ReplyOrInterruptionAsync(4));
                break;
            }
            case "account5":
            {
                using var input = Frames(update, interrupted, """{"id":5,"error":{"code":-32603,"message":"different"}}""");
                var reader = Established(input);
                (await reader.ReplyOrInterruptionAsync(4)).ShouldBeNull();
                await Should.ThrowAsync<InvalidDataException>(() => reader.ReplyAsync(5));
                break;
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(scenario));
        }
    }

    [Test]
    [Arguments("alone", 4, CodexQuotaReadStatus.Unavailable)]
    [Arguments("error8", 8, CodexQuotaReadStatus.Unavailable)]
    [Arguments("workspace7", 7, CodexQuotaReadStatus.AccountUnverified)]
    [Arguments("user9", 9, CodexQuotaReadStatus.AccountUnverified)]
    [Arguments("owner8", 9, CodexQuotaReadStatus.AccountUnverified)]
    [Arguments("proof8", 9, CodexQuotaReadStatus.AccountUnverified)]
    public async Task C2264_Retry_guards(string scenario, int lastId, CodexQuotaReadStatus expected, CancellationToken ct)
    {
        await using var fixture = new Replay("rpc-" + scenario);
        var answer = await fixture.DispatchAsync(fixture.Request, ct);
        fixture.AssertExchange(lastId);
        answer.Status.ShouldBe(expected);
    }

    [Test]
    public async Task C2264_Retry_cancellation(CancellationToken ct)
    {
        await using var fixture = new Replay("rpc-cancel");
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watcher = new FileSystemWatcher(fixture.Home, "retry-ready");
        watcher.Created += (_, _) => received.TrySetResult();
        watcher.EnableRaisingEvents = true;
        var dispatch = fixture.DispatchAsync(fixture.Request, caller.Token);
        using (TestTrace.Span("quota retry receipt"))
        {
            (await Task.WhenAny(received.Task, dispatch).WaitAsync(ct)).ShouldBeSameAs(received.Task);
            dispatch.IsCompleted.ShouldBeFalse();
            fixture.Child.ShouldNotBeNull().HasExited.ShouldBeFalse();
        }
        using (TestTrace.Span("quota caller cancellation and child exit"))
        {
            caller.Cancel();
            await Should.ThrowAsync<OperationCanceledException>(() => dispatch);
            ct.ThrowIfCancellationRequested();
            await fixture.Child!.WaitForExitAsync(ct);
        }
        fixture.AssertExchange(8);
    }

    private sealed class CleanupClock : FakeTimeProvider
    {
        public int Callbacks { get; private set; }
        public Task Retired { get; private set; } = Task.CompletedTask;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var retired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Retired = retired.Task;
            return new RecordingTimer(base.CreateTimer(s =>
            {
                Callbacks++;
                callback(s);
            }, state, dueTime, period), retired);
        }

        private sealed class RecordingTimer(ITimer timer, TaskCompletionSource retired) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => timer.Change(dueTime, period);

            public void Dispose()
            {
                timer.Dispose();
                retired.TrySetResult();
            }

            public async ValueTask DisposeAsync()
            {
                await timer.DisposeAsync();
                retired.TrySetResult();
            }
        }
    }

    private static string ProbeTail(Replay fixture)
    {
        var logs = string.Join(" | ", fixture.Logs);
        return logs.Length <= 400 ? logs : logs[^400..];
    }

    private sealed class Replay : IAsyncDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), $"c0290-probe-{Guid.NewGuid():N}");
        private readonly PhoneHomeCommandDispatcher _dispatcher;
        private readonly List<Process> _children = [];

        public CodexQuotaReadRequest Request { get; } = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 1);
        public PhoneHomeSettings Settings { get; }
        public string Home { get; }
        public Process? Child => _children.LastOrDefault();
        public int ChildCount => _children.Count;
        public List<string> Logs { get; } = [];
        public CleanupClock Clock { get; } = new();
        public List<CodexQuotaProbeBinding> Starts { get; } = [];
        public Action? BeforeStart { get; set; }
        private int _dispatches;
        public CodexSubscriptionUsageProbe Probe { get; }
        public string Scenario { get; set; }
        public string?[] AdditionalInteractiveHomes => [null, Path.Combine(_root, "profile", ".codex")];

        public Replay(string scenario, Action<Process>? kill = null)
        {
            using var setup = TestTrace.Span("quota replay files");
            Scenario = scenario;
            var executable = PowerShell();
            var binding = new CodexQuotaProbeBinding
            {
                BindingId = Request.BindingId, Generation = 1, UserId = "user-synthetic-a", WorkspaceId = "workspace-synthetic-a",
            };
            var probeRoot = Path.Combine(_root, "quota");
            Home = Directory.CreateDirectory(Path.Combine(probeRoot, $"{Request.BindingId:N}-1")).FullName;
            File.WriteAllText(Path.Combine(Home, "auth.json"), "{}");
            var storePath = Path.Combine(_root, "registration-store");
            File.WriteAllText(storePath, Request.RunnerStoreId.ToString("D"));
            Settings = new PhoneHomeSettings
            {
                Enabled = true,
                StoreIdPath = storePath,
                CodexHome = Path.Combine(_root, "interactive"),
                CodexQuota = new CodexQuotaProbeSettings
                {
                    Enabled = true, QualifiedVersion = "0.169.1", HomeRoot = probeRoot, Executable = executable,
                    Bindings = [binding],
                },
            };
            var budget = TimeSpan.FromSeconds(scenario == "timeout" ? 5 : 8);
            Probe = new CodexSubscriptionUsageProbe(() => Settings, Start, budget,
                new ListLogger<CodexSubscriptionUsageProbe>(Logs), kill, AdditionalInteractiveHomes, Clock);
            _dispatcher = new PhoneHomeCommandDispatcher(null!, Settings, codexQuota: Probe);
        }

        public CodexQuotaReadRequest AddBinding()
        {
            var binding = Settings.CodexQuota.Bindings.Single() with { BindingId = Guid.NewGuid() };
            CreateHome(binding);
            Settings.CodexQuota.Bindings = [.. Settings.CodexQuota.Bindings, binding];
            return Request with { RequestId = Guid.NewGuid(), BindingId = binding.BindingId };
        }

        public CodexQuotaReadRequest RotateBinding(CodexQuotaReadRequest request)
        {
            var bindings = Settings.CodexQuota.Bindings;
            var current = bindings.Single(b => b.BindingId == request.BindingId);
            var binding = current with { Generation = request.Generation + 1 };
            CreateHome(binding);
            Settings.CodexQuota.Bindings = [.. bindings.Select(b => b == current ? binding : b)];
            return request with { RequestId = Guid.NewGuid(), Generation = binding.Generation };
        }

        private void CreateHome(CodexQuotaProbeBinding binding)
        {
            using var setup = TestTrace.Span("quota replay additional home");
            var home = Directory.CreateDirectory(Path.Combine(Settings.CodexQuota.HomeRoot, $"{binding.BindingId:N}-{binding.Generation}"));
            File.WriteAllText(Path.Combine(home.FullName, "auth.json"), "{}");
        }

        public async Task<CodexQuotaReadResult> DispatchAsync(CodexQuotaReadRequest request, CancellationToken ct)
        {
            using var exchange = TestTrace.Span("quota dispatch and stdio");
            _dispatches++;
            var frame = new PhoneHomeFrame(PhoneHomeFrameKind.Request, 1, Guid.NewGuid(), PhoneHomeOperation.ReadCodexQuota,
                JsonSerializer.SerializeToElement(request, PhoneHomeFraming.Json));
            var response = await _dispatcher.DispatchAsync(frame, ct);
            response.Kind.ShouldBe(PhoneHomeFrameKind.Result);
            response.RequestId.ShouldBe(frame.RequestId);
            response.Operation.ShouldBe(PhoneHomeOperation.ReadCodexQuota);
            var payload = response.Payload!.Value;
            payload.GetRawText().ShouldNotContain("c2264-private-rpc-detail");
            var answer = payload.Deserialize<CodexQuotaReadResult>(PhoneHomeFraming.Json)!;
            exchange?.SetTag("outcome", answer.Status.ToString());
            answer.Request.ShouldBe(request);
            if (answer.Status != CodexQuotaReadStatus.Observed)
            {
                answer.Primary.ShouldBeNull();
                answer.Secondary.ShouldBeNull();
            }
            return answer;
        }

        public void AssertExchange(int lastId)
        {
            using var read = TestTrace.Span("quota peer receipts");
            string[] expected =
            [
                "initialize:1", "initialized:", "account/read:2:false", "account/read:3:false",
                "account/rateLimits/read:4:true:false", "account/read:5:false", "account/read:7:false",
                "account/rateLimits/read:8:true:false", "account/read:9:false",
            ];
            var end = Array.FindIndex(expected, line => line.Split(':')[1] == lastId.ToString());
            File.ReadAllLines(Path.Combine(Home, "receipts")).ShouldBe(expected[..(end + 1)]);
            _dispatches.ShouldBe(1);
            _children.Single().HasExited.ShouldBeTrue();
            Starts.Single().BindingId.ShouldBe(Request.BindingId);
            string.Join('\n', Logs).ShouldNotContain("c2264-private-rpc-detail");
        }

        private Process Start(ProcessStartInfo start)
        {
            using var spawn = TestTrace.Span("quota peer spawn");
            start.ArgumentList.ShouldBe(new[] { "app-server", "--listen", "stdio://" });
            start.FileName.ShouldBe(Settings.CodexQuota.Executable);
            var launched = Settings.CodexQuota.Bindings.Single(binding =>
                Path.Combine(Settings.CodexQuota.HomeRoot, $"{binding.BindingId:N}-{binding.Generation}") == start.WorkingDirectory);
            start.Environment["CODEX_HOME"].ShouldBe(start.WorkingDirectory);
            start.Environment.ContainsKey("OPENAI_API_KEY").ShouldBeFalse();
            start.Environment.ContainsKey("CODEX_API_KEY").ShouldBeFalse();
            start.Environment.Keys.ShouldAllBe(key => key == "CODEX_HOME" || key == "HOME" || key == "USERPROFILE" || key == "SystemRoot");
            if (Environment.GetEnvironmentVariable("SystemRoot") is { Length: > 0 } systemRoot)
                start.Environment["SystemRoot"].ShouldBe(systemRoot);
            else
                start.Environment.ContainsKey("SystemRoot").ShouldBeFalse();

            start.RedirectStandardInput.ShouldBeTrue();
            start.RedirectStandardOutput.ShouldBeTrue();
            start.RedirectStandardError.ShouldBeTrue();
            start.ArgumentList.Clear();
            var script = $"$scenario = '{Scenario}'\n" + StdioReplay;
            foreach (var arg in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand",
                Convert.ToBase64String(Encoding.Unicode.GetBytes(script)) })
                start.ArgumentList.Add(arg);
            if (Scenario == "rotated-generation")
                Settings.CodexQuota.Bindings = [Settings.CodexQuota.Bindings.Single() with { Generation = 2 }];
            BeforeStart?.Invoke();
            var child = Process.Start(start) ?? throw new InvalidOperationException("Synthetic stdio child did not start.");
            Starts.Add(launched);
            _children.Add(Process.GetProcessById(child.Id));
            return child;
        }

        public async ValueTask DisposeAsync()
        {
            using var cleanup = TestTrace.Span("quota replay cleanup");
            try
            {
                using var drain = TestTrace.Span("quota probe exit and drain");
                await Probe.DisposeAsync();
            }
            finally
            {
                foreach (var child in _children)
                {
                    using (child)
                    {
                        if (child.HasExited)
                            continue;
                        using var rescue = TestTrace.Span("quota emergency exit");
                        child.Kill(entireProcessTree: true);
                        child.WaitForExit(30_000).ShouldBeTrue("the fixture must reap its replay child");
                    }
                }
                if (!Clock.Retired.IsCompleted)
                {
                    Clock.Advance(TimeSpan.FromSeconds(5));
                    await Clock.Retired.WaitAsync(TimeSpan.FromSeconds(30));
                }
                Directory.Delete(_root, recursive: true);
            }
        }

        private static string PowerShell() =>
            (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .SelectMany(directory => new[] { Path.Combine(directory, "pwsh"), Path.Combine(directory, "pwsh.exe") })
                .Where(Path.IsPathFullyQualified).First(File.Exists);
    }

    // Sanitized 0.169.1 wire shape. The interrupted exchange records even unexpected
    // requests so a later rejection cannot hide a crossed identity or extra retry.
    private const string StdioReplay = """
        $ErrorActionPreference = 'Stop'
        $rpc = $scenario.StartsWith('rpc-')
        function Flag($value) {
            if ($value -isnot [bool]) { return 'invalid' }
            return $value.ToString().ToLowerInvariant()
        }
        function Record($request) {
            $line = "$($request.method):$($request.id)"
            if ($request.method -ceq 'account/read') {
                $line += ":$(Flag $request.params.refreshToken)"
            } elseif ($request.method -ceq 'account/rateLimits/read') {
                $line += ":$(Flag $request.params.excludeResetCreditDetails):$(Flag $request.params.supportsLunaReserve)"
            }
            [IO.File]::AppendAllText((Join-Path $env:CODEX_HOME 'receipts'), $line + "`n")
        }
        function Request($method, $id) {
            $request = [Console]::ReadLine() | ConvertFrom-Json
            if ($rpc) { Record $request }
            if ($null -eq $request -or $request.method -cne $method -or $request.id -ne $id) { exit 31 }
            return $request
        }
        function Reply($id, $result) {
            [Console]::WriteLine((@{ id = $id; result = $result } | ConvertTo-Json -Compress -Depth 12))
        }
        function Account($id, $user, $workspace) {
            Reply $id @{
                account = @{type = 'chatgpt'; email = 'synthetic@example.invalid'; planType = 'pro'}
                userId = $user
                workspaceRouting = @{ chatgptAccountId = $workspace; backendOrigin = 'https://example.invalid'; accountRoutingOverride = 'NO_CONSTRAINT' }
            }
        }
        $init = Request 'initialize' 1
        if (!$init.params.capabilities.experimentalApi -or !$init.params.capabilities.explicitGatewayOauth) { exit 32 }
        if ($scenario -eq 'init-error') {
            [Console]::WriteLine('{"id":1,"error":{"code":-32000,"message":"synthetic"}}')
            $null = [Console]::ReadLine()
            exit 0
        }
        Reply 1 @{userAgent = 'antiphon-quota/0.169.1 (synthetic)'; codexHome = $env:CODEX_HOME}
        $null = Request 'initialized' $null
        $pre = Request 'account/read' 2
        if (!$rpc -and $pre.params.refreshToken -ne $false) { exit 33 }
        $workspace = if ($scenario -eq 'other-workspace') { 'workspace-synthetic-b' } else { 'workspace-synthetic-a' }
        $user = if ($scenario -eq 'other-user') { 'user-synthetic-b' } else { 'user-synthetic-a' }
        Account 2 $user $workspace
        if ($scenario -in 'startup-update', 'startup-then-auth-update') {
            [Console]::WriteLine('{"method":"account/updated","params":{"authMode":"chatgpt","planType":"pro"}}')
        }
        $baseline = Request 'account/read' 3
        if (!$rpc -and $baseline.params.refreshToken -ne $false) { exit 39 }
        Account 3 $user $workspace
        if ($scenario.StartsWith('late-startup-')) {
            [System.Threading.Thread]::Sleep(100)
            [Console]::WriteLine('{"method":"account/updated","params":{"authMode":"chatgpt","planType":"pro"}}')
            $limits = [Console]::ReadLine() | ConvertFrom-Json
            if ($limits.method -ceq 'account/read' -and $limits.id -eq 6 -and $limits.params.refreshToken -eq $false) {
                $newUser = if ($scenario -eq 'late-startup-crossed-user') { 'user-synthetic-b' } else { $user }
                $newWorkspace = if ($scenario -eq 'late-startup-crossed-workspace') { 'workspace-synthetic-b' } else { $workspace }
                Account 6 $newUser $newWorkspace
                $limits = [Console]::ReadLine() | ConvertFrom-Json
            }
            if ($null -eq $limits) { exit 0 }
            if ($limits.method -cne 'account/rateLimits/read' -or $limits.id -ne 4) { exit 40 }
            [System.IO.File]::WriteAllText((Join-Path $env:CODEX_HOME 'limits-read'), 'ready')
        } else {
            $limits = Request 'account/rateLimits/read' 4
        }
        if (!$limits.params.excludeResetCreditDetails -or $limits.params.supportsLunaReserve -ne $false) { exit 34 }
        if ($scenario -eq 'timeout') {
            [System.IO.File]::WriteAllText((Join-Path $env:CODEX_HOME 'limits-read'), 'ready')
            [System.Threading.Thread]::Sleep(60000)
            exit 35
        }
        if ($scenario -eq 'oversize') { [Console]::WriteLine('x' * 66000); exit 36 }
        $startupDuringLimits = $scenario.StartsWith('startup-during-limits-')
        if ($startupDuringLimits) {
            # Receiving request 4 proves the startup wait has ended.
            [Console]::WriteLine('{"method":"account/updated","params":{"authMode":"chatgpt","planType":"pro"}}')
        }
        $owner = if ($scenario -eq 'wrong-limits-owner') { 'workspace-synthetic-b' } else { 'workspace-synthetic-a' }
        $proof = if ($scenario -eq 'no-owner-proof') { $null } else { $false }
        $shortDuration = if ($scenario -eq 'invalid-window') { 10080 } else { 300 }
        $bucket = @{
            limitId = 'codex'
            primary = @{ usedPercent = 27; windowDurationMins = $shortDuration; resetsAt = 1796304600 }
            secondary = @{ usedPercent = 55; windowDurationMins = 10080 }
        }
        if ($rpc) {
            if ($scenario -ne 'rpc-alone') {
                [Console]::WriteLine('{"method":"account/updated","params":{"authMode":"chatgpt","planType":"pro"}}')
            }
            [Console]::WriteLine('{"id":4,"error":{"code":-32000,"message":"c2264-private-rpc-detail"}}')
            while ($null -ne ($line = [Console]::ReadLine())) {
                $next = $line | ConvertFrom-Json
                Record $next
                $id = $next.id
                if ($next.method -ceq 'account/read') {
                    $u = if ($scenario -eq "rpc-user$id") { 'user-synthetic-b' } else { $user }
                    $w = if ($scenario -eq "rpc-workspace$id") { 'workspace-synthetic-b' } else { $workspace }
                    Account $id $u $w
                } elseif ($next.method -ceq 'account/rateLimits/read') {
                    if ($id -eq 8 -and $scenario -eq 'rpc-cancel') {
                        if (!$next.params.excludeResetCreditDetails -or $next.params.supportsLunaReserve -ne $false) { exit 46 }
                        [IO.File]::WriteAllText((Join-Path $env:CODEX_HOME 'retry-ready'), 'ready')
                        continue
                    }
                    if ($id -eq 8 -and $scenario -eq 'rpc-error8') {
                        [Console]::WriteLine('{"id":8,"error":{"code":-32000,"message":"c2264-private-rpc-detail"}}')
                        continue
                    }
                    $result = @{accountId = $owner; ordinaryUsageAllowed = $false; rateLimitsByLimitId = @{codex = $bucket}}
                    if ($id -eq 8 -and $scenario -eq 'rpc-owner8') { $result.accountId = 'workspace-synthetic-b' }
                    if ($id -eq 8 -and $scenario -eq 'rpc-proof8') { $result.Remove('ordinaryUsageAllowed') }
                    Reply $id $result
                } else { exit 45 }
            }
            exit 0
        }
        if ($startupDuringLimits) { $bucket.primary.usedPercent = 90 }
        Reply 4 @{
            accountId = $owner
            ordinaryUsageAllowed = $proof
            rateLimits = @{limitId = 'different-bucket'}
            rateLimitsByLimitId = @{ codex = $bucket }
        }
        $post = Request 'account/read' 5
        if ($post.params.refreshToken -ne $false) { exit 37 }
        $workspace = if ($scenario -in 'changed-workspace', 'startup-during-limits-crossed-workspace') { 'workspace-synthetic-b' } else { 'workspace-synthetic-a' }
        if ($scenario -eq 'startup-during-limits-crossed-user') { $user = 'user-synthetic-b' }
        Account 5 $user $workspace
        if ($scenario -in 'auth-update', 'startup-then-auth-update') {
            [Console]::WriteLine('{"method":"account/updated","params":{"authMode":"chatgpt","planType":"pro"}}')
        }
        $retry = [Console]::ReadLine()
        if ($null -ne $retry) {
            if ($scenario -ne 'startup-during-limits-unchanged') { exit 38 }
            $retry = $retry | ConvertFrom-Json
            if ($retry.method -cne 'account/read' -or $retry.id -ne 7 -or $retry.params.refreshToken -ne $false) { exit 41 }
            Account 7 $user $workspace
            $limits = Request 'account/rateLimits/read' 8
            if (!$limits.params.excludeResetCreditDetails -or $limits.params.supportsLunaReserve -ne $false) { exit 42 }
            $bucket.primary.usedPercent = 27
            Reply 8 @{ accountId = $owner; ordinaryUsageAllowed = $proof; rateLimitsByLimitId = @{ codex = $bucket } }
            $post = Request 'account/read' 9
            if ($post.params.refreshToken -ne $false) { exit 43 }
            Account 9 $user $workspace
            if ($null -ne [Console]::ReadLine()) { exit 44 }
        }
        """;
}
