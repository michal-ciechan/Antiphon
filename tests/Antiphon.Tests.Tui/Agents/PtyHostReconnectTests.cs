using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;
using TUnit.Core.Exceptions;

namespace Antiphon.Tests.Agents;

/// <summary>
/// CARD-2785. The pipe between a runner and a live pty-host is lost. The runner, the host process and the
/// agent's terminal are real.
/// </summary>
[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class PtyHostReconnectTests
{
    private const string Unreachable = "pty_host_unreachable";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    [Test]
    [Timeout(60_000)]
    public async Task C2785_Output_around_lost_pipes_arrives_once_and_in_order(CancellationToken ct)
    {
        await using var agent = await Agent.StartAgentAsync(
            "i=0; while [ $i -lt 300 ]; do echo line-$i; i=$((i+1)); sleep 0.01; done; exit 7", ct);

        foreach (var line in new[] { "line-20", "line-90", "line-160" })
        {
            await agent.UntilAsync(() => agent.Output.Contains(line, StringComparison.Ordinal), line);
            await agent.LosePipeAsync();
        }

        await agent.UntilAsync(() => agent.Exits.Length > 0, "the exit was reported");
        (agent.Output == agent.Log).ShouldBeTrue($"the whole stream, got {agent.Output.Length} of {agent.Log.Length} characters");
        agent.Output.ShouldContain("line-299");
        agent.Sequences.ShouldBe(Enumerable.Range(1, agent.Sequences.Length).Select(i => (long)i));
        (await agent.Runner.Runtime.GetSnapshotAsync(agent.Id, ct)).RawOutput.ShouldBe(agent.Log);
        agent.Connections.ShouldBe(4, "one for each loss, and none beside another");
        agent.Exits.ShouldHaveSingleItem().ExitCode.ShouldBe(7);
        await agent.ShouldBeGoneAsync();
    }

    [Test]
    [Timeout(60_000)]
    public async Task C2785_An_exit_while_the_pipe_is_lost_is_reported_once_with_its_code(CancellationToken ct)
    {
        await using var agent = await Agent.StartAgentAsync("while [ ! -e go ]; do sleep 0.02; done; echo bye; exit 7", ct, TimeSpan.FromSeconds(1));
        await agent.LosePipeAsync();

        agent.Touch("go");
        await agent.UntilAsync(() => !agent.ChildLives, "the agent ended");
        // The sweep sees a dead process too, but only the host knows how it ended.
        (await agent.Runner.Runtime.SweepVanishedSessionsAsync(new SystemProcessLivenessProbe(), ct)).ShouldBeEmpty();
        await agent.UntilAsync(() => agent.Exits.Length > 0, "the exit was reported");
        await agent.Runner.Runtime.SweepVanishedSessionsAsync(new SystemProcessLivenessProbe(), ct);

        await agent.ShouldBeGoneAsync();
        agent.Exits.ShouldHaveSingleItem().ExitCode.ShouldBe(7);
        agent.Output.TrimEnd().ShouldBe("bye");
    }

    /// <summary>More output than the host keeps. The mirror loses its beginning, but never the middle.</summary>
    [Test]
    [Timeout(60_000)]
    public async Task C2785_After_more_output_than_the_host_keeps_the_buffer_has_no_gap(CancellationToken ct)
    {
        await using var agent = await Agent.StartAgentAsync(
            "echo start; while [ ! -e go ]; do sleep 0.02; done; i=0; while [ $i -lt 600 ]; do echo line-$i; i=$((i+1)); [ $i -lt 400 ] || sleep 0.01; done; sleep 300",
            ct, TimeSpan.FromSeconds(1), replayChars: 1000);
        await agent.UntilAsync(() => agent.Output.Contains("start"), "the agent runs");
        await agent.LosePipeAsync();
        agent.Touch("go");

        await agent.UntilAsync(() => agent.Output.TrimEnd().EndsWith("line-599", StringComparison.Ordinal), "the last output arrived");

        var buffer = (await agent.Runner.Runtime.GetSnapshotAsync(agent.Id, ct)).RawOutput;
        buffer.Length.ShouldBeGreaterThan(900);
        agent.Log.ShouldEndWith(buffer);
        agent.Sequences.SequenceEqual(agent.Sequences.Distinct().Order()).ShouldBeTrue("nothing twice");
        agent.Sequences.Zip(agent.Sequences.Skip(1)).Count(pair => pair.Second != pair.First + 1).ShouldBe(1, "one gap, at the loss");
        agent.Names.Count(name => name == SessionRunnerEventNames.SessionAdopted).ShouldBe(1, "open terminals read the buffer again");
    }

    /// <summary>Its effect is unknown, so nobody but the caller may decide to type it again.</summary>
    [Test]
    [Timeout(60_000)]
    public async Task C2785_An_input_under_way_at_the_loss_is_not_sent_again(CancellationToken ct)
    {
        await using var agent = await Agent.StartAgentAsync(
            "stty raw -echo; echo ready; while [ ! -e go ]; do sleep 0.02; done; cat > typed", ct);
        await agent.UntilAsync(() => agent.Output.Contains("ready"), "the agent runs");
        var first = new string('a', 20 * 1024);
        (await agent.SendAsync(first).WaitAsync(Wait, ct)).Kind.ShouldBe(PhoneHomeFrameKind.Result);
        var stuck = agent.SendAsync(new string('b', 1024 * 1024));
        stuck.IsCompleted.ShouldBeFalse("the agent does not read yet");

        await agent.LosePipeAsync();
        (await stuck.WaitAsync(Wait, ct)).Kind.ShouldBe(PhoneHomeFrameKind.Error);
        agent.Touch("go");
        await agent.UntilAsync(() => agent.Connections == 2, "the runner reconnected");

        await agent.UntilAsync(() => agent.SendAsync("last").GetAwaiter().GetResult().Kind == PhoneHomeFrameKind.Result, "the session takes input");
        await agent.UntilAsync(() => agent.Read("typed").EndsWith("last", StringComparison.Ordinal), "it was typed");
        agent.Read("typed").ShouldBe(first + "last");
    }

    /// <summary>Between two attempts, and in an attempt that a host which does not answer holds up.</summary>
    [Test]
    [Arguments("kill", false)]
    [Arguments("kill", true)]
    [Arguments("kill-generation", false)]
    [Arguments("kill-generation", true)]
    [Arguments("release", false)]
    [Arguments("release", true)]
    [Timeout(60_000)]
    public async Task C2785_A_stop_wins_over_a_reconnect(string stop, bool attempting, CancellationToken ct)
    {
        await using var agent = await Agent.StartAgentAsync("sleep 300", ct, attempting ? TimeSpan.FromMilliseconds(10) : TimeSpan.FromSeconds(2));
        if (attempting)
            agent.SignalHost("STOP");
        await agent.LosePipeAsync();
        await Task.Delay(300, ct);
        var runtime = agent.Runner.Runtime;
        var bound = TimeSpan.FromSeconds(1);

        await (stop switch
        {
            "kill" => runtime.KillAsync(agent.Id, bound, CancellationToken.None),
            "kill-generation" => (Task)runtime.KillGenerationAsync(agent.Id, agent.Runner.Generation, bound, CancellationToken.None),
            _ => runtime.ReleaseSlotAsync(agent.Id, "test", bound, CancellationToken.None),
        }).WaitAsync(TimeSpan.FromSeconds(8), ct);

        await agent.ShouldBeGoneAsync();
        await agent.UntilAsync(() => agent.Exits.Length > 0, "the exit was reported");
        agent.Exits.ShouldHaveSingleItem().ExitReason.ShouldBe("KilledByRequest");
        if (stop != "release")
            runtime.Get(agent.Id).Status.ShouldBe("Exited");
        await Task.Delay(2500, ct);
        agent.Connections.ShouldBe(1, "the reconnect gave up");
        agent.Exits.Length.ShouldBe(1);
    }

    [Test]
    [Timeout(60_000)]
    public async Task C2785_A_relaunch_during_a_reconnect_is_not_disturbed_by_it(CancellationToken ct)
    {
        await using var agent = await Agent.StartAgentAsync("sleep 300", ct, TimeSpan.FromSeconds(1));
        await agent.LosePipeAsync();
        await agent.Runner.Runtime.KillGenerationAsync(agent.Id, agent.Runner.Generation, TimeSpan.FromSeconds(1), CancellationToken.None);
        await agent.ShouldBeGoneAsync();
        var next = agent.Runner.Request with { Args = ["-c", "cat"], AcceptedStartedAt = agent.Runner.Generation.AddSeconds(1) };

        var launched = await agent.Runner.LaunchAsync(next, CancellationToken.None).WaitAsync(Wait, ct);
        launched.Kind.ShouldBe(PhoneHomeFrameKind.Result, launched.ErrorDetail);
        await Task.Delay(1500, ct);

        (await agent.SendAsync("hello").WaitAsync(Wait, ct)).Kind.ShouldBe(PhoneHomeFrameKind.Result);
        await agent.UntilAsync(() => agent.Output.Contains("hello"), "the new agent echoes");
        var session = await agent.Runner.GetAsync();
        (session.Status, session.AcceptedStartedAt).ShouldBe(("Running", next.AcceptedStartedAt));
        agent.Connections.ShouldBe(2, "one for each generation");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [Timeout(60_000)]
    public async Task C2785_A_runner_that_stops_during_a_reconnect_leaves_the_host_to_the_next_one(bool attempting, CancellationToken ct)
    {
        await using var agent = await Agent.StartAgentAsync("echo ready; sleep 300", ct, attempting ? TimeSpan.FromMilliseconds(10) : TimeSpan.FromSeconds(1));
        await agent.UntilAsync(() => agent.Output.Contains("ready"), "the agent runs");
        if (attempting)
            agent.SignalHost("STOP");
        await agent.LosePipeAsync();
        await Task.Delay(300, ct);

        await agent.Runner.Runtime.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);

        if (attempting)
            agent.SignalHost("CONT");
        agent.ChildLives.ShouldBeTrue();
        await using var next = agent.NewRuntime();
        await next.AdoptOrphanedHostsAsync(new SystemProcessLivenessProbe(), CancellationToken.None);
        next.List().ShouldHaveSingleItem().Status.ShouldBe("Running");
        await Task.Delay(1500, ct);
        next.List().ShouldHaveSingleItem().Status.ShouldBe("Running", "the old runner took no pipe from it");
        await next.ReleaseSlotAsync(agent.Id, "test", TimeSpan.FromSeconds(5), CancellationToken.None);
        await agent.ShouldBeGoneAsync();
    }

    /// <summary>The runner has one lock for the changes of all sessions.</summary>
    [Test]
    [Timeout(60_000)]
    public async Task C2785_A_reconnect_holds_up_no_other_session(CancellationToken ct)
    {
        await using var agent = await Agent.StartAgentAsync("sleep 300", ct, TimeSpan.FromMilliseconds(100));
        agent.SignalHost("STOP");
        await agent.LosePipeAsync();
        var elapsed = Stopwatch.StartNew();

        for (var i = 0; i < 3; i++)
        {
            var other = agent.Runner.Request with { SessionId = Guid.NewGuid() };
            await PassesAsync(agent.Runner.LaunchAsync(other, CancellationToken.None));
            await PassesAsync(agent.Runner.Dispatcher.DispatchAsync(PhoneHomeLaunchRunner.Frame(PhoneHomeOperation.ReleaseSlot,
                new { sessionId = other.SessionId, reason = "test" }), CancellationToken.None));
        }

        elapsed.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10));
        (await agent.Runner.GetAsync()).Pending.ShouldBeNull("it still reconnects");
        agent.SignalHost("CONT");
        await agent.UntilAsync(() => agent.Connections == 2, "the runner reconnected");

        async Task PassesAsync(Task<PhoneHomeFrame> command)
        {
            var reply = await command.WaitAsync(TimeSpan.FromSeconds(10), ct);
            reply.Kind.ShouldBe(PhoneHomeFrameKind.Result, reply.ErrorDetail);
        }
    }

    [Test]
    [Arguments("release")]
    [Arguments("agent-ends")]
    [Arguments("runner-restarts")]
    [Timeout(60_000)]
    public async Task C2785_A_pipe_that_is_lost_again_and_again_ends_in_a_held_session(string then, CancellationToken ct)
    {
        await using var agent = await Agent.StartAgentAsync("while [ ! -e go ]; do sleep 0.02; done", ct, TimeSpan.FromMilliseconds(5));
        var runtime = agent.Runner.Runtime;
        while (runtime.Get(agent.Id).Pending is null)
        {
            await agent.LosePipeAsync(); // Nothing happens while the last one is still lost.
            await Task.Delay(1, ct);
        }

        var held = runtime.Get(agent.Id);
        (held.Status, held.Pending).ShouldBe(("Starting", Unreachable));
        agent.Connections.ShouldBeInRange(2, 9);
        (await agent.SendAsync("x").WaitAsync(Wait, ct)).Kind.ShouldBe(PhoneHomeFrameKind.Error);
        (await runtime.SweepVanishedSessionsAsync(new SystemProcessLivenessProbe(), ct)).ShouldBeEmpty();
        agent.ChildLives.ShouldBeTrue("nothing here may end an agent that works");
        agent.Exits.ShouldBeEmpty();

        switch (then)
        {
            case "release":
                await runtime.ReleaseSlotAsync(agent.Id, "test", TimeSpan.FromSeconds(1), CancellationToken.None).WaitAsync(Wait, ct);
                await agent.ShouldBeGoneAsync();
                await agent.UntilAsync(() => agent.Exits.Length > 0, "the exit was reported");
                agent.Exits.ShouldHaveSingleItem().ExitReason.ShouldBe("KilledByRequest");
                break;
            case "agent-ends":
                agent.Touch("go");
                await agent.UntilAsync(() => !agent.ChildLives, "the agent ended");
                await runtime.SweepVanishedSessionsAsync(new SystemProcessLivenessProbe(), ct);
                var ended = runtime.Get(agent.Id);
                (ended.Status, ended.Pending, ended.ExitCode).ShouldBe(("Exited", null, null));
                await agent.UntilAsync(() => agent.Exits.Length > 0, "the exit was reported");
                break;
            default:
                await runtime.DisposeAsync();
                await using (var next = agent.NewRuntime())
                {
                    await next.AdoptOrphanedHostsAsync(new SystemProcessLivenessProbe(), CancellationToken.None);
                    next.List().ShouldHaveSingleItem().Status.ShouldBe("Running");
                    await next.ReleaseSlotAsync(agent.Id, "test", TimeSpan.FromSeconds(5), CancellationToken.None);
                }
                await agent.ShouldBeGoneAsync();
                break;
        }
    }

    [Test]
    [Timeout(60_000)]
    public async Task C2785_A_tracked_execution_is_not_reconnected(CancellationToken ct)
    {
        await using var agent = await Agent.StartAgentAsync("sleep 300", ct, TimeSpan.FromMilliseconds(5));
        var session = agent.Runner.Runtime.SessionForTests(agent.Id);
        var binding = typeof(SessionRunnerRuntime.RunnerSession).GetProperty("VerificationBinding",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).ShouldNotBeNull();
        binding.SetValue(session, new VerificationExecutionBinding(Guid.NewGuid(), new(Guid.NewGuid(), Guid.NewGuid(), new string('a', 40)),
            new(agent.Id, agent.Runner.Generation),
            new("/tmp", "/tmp/.git", "/tmp/snapshot", "/tmp/.git/worktrees/snapshot", "feat/c2785", Guid.NewGuid()),
            VerificationCustodyBackends.LinuxCgroup, Guid.NewGuid()));

        await agent.LosePipeAsync();
        await Task.Delay(500, ct);

        agent.Connections.ShouldBe(1);
        binding.SetValue(session, null); // The cleanup releases an ordinary session.
    }

    private sealed class Agent : IAsyncDisposable
    {
        private readonly CancellationTokenSource _subscription = new();
        private readonly List<RunnerServerSentEvent> _events = [];
        private int _hostPid;
        private int _childPid;
        private DateTime _childStart;
        private CancellationTokenRegistration _timeout;

        private Agent(string script, TimeSpan delay, int? replayChars)
        {
            Runner = new PhoneHomeLaunchRunner(["-c", script], replayChars: replayChars);
            Runner.Runtime.HostReconnectDelay = delay;
            _ = CollectAsync(Runner.Runtime.Subscribe(_subscription.Token));
        }

        public PhoneHomeLaunchRunner Runner { get; }
        public Guid Id => Runner.SessionId;
        private string Root => Path.GetDirectoryName(Runner.Request.Cwd)!;

        public static async Task<Agent> StartAgentAsync(string script, CancellationToken timeout, TimeSpan? delay = null, int? replayChars = null)
        {
            if (OperatingSystem.IsWindows())
                throw new SkipTestException("The agent is a Unix shell script.");
            var agent = new Agent(script, delay ?? TimeSpan.FromMilliseconds(50), replayChars);
            var launched = await agent.Runner.LaunchAsync(CancellationToken.None).WaitAsync(Wait);
            launched.Kind.ShouldBe(PhoneHomeFrameKind.Result, launched.ErrorDetail);
            var session = await agent.Runner.GetAsync();
            agent._hostPid = session.HostPid.ShouldNotBeNull();
            agent._childPid = session.Pid.ShouldNotBeNull();
            agent._childStart = session.StartedAt;
            agent._timeout = timeout.Register(agent.KillHost);
            return agent;
        }

        private async Task CollectAsync(ChannelReader<RunnerServerSentEvent> events)
        {
            await foreach (var one in events.ReadAllAsync())
                lock (_events) _events.Add(one);
        }

        private T[] Of<T>(string name)
        {
            lock (_events)
                return [.. _events.Where(one => one.EventName == name).Select(one => JsonSerializer.Deserialize<T>(one.Json)!)];
        }

        public string[] Names { get { lock (_events) return [.. _events.Select(one => one.EventName)]; } }
        public string Output => string.Concat(Of<RunnerOutputEvent>(SessionRunnerEventNames.SessionOutput).Where(one => one.SessionId == Id).Select(one => one.Text));
        public long[] Sequences => [.. Of<RunnerOutputEvent>(SessionRunnerEventNames.SessionOutput).Select(one => one.Sequence)];
        public RunnerSessionExitedEvent[] Exits => Of<RunnerSessionExitedEvent>(SessionRunnerEventNames.SessionExited);
        public string Log => File.ReadAllText(Path.Combine(Root, $"{Id:N}.ansi.log"));

        /// <summary>How many clients the host has served, one after the other.</summary>
        public int Connections
        {
            get
            {
                var file = Directory.GetFiles(Root, $"{Id:N}.log", SearchOption.AllDirectories).ShouldHaveSingleItem();
                var lines = File.ReadAllLines(file).Where(line => line.Contains("] Runner ")).Select(line => line.Contains("Runner connected")).ToArray();
                lines.Where((connected, i) => connected != (i % 2 == 0)).ShouldBeEmpty("a client only after the one before it");
                return lines.Count(connected => connected);
            }
        }

        public bool ChildLives => new SystemProcessLivenessProbe().IsAlive(_childPid, _childStart);

        public Task LosePipeAsync() => Runner.Runtime.SessionForTests(Id).ClosePipeForTestAsync().AsTask();
        public void Touch(string name) => File.WriteAllText(Path.Combine(Runner.Request.Cwd!, name), "");
        public string Read(string name) => File.Exists(Path.Combine(Runner.Request.Cwd!, name)) ? File.ReadAllText(Path.Combine(Runner.Request.Cwd!, name)) : "";
        public Task UntilAsync(Func<bool> reached, string what) => PhoneHomeLaunchRunner.UntilAsync(reached, what);

        public Task<PhoneHomeFrame> SendAsync(string input) => Runner.Dispatcher.DispatchAsync(
            PhoneHomeLaunchRunner.Frame(PhoneHomeOperation.Input, new { sessionId = Id, input }), CancellationToken.None);

        public void SignalHost(string signal)
        {
            using var kill = Process.Start("/bin/kill", [$"-{signal}", _hostPid.ToString()]);
            kill.WaitForExit();
            kill.ExitCode.ShouldBe(0);
        }

        public SessionRunnerRuntime NewRuntime() => new(
            Options.Create(new SessionRunnerSettings { SessionLogPath = Root, PtyHostLingerHours = 0.02, CpuWatchdogEnabled = false }),
            NullLogger<SessionRunnerRuntime>.Instance);

        public async Task ShouldBeGoneAsync()
        {
            var probe = new SystemProcessLivenessProbe();
            foreach (var pid in new[] { _hostPid, _childPid })
                await UntilAsync(() => probe.TryGetStartTimeUtc(pid) is null, $"process {pid} ended");
        }

        private void KillHost()
        {
            try
            {
                using var host = Process.GetProcessById(_hostPid);
                host.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { /* It has ended. */ }
        }

        public async ValueTask DisposeAsync()
        {
            await Runner.DisposeAsync();
            _timeout.Dispose();
            _subscription.Cancel();
        }
    }
}
