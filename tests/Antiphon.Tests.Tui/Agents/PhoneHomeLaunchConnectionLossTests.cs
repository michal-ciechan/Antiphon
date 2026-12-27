using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Agents;

/// <summary>
/// CARD-0683. A launch belongs to the runner, not to the phone-home connection that asked for it: a
/// lost connection neither ends it nor lets its generation start twice, while a kill, the runner's
/// stop and the launch's own time limit do end it. The dispatcher, the session table and the
/// pty-host are real; a "connection" here is the token the connection service dispatches with.
/// </summary>
[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class PhoneHomeLaunchConnectionLossTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    [Test]
    public async Task C0683_A_connection_lost_before_the_process_exists_leaves_the_launch_running()
    {
        await using var runner = new PhoneHomeLaunchRunner();
        var gate = runner.HoldBeforeProcess();
        using var connection = new CancellationTokenSource();
        var launch = runner.LaunchAsync(connection.Token);
        await gate.Entered.WaitAsync(Wait);

        connection.Cancel();
        await ShouldEndWithItsConnectionAsync(launch);

        var starting = await runner.GetAsync();
        starting.Status.ShouldBe("Starting");
        starting.AcceptedStartedAt.ShouldBe(runner.Generation);
        var resend = runner.LaunchAsync(CancellationToken.None);
        gate.Release();

        await ShouldAnswerFromTheFirstLaunchAsync(runner, resend);
    }

    [Test]
    public async Task C0683_A_connection_lost_while_the_host_is_up_leaves_the_launch_running()
    {
        await using var runner = new PhoneHomeLaunchRunner();
        var gate = runner.HoldAfterHostStarted();
        using var connection = new CancellationTokenSource();
        var launch = runner.LaunchAsync(connection.Token);
        await gate.Entered.WaitAsync(Wait);

        connection.Cancel();
        await ShouldEndWithItsConnectionAsync(launch);

        var starting = await runner.GetAsync();
        starting.Status.ShouldBe("Starting");
        var resend = runner.LaunchAsync(CancellationToken.None);
        gate.Release();

        var running = await ShouldAnswerFromTheFirstLaunchAsync(runner, resend);
        running.HostPid.ShouldBe(starting.HostPid, "the host the first launch started");
    }

    [Test]
    public async Task C0683_A_connection_lost_between_running_and_attach_leaves_the_session()
    {
        await using var runner = new PhoneHomeLaunchRunner();
        using var connection = new CancellationTokenSource();
        runner.WhenRunningIsPublished(connection.Cancel);

        try { await runner.LaunchAsync(connection.Token).WaitAsync(Wait); }
        catch (OperationCanceledException) { /* No reply: the connection is gone. */ }

        connection.IsCancellationRequested.ShouldBeTrue("the connection was lost at the published Running");
        await ShouldAnswerFromTheFirstLaunchAsync(runner, runner.LaunchAsync(CancellationToken.None));
    }

    /// <summary>The direct HTTP route hands the runtime its request's token, with no dispatcher between.</summary>
    [Test]
    public async Task C0683_A_running_session_survives_the_cancellation_of_its_attach()
    {
        await using var runner = new PhoneHomeLaunchRunner();
        using var caller = new CancellationTokenSource();
        runner.WhenRunningIsPublished(caller.Cancel);

        var started = await runner.Runtime.StartAsync(runner.Request, caller.Token);

        caller.IsCancellationRequested.ShouldBeTrue();
        started.Status.ShouldBe("Running");
        (await runner.Runtime.GetAsync(runner.SessionId, CancellationToken.None)).Pid.ShouldBe(started.Pid);
        new SystemProcessLivenessProbe().TryGetStartTimeUtc(started.HostPid!.Value).ShouldNotBeNull("the host still runs");
    }

    [Test]
    [Arguments("kill-generation")]
    [Arguments("release-slot")]
    public async Task C0683_A_stop_over_a_new_connection_ends_the_launch_and_its_host(string stop)
    {
        await using var runner = new PhoneHomeLaunchRunner();
        var gate = runner.HoldAfterHostStarted();
        using var connection = new CancellationTokenSource();
        var launch = runner.LaunchAsync(connection.Token);
        await gate.Entered.WaitAsync(Wait);
        var hostPid = (await runner.GetAsync()).HostPid.ShouldNotBeNull();
        connection.Cancel();
        await ShouldEndWithItsConnectionAsync(launch);

        var stopping = runner.Dispatcher.DispatchAsync(StopFrame(runner, stop), CancellationToken.None);
        gate.Release();

        var stopped = await stopping.WaitAsync(Wait);
        stopped.Kind.ShouldBe(PhoneHomeFrameKind.Result, stopped.ErrorDetail);
        if (stop == "kill-generation")
            stopped.Payload!.Value.Deserialize<RunnerKillGenerationResult>(PhoneHomeFraming.Json)!
                .Outcome.ShouldBe(KillGenerationOutcomes.Missing, "the kill ends the launch; it does not wait for a session to kill");
        else
            stopped.Payload!.Value.Deserialize<RunnerSessionDto>(PhoneHomeFraming.Json)!
                .ExitReason.ShouldBe("Released", "the release ends the launch; it does not wait for a session to kill");
        await runner.ShouldHoldNothingAsync(hostPid);

        var resend = await runner.LaunchAsync(CancellationToken.None).WaitAsync(Wait);
        resend.ErrorCode.ShouldBe(PhoneHomeProblemTypes.SessionGenerationAlreadyAccepted, "a stopped launch is not started again");
        runner.Runtime.List().ShouldBeEmpty();
    }

    [Test]
    [Arguments("kill-generation")]
    [Arguments("release-slot")]
    public async Task C0683_A_launch_stopped_before_its_process_is_not_started_again(string stop)
    {
        await using var runner = new PhoneHomeLaunchRunner();
        var gate = runner.HoldBeforeProcess();
        var launch = runner.LaunchAsync(CancellationToken.None);
        await gate.Entered.WaitAsync(Wait);

        var stopping = runner.Dispatcher.DispatchAsync(StopFrame(runner, stop), CancellationToken.None);
        gate.Release();

        (await stopping.WaitAsync(Wait)).Kind.ShouldBe(PhoneHomeFrameKind.Result);
        var told = await launch.WaitAsync(Wait);
        told.Kind.ShouldBe(PhoneHomeFrameKind.Error, "the server that still listens is told");
        told.ErrorCode.ShouldBe(PhoneHomeProblemTypes.SessionGenerationAlreadyAccepted);
        told.ErrorDetail.ShouldNotBeNull().ShouldContain("was stopped before");
        runner.Runtime.List().ShouldBeEmpty();
        (await runner.LaunchAsync(CancellationToken.None).WaitAsync(Wait))
            .ErrorCode.ShouldBe(PhoneHomeProblemTypes.SessionGenerationAlreadyAccepted, "stopped, so not started again");
    }

    [Test]
    public async Task C0683_A_runner_stopped_before_the_process_lets_the_next_runner_start_it()
    {
        await using var runner = new PhoneHomeLaunchRunner();
        var gate = runner.HoldBeforeProcess();
        using var connection = new CancellationTokenSource();
        var launch = runner.LaunchAsync(connection.Token);
        await gate.Entered.WaitAsync(Wait);
        connection.Cancel();
        await ShouldEndWithItsConnectionAsync(launch);

        var stopping = runner.Dispatcher.EndLaunchesAsync();
        gate.Release();
        await stopping.WaitAsync(Wait);

        runner.Runtime.List().ShouldBeEmpty();
        var resend = await runner.NewDispatcher().DispatchAsync(
            PhoneHomeLaunchRunner.Frame(PhoneHomeOperation.Launch, runner.Request), CancellationToken.None).WaitAsync(Wait);
        resend.Kind.ShouldBe(PhoneHomeFrameKind.Result, resend.ErrorDetail);
    }

    [Test]
    public async Task C0683_A_kill_of_another_generation_leaves_the_launch_alone()
    {
        await using var runner = new PhoneHomeLaunchRunner();
        var gate = runner.HoldAfterHostStarted();
        var launch = runner.LaunchAsync(CancellationToken.None);
        await gate.Entered.WaitAsync(Wait);

        var kill = runner.Dispatcher.DispatchAsync(PhoneHomeLaunchRunner.Frame(PhoneHomeOperation.KillGeneration,
            new { sessionId = runner.SessionId, expectedAcceptedStartedAt = runner.Generation.AddSeconds(-1) }), CancellationToken.None);
        gate.Release();

        (await launch.WaitAsync(Wait)).Kind.ShouldBe(PhoneHomeFrameKind.Result);
        (await kill.WaitAsync(Wait)).Payload!.Value.Deserialize<RunnerKillGenerationResult>(PhoneHomeFraming.Json)!
            .Outcome.ShouldBe(KillGenerationOutcomes.Mismatch);
        (await runner.GetAsync()).Status.ShouldBe("Running");
    }

    [Test]
    public async Task C0683_A_launch_nobody_waits_for_ends_at_its_own_time_limit()
    {
        await using var runner = new PhoneHomeLaunchRunner();
        var gate = runner.HoldAfterHostStarted();
        using var connection = new CancellationTokenSource();
        var launch = runner.LaunchAsync(connection.Token);
        await gate.Entered.WaitAsync(Wait);
        var hostPid = (await runner.GetAsync()).HostPid.ShouldNotBeNull();
        connection.Cancel();
        await ShouldEndWithItsConnectionAsync(launch);

        runner.Clock.Advance(PhoneHomeProtocol.LaunchTimeout);
        gate.Release();

        var resend = await runner.LaunchAsync(CancellationToken.None).WaitAsync(Wait);
        resend.ErrorCode.ShouldBe(PhoneHomeProblemTypes.SessionGenerationAlreadyAccepted);
        await runner.ShouldHoldNothingAsync(hostPid);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C0683_A_launch_that_failed_before_any_process_may_be_sent_again(bool lostConnection)
    {
        await using var runner = new PhoneHomeLaunchRunner();
        var gate = runner.HoldBeforeProcess(new IOException("no space left"));
        using var connection = new CancellationTokenSource();
        var launch = runner.LaunchAsync(connection.Token);
        await gate.Entered.WaitAsync(Wait);
        if (lostConnection)
        {
            connection.Cancel();
            await ShouldEndWithItsConnectionAsync(launch);
        }

        // Queued behind the first launch, so its answer proves how that one ended.
        var resend = runner.LaunchAsync(CancellationToken.None);
        gate.Release();

        var answer = await resend.WaitAsync(Wait);
        answer.Kind.ShouldBe(PhoneHomeFrameKind.Result, answer.ErrorDetail);
        (await runner.GetAsync()).Status.ShouldBe("Running");
    }

    [Test]
    public async Task C0683_A_failure_before_any_process_keeps_the_older_accepted_generation()
    {
        await using var runner = new PhoneHomeLaunchRunner();
        (await runner.LaunchAsync(CancellationToken.None).WaitAsync(Wait)).Kind.ShouldBe(PhoneHomeFrameKind.Result);
        await runner.Dispatcher.DispatchAsync(PhoneHomeLaunchRunner.Frame(PhoneHomeOperation.ReleaseSlot,
            new { sessionId = runner.SessionId, reason = "session-stop" }), CancellationToken.None).WaitAsync(Wait);
        runner.HoldBeforeProcess(new IOException("no space left")).Release();
        var resumed = runner.Request with { AcceptedStartedAt = SessionGeneration.Next(runner.Generation, runner.Generation) };
        (await runner.LaunchAsync(resumed, CancellationToken.None).WaitAsync(Wait)).Kind.ShouldBe(PhoneHomeFrameKind.Error);

        // A runner that restarts reads the same answer from its file.
        foreach (var dispatcher in new[] { runner.Dispatcher, runner.NewDispatcher() })
        {
            var older = await dispatcher.DispatchAsync(
                PhoneHomeLaunchRunner.Frame(PhoneHomeOperation.Launch, runner.Request), CancellationToken.None).WaitAsync(Wait);
            older.ErrorCode.ShouldBe(PhoneHomeProblemTypes.SessionGenerationAlreadyAccepted);
        }

        (await runner.LaunchAsync(resumed, CancellationToken.None).WaitAsync(Wait)).Kind.ShouldBe(PhoneHomeFrameKind.Result);
    }

    [Test]
    public async Task C0683_A_launch_that_failed_with_a_host_is_not_started_again()
    {
        await using var runner = new PhoneHomeLaunchRunner();
        var gate = runner.HoldAfterHostStarted(new IOException("connect failed"));
        var launch = runner.LaunchAsync(CancellationToken.None);
        await gate.Entered.WaitAsync(Wait);
        var hostPid = (await runner.GetAsync()).HostPid.ShouldNotBeNull();
        gate.Release();

        (await launch.WaitAsync(Wait)).Kind.ShouldBe(PhoneHomeFrameKind.Error);
        await runner.ShouldHoldNothingAsync(hostPid);
        (await runner.LaunchAsync(CancellationToken.None).WaitAsync(Wait))
            .ErrorCode.ShouldBe(PhoneHomeProblemTypes.SessionGenerationAlreadyAccepted);
    }

    [Test]
    public async Task C0683_A_launch_lost_while_it_waits_its_turn_was_never_accepted()
    {
        await using var runner = new PhoneHomeLaunchRunner();
        var gate = runner.HoldBeforeProcess();
        var first = runner.LaunchAsync(CancellationToken.None);
        await gate.Entered.WaitAsync(Wait);
        var waiting = runner.Request with { SessionId = Guid.NewGuid() };
        using var connection = new CancellationTokenSource();
        var second = runner.LaunchAsync(waiting, connection.Token);

        connection.Cancel();
        // The connection's end joins its requests, so a wait it cannot leave would hold up the reconnect.
        await ShouldEndWithItsConnectionAsync(second);
        gate.Release();
        (await first.WaitAsync(Wait)).Kind.ShouldBe(PhoneHomeFrameKind.Result);

        var resend = await runner.LaunchAsync(waiting, CancellationToken.None).WaitAsync(Wait);
        resend.Kind.ShouldBe(PhoneHomeFrameKind.Result, resend.ErrorDetail);
    }

    [Test]
    public async Task C0683_A_queued_kill_lost_with_its_connection_works_when_it_is_sent_again()
    {
        await using var runner = new PhoneHomeLaunchRunner();
        var gate = runner.HoldAfterHostStarted();
        var launch = runner.LaunchAsync(CancellationToken.None);
        await gate.Entered.WaitAsync(Wait);
        var hostPid = (await runner.GetAsync()).HostPid.ShouldNotBeNull();
        using var connection = new CancellationTokenSource();
        var kill = Task.Run(() => runner.Dispatcher.DispatchAsync(StopFrame(runner, "kill-generation"), connection.Token));

        connection.Cancel();
        // No answer, so the server keeps its kill intent and sends it again.
        await ShouldEndWithItsConnectionAsync(kill);
        var again = runner.Dispatcher.DispatchAsync(StopFrame(runner, "kill-generation"), CancellationToken.None);
        gate.Release();

        (await again.WaitAsync(Wait)).Payload!.Value.Deserialize<RunnerKillGenerationResult>(PhoneHomeFraming.Json)!
            .Outcome.ShouldBe(KillGenerationOutcomes.Missing);
        (await launch.WaitAsync(Wait)).Kind.ShouldBe(PhoneHomeFrameKind.Error);
        await runner.ShouldHoldNothingAsync(hostPid);
        (await runner.LaunchAsync(CancellationToken.None).WaitAsync(Wait))
            .ErrorCode.ShouldBe(PhoneHomeProblemTypes.SessionGenerationAlreadyAccepted);
    }

    /// <summary>The launch withdraws its generation when no process existed, but not one that a stop ended.</summary>
    [Test]
    [Arguments("kill-generation")]
    [Arguments("release-slot")]
    public async Task C0683_A_stop_lost_with_its_connection_still_fences_a_launch_without_a_process(string stop)
    {
        await using var runner = new PhoneHomeLaunchRunner();
        var gate = runner.HoldBeforeProcess();
        var launch = runner.LaunchAsync(CancellationToken.None);
        await gate.Entered.WaitAsync(Wait);
        using var connection = new CancellationTokenSource();
        // Called here, not on the pool: it has ended the launch once it waits for the lock.
        var stopping = runner.Dispatcher.DispatchAsync(StopFrame(runner, stop), connection.Token);

        connection.Cancel();
        await ShouldEndWithItsConnectionAsync(stopping);
        gate.Release();

        (await launch.WaitAsync(Wait)).ErrorCode.ShouldBe(PhoneHomeProblemTypes.SessionGenerationAlreadyAccepted);
        runner.Runtime.List().ShouldBeEmpty();
        // A runner that restarts reads the same answer from its file.
        foreach (var dispatcher in new[] { runner.Dispatcher, runner.NewDispatcher() })
            (await dispatcher.DispatchAsync(PhoneHomeLaunchRunner.Frame(PhoneHomeOperation.Launch, runner.Request), CancellationToken.None)
                .WaitAsync(Wait)).ErrorCode.ShouldBe(PhoneHomeProblemTypes.SessionGenerationAlreadyAccepted, "stopped, so not started again");
    }

    [Test]
    public async Task C0683_A_stopped_older_generation_stays_fenced_when_the_newer_one_is_withdrawn()
    {
        await using var runner = new PhoneHomeLaunchRunner();
        var gate = runner.HoldBeforeProcess(new IOException("no space left"));
        var newer = runner.Request with { AcceptedStartedAt = SessionGeneration.Next(runner.Generation, runner.Generation) };
        var newerLaunch = runner.LaunchAsync(newer, CancellationToken.None);
        await gate.Entered.WaitAsync(Wait);
        var older = runner.Dispatcher.DispatchAsync(
            PhoneHomeLaunchRunner.Frame(PhoneHomeOperation.Launch, runner.Request), CancellationToken.None);
        using var connection = new CancellationTokenSource();
        var stopping = runner.Dispatcher.DispatchAsync(StopFrame(runner, "kill-generation"), connection.Token);
        connection.Cancel();
        await ShouldEndWithItsConnectionAsync(stopping);
        (await older.WaitAsync(Wait)).ErrorCode.ShouldBe(PhoneHomeProblemTypes.SessionGenerationAlreadyAccepted);

        gate.Release();
        (await newerLaunch.WaitAsync(Wait)).Kind.ShouldBe(PhoneHomeFrameKind.Error);

        (await runner.LaunchAsync(CancellationToken.None).WaitAsync(Wait))
            .ErrorCode.ShouldBe(PhoneHomeProblemTypes.SessionGenerationAlreadyAccepted, "stopped, so not started again");
        // The stop of the older one did not fence the newer one.
        (await runner.LaunchAsync(newer, CancellationToken.None).WaitAsync(Wait)).Kind.ShouldBe(PhoneHomeFrameKind.Result);
    }

    [Test]
    public async Task C0683_A_forced_retire_ends_the_launch_under_way_and_counts_it()
    {
        await using var runner = new PhoneHomeLaunchRunner();
        var gate = runner.HoldAfterHostStarted();
        var launch = runner.LaunchAsync(CancellationToken.None);
        await gate.Entered.WaitAsync(Wait);
        var hostPid = (await runner.GetAsync()).HostPid.ShouldNotBeNull();

        var retire = runner.Dispatcher.DispatchAsync(PhoneHomeLaunchRunner.Frame(PhoneHomeOperation.Retire,
            new RunnerRetireRequest(Force: true, "upgrade")), CancellationToken.None);
        gate.Release();

        (await retire.WaitAsync(Wait)).Payload!.Value.Deserialize<RunnerRetireResult>(PhoneHomeFraming.Json)!
            .KilledSessions.ShouldBe(1);
        (await launch.WaitAsync(Wait)).ErrorDetail.ShouldNotBeNull().ShouldContain("the runner's own stop");
        await runner.ShouldHoldNothingAsync(hostPid);
    }

    [Test]
    public async Task C0683_A_launch_ended_by_its_time_limit_says_so()
    {
        await using var runner = new PhoneHomeLaunchRunner();
        var gate = await runner.HoldAtTheSessionGateAsync();
        var launch = runner.LaunchAsync(CancellationToken.None);
        await runner.AcceptedAsync();
        try
        {
            // The record precedes the clock's start by a few instructions, so advance until it has run.
            await PhoneHomeLaunchRunner.UntilAsync(() => { runner.Clock.Advance(PhoneHomeProtocol.LaunchTimeout); return launch.IsCompleted; },
                "the launch ended");
        }
        finally { gate.Release(); }

        var told = await launch;
        told.ErrorCode.ShouldBe(PhoneHomeProblemTypes.UnsupportedTarget);
        told.ErrorDetail.ShouldNotBeNull().ShouldContain("took longer than 120 s");
    }

    /// <summary>A stop can end a launch while its host already runs the agent, and an agent may ignore the hangup.</summary>
    [Test]
    public async Task C0683_The_clean_up_of_a_launch_ends_an_agent_that_ignores_the_hangup()
    {
        await using var runner = new PhoneHomeLaunchRunner(OperatingSystem.IsWindows()
            ? ["/d", "/q", "/k"] : ["-c", "trap '' HUP; echo armed; while :; do sleep 1; done"]);
        (await runner.LaunchAsync(CancellationToken.None).WaitAsync(Wait)).Kind.ShouldBe(PhoneHomeFrameKind.Result);
        var session = await runner.GetAsync();
        if (!OperatingSystem.IsWindows())
            await PhoneHomeLaunchRunner.UntilAsync(
                () => runner.Runtime.GetBuffer(runner.SessionId).Buffer.Contains("armed", StringComparison.Ordinal), "the agent set its trap");

        runner.Runtime.SessionForTests(runner.SessionId).TearDownFailedLaunch();

        var probe = new SystemProcessLivenessProbe();
        await PhoneHomeLaunchRunner.UntilAsync(() => probe.TryGetStartTimeUtc(session.HostPid!.Value) is null, "the host ended");
        await PhoneHomeLaunchRunner.UntilAsync(() => probe.TryGetStartTimeUtc(session.Pid!.Value) is null, "the agent ended");
        // No exit was reported for it, and a release refuses a session that may still run.
        runner.Runtime.SessionForTests(runner.SessionId).MarkVanishedIfDead(probe).ShouldBeTrue();
    }

    // A server stops a remote session with either: its deferred kill, or the slot release behind Stop.
    private static PhoneHomeFrame StopFrame(PhoneHomeLaunchRunner runner, string stop) => stop == "kill-generation"
        ? PhoneHomeLaunchRunner.Frame(PhoneHomeOperation.KillGeneration,
            new { sessionId = runner.SessionId, expectedAcceptedStartedAt = runner.Generation })
        : PhoneHomeLaunchRunner.Frame(PhoneHomeOperation.ReleaseSlot, new { sessionId = runner.SessionId, reason = "session-stop" });

    private static async Task ShouldEndWithItsConnectionAsync(Task<PhoneHomeFrame> request) =>
        await Should.ThrowAsync<OperationCanceledException>(() => request.WaitAsync(Wait));

    private static async Task<RunnerSessionDto> ShouldAnswerFromTheFirstLaunchAsync(PhoneHomeLaunchRunner runner, Task<PhoneHomeFrame> resend)
    {
        var answer = await resend.WaitAsync(Wait);
        answer.Kind.ShouldBe(PhoneHomeFrameKind.Result, answer.ErrorDetail);
        var acked = answer.Payload!.Value.Deserialize<RunnerSessionDto>(PhoneHomeFraming.Json).ShouldNotBeNull();
        acked.Status.ShouldBe("Running");
        acked.AcceptedStartedAt.ShouldBe(runner.Generation);
        (await runner.GetAsync()).Pid.ShouldBe(acked.Pid);
        runner.Runtime.StartCoreSessionRegistrations.ShouldBe(1, "one generation starts one process");
        return acked;
    }
}

/// <summary>Holds, and with a failure ends, the first launch to arrive. Later ones pass.</summary>
internal sealed class LaunchGate
{
    private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Exception? _failure;
    private int _used;

    public LaunchGate(Exception? failure) => _failure = failure;
    public Task Entered => _entered.Task;
    public void Release() => _released.TrySetResult();

    public async Task PassAsync()
    {
        if (Interlocked.Exchange(ref _used, 1) != 0)
            return;
        _entered.TrySetResult();
        await _released.Task;
        if (_failure is not null)
            throw _failure;
    }
}

/// <summary>A runner without its connection service: the real dispatcher, session table and pty-host in a private root.</summary>
internal sealed class PhoneHomeLaunchRunner : IAsyncDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private static readonly string Shell = OperatingSystem.IsWindows()
        ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/sh";
    private readonly string _root = Directory.CreateTempSubdirectory("c683-").FullName;
    private readonly PhoneHomeSettings _settings;
    private readonly PhoneHomeRuntimeAdapter _adapter;
    private readonly IProviderAuthProbe? _probe;
    private readonly CancellationTokenSource _events = new();
    private readonly List<LaunchGate> _gates = [];

    public PhoneHomeLaunchRunner(string[]? agent = null, IProviderAuthProbe? probe = null, int? replayChars = null)
    {
        _probe = probe;
        var work = Directory.CreateDirectory(Path.Combine(_root, "work")).FullName;
        var runner = new SessionRunnerSettings { SessionLogPath = _root, PtyHostLingerHours = 0.02, CpuWatchdogEnabled = false };
        runner.ReplayBufferMaxChars = replayChars ?? runner.ReplayBufferMaxChars;
        Runtime = new SessionRunnerRuntime(Options.Create(runner), NullLogger<SessionRunnerRuntime>.Instance);
        _settings = new PhoneHomeSettings
        {
            Enabled = true,
            AllowedCwd = work,
            Capacity = 2,
            CapacityStatePath = Path.Combine(_root, "capacity"),
            LaunchGenerationsPath = Path.Combine(_root, "generations"),
            RawExeAllowList = [Shell],
        };
        _adapter = new PhoneHomeRuntimeAdapter(Runtime, RunnerBuildIdentity.Resolve());
        Dispatcher = NewDispatcher();
        Request = new RunnerLaunchRequest(Guid.NewGuid(), Shell, agent ?? (OperatingSystem.IsWindows() ? ["/d", "/q", "/k"] : ["-c", "sleep 300"]),
            new Dictionary<string, string>(), work, 80, 24,
            AcceptedStartedAt: SessionGeneration.Normalize(DateTime.UtcNow));
    }

    public SessionRunnerRuntime Runtime { get; }
    public FakeTimeProvider Clock { get; } = new(DateTimeOffset.UtcNow);
    public PhoneHomeCommandDispatcher Dispatcher { get; }
    public RunnerLaunchRequest Request { get; }
    public Guid SessionId => Request.SessionId;
    public DateTime Generation => Request.AcceptedStartedAt!.Value;

    /// <summary>The launch the server sends for <see cref="Request"/>.</summary>
    public AgentLaunchSpec Spec => new("raw", AgentKind.Raw, Request.Exe, Request.Args, Request.Env, Request.Cwd,
        Request.Cols, Request.Rows) { AcceptedStartedAt = Generation };

    /// <summary>The connection service over this runner. A gate must be set before it starts.</summary>
    public PhoneHomeConnectionService ConnectTo(PhoneHomeTestHost host, int? maxInFlightRequests = null)
    {
        if (maxInFlightRequests is { } limit)
            _settings.Limits = new PhoneHomeLimits(MaxInFlightRequests: limit);
        _settings.RunnerId = host.AllowedRunnerId;
        _settings.ServerOrigin = host.Http.BaseAddress!.ToString();
        _settings.SecretPath = Path.Combine(_root, "secret");
        _settings.StoreIdPath = Path.Combine(_root, "store");
        _settings.HeartbeatSeconds = 1;
        _settings.ReconnectBackoffMs = 50;
        _settings.ReconnectBackoffMaxMs = 100;
        File.WriteAllText(_settings.SecretPath, host.Secret);
        var adopted = new PhoneHomeAdoptionGate();
        adopted.SignalReady();
        return new PhoneHomeConnectionService(Options.Create(_settings), adopted, Dispatcher, Runtime,
            new PhoneHomeSessionReconnectTests.PlainHttpFactory(), TimeProvider.System,
            NullLogger<PhoneHomeConnectionService>.Instance);
    }

    public static PhoneHomeFrame Frame(PhoneHomeOperation operation, object payload) =>
        new(PhoneHomeFrameKind.Request, 1, Guid.NewGuid(), operation,
            JsonSerializer.SerializeToElement(payload, PhoneHomeFraming.Json));

    public PhoneHomeCommandDispatcher NewDispatcher() => new(_adapter, _settings, _probe, time: Clock);

    public LaunchGate HoldBeforeProcess(Exception? failure = null)
    {
        var gate = NewGate(failure);
        Runtime.CreationEffectForTest = (_, _) => gate.PassAsync();
        return gate;
    }

    /// <summary>Holds the launch once its pty-host process runs and before the runner talks to it.</summary>
    public LaunchGate HoldAfterHostStarted(Exception? failure = null)
    {
        var gate = NewGate(failure);
        PtyHostPeerPolicy.ConnectPolicyObserver.Value = _ => gate.PassAsync().GetAwaiter().GetResult();
        return gate;
    }

    /// <summary>
    /// A one-byte subscription overflows on its first event, and the hub calls back inside that
    /// publish: after SessionStarted and before the attach that follows it.
    /// </summary>
    public void WhenRunningIsPublished(Action action) => Runtime.SubscribeBounded(1, 1, action, _events.Token);

    public Task<PhoneHomeFrame> LaunchAsync(CancellationToken connection) => LaunchAsync(Request, connection);

    // Off the caller's thread, as the connection service dispatches.
    public Task<PhoneHomeFrame> LaunchAsync(RunnerLaunchRequest request, CancellationToken connection) =>
        Task.Run(() => Dispatcher.DispatchAsync(Frame(PhoneHomeOperation.Launch, request), connection));

    public async Task<RunnerSessionDto> GetAsync()
    {
        var reply = await Dispatcher.DispatchAsync(
            Frame(PhoneHomeOperation.Get, new { sessionId = SessionId }), CancellationToken.None).WaitAsync(Wait);
        reply.Kind.ShouldBe(PhoneHomeFrameKind.Result, reply.ErrorDetail);
        return reply.Payload!.Value.Deserialize<RunnerSessionDto>(PhoneHomeFraming.Json).ShouldNotBeNull();
    }

    public async Task ShouldHoldNothingAsync(int hostPid)
    {
        Runtime.List().ShouldBeEmpty();
        Runtime.LiveSessionCount.ShouldBe(0);
        // The kill is a signal; the process table forgets the host a moment later.
        await UntilAsync(() => new SystemProcessLivenessProbe().TryGetStartTimeUtc(hostPid) is null, $"pty-host {hostPid} ended");
    }

    public static async Task UntilAsync(Func<bool> reached, string what)
    {
        var deadline = DateTime.UtcNow + Wait;
        while (!reached())
        {
            DateTime.UtcNow.ShouldBeLessThan(deadline, $"never true: {what}");
            await Task.Delay(20);
        }
    }

    /// <summary>
    /// Holds the launch at a wait its own stop can end: the session gate, after its generation was
    /// accepted and before any process. Release the returned gate once.
    /// </summary>
    public async Task<SemaphoreSlim> HoldAtTheSessionGateAsync()
    {
        var gate = Runtime.LaunchGateForTest(SessionId);
        await gate.WaitAsync(Wait);
        return gate;
    }

    public Task AcceptedAsync() => UntilAsync(() => GenerationIsRecorded, "the launch was accepted");

    public bool GenerationIsRecorded =>
        File.Exists(Path.Combine(_settings.LaunchGenerationsPath!, SessionId.ToString("N") + ".generation"));

    private LaunchGate NewGate(Exception? failure)
    {
        var gate = new LaunchGate(failure);
        _gates.Add(gate);
        return gate;
    }

    public async ValueTask DisposeAsync()
    {
        PtyHostPeerPolicy.ConnectPolicyObserver.Value = null;
        foreach (var gate in _gates) gate.Release();
        _events.Cancel();
        // Not KillAll: a release also waits until the host is gone, which would otherwise linger and
        // write its log into a root that no longer exists.
        foreach (var session in Runtime.List())
            await Runtime.ReleaseSlotAsync(session.SessionId, "test-cleanup", TimeSpan.FromSeconds(5), CancellationToken.None);
        await Runtime.DisposeAsync();
        await UntilAsync(Deleted, $"{_root} was deleted");
    }

    private bool Deleted()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (DirectoryNotFoundException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        return !Directory.Exists(_root);
    }
}
