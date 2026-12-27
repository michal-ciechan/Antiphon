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
/// CARD-2780. An agent that does not read its terminal for a while blocks its healthy pty-host in the
/// write to the terminal, so the host takes no command either. The runner, the host process and the
/// terminal are real; the agent reads only when the test says so.
/// </summary>
[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class PtyHostSlowReaderTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    // Longer than every write of a healthy host takes, so a limit on a write would show here.
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(2);

    // The first fills the terminal's buffer; the second exceeds what the pipe holds on any platform.
    private static readonly string First = new('a', 20 * 1024);
    private static readonly string Second = new('b', 1024 * 1024);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C2780_An_agent_that_pauses_its_reading_gets_every_input_once(bool connectionDrops)
    {
        await using var agent = await PausedAgent.StartAsync(First.Length + Second.Length + 4);
        using var connection = new CancellationTokenSource();
        var stuck = await agent.FillAsync(connection.Token);

        await Task.Delay(Pause);

        stuck.IsCompleted.ShouldBeFalse("the agent has not read yet");
        if (connectionDrops)
        {
            // The runner reconnects only when every request of the old connection has ended.
            connection.Cancel();
            await Should.ThrowAsync<OperationCanceledException>(() => stuck.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        var next = agent.SendAsync("last", CancellationToken.None);
        agent.Read();

        (await next.WaitAsync(Wait)).Kind.ShouldBe(PhoneHomeFrameKind.Result);
        if (!connectionDrops)
            (await stuck.WaitAsync(Wait)).Kind.ShouldBe(PhoneHomeFrameKind.Result);
        await PhoneHomeLaunchRunner.UntilAsync(() => agent.Typed.Length == First.Length + Second.Length + 4, "everything was typed");
        (agent.Typed == First + Second + "last").ShouldBeTrue("each input once and in order");
        (await agent.Runner.GetAsync()).Status.ShouldBe("Running");
    }

    [Test]
    [Arguments("kill")]
    [Arguments("kill-generation")]
    [Arguments("release")]
    [Arguments("kill-all")]
    public async Task C2780_A_stop_ends_an_agent_that_does_not_read(string stop)
    {
        await using var agent = await PausedAgent.StartAsync(1);
        var stuck = await agent.FillAsync(CancellationToken.None);
        var behind = agent.SendAsync("behind", CancellationToken.None);
        var bound = TimeSpan.FromMilliseconds(500);
        var runtime = agent.Runner.Runtime;
        var id = agent.Runner.SessionId;

        var stopped = await (stop switch
        {
            "kill" => runtime.KillAsync(id, bound, CancellationToken.None),
            "kill-generation" => KillGenerationAsync(),
            "release" => runtime.ReleaseSlotAsync(id, "test", bound, CancellationToken.None),
            _ => KillAllAsync(),
        }).WaitAsync(TimeSpan.FromSeconds(10));

        stopped.Status.ShouldBe("Exited");
        stopped.ExitReason.ShouldBe("KilledByRequest");
        await agent.ShouldBeGoneAsync();
        foreach (var input in new[] { stuck, behind })
            (await input.WaitAsync(Wait)).Kind.ShouldBe(PhoneHomeFrameKind.Error);

        async Task<RunnerSessionDto> KillGenerationAsync()
        {
            (await runtime.KillGenerationAsync(id, agent.Runner.Generation, bound, CancellationToken.None))
                .Outcome.ShouldBe(KillGenerationOutcomes.Killed);
            return await runtime.GetAsync(id, CancellationToken.None);
        }
        async Task<RunnerSessionDto> KillAllAsync() =>
            (await runtime.KillAllAsync(bound, CancellationToken.None)).ShouldHaveSingleItem();
    }

    /// <summary>A resize waits for the host under the lock that every stop needs, too.</summary>
    [Test]
    public async Task C2780_A_stop_does_not_wait_for_a_resize_that_waits_for_the_host()
    {
        await using var agent = await PausedAgent.StartAsync(1);
        await agent.FillAsync(CancellationToken.None);
        PhoneHomeFrame Resize(int cols) => PhoneHomeLaunchRunner.Frame(PhoneHomeOperation.Resize, new { sessionId = agent.Runner.SessionId, cols, rows = 40 });
        // Called here, not on the pool: the first holds the lock, the second waits for it.
        var resizes = new[] { 100, 101 }.Select(cols => agent.Runner.Dispatcher.DispatchAsync(Resize(cols), CancellationToken.None)).ToArray();

        var released = await agent.Runner.Dispatcher.DispatchAsync(PhoneHomeLaunchRunner.Frame(
            PhoneHomeOperation.ReleaseSlot, new { sessionId = agent.Runner.SessionId, reason = "test" }), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(15));

        released.Kind.ShouldBe(PhoneHomeFrameKind.Result, released.ErrorDetail);
        await agent.ShouldBeGoneAsync();
        await Task.WhenAll(resizes).WaitAsync(Wait);
    }

    /// <summary>A runner that stops leaves its hosts to the next one, also with a command under way.</summary>
    [Test]
    public async Task C2780_A_runner_that_stops_leaves_a_host_that_does_not_read_to_the_next_runner()
    {
        await using var agent = await PausedAgent.StartAsync(First.Length);
        var stuck = await agent.FillAsync(CancellationToken.None);

        await agent.Runner.Runtime.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        (await stuck.WaitAsync(Wait)).Kind.ShouldBe(PhoneHomeFrameKind.Error);
        agent.Read();
        await PhoneHomeLaunchRunner.UntilAsync(() => agent.Typed.Length == First.Length, "the first input was typed");
        await using var next = agent.NewRuntime();
        await next.AdoptOrphanedHostsAsync(new SystemProcessLivenessProbe(), CancellationToken.None);
        next.List().ShouldHaveSingleItem().Status.ShouldBe("Running");
        await next.ReleaseSlotAsync(agent.Runner.SessionId, "test", TimeSpan.FromSeconds(5), CancellationToken.None);
        await agent.ShouldBeGoneAsync();
    }

    private sealed class PausedAgent : IAsyncDisposable
    {
        private int _hostPid;
        private int _childPid;

        private PausedAgent(int length) => Runner = new PhoneHomeLaunchRunner(["-c",
            $"stty raw -echo; : > ready; while [ ! -e go ]; do sleep 0.05; done; head -c {length} > typed; exec sleep 300"]);

        public PhoneHomeLaunchRunner Runner { get; }
        private string PathOf(string name) => Path.Combine(Runner.Request.Cwd!, name);
        public string Typed => File.Exists(PathOf("typed")) ? File.ReadAllText(PathOf("typed")) : "";

        public static async Task<PausedAgent> StartAsync(int length)
        {
            if (OperatingSystem.IsWindows())
                throw new SkipTestException("The paused agent is a Unix shell script.");
            var agent = new PausedAgent(length);
            var launched = await agent.Runner.LaunchAsync(CancellationToken.None).WaitAsync(Wait);
            launched.Kind.ShouldBe(PhoneHomeFrameKind.Result, launched.ErrorDetail);
            var session = await agent.Runner.GetAsync();
            agent._hostPid = session.HostPid.ShouldNotBeNull();
            agent._childPid = session.Pid.ShouldNotBeNull();
            await PhoneHomeLaunchRunner.UntilAsync(() => File.Exists(agent.PathOf("ready")), "the agent runs");
            return agent;
        }

        /// <summary>Returns the input that the host does not take.</summary>
        public async Task<Task<PhoneHomeFrame>> FillAsync(CancellationToken connection)
        {
            (await SendAsync(First, CancellationToken.None).WaitAsync(Wait)).Kind.ShouldBe(PhoneHomeFrameKind.Result);
            var stuck = SendAsync(Second, connection);
            stuck.IsCompleted.ShouldBeFalse("the host waits for the agent");
            return stuck;
        }

        // Called on the test's thread, so the write has begun when this returns.
        public Task<PhoneHomeFrame> SendAsync(string input, CancellationToken connection) =>
            Runner.Dispatcher.DispatchAsync(PhoneHomeLaunchRunner.Frame(
                PhoneHomeOperation.Input, new { sessionId = Runner.SessionId, input }), connection);

        public void Read() => File.WriteAllText(PathOf("go"), "");

        public SessionRunnerRuntime NewRuntime() => new(
            Options.Create(new SessionRunnerSettings
            {
                SessionLogPath = Path.GetDirectoryName(Runner.Request.Cwd)!, PtyHostLingerHours = 0.02, CpuWatchdogEnabled = false,
            }), NullLogger<SessionRunnerRuntime>.Instance);

        public async Task ShouldBeGoneAsync()
        {
            var probe = new SystemProcessLivenessProbe();
            foreach (var pid in new[] { _hostPid, _childPid })
                await PhoneHomeLaunchRunner.UntilAsync(() => probe.TryGetStartTimeUtc(pid) is null, $"process {pid} ended");
        }

        public async ValueTask DisposeAsync()
        {
            Read();
            await Runner.DisposeAsync();
        }
    }
}
