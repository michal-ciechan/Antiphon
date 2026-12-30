using Antiphon.Agents.Pty;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Agents;

[Category("Unit")]
public class RunnerGrokAdapterReadyTests
{
    private static readonly string Ready = GrokStartupFixture.ReadyScreen();
    private const string Trust = "Do you trust the contents of this directory?\nYes, proceed  y\nNo, quit  n";
    private const string SignIn = "Approve in your browser to finish signing in.\nWaiting for approval...";
    private static readonly string Working = Ready.Replace(GrokStartupScreen.EnabledHint,
        "  Ctrl+c:cancel  │  Ctrl+;:queue", StringComparison.Ordinal);

    [Test]
    public async Task C2047_Working_at_deadline_stays_gated_until_positive_composer()
    {
        var client = new ScriptedClient(["initial frame", Working, Ready]);
        var clock = new PollGateClock();
        var directory = Directory.CreateTempSubdirectory("c2047-working-");
        try
        {
            await using var adapter = NewAdapter(client, max: 60000, settle: 50,
                captureDirectory: directory.FullName, time: clock);
            await adapter.StartAsync(Spec(), CancellationToken.None);
            var wait = adapter.WaitForReadyAsync(CancellationToken.None);

            await AdvanceStartup(wait, clock, 1, TimeSpan.FromSeconds(60));
            await AdvanceStartup(wait, clock, 2, TimeSpan.FromSeconds(10));
            await AdvanceStartup(wait, clock, 3, TimeSpan.FromMilliseconds(50));

            (await wait.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBeTrue("Working must permit later settled readiness");
            client.SnapshotReads.ShouldBe(4);
            client.Writes.ShouldBeEmpty();
            directory.GetFiles().ShouldBeEmpty();
        }
        finally { directory.Delete(true); }
    }

    [Test]
    public async Task C2047_Continuous_working_stops_at_the_ceiling()
    {
        var client = new ScriptedClient([Working]);
        var clock = new PollGateClock();
        var directory = Directory.CreateTempSubdirectory("c2047-ceiling-");
        var logger = new TestLogger();
        try
        {
            await using var adapter = NewAdapter(client, max: 60000,
                captureDirectory: directory.FullName, time: clock, logger: logger);
            await adapter.StartAsync(Spec(), CancellationToken.None);
            var wait = adapter.WaitForReadyAsync(CancellationToken.None);

            await AdvanceStartup(wait, clock, 1, TimeSpan.FromSeconds(60));
            for (var ordinal = 2; ordinal <= 5; ordinal++)
                await AdvanceStartup(wait, clock, ordinal, TimeSpan.FromSeconds(30));

            await AssertStartupEnded(wait, clock, 6, "Working must stop at the ceiling");
            (await wait.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBeFalse();
            client.SnapshotReads.ShouldBe(6);
            client.Writes.ShouldBeEmpty();
            var capture = File.ReadAllText(directory.GetFiles().Single().FullName);
            capture.ShouldContain("outcome: Deadline");
            capture.ShouldContain("lastScreenReason: Working");
            capture.ShouldContain("elapsedMs: 180000");
            capture.ShouldContain("workingCeilingMs: 180000");
            logger.Messages.Single().ShouldContain("workingCeilingMs=180000");
        }
        finally { directory.Delete(true); }
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task C2047_Unknown_retries_only_if_mcp_was_seen(bool mcpSeen)
    {
        // Only the first frame carries the banner. The deadline frame is Unknown in both cases.
        var client = new ScriptedClient([mcpSeen ? "MCP (one)" : "preparing", "unknown at deadline", Ready]);
        var clock = new PollGateClock();
        var directory = Directory.CreateTempSubdirectory("c2047-retry-");
        try
        {
            await using var adapter = NewAdapter(client, max: 60000, settle: 50,
                captureDirectory: directory.FullName, time: clock);
            await adapter.StartAsync(Spec(), CancellationToken.None);
            var wait = adapter.WaitForReadyAsync(CancellationToken.None);

            await AdvanceStartup(wait, clock, 1, TimeSpan.FromSeconds(60));
            if (mcpSeen)
            {
                await AdvanceStartup(wait, clock, 2, TimeSpan.FromSeconds(10));
                await AdvanceStartup(wait, clock, 3, TimeSpan.FromMilliseconds(50));
            }
            else
                await AssertStartupEnded(wait, clock, 2, "Unknown without MCP must stop at the first deadline");

            (await wait.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBe(mcpSeen);
            client.SnapshotReads.ShouldBe(mcpSeen ? 4 : 2);
            client.StartCalls.ShouldBe(1);
            client.Writes.ShouldBeEmpty();
            if (mcpSeen)
                directory.GetFiles().ShouldBeEmpty();
            else
            {
                var capture = File.ReadAllText(directory.GetFiles().Single().FullName);
                capture.ShouldContain("elapsedMs: 60000");
                capture.ShouldNotContain("firstWindow");
            }
        }
        finally { directory.Delete(true); }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C2047_Retry_exhaustion_captures_both_windows_without_input(bool trustDuringRetry)
    {
        const string firstFrame = "MCP (one) FIRST_WINDOW_FRAME";
        var secondFrame = trustDuringRetry ? Trust : "MCP (one) SECOND_WINDOW_FRAME";
        var client = new ScriptedClient([firstFrame, firstFrame, secondFrame]);
        var clock = new PollGateClock();
        var directory = Directory.CreateTempSubdirectory("c2047-retry-end-");
        var logger = new TestLogger();
        try
        {
            await using var adapter = NewAdapter(client, max: 60000,
                captureDirectory: directory.FullName, time: clock, logger: logger);
            await adapter.StartAsync(Spec(), CancellationToken.None);
            var wait = adapter.WaitForReadyAsync(CancellationToken.None);

            await AdvanceStartup(wait, clock, 1, TimeSpan.FromSeconds(60));
            await AdvanceStartup(wait, clock, 2, TimeSpan.FromSeconds(10));
            await AdvanceStartup(wait, clock, 3, TimeSpan.FromSeconds(50));

            await AssertStartupEnded(wait, clock, 4, "the second window must stop at its deadline");
            (await wait.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBeFalse();
            client.SnapshotReads.ShouldBe(4);
            client.StartCalls.ShouldBe(1);
            client.Writes.ShouldBeEmpty();
            var capture = File.ReadAllText(directory.GetFiles().Single().FullName);
            capture.ShouldContain("outcome: Deadline");
            capture.ShouldContain($"lastScreenReason: {(trustDuringRetry ? "Trust" : "Unknown")}");
            capture.ShouldContain("elapsedMs: 120000");
            capture.ShouldContain("firstWindowElapsedMs: 60000");
            capture.ShouldContain("secondWindowElapsedMs: 60000");
            capture.ShouldContain("FIRST_WINDOW_FRAME");
            capture.ShouldContain(trustDuringRetry ? "Yes, proceed" : "SECOND_WINDOW_FRAME");
            var warning = logger.Messages.Single();
            warning.ShouldContain("firstWindowElapsedMs=60000");
            warning.ShouldContain("secondWindowElapsedMs=60000");
            warning.ShouldNotContain("FIRST_WINDOW_FRAME");
            warning.ShouldNotContain("SECOND_WINDOW_FRAME");
        }
        finally { directory.Delete(true); }
    }

    private static async Task AdvanceStartup(Task<bool> wait, PollGateClock clock,
        int ordinal, TimeSpan advance)
    {
        var poll = clock.PollInstalled(ordinal);
        var next = await Task.WhenAny(wait, poll).WaitAsync(TimeSpan.FromSeconds(5));
        next.ShouldBe(poll, $"startup must stay gated before poll {ordinal}");
        clock.Advance(advance);
    }

    private static async Task AssertStartupEnded(Task<bool> wait, PollGateClock clock,
        int nextPollOrdinal, string expectation)
    {
        var next = await Task.WhenAny(wait, clock.PollInstalled(nextPollOrdinal))
            .WaitAsync(TimeSpan.FromSeconds(5));
        next.ShouldBe(wait, expectation);
    }

    [Test]
    [Arguments(80, 24)]
    [Arguments(100, 30)]
    [Arguments(160, 50)]
    [Arguments(200, 60)]
    public async Task Captured_nondefault_size_reaches_ready_without_input(int cols, int rows)
    {
        var clock = new JumpClock();
        var client = new ScriptedClient([GrokStartupSizeFixture.Screen(cols, rows)],
            onSnapshot: count => { if (count == 3) clock.Advance(TimeSpan.FromSeconds(6)); });
        await using var adapter = NewAdapter(client, max: 5000, settle: 0, time: clock);
        await adapter.StartAsync(Spec() with { Cols = cols, Rows = rows }, CancellationToken.None);
        (await adapter.WaitForReadyAsync(CancellationToken.None)).ShouldBeTrue($"native-adapter:{cols}x{rows}");
        client.SnapshotReads.ShouldBe(2);
        client.BufferReads.ShouldBe(0);
        client.Writes.ShouldBeEmpty();
    }

    [Test]
    [Arguments("1.0.40")]
    [Arguments("1.0.41")]
    public async Task Captured_linux_frame_reaches_ready_without_startup_input(string version)
    {
        var client = new ScriptedClient([GrokLinuxStartupFixture.Screen(version)]);
        await using var adapter = NewAdapter(client, max: 5000, settle: 60);
        await adapter.StartAsync(Spec(), CancellationToken.None);
        (await adapter.WaitForReadyAsync(CancellationToken.None)).ShouldBeTrue();
        client.SnapshotReads.ShouldBeGreaterThanOrEqualTo(2);
        client.BufferReads.ShouldBe(0);
        client.Writes.ShouldBeEmpty();
    }

    [Test]
    public async Task Spinner_sequence_advance_does_not_prevent_positive_ready()
    {
        using var document = GrokStartupFixture.Read();
        var idle = GrokStartupFixture.Capture(document, "idle-");
        var animated = idle.GetProperty("checkpoints").EnumerateArray()
            .Where(x => x.GetProperty("expectedReason").GetString() == "Ready")
            .Select(x => x.GetProperty("screen").GetString()!).ToArray();
        var client = new ScriptedClient(animated, loop: true);
        await using var adapter = NewAdapter(client, max: 5000, settle: 60);
        await adapter.StartAsync(Spec(), CancellationToken.None);
        var ready = await adapter.WaitForReadyAsync(CancellationToken.None);
        ready.ShouldBeTrue("ready must survive every advancing spinner frame");
        client.SnapshotReads.ShouldBeGreaterThanOrEqualTo(2);
        client.BufferReads.ShouldBe(0);
        client.Writes.ShouldBeEmpty();
        // With zero settlement there are exactly two completed observations. A
        // second DTO fetch inside either decision violates snapshot coherence.
        var coherent = new ScriptedClient([Ready]);
        await using var coherentAdapter = NewAdapter(coherent, max: 5000, settle: 0);
        await coherentAdapter.StartAsync(Spec(), CancellationToken.None);
        (await coherentAdapter.WaitForReadyAsync(CancellationToken.None)).ShouldBeTrue();
        coherent.SnapshotReads.ShouldBe(2, "snapshotReads must equal completedDecisions");
        coherent.BufferReads.ShouldBe(0);
    }

    /// <summary>
    /// GitHub #187: a resumed conversation in a Herdr-sized pane, with its history above the composer, never
    /// satisfies the first-launch wait but satisfies the resumed-conversation wait without typing anything.
    /// </summary>
    [Test]
    public async Task Gh187_resumed_conversation_is_ready_for_the_resumed_wait_only()
    {
        var resumed = string.Join('\n', GrokLinuxStartupReadinessTests.ResumedRows(29));

        var firstClient = new ScriptedClient([resumed]);
        await using var first = NewAdapter(firstClient, max: 300, settle: 0);
        await first.StartAsync(Spec(), CancellationToken.None);
        (await first.WaitForReadyAsync(CancellationToken.None)).ShouldBeFalse();

        var client = new ScriptedClient([resumed]);
        await using var adapter = NewAdapter(client, max: 5000, settle: 60);
        await adapter.StartAsync(Spec(), CancellationToken.None);
        (await adapter.WaitForResumedReadyAsync(CancellationToken.None)).ShouldBeTrue();
        client.SnapshotReads.ShouldBeGreaterThanOrEqualTo(2);
        client.Writes.ShouldBeEmpty();
    }

    /// <summary>GitHub #187: the resumed wait still fails on a pane that never paints a composer, and still blocks on sign-in.</summary>
    [Test]
    public async Task Gh187_resumed_wait_fails_without_a_composer_and_blocks_on_sign_in()
    {
        var echo = new ScriptedClient(["PS /w> & '/tmp/grok.launch.ps1'"]);
        await using var noComposer = NewAdapter(echo, max: 300, settle: 0);
        await noComposer.StartAsync(Spec(), CancellationToken.None);
        (await noComposer.WaitForResumedReadyAsync(CancellationToken.None)).ShouldBeFalse();
        noComposer.LaunchBlock.ShouldBeNull();
        echo.Writes.ShouldBeEmpty();

        var signIn = new ScriptedClient([SignIn]);
        await using var blocked = NewAdapter(signIn);
        await blocked.StartAsync(Spec(), CancellationToken.None);
        (await blocked.WaitForResumedReadyAsync(CancellationToken.None)).ShouldBeFalse();
        blocked.LaunchBlock!.Kind.ShouldBe(AgentLaunchBlockKind.ProviderSignInRequired);
        signIn.Writes.ShouldBeEmpty();
    }

    [Test]
    public async Task Animated_sign_in_blocks_without_input_and_sets_launch_block()
    {
        var client = new ScriptedClient([SignIn + "\n" + Trust]);
        await using var adapter = NewAdapter(client);
        await adapter.StartAsync(Spec(), CancellationToken.None);
        (await adapter.WaitForReadyAsync(CancellationToken.None)).ShouldBeFalse();
        adapter.LaunchBlock!.Kind.ShouldBe(AgentLaunchBlockKind.ProviderSignInRequired);
        adapter.LaunchBlock.Reason.ShouldContain("grok login");
        client.Writes.ShouldBeEmpty();
        client.SnapshotReads.ShouldBe(1);
    }

    [Test]
    public async Task Current_trust_is_answered_once_before_positive_ready()
    {
        var client = new ScriptedClient([Trust, Trust, Ready, Ready], raw: Trust);
        await using var adapter = NewAdapter(client, max: 10000, settle: 50, trust: 5000);
        await adapter.StartAsync(Spec(), CancellationToken.None);
        (await adapter.WaitForReadyAsync(CancellationToken.None)).ShouldBeTrue();
        client.Writes.ShouldBe(["y"]);
        var stale = new ScriptedClient([Ready], raw: Trust);
        await using var staleAdapter = NewAdapter(stale, max: 5000, settle: 50);
        await staleAdapter.StartAsync(Spec(), CancellationToken.None);
        (await staleAdapter.WaitForReadyAsync(CancellationToken.None)).ShouldBeTrue();
        stale.Writes.ShouldBeEmpty();
        var questionOnly = new ScriptedClient(["Do you trust the contents of this directory?"]);
        await using var questionAdapter = NewAdapter(questionOnly, max: 5000);
        await questionAdapter.StartAsync(Spec(), CancellationToken.None);
        (await questionAdapter.WaitForReadyAsync(CancellationToken.None)).ShouldBeFalse();
        questionOnly.Writes.ShouldBeEmpty();
    }

    [Test]
    public async Task Post_trust_blank_or_sign_in_is_not_ready()
    {
        var blank = new ScriptedClient([Trust, ""]);
        await using var adapter = NewAdapter(blank, max: 5000, trust: 0);
        await adapter.StartAsync(Spec(), CancellationToken.None);
        (await adapter.WaitForReadyAsync(CancellationToken.None)).ShouldBeFalse();
        blank.Writes.ShouldBe(["y"]);
        var signin = new ScriptedClient([Trust, SignIn]);
        await using var second = NewAdapter(signin, max: 10000, trust: 3000);
        await second.StartAsync(Spec(), CancellationToken.None);
        (await second.WaitForReadyAsync(CancellationToken.None)).ShouldBeFalse();
        second.LaunchBlock!.Kind.ShouldBe(AgentLaunchBlockKind.ProviderSignInRequired);
        signin.Writes.ShouldBe(["y"]);
        var trustClock = new PollGateClock();
        var trustStarted = trustClock.GetTimestamp();
        var trustReads = 0;
        var lateTrustRead = new TaskCompletionSource<GrokStartupSnapshot?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        GrokStartupReason? trustOutcome = null;
        var trustReady = GrokReadyWait.WaitAsync(_ =>
            {
                if (++trustReads == 1)
                    return Task.FromResult<GrokStartupSnapshot?>(new(Trust, Trust, 1, DateTime.UtcNow));
                return lateTrustRead.Task;
            },
            new GrokReadyWaitOptions { MaxWait = TimeSpan.FromSeconds(5),
                TrustSettle = TimeSpan.FromMilliseconds(500), PollInterval = TimeSpan.FromMilliseconds(1),
                TimeProvider = trustClock,
                OnFailure = failure => trustOutcome = failure.Outcome },
            (_, _) => Task.CompletedTask);
        await trustClock.PollInstalled(1).WaitAsync(TimeSpan.FromSeconds(5));
        var heldReadTimer = trustClock.NextTimerInstalled();
        trustClock.Advance(TimeSpan.FromMilliseconds(1));
        var trustTimeout = await TimerRegistered(heldReadTimer, "PC-24 held trust read");
        trustClock.Advance(trustTimeout);
        lateTrustRead.TrySetResult(new GrokStartupSnapshot(Ready, "", 2, DateTime.UtcNow));
        var trustCompletion = await trustReady.WaitAsync(TimeSpan.FromSeconds(5));
        var trustCompletionElapsed = trustClock.GetElapsedTime(trustStarted);
        trustCompletionElapsed.ShouldBeLessThanOrEqualTo(TimeSpan.FromMilliseconds(500),
            "trustCompletionElapsed");
        trustOutcome.ShouldBe(GrokStartupReason.Trust, "trustExpiryOutcome");
        trustCompletion.ShouldBeFalse();
    }

    [Test]
    public async Task Late_poll_after_trust_still_records_sign_in_block()
    {
        await AssertLateSignIn(TimeSpan.FromMilliseconds(3000), "launchBlockAfterLateTrustPoll");
        await AssertLateSignIn(TimeSpan.FromMilliseconds(10000), "launchBlockAfterLateDeadlinePoll");
    }

    private static async Task AssertLateSignIn(TimeSpan lateWake, string label)
    {
        var clock = new PollGateClock();
        var signin = new ScriptedClient([Trust, SignIn]);
        await using var adapter = NewAdapter(signin, max: 10000, trust: 3000, time: clock);
        await adapter.StartAsync(Spec(), CancellationToken.None);
        var wait = adapter.WaitForReadyAsync(CancellationToken.None);
        await TimerInstalled(clock.PollInstalled(1), label);
        clock.Advance(lateWake);
        (await wait.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBeFalse(label);
        adapter.LaunchBlock.ShouldNotBeNull(label);
        adapter.LaunchBlock!.Kind.ShouldBe(AgentLaunchBlockKind.ProviderSignInRequired);
        signin.Writes.ShouldBe(["y"]);
        signin.SnapshotReads.ShouldBe(2, label);
    }

    [Test]
    public async Task Expired_trust_budget_cancels_pending_read()
    {
        await AssertPendingReadCancelled(
            TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(500),
            new GrokStartupSnapshot(Trust, Trust, 1, DateTime.UtcNow), answerTrust: true,
            GrokStartupReason.Trust, "pendingTrustReadCancelled");
    }

    [Test]
    public void Expired_budget_observes_fault_between_status_checks()
    {
        var unobserved = 0;
        void OnUnobserved(object? _, UnobservedTaskExceptionEventArgs args)
        {
            if (!args.Exception.Flatten().InnerExceptions.OfType<UnobservedSnapshotException>().Any())
                return;
            Interlocked.Increment(ref unobserved);
            args.SetObserved();
        }

        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            var (ready, outcome) = FaultBetweenStatusChecks();
            ready.ShouldBeFalse("faultedSnapshotReady");
            outcome.ShouldBe(GrokStartupReason.SnapshotFailure, "faultedSnapshotOutcome");
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            unobserved.ShouldBe(0, "unobservedSnapshotFault");
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
            GrokReadyWait.SnapshotFaultGate.Value = null;
        }
    }

    private static (bool Ready, GrokStartupReason? Outcome) FaultBetweenStatusChecks()
    {
        var pending = new TaskCompletionSource<GrokStartupSnapshot?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var marker = new UnobservedSnapshotException();
        GrokReadyWait.SnapshotFaultGate.Value = task =>
        {
            if (ReferenceEquals(task, pending.Task))
                pending.TrySetException(marker);
        };
        GrokStartupReason? outcome = null;
        var ready = GrokReadyWait.WaitAsync(
            _ => pending.Task,
            new GrokReadyWaitOptions
            {
                MaxWait = TimeSpan.FromMilliseconds(1),
                Settle = TimeSpan.Zero,
                TrustSettle = TimeSpan.Zero,
                PollInterval = TimeSpan.FromMilliseconds(1),
                TimeProvider = new AlreadyExpiredClock(),
                OnFailure = failure => outcome = failure.Outcome,
            }).GetAwaiter().GetResult();
        GrokReadyWait.SnapshotFaultGate.Value = null;
        return (ready, outcome);
    }

    private sealed class UnobservedSnapshotException()
        : InvalidOperationException("CARD-0988-unobserved-snapshot");

    private sealed class AlreadyExpiredClock : TimeProvider
    {
        private long _origin;
        private int _calls;

        public override long TimestampFrequency => Stopwatch.Frequency;

        public override long GetTimestamp()
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                _origin = Stopwatch.GetTimestamp();
                return _origin;
            }

            return _origin + Stopwatch.Frequency;
        }
    }

    [Test]
    public async Task Expired_outer_deadline_cancels_pending_read()
    {
        await AssertPendingReadCancelled(
            TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(15), TimeSpan.FromMilliseconds(500),
            new GrokStartupSnapshot("not-ready", "", 1, DateTime.UtcNow), answerTrust: false,
            GrokStartupReason.Deadline, "pendingDeadlineReadCancelled");
    }

    private static async Task AssertPendingReadCancelled(
        TimeSpan maxWait, TimeSpan trustSettle, TimeSpan lateWake, GrokStartupSnapshot first,
        bool answerTrust, GrokStartupReason expected, string label)
    {
        var clock = new PollGateClock();
        var pending = new TaskCompletionSource<GrokStartupSnapshot?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var sawCancel = false;
        GrokStartupReason? outcome = null;
        var wait = GrokReadyWait.WaitAsync(token =>
            {
                if (++reads == 1)
                    return Task.FromResult<GrokStartupSnapshot?>(first);
                token.Register(() =>
                {
                    sawCancel = token.IsCancellationRequested;
                    observed.TrySetResult();
                    pending.TrySetCanceled(token);
                });
                return pending.Task;
            },
            new GrokReadyWaitOptions
            {
                MaxWait = maxWait,
                TrustSettle = trustSettle,
                Settle = TimeSpan.Zero,
                PollInterval = TimeSpan.FromMilliseconds(1),
                TimeProvider = clock,
                OnFailure = failure => outcome = failure.Outcome,
            },
            answerTrust ? (_, _) => Task.CompletedTask : null);

        await TimerInstalled(clock.PollInstalled(1), label);
        clock.Advance(lateWake);
        var ready = await wait.WaitAsync(TimeSpan.FromSeconds(5));
        ready.ShouldBeFalse(label);
        reads.ShouldBe(2, label);
        outcome.ShouldBe(expected, label);
        sawCancel.ShouldBeTrue(label);
        observed.Task.IsCompleted.ShouldBeTrue(label);
        pending.Task.IsCanceled.ShouldBeTrue(label);
    }

    [Test]
    public async Task One_deadline_covers_reads_trust_and_minimum_age()
    {
        var frame = new GrokStartupSnapshot(Ready, "historical", 1, DateTime.UtcNow);
        var clock = new JumpClock();
        var lateReads = 0;
        var late = await GrokReadyWait.WaitAsync(async _ =>
        {
            if (++lateReads == 2)
            {
                await Task.Yield();
                clock.Advance(TimeSpan.FromSeconds(6));
            }
            return frame;
        }, new GrokReadyWaitOptions { MaxWait = TimeSpan.FromSeconds(5),
            Settle = TimeSpan.Zero, PollInterval = TimeSpan.FromMilliseconds(5), TimeProvider = clock });
        lateReads.ShouldBe(2);
        late.ShouldBeFalse("lateReadReady");
        var hung = new TaskCompletionSource<GrokStartupSnapshot?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var boundClock = new PollGateClock();
        var boundStarted = boundClock.GetTimestamp();
        var boundedTimer = boundClock.NextTimerInstalled();
        var bounded = GrokReadyWait.WaitAsync(_ => hung.Task,
            new GrokReadyWaitOptions { MaxWait = TimeSpan.FromSeconds(5), TimeProvider = boundClock });
        // Bounded registers its read timer synchronously. The direct-await mutant
        // does not: force its held read to finish beyond the deadline instead.
        boundClock.Advance(boundedTimer.IsCompleted
            ? TimeSpan.FromSeconds(5) : TimeSpan.FromMilliseconds(5001));
        hung.TrySetResult(frame);
        var boundedResult = await bounded.WaitAsync(TimeSpan.FromSeconds(5));
        var completionElapsed = boundClock.GetElapsedTime(boundStarted);
        boundedResult.ShouldBeFalse();
        completionElapsed.ShouldBeLessThanOrEqualTo(TimeSpan.FromSeconds(5), "completionElapsed");
        (await GrokReadyWait.WaitAsync(_ => Task.FromResult<GrokStartupSnapshot?>(frame),
            new GrokReadyWaitOptions { MaxWait = TimeSpan.Zero })).ShouldBeFalse();
        var minimumClock = new PollGateClock();
        var minimumWait = GrokReadyWait.WaitAsync(
            _ => Task.FromResult<GrokStartupSnapshot?>(frame),
            new GrokReadyWaitOptions { MaxWait = TimeSpan.FromSeconds(5),
                MinimumAgeRemaining = TimeSpan.FromSeconds(10), PollInterval = TimeSpan.FromMilliseconds(1),
                Settle = TimeSpan.Zero, TimeProvider = minimumClock });
        await TimerInstalled(minimumClock.PollInstalled(1), "minimum-age first poll");
        minimumClock.Advance(TimeSpan.FromMilliseconds(1));
        var minimumNext = await TimerInstalled(
            Task.WhenAny(minimumWait, minimumClock.PollInstalled(2)), "minimum-age second poll");
        if (minimumNext != minimumWait) minimumClock.Advance(TimeSpan.FromSeconds(5));
        var readyBeforeMinimumAge = await minimumWait.WaitAsync(TimeSpan.FromSeconds(5));
        readyBeforeMinimumAge.ShouldBeFalse("readyBeforeMinimumAge");
        var trustClock = new PollGateClock();
        var trustBudgetStarted = trustClock.GetTimestamp();
        var trustReads = 0;
        var trustLateRead = new TaskCompletionSource<GrokStartupSnapshot?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var trustBudgetWait = GrokReadyWait.WaitAsync(_ =>
        {
            if (++trustReads == 1)
                return Task.FromResult<GrokStartupSnapshot?>(new(Trust, "", 1, DateTime.UtcNow));
            return trustLateRead.Task;
        }, new GrokReadyWaitOptions { MaxWait = TimeSpan.FromSeconds(5),
            Settle = TimeSpan.Zero, TrustSettle = TimeSpan.Zero,
            PollInterval = TimeSpan.FromMilliseconds(1), TimeProvider = trustClock },
            (_, _) => { trustClock.Advance(TimeSpan.FromSeconds(4)); return Task.CompletedTask; });
        await trustClock.PollInstalled(1).WaitAsync(TimeSpan.FromSeconds(5));
        var trustBudgetTimer = trustClock.NextTimerInstalled();
        trustClock.Advance(TimeSpan.FromMilliseconds(1));
        var budgetTimeout = await TimerRegistered(trustBudgetTimer, "PC-29 held trust read");
        trustClock.Advance(budgetTimeout);
        trustLateRead.TrySetResult(frame);
        var trustBudgetReady = await trustBudgetWait.WaitAsync(TimeSpan.FromSeconds(5));
        var trustBudgetElapsed = trustClock.GetElapsedTime(trustBudgetStarted);
        trustBudgetElapsed.ShouldBeLessThan(
            TimeSpan.FromMilliseconds(5500), "trustCompletionElapsed inside originalMax");
        trustBudgetReady.ShouldBeFalse("trustCompletionElapsed must stay inside originalMax");
    }

    [Test]
    public async Task Floor_modal_invalidates_stale_positive_at_minimum_age()
    {
        var floorClock = new PollGateClock();
        var floorReads = 0;
        var floorWait = GrokReadyWait.WaitAsync(_ =>
        {
            floorReads++;
            if (floorReads == 3) floorClock.Advance(TimeSpan.FromMilliseconds(80));
            return Task.FromResult<GrokStartupSnapshot?>(new(
                floorReads < 3 ? Ready : SignIn, "", floorReads, DateTime.UtcNow));
        }, new GrokReadyWaitOptions { MaxWait = TimeSpan.FromSeconds(5),
            MinimumAgeRemaining = TimeSpan.FromMilliseconds(80), Settle = TimeSpan.Zero,
            PollInterval = TimeSpan.FromMilliseconds(1), TimeProvider = floorClock });
        // Advance only after each poll timer exists. If readiness instead
        // sleeps to the floor after the second positive observation, release
        // that timer so the stale-positive result reaches the named assertion.
        await TimerInstalled(floorClock.PollInstalled(1), "floor first poll");
        floorClock.Advance(TimeSpan.FromMilliseconds(1));
        var secondPoll = floorClock.PollInstalled(2);
        var next = await TimerInstalled(
            Task.WhenAny(floorWait, secondPoll, floorClock.FloorSleepInstalled),
            "floor second poll or floor sleep");
        if (next == floorWait)
        {
            (await floorWait).ShouldBeFalse("readyWithFloorModal");
            return;
        }
        floorClock.Advance(next == secondPoll
            ? TimeSpan.FromMilliseconds(1) : TimeSpan.FromMilliseconds(80));
        var floor = await floorWait.WaitAsync(TimeSpan.FromSeconds(5));
        floor.ShouldBeFalse("readyWithFloorModal");
        floorReads.ShouldBeGreaterThanOrEqualTo(3);
    }

    [Test]
    public async Task Utc_jump_does_not_advance_monotonic_settle()
    {
        var frame = new GrokStartupSnapshot(Ready, "", 1, DateTime.UtcNow);
        var utcClock = new UtcJumpClock();
        var utcReads = 0;
        var wait = GrokReadyWait.WaitAsync(_ =>
        {
            utcReads++;
            return Task.FromResult<GrokStartupSnapshot?>(frame);
        }, new GrokReadyWaitOptions { MaxWait = TimeSpan.FromSeconds(5),
            Settle = TimeSpan.FromSeconds(2), PollInterval = TimeSpan.FromMilliseconds(5),
            TimeProvider = utcClock });
        await TimerInstalled(utcClock.FirstPollInstalled, "UTC first poll");
        utcClock.AdvanceUtc(TimeSpan.FromSeconds(3));
        var nextPoll = utcClock.NextPollInstalled();
        utcClock.Advance(TimeSpan.FromMilliseconds(5));
        await TimerInstalled(Task.WhenAny(wait, nextPoll), "UTC second poll");
        utcReads.ShouldBeGreaterThanOrEqualTo(2);
        wait.IsCompleted.ShouldBeFalse("readyAfterUtcJumpWithoutElapsed");
        for (var tick = 0; tick < 400 && !wait.IsCompleted; tick++)
        {
            nextPoll = utcClock.NextPollInstalled();
            utcClock.Advance(TimeSpan.FromMilliseconds(5));
            await TimerInstalled(Task.WhenAny(wait, nextPoll), "UTC subsequent poll");
        }
        (await wait.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBeTrue();
    }

    [Test]
    public async Task Exit_and_cancellation_stop_without_input()
    {
        var reads = 0;
        (await GrokReadyWait.WaitAsync(_ => { reads++; return Task.FromResult<GrokStartupSnapshot?>(null); },
            new GrokReadyWaitOptions(), isExited: () => true)).ShouldBeFalse();
        reads.ShouldBe(0);
        var exitReads = 0;
        var exited = false;
        var exitedReady = await GrokReadyWait.WaitAsync(_ =>
        {
            exitReads++;
            if (exitReads == 2) exited = true;
            return Task.FromResult<GrokStartupSnapshot?>(new(Ready, "", exitReads, DateTime.UtcNow));
        }, new GrokReadyWaitOptions { MaxWait = TimeSpan.FromSeconds(5), Settle = TimeSpan.Zero,
            PollInterval = TimeSpan.FromMilliseconds(5) }, isExited: () => exited);
        exitReads.ShouldBe(2);
        exitedReady.ShouldBeFalse("exitedReady");
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => GrokReadyWait.WaitAsync(
            _ => Task.FromResult<GrokStartupSnapshot?>(null), new GrokReadyWaitOptions(), ct: cancel.Token));
    }

    [Test]
    public async Task Cancellation_during_held_read_escapes_without_more_io()
    {
        using var cancel = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var writes = 0;
        var wait = GrokReadyWait.WaitAsync(async token =>
        {
            reads++;
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new GrokStartupSnapshot(Ready, "", reads, DateTime.UtcNow);
        }, new GrokReadyWaitOptions { MaxWait = TimeSpan.FromSeconds(5) },
            (_, _) => { writes++; return Task.CompletedTask; }, ct: cancel.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancel.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => wait.WaitAsync(TimeSpan.FromSeconds(5)));
        reads.ShouldBe(1);
        writes.ShouldBe(0);
    }

    [Test]
    public async Task Cancellation_during_pending_poll_escapes_without_more_io()
    {
        using var cancel = new CancellationTokenSource();
        var clock = new FakeTimeProvider();
        var reads = 0;
        var writes = 0;
        var wait = GrokReadyWait.WaitAsync(_ =>
        {
            reads++;
            return Task.FromResult<GrokStartupSnapshot?>(new(Ready, "", reads, DateTime.UtcNow));
        }, new GrokReadyWaitOptions { MaxWait = TimeSpan.FromSeconds(5),
            Settle = TimeSpan.FromSeconds(1), PollInterval = TimeSpan.FromMilliseconds(50),
            TimeProvider = clock },
            (_, _) => { writes++; return Task.CompletedTask; }, ct: cancel.Token);
        reads.ShouldBe(1);
        cancel.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => wait.WaitAsync(TimeSpan.FromSeconds(5)));
        reads.ShouldBe(1);
        writes.ShouldBe(0);
    }

    [Test]
    public async Task Cancellation_during_held_trust_write_escapes_without_more_io()
    {
        using var cancel = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var writes = 0;
        var wait = GrokReadyWait.WaitAsync(_ =>
        {
            reads++;
            return Task.FromResult<GrokStartupSnapshot?>(new(Trust, Trust, reads, DateTime.UtcNow));
        }, new GrokReadyWaitOptions { MaxWait = TimeSpan.FromSeconds(5) },
            async (_, token) =>
            {
                writes++;
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }, ct: cancel.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancel.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => wait.WaitAsync(TimeSpan.FromSeconds(5)));
        reads.ShouldBe(1);
        writes.ShouldBe(1);
    }

    [Test]
    public async Task Timeout_captures_last_frame_and_io_failure_preserves_failure()
    {
        var root = Path.Combine(Path.GetTempPath(), "c778-v12-" + Guid.NewGuid().ToString("N"));
        try
        {
            const string sentinel = "C778_PRIVATE_SCREEN_SENTINEL";
            var logger = new TestLogger();
            var deadlineClock = new PollGateClock();
            var client = new ScriptedClient(["Starting session… " + sentinel,
                "Second startup frame " + sentinel],
                onSnapshot: count => { if (count == 2) deadlineClock.Advance(TimeSpan.FromSeconds(6)); });
            await using var adapter = NewAdapter(client, max: 5000, captureDirectory: root,
                logger: logger, time: deadlineClock);
            await adapter.StartAsync(Spec(), CancellationToken.None);
            var deadlineWait = adapter.WaitForReadyAsync(CancellationToken.None);
            await deadlineClock.PollInstalled(1).WaitAsync(TimeSpan.FromSeconds(5));
            deadlineClock.Advance(TimeSpan.FromMilliseconds(50));
            (await deadlineWait.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBeFalse();
            var file = Directory.GetFiles(root, "grok-startup-*.txt").Single();
            var content = File.ReadAllText(file);
            content.ShouldContain("outcome: Deadline");
            content.ShouldContain("frameSequence: 2");
            client.SnapshotReads.ShouldBe(2, "readsAfterFailureDecision");
            client.BufferReads.ShouldBe(0);
            logger.Messages.ShouldHaveSingleItem();
            string.Join("\n", logger.Messages).ShouldNotContain(sentinel,
                customMessage: "logSecretSentinel");
            var blockedPath = Path.Combine(root, "not-a-directory-" + sentinel);
            File.WriteAllText(blockedPath, "sentinel");
            var badClock = new PollGateClock();
            var bad = new ScriptedClient([sentinel],
                onSnapshot: _ => badClock.Advance(TimeSpan.FromSeconds(6)));
            await using var second = NewAdapter(bad, max: 5000, captureDirectory: blockedPath,
                logger: logger, time: badClock);
            await second.StartAsync(Spec(), CancellationToken.None);
            (await second.WaitForReadyAsync(CancellationToken.None)).ShouldBeFalse();
            logger.Messages.Count.ShouldBe(2);
            string.Join("\n", logger.Messages).ShouldNotContain(sentinel,
                customMessage: "logSecretSentinel");
            var lastFrameRoot = Path.Combine(root, "last-frame");
            var lastFrameClock = new JumpClock();
            var lastFrameClient = new ScriptedClient(["first observed frame", "extra forbidden read"],
                onSnapshot: count => { if (count == 1) lastFrameClock.Advance(TimeSpan.FromSeconds(6)); });
            await using var lastFrameAdapter = NewAdapter(lastFrameClient, max: 5000,
                captureDirectory: lastFrameRoot, time: lastFrameClock);
            await lastFrameAdapter.StartAsync(Spec(), CancellationToken.None);
            (await lastFrameAdapter.WaitForReadyAsync(CancellationToken.None)).ShouldBeFalse();
            var lastCapture = File.ReadAllText(Directory.GetFiles(lastFrameRoot,
                "grok-startup-*.txt").Single());
            lastFrameClient.SnapshotReads.ShouldBe(1, "readsAfterFailureDecision");
            lastCapture.ShouldContain("frameSequence: 1");
            var failureClock = new PollGateClock();
            var failureReads = 0;
            GrokStartupReason? failureOutcome = null;
            // One in-budget fault is retried immediately, so every read throws.
            var snapshotFailureWait = GrokReadyWait.WaitAsync(_ =>
            {
                failureReads++;
                return Task.FromException<GrokStartupSnapshot?>(
                    new IOException("snapshot failure sentinel"));
            }, new GrokReadyWaitOptions { MaxWait = TimeSpan.FromSeconds(5),
                Settle = TimeSpan.Zero, PollInterval = TimeSpan.FromMilliseconds(1),
                TimeProvider = failureClock,
                OnFailure = failure => failureOutcome = failure.Outcome });
            var failureRaced = await Task.WhenAny(snapshotFailureWait, failureClock.PollInstalled(1))
                .WaitAsync(TimeSpan.FromSeconds(5));
            if (failureRaced != snapshotFailureWait)
                failureClock.Advance(TimeSpan.FromSeconds(5));
            var snapshotFailureReady = await snapshotFailureWait.WaitAsync(TimeSpan.FromSeconds(5));
            failureReads.ShouldBe(2, "snapshotFailureReads");
            failureOutcome.ShouldBe(GrokStartupReason.SnapshotFailure, "snapshotFailureOutcome");
            snapshotFailureReady.ShouldBeFalse("snapshotFailureReady");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    // CARD-2400 S4. One snapshot fault inside the deadline still reaches Ready.
    // The poll is not awaited first.
    [Test]
    public async Task C2400_One_snapshot_fault_still_reaches_Ready()
    {
        var clock = new PollGateClock();
        var logger = new TestLogger();
        var client = new ScriptedClient([Ready], raw: "c2400-screen-sentinel",
            fault: count => count == 1 ? new IOException("c2400-snapshot-fault") : null);
        await using var adapter = NewAdapter(client, max: 5000, settle: 0, logger: logger, time: clock);
        await adapter.StartAsync(Spec(), CancellationToken.None);
        var wait = adapter.WaitForReadyAsync(CancellationToken.None);
        var raced = await Task.WhenAny(wait, clock.PollInstalled(1)).WaitAsync(TimeSpan.FromSeconds(5));
        bool ready;
        if (raced == wait)
            ready = await wait;
        else
        {
            clock.Advance(TimeSpan.FromMilliseconds(50));
            ready = await wait.WaitAsync(TimeSpan.FromSeconds(5));
        }

        ready.ShouldBeTrue("oneSnapshotFault");
        var logged = string.Join("\n", logger.Messages);
        logged.Contains("c2400-snapshot-fault", StringComparison.Ordinal).ShouldBeTrue("snapshotFaultLogged");
        logged.Contains("c2400-screen-sentinel", StringComparison.Ordinal).ShouldBeFalse("snapshotFaultLogged");

        var retryClock = new PollGateClock();
        var throws = 0;
        GrokStartupReason? retryOutcome = null;
        var retryWait = GrokReadyWait.WaitAsync(_ =>
        {
            if (++throws <= 2)
                throw new IOException("c2400-second-fault");
            return Task.FromResult<GrokStartupSnapshot?>(new(Ready, "", throws, DateTime.UtcNow));
        }, new GrokReadyWaitOptions
        {
            MaxWait = TimeSpan.FromSeconds(5),
            Settle = TimeSpan.Zero,
            PollInterval = TimeSpan.FromMilliseconds(1),
            TimeProvider = retryClock,
            OnFailure = failure => retryOutcome = failure.Outcome,
        });
        var retryRaced = await Task.WhenAny(retryWait, retryClock.PollInstalled(1)).WaitAsync(TimeSpan.FromSeconds(5));
        bool retryReady;
        if (retryRaced == retryWait)
            retryReady = await retryWait;
        else
        {
            retryClock.Advance(TimeSpan.FromMilliseconds(1));
            retryReady = await retryWait.WaitAsync(TimeSpan.FromSeconds(5));
        }

        retryReady.ShouldBeFalse("snapshotFailureStays");
        retryOutcome.ShouldBe(GrokStartupReason.SnapshotFailure, "snapshotFailureStays");

        var deadlineClock = new PollGateClock();
        var deadlineReads = 0;
        GrokStartupReason? deadlineOutcome = null;
        var deadlineWait = GrokReadyWait.WaitAsync(_ =>
        {
            deadlineReads++;
            if (deadlineReads == 1)
                return Task.FromResult<GrokStartupSnapshot?>(new("not ready", "", 1, DateTime.UtcNow));
            if (deadlineReads == 2)
                return Task.FromException<GrokStartupSnapshot?>(new IOException("c2400-deadline-fault"));
            return Task.FromResult<GrokStartupSnapshot?>(new(Ready, "", deadlineReads, DateTime.UtcNow));
        }, new GrokReadyWaitOptions
        {
            MaxWait = TimeSpan.FromSeconds(5),
            Settle = TimeSpan.Zero,
            PollInterval = TimeSpan.FromMilliseconds(1),
            TimeProvider = deadlineClock,
            OnFailure = failure => deadlineOutcome = failure.Outcome,
        });
        await deadlineClock.PollInstalled(1).WaitAsync(TimeSpan.FromSeconds(5));
        deadlineClock.Advance(TimeSpan.FromSeconds(6));
        var deadlineReady = await deadlineWait.WaitAsync(TimeSpan.FromSeconds(5));
        deadlineReady.ShouldBeFalse("deadlineExhausted");
        deadlineOutcome.ShouldBe(GrokStartupReason.SnapshotFailure, "deadlineExhausted");
    }

    private static RunnerGrokAdapter NewAdapter(ScriptedClient client, int max = 5000,
        int settle = 50, int trust = 3000, string? captureDirectory = null,
        ILogger? logger = null, TimeProvider? time = null) => new(client,
        Options.Create(new AgentRegistrySettings
        {
            GrokReadyMaxWaitMs = max, GrokReadyQuietPeriodMs = settle,
            GrokReadyMinTotalWaitMs = 0, GrokTrustPromptSettleMs = trust,
            GrokStartupCaptureDirectory = captureDirectory,
        }), logger: logger, time: time);

    internal static async Task<bool> AnimatedAdapterReadyAsync()
    {
        using var document = GrokStartupFixture.Read();
        var screens = GrokStartupFixture.Capture(document, "idle-").GetProperty("checkpoints")
            .EnumerateArray().Where(x => x.GetProperty("expectedReason").GetString() == "Ready")
            .Select(x => x.GetProperty("screen").GetString()!).ToArray();
        var client = new ScriptedClient(screens, loop: true);
        await using var adapter = NewAdapter(client, max: 5000, settle: 60);
        await adapter.StartAsync(Spec(), CancellationToken.None);
        return await adapter.WaitForReadyAsync(CancellationToken.None);
    }

    private static AgentLaunchSpec Spec() => new("grok", AgentKind.Grok, "grok.exe", [],
        new Dictionary<string, string>(), "/tmp", 120, 30, SessionId: Guid.NewGuid());

    private sealed class ScriptedClient(IReadOnlyList<string> screens, string? raw = null,
        bool loop = false, Action<int>? onSnapshot = null, Func<int, Exception?>? fault = null) : ISessionRunnerClient
    {
        private int _index;
        public int StartCalls { get; private set; }
        public int SnapshotReads { get; private set; }
        public int BufferReads { get; private set; }
        public List<string> Writes { get; } = [];
        private string Screen => screens[loop ? _index % screens.Count : Math.Min(_index, screens.Count - 1)];
        public Task<SessionRunnerSessionDto> StartAsync(Guid id, AgentLaunchSpec spec, CancellationToken ct)
        {
            StartCalls++;
            return GetAsync(id, ct);
        }
        public Task<SessionRunnerSessionDto> GetAsync(Guid id, CancellationToken ct) =>
            Task.FromResult(new SessionRunnerSessionDto(id, 12, DateTime.UtcNow.AddMinutes(-1), "Running", null,
                AgentExitReason.Unknown, 0));
        public Task<IReadOnlyList<SessionRunnerSessionDto>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SessionRunnerSessionDto>>([]);
        public Task<SessionRunnerBufferDto> GetBufferAsync(Guid id, CancellationToken ct)
        {
            BufferReads++;
            // The legacy quiet gate reads this DTO. Keep its sequence moving even
            // when the modern adapter correctly reads only coherent snapshots.
            return Task.FromResult(new SessionRunnerBufferDto(id, Screen, BufferReads));
        }
        public Task<SessionRunnerSnapshotDto> GetSnapshotAsync(Guid id, CancellationToken ct)
        {
            var screen = Screen;
            _index++;
            SnapshotReads++;
            onSnapshot?.Invoke(SnapshotReads);
            var thrown = fault?.Invoke(SnapshotReads);
            if (thrown is not null)
                throw thrown;
            return Task.FromResult(new SessionRunnerSnapshotDto(id, raw ?? screen, screen,
                SnapshotReads, DateTime.UtcNow.AddMinutes(-1)));
        }
        public Task SendInputAsync(Guid id, string input, CancellationToken ct)
        {
            Writes.Add(input);
            return Task.CompletedTask;
        }
        public Task<SessionRunnerTranscriptDto> GetTranscriptAsync(Guid id, CancellationToken ct) =>
            Task.FromResult(new SessionRunnerTranscriptDto(id, [], 0));
        public Task ClearLiveBufferAsync(Guid id, CancellationToken ct) => Task.CompletedTask;
        public Task ResizeAsync(Guid id, int cols, int rows, CancellationToken ct) => Task.CompletedTask;
        public Task<SessionRunnerSessionDto> KillAsync(Guid id, CancellationToken ct) =>
            Task.FromResult(new SessionRunnerSessionDto(id, null, DateTime.UtcNow, "Exited", 0,
                AgentExitReason.KilledByRequest, SnapshotReads));
        public async IAsyncEnumerable<SessionRunnerEvent> StreamEventsAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        { await Task.CompletedTask; yield break; }

        public Task<RunnerKillGenerationResult> KillGenerationAsync(Guid sessionId, DateTime expectedAcceptedStartedAt, CancellationToken ct) =>
            Task.FromResult(new RunnerKillGenerationResult(sessionId, false, KillGenerationOutcomes.Missing, null));

        public Task<IReadOnlyList<RunnerTaskConversation>> GetTaskTranscriptRangesAsync(Guid sessionId, Guid taskId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RunnerTaskConversation>>([]);

        public Task<RunnerTranscriptRangePage?> ReadTaskTranscriptRangeAsync(Guid sessionId, RunnerTranscriptRangeRequest request, CancellationToken ct) =>
            Task.FromResult<RunnerTranscriptRangePage?>(null);

        public Task<HerdrPlacementCheckResult> CheckHerdrPlacementAsync(HerdrPlacementCheckRequest request, CancellationToken ct) =>
            Task.FromResult(new HerdrPlacementCheckResult("create"));
    }

    private sealed class JumpClock : TimeProvider
    {
        private long _timestampOffset;
        public override long GetTimestamp() => Stopwatch.GetTimestamp() + Interlocked.Read(ref _timestampOffset);
        public void Advance(TimeSpan amount) => Interlocked.Add(ref _timestampOffset,
            (long)(amount.TotalSeconds * Stopwatch.Frequency));
    }

    private sealed class UtcJumpClock : TimeProvider
    {
        private readonly FakeTimeProvider _timer = new();
        private readonly Queue<TaskCompletionSource> _nextPolls = new();
        private readonly TaskCompletionSource _firstPoll =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _pollCount;
        private TimeSpan _utcOffset;
        public Task FirstPollInstalled => _firstPoll.Task;
        public override DateTimeOffset GetUtcNow() => _timer.GetUtcNow() + _utcOffset;
        public override long GetTimestamp() => _timer.GetTimestamp();
        public override long TimestampFrequency => _timer.TimestampFrequency;
        public override ITimer CreateTimer(TimerCallback callback, object? state,
            TimeSpan dueTime, TimeSpan period)
        {
            var timer = _timer.CreateTimer(callback, state, dueTime, period);
            if (dueTime == TimeSpan.FromMilliseconds(5))
            {
                if (Interlocked.Increment(ref _pollCount) == 1)
                    _firstPoll.TrySetResult();
                else
                {
                    TaskCompletionSource? next;
                    lock (_nextPolls) next = _nextPolls.Count > 0 ? _nextPolls.Dequeue() : null;
                    next?.TrySetResult();
                }
            }
            return timer;
        }
        public Task NextPollInstalled()
        {
            var next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_nextPolls) _nextPolls.Enqueue(next);
            return next.Task;
        }
        public void Advance(TimeSpan amount) => _timer.Advance(amount);
        public void AdvanceUtc(TimeSpan amount) => _utcOffset += amount;
    }

    private sealed class PollGateClock : TimeProvider
    {
        // ScriptedClient reports a UTC process start one minute before the launch.
        private readonly FakeTimeProvider _timer = new(DateTimeOffset.UtcNow);
        private readonly Queue<TaskCompletionSource<TimeSpan>> _nextTimers = new();
        private readonly TaskCompletionSource[] _polls = Enumerable.Range(0, 6)
            .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
            .ToArray();
        private readonly TaskCompletionSource _floorSleep =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _pollCount;
        public Task FloorSleepInstalled => _floorSleep.Task;
        public override DateTimeOffset GetUtcNow() => _timer.GetUtcNow();
        public override long GetTimestamp() => _timer.GetTimestamp();
        public override long TimestampFrequency => _timer.TimestampFrequency;
        public override ITimer CreateTimer(TimerCallback callback, object? state,
            TimeSpan dueTime, TimeSpan period)
        {
            var timer = _timer.CreateTimer(callback, state, dueTime, period);
            TaskCompletionSource<TimeSpan>? next;
            lock (_nextTimers) next = _nextTimers.Count > 0 ? _nextTimers.Dequeue() : null;
            next?.TrySetResult(dueTime);
            if (dueTime == TimeSpan.FromMilliseconds(1)
                || dueTime == TimeSpan.FromMilliseconds(50))
            {
                var index = Interlocked.Increment(ref _pollCount) - 1;
                if (index < _polls.Length) _polls[index].TrySetResult();
            }
            else if (dueTime > TimeSpan.FromMilliseconds(1)
                && dueTime <= TimeSpan.FromMilliseconds(80))
                _floorSleep.TrySetResult();
            return timer;
        }
        public Task PollInstalled(int ordinal) => _polls[ordinal - 1].Task;
        public Task<TimeSpan> NextTimerInstalled()
        {
            var next = new TaskCompletionSource<TimeSpan>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_nextTimers) _nextTimers.Enqueue(next);
            return next.Task;
        }
        public void Advance(TimeSpan amount) => _timer.Advance(amount);
    }

    private static async Task<TimeSpan> TimerRegistered(Task<TimeSpan> timer, string phase)
    {
        try { return await timer.WaitAsync(TimeSpan.FromSeconds(30)); }
        catch (TimeoutException ex)
        {
            throw new InvalidOperationException(
                $"Harness never registered the timer for {phase}", ex);
        }
    }

    private static async Task TimerInstalled(Task timer, string phase)
    {
        try { await timer.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (TimeoutException ex)
        {
            throw new InvalidOperationException(
                $"Harness never registered the timer for {phase}", ex);
        }
    }

    private static async Task<T> TimerInstalled<T>(Task<T> timer, string phase)
    {
        try { return await timer.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (TimeoutException ex)
        {
            throw new InvalidOperationException(
                $"Harness never registered the timer for {phase}", ex);
        }
    }

    private sealed class TestLogger : ILogger
    {
        public List<string> Messages { get; } = [];
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception) + exception?.Message);
        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();
            public void Dispose() { }
        }
    }
}
