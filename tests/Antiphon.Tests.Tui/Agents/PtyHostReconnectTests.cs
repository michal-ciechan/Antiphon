using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using System.Threading.Channels;
using Antiphon.PtyHost.Protocol;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.TestSupport;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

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

    [NativeLinuxOnly("The agent is a Unix shell script.", RunsOnMacOs = true)]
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

    [NativeLinuxOnly("The agent is a Unix shell script.", RunsOnMacOs = true)]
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
    [NativeLinuxOnly("The agent is a Unix shell script.", RunsOnMacOs = true)]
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

    /// <summary>The first attempt starts the buffer again and is lost. The second one has nothing left to start again.</summary>
    [NativeLinuxOnly("The agent is a Unix shell script.", RunsOnMacOs = true)]
    [Test]
    [Timeout(60_000)]
    public async Task C2785_A_pipe_lost_during_the_attach_is_reconnected_again(CancellationToken ct)
    {
        await using var agent = await Agent.StartAgentAsync(
            "echo start; while [ ! -e go ]; do sleep 0.02; done; i=0; while [ $i -lt 400 ]; do echo line-$i; i=$((i+1)); done; cat",
            ct, TimeSpan.FromSeconds(1), replayChars: 1000);
        await agent.UntilAsync(() => agent.Output.Contains("start"), "the agent runs");
        var attempts = 0;
        agent.Session.ReconnectStepForTest = step =>
            step == "attached" && ++attempts == 1 ? agent.LosePipeAsync() : Task.CompletedTask;
        await agent.LosePipeAsync();
        agent.Touch("go");

        await agent.UntilAsync(() => agent.Names.Contains(SessionRunnerEventNames.SessionAdopted), "open terminals read the buffer again");

        attempts.ShouldBe(2);
        await agent.UntilAsync(() => agent.Output.Contains("line-399"), "the last output arrived");
        agent.Log.ShouldEndWith((await agent.Runner.Runtime.GetSnapshotAsync(agent.Id, ct)).RawOutput);
        (await agent.SendAsync("hello").WaitAsync(Wait, ct)).Kind.ShouldBe(PhoneHomeFrameKind.Result);
        await agent.UntilAsync(() => agent.Output.Contains("hello"), "the agent echoes");
        agent.Names.Count(name => name == SessionRunnerEventNames.SessionAdopted).ShouldBe(1);
    }

    /// <summary>Its effect is unknown, so nobody but the caller may decide to type it again.</summary>
    [NativeLinuxOnly("The agent is a Unix shell script.", RunsOnMacOs = true)]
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
    [NativeLinuxOnly("The agent is a Unix shell script.", RunsOnMacOs = true)]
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

    [NativeLinuxOnly("The agent is a Unix shell script.", RunsOnMacOs = true)]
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

    [NativeLinuxOnly("The agent is a Unix shell script.", RunsOnMacOs = true)]
    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    [Timeout(60_000)]
    public async Task C2785_A_runner_that_stops_during_a_reconnect_leaves_the_host_to_the_next_one(bool attempting, bool connected, CancellationToken ct)
    {
        await using var agent = await Agent.StartAgentAsync("echo ready; sleep 300", ct, attempting ? TimeSpan.FromMilliseconds(10) : TimeSpan.FromSeconds(1));
        await agent.UntilAsync(() => agent.Output.Contains("ready"), "the agent runs");
        var stopped = new TaskCompletionSource();
        if (connected)
            agent.Session.ReconnectStepForTest = async step =>
            {
                if (step == "connected")
                    await agent.Runner.Runtime.DisposeAsync();
                stopped.TrySetResult();
            };
        else if (attempting)
            agent.SignalHost("STOP");
        await agent.LosePipeAsync();
        if (connected)
            await stopped.Task.WaitAsync(Wait, ct);
        else
            await Task.Delay(300, ct);

        await agent.Runner.Runtime.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);

        if (attempting && !connected)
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
    [NativeLinuxOnly("The agent is a Unix shell script.", RunsOnMacOs = true)]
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

    [NativeLinuxOnly("The agent is a Unix shell script.", RunsOnMacOs = true)]
    [Test]
    [Arguments("release")]
    [Arguments("agent-ends")]
    [Arguments("runner-restarts")]
    [Timeout(60_000)]
    public async Task C2785_A_pipe_that_is_lost_again_and_again_ends_in_a_held_session(string then, CancellationToken ct)
    {
        await using var agent = await Agent.StartAgentAsync("while [ ! -e go ]; do sleep 0.02; done", ct, TimeSpan.FromMilliseconds(20));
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
                await agent.UntilAsync(() => agent.SweepAsync().Result.Count > 0 || agent.Exits.Length > 0, "the exit was reported");
                var ended = runtime.Get(agent.Id);
                (ended.Status, ended.Pending, ended.ExitCode).ShouldBe(("Exited", null, 0));
                await agent.SingleExitAsync();
                await agent.ShouldBeGoneAsync();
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

    /// <summary>A host that did not answer for longer than all attempts take, for example a suspended one.</summary>
    [NativeLinuxOnly("The agent is a Unix shell script.", RunsOnMacOs = true)]
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [Timeout(60_000)]
    public async Task C2785_A_held_session_goes_on_when_its_host_answers_again(bool ended, CancellationToken ct)
    {
        await using var agent = await Agent.StartAgentAsync(
            "stty raw -echo; echo ready; while [ ! -e go ]; do sleep 0.02; done; echo later; " + (ended ? "exit 7" : "cat > typed"),
            ct, TimeSpan.FromMilliseconds(20));
        await agent.UntilAsync(() => agent.Output.Contains("ready"), "the agent runs");
        var runtime = agent.Runner.Runtime;
        agent.SignalHost("STOP");
        await agent.LosePipeAsync();
        await agent.UntilAsync(() => runtime.Get(agent.Id).Pending == Unreachable, "the session is held");

        (await runtime.GetSnapshotAsync(agent.Id, ct)).RenderedScreen.ShouldContain("ready", customMessage: "the last screen");
        var refused = await agent.SendAsync("refused").WaitAsync(Wait, ct);
        (refused.ErrorCode, refused.StatusCode).ShouldBe((HerdrProblemTypes.Unreachable, 503));
        refused.ErrorDetail.ShouldNotBeNull().ShouldNotContain("Herdr", Case.Insensitive);
        refused.ErrorDetail.ShouldContain("stop the session");
        if (ended) // The exit comes before the attempt is over, so while the session is held.
            agent.Session.ReconnectStepForTest = step =>
                step == "attached" ? agent.UntilAsync(() => agent.Exits.Length > 0, "the exit was reported") : Task.CompletedTask;
        agent.Touch("go");
        await Task.Delay(300, ct);
        agent.SignalHost("CONT");

        await agent.UntilAsync(() => runtime.Get(agent.Id).Pending is null, "the session is no longer held");
        await agent.UntilAsync(() => agent.Output.Contains("later"), "nothing is missing");
        (agent.Output == agent.Log).ShouldBeTrue();
        if (ended)
        {
            await agent.UntilAsync(() => agent.Exits.Length > 0, "the exit was reported");
            agent.Exits.ShouldHaveSingleItem().ExitCode.ShouldBe(7);
            var session = runtime.Get(agent.Id);
            (session.Status, session.Pending).ShouldBe(("Exited", null));
            await agent.ShouldBeGoneAsync();
            return;
        }

        runtime.Get(agent.Id).Status.ShouldBe("Running");
        (await agent.SendAsync("next").WaitAsync(Wait, ct)).Kind.ShouldBe(PhoneHomeFrameKind.Result);
        await agent.UntilAsync(() => agent.Read("typed") == "next", "only the next input was typed");
        agent.Exits.ShouldBeEmpty();
    }

    /// <summary>
    /// The server defers a message on this answer and charges no attempt. It withholds every later one from
    /// a session whose input is uncertain, so a refused input must leave no trace.
    /// </summary>
    [NativeLinuxOnly("The agent is a Unix shell script.", RunsOnMacOs = true)]
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [Timeout(60_000)]
    public async Task C2785_An_input_while_the_pipe_is_lost_is_deferred_and_the_next_one_arrives(bool conditional, CancellationToken ct)
    {
        await using var agent = await Agent.StartAgentAsync(
            "stty raw -echo; printf '────────────────────\\r\\n❯ \\r\\n────────────────────\\r\\n? for shortcuts'; cat > typed",
            ct, TimeSpan.FromSeconds(2));
        await agent.UntilAsync(() => agent.Output.Contains("shortcuts"), "the agent runs");
        await using var host = await PhoneHomeTestHost.StartAsync();
        using var service = agent.Runner.ConnectTo(host);
        await service.StartAsync(ct);
        try
        {
            host.Directory.MarkRecovered(await host.WaitLiveAsync());
            var client = host.Directory.Resolve(host.AllowedRunnerId);
            var before = (await client.GetSnapshotAsync(agent.Id, ct)).Dialog;
            DialogDeliveryAdmission.Describe(before, agent.Id, agent.Runner.Generation).ShouldBeNull("the server may type");
            await agent.LosePipeAsync();

            // The queue defers on both, and on both it keeps a body that waits for its Enter.
            if (conditional)
            {
                (await Should.ThrowAsync<ProviderDialogInputRefusedException>(() => TypeAsync("refused")))
                    .Reason.ShouldBe(ConditionalInputOutcomes.ObservationUnknown);
            }
            else
            {
                var refused = await Should.ThrowAsync<ServiceUnavailableException>(() => TypeAsync("refused"));
                refused.Code.ShouldBe(HerdrProblemTypes.Unreachable);
                refused.Message.ShouldNotContain("Herdr", Case.Insensitive);
            }

            await agent.UntilAsync(() => agent.Connections == 2, "the runner reconnected");
            await agent.UntilAsync(() => !agent.Session.IsReconnecting, "the session takes input");
            var after = (await client.GetSnapshotAsync(agent.Id, ct)).Dialog;
            DialogDeliveryAdmission.Describe(after, agent.Id, agent.Runner.Generation).ShouldBeNull("the server may still type");
            after.ShouldNotBeNull().InputRevision.ShouldBe(before!.InputRevision, "the refused input was not recorded");
            await TypeAsync("next");
            await agent.UntilAsync(() => agent.Read("typed") == "next", "only the next input was typed");

            async Task TypeAsync(string text)
            {
                if (!conditional)
                {
                    await client.SendInputAsync(agent.Id, text, ct);
                    return;
                }

                var dialog = (await client.GetSnapshotAsync(agent.Id, ct)).Dialog;
                ProviderDialogObservationService.RequireWritten(await client.SendConditionalInputAsync(agent.Id,
                    ProviderDialogObservationService.Request(dialog, agent.Id, agent.Runner.Generation, text), ct));
            }
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    /// <summary>The pipe name is no identity: something else can answer at it.</summary>
    [NativeLinuxOnly("The agent is a Unix shell script.", RunsOnMacOs = true)]
    [Test]
    [Timeout(60_000)]
    public async Task C2785_A_reconnect_attaches_to_no_other_host(CancellationToken ct)
    {
        await using var agent = await Agent.StartAgentAsync("sleep 300", ct, TimeSpan.FromSeconds(1));
        var name = PtyHostProtocol.PipeNameFor(agent.Id);
        await agent.LosePipeAsync();
        await agent.UntilAsync(() => !agent.HasClient && File.Exists(name), "the host listens again");
        File.Move(name, name + ".real");
        await using (var other = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
        {
            await other.WaitForConnectionAsync(ct);
            (await PtyHostFraming.ReadAsync(other, ct)).ShouldBeOfType<HelloMessage>();
            var ack = agent.Session.HostHelloForTest with { HostInstanceId = Guid.NewGuid() };
            await PtyHostFraming.WriteAsync(other, ack, ct);
            (await PtyHostFraming.ReadAsync(other, ct)).ShouldBeNull("the runner leaves without an attach");
        }

        File.Move(name + ".real", name);
        await agent.UntilAsync(() => agent.Connections == 2 && !agent.Session.IsReconnecting, "the runner found the real host");
        agent.Runner.Runtime.Get(agent.Id).Status.ShouldBe("Running");
    }

    /// <summary>A stop has already taken the lost client, so it would not know of a new one.</summary>
    [NativeLinuxOnly("The agent is a Unix shell script.", RunsOnMacOs = true)]
    [Test]
    [Timeout(60_000)]
    public async Task C2785_A_stop_that_comes_when_a_new_client_is_connected_gets_no_new_client(CancellationToken ct)
    {
        await using var agent = await Agent.StartAgentAsync("cat", ct);
        IDisposable? stop = null;
        agent.Session.ReconnectStepForTest = step =>
        {
            if (step == "connected")
                stop ??= agent.Session.BeginStop();
            return Task.CompletedTask;
        };

        await agent.LosePipeAsync();
        await agent.UntilAsync(() => stop is not null && agent.Connections == 2, "the runner connected");
        await agent.UntilAsync(() => !agent.HasClient, "it left again");
        await Task.Delay(500, ct);
        agent.Connections.ShouldBe(2, "and does not come back during the stop");

        stop!.Dispose(); // A stop that did not happen.
        await agent.UntilAsync(() => agent.SendAsync("hello").GetAwaiter().GetResult().Kind == PhoneHomeFrameKind.Result, "the session takes input");
        await agent.UntilAsync(() => agent.Output.Contains("hello"), "the agent echoes");
    }

    /// <summary>The attempts connect, but none of them gets to its end.</summary>
    [NativeLinuxOnly("The agent is a Unix shell script.", RunsOnMacOs = true)]
    [Test]
    [Timeout(60_000)]
    public async Task C2785_A_held_session_has_no_client(CancellationToken ct)
    {
        await using var agent = await Agent.StartAgentAsync("cat", ct, TimeSpan.FromMilliseconds(20));
        var fails = true;
        agent.Session.ReconnectStepForTest = step =>
            step == "attached" && Volatile.Read(ref fails) ? Task.FromException(new IOException("test")) : Task.CompletedTask;
        await agent.LosePipeAsync();
        await agent.UntilAsync(() => agent.Runner.Runtime.Get(agent.Id).Pending == Unreachable, "the session is held");

        await Task.Delay(500, ct);
        agent.HasClient.ShouldBeFalse();

        Volatile.Write(ref fails, false);
        await agent.UntilAsync(() => agent.Runner.Runtime.Get(agent.Id).Status == "Running", "the next attempt succeeds");
        agent.HasClient.ShouldBeTrue();
    }

    /// <summary>
    /// The agent of a held session has ended. Its host may still know how, so the sweep asks for one attempt at
    /// once, and ends the host only after that one.
    /// </summary>
    [NativeLinuxOnly("The agent is a Unix shell script.", RunsOnMacOs = true)]
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    [Timeout(60_000)]
    public async Task C2785_The_end_of_an_agent_in_a_held_session_is_asked_of_its_host_once(bool answers, CancellationToken ct)
    {
        await using var agent = await Agent.StartAgentAsync(
            "while [ ! -e go ]; do sleep 0.02; done; echo bye; exit 7", ct, TimeSpan.FromMilliseconds(40)); // Held: an attempt each 9.6 s.
        var fails = true;
        // "connected": that client stays, and the host serves one at a time, so no later attempt reaches it.
        agent.Session.ReconnectStepForTest = step => step == (answers ? "attached" : "connected") && Volatile.Read(ref fails)
            ? Task.FromException(new IOException("test")) : Task.CompletedTask;
        await agent.LosePipeAsync();
        await agent.UntilAsync(() => agent.Runner.Runtime.Get(agent.Id).Pending == Unreachable, "the session is held");
        Volatile.Write(ref fails, false);

        agent.Touch("go");
        await agent.UntilAsync(() => !agent.ChildLives, "the agent ended");
        var elapsed = Stopwatch.StartNew();
        (await agent.SweepAsync()).ShouldBeEmpty("the host may still have the exit");
        await agent.UntilAsync(() => agent.SweepAsync().Result.Count > 0 || agent.Exits.Length > 0, "the exit was reported");

        elapsed.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5), "nobody waits for the next regular attempt");
        var exit = await agent.SingleExitAsync();
        (exit.ExitCode, exit.ExitReason == "ProcessVanished").ShouldBe(answers ? (7, false) : ((int?)null, true));
        agent.Output.TrimEnd().ShouldBe(answers ? "bye" : "");
        await agent.ShouldBeGoneAsync();
    }

    /// <summary>The replay of the output can take longer than the attempt, and the exit comes after it.</summary>
    [NativeLinuxOnly("The agent is a Unix shell script.", RunsOnMacOs = true)]
    [Test]
    [Timeout(60_000)]
    public async Task C2785_A_sweep_right_after_a_reconnect_waits_for_the_exit_but_not_for_ever(CancellationToken ct)
    {
        await using var agent = await Agent.StartAgentAsync("cat", ct);
        await agent.LosePipeAsync();
        await agent.UntilAsync(() => agent.Connections == 2 && !agent.Session.IsReconnecting, "the runner reconnected");

        agent.Runner.Runtime.SweepVanishedSessions(new Dead()).ShouldBeEmpty();

        await agent.UntilAsync(() => agent.Runner.Runtime.SweepVanishedSessions(new Dead()).Count > 0, "a host that owes the exit is given up");
        (await agent.SingleExitAsync()).ExitReason.ShouldBe("ProcessVanished");
        // The sweep also requests host shutdown. It can finish before the collector sees the exit.
        await agent.ShouldBeGoneAsync();
    }

    /// <summary>The runner once took the living host for dead and stopped trying, so nobody is left to ask it for the exit.</summary>
    [NativeLinuxOnly("The agent is a Unix shell script.", RunsOnMacOs = true)]
    [Test]
    [Timeout(60_000)]
    public async Task C2785_A_host_wrongly_taken_for_dead_does_not_hold_back_the_end_of_the_agent(CancellationToken ct)
    {
        await using var agent = await Agent.StartAgentAsync("cat", ct, TimeSpan.FromMilliseconds(400));
        var hostStart = typeof(SessionRunnerRuntime.RunnerSession).GetField("_hostStartTimeUtc",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).ShouldNotBeNull();
        var recorded = hostStart.GetValue(agent.Session);
        hostStart.SetValue(agent.Session, DateTime.UnixEpoch);
        await agent.LosePipeAsync();
        await agent.UntilAsync(() => agent.Runner.Runtime.Get(agent.Id).Pending == Unreachable, "the session is held");
        hostStart.SetValue(agent.Session, recorded);

        await agent.UntilAsync(() => agent.Runner.Runtime.SweepVanishedSessions(new Dead()).Count > 0, "the end was reported");

        (await agent.SingleExitAsync()).ExitReason.ShouldBe("ProcessVanished");
        await agent.ShouldBeGoneAsync();
    }

    private sealed class Dead : IProcessLivenessProbe
    {
        public bool IsAlive(int pid, DateTime startedAtUtc) => false;
        public DateTime? TryGetStartTimeUtc(int pid) => null;
        public string? TryGetProcessName(int pid) => null;
    }

    /// <summary>Nothing can reach an agent again that outlives its host.</summary>
    [NativeLinuxOnly("The agent is a Unix shell script.", RunsOnMacOs = true)]
    [Test]
    [Timeout(60_000)]
    public async Task C2785_A_session_whose_host_died_is_held_at_once(CancellationToken ct)
    {
        await using var agent = await Agent.StartAgentAsync(
            "trap '' HUP; exec >/dev/null 2>&1 </dev/null; echo > ready; while [ ! -e go ]; do sleep 0.05; done", ct, TimeSpan.FromMilliseconds(400));
        await agent.UntilAsync(() => agent.Read("ready") != "", "the agent runs");
        try
        {
            var elapsed = Stopwatch.StartNew();
            agent.SignalHost("KILL");
            await agent.UntilAsync(() => agent.Runner.Runtime.Get(agent.Id).Pending == Unreachable, "the session is held");

            elapsed.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5), "there is nothing to try");
            agent.ChildLives.ShouldBeTrue();
        }
        finally { agent.Touch("go"); }

        await agent.UntilAsync(() => !agent.ChildLives, "the agent ended");
        await agent.Runner.Runtime.SweepVanishedSessionsAsync(new SystemProcessLivenessProbe(), ct);
        agent.Runner.Runtime.Get(agent.Id).Status.ShouldBe("Exited");
    }

    [NativeLinuxOnly("The agent is a Unix shell script.", RunsOnMacOs = true)]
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
        public SessionRunnerRuntime.RunnerSession Session => Runner.Runtime.SessionForTests(Id);
        private string Root => Path.GetDirectoryName(Runner.Request.Cwd)!;

        public static async Task<Agent> StartAgentAsync(string script, CancellationToken timeout, TimeSpan? delay = null, int? replayChars = null)
        {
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

        // A sweep can report a transition before CollectAsync has read its event from the channel.
        public async Task<RunnerSessionExitedEvent> SingleExitAsync()
        {
            await UntilAsync(() => Exits.Length > 0, "the collector received the exit");
            return Exits.ShouldHaveSingleItem();
        }

        public string Log => File.ReadAllText(Path.Combine(Root, $"{Id:N}.ansi.log"));

        /// <summary>How many clients the host has served, one after the other.</summary>
        public int Connections => Clients.Count(connected => connected);
        public bool HasClient => Clients[^1];

        private bool[] Clients
        {
            get
            {
                var file = Directory.GetFiles(Root, $"{Id:N}.log", SearchOption.AllDirectories).ShouldHaveSingleItem();
                var lines = File.ReadAllLines(file).Where(line => line.Contains("] Runner ")).Select(line => line.Contains("Runner connected")).ToArray();
                lines.Where((connected, i) => connected != (i % 2 == 0)).ShouldBeEmpty("a client only after the one before it");
                return lines;
            }
        }

        public bool ChildLives => new SystemProcessLivenessProbe().IsAlive(_childPid, _childStart);

        public Task LosePipeAsync() => Runner.Runtime.SessionForTests(Id).ClosePipeForTestAsync().AsTask();
        public void Touch(string name) => File.WriteAllText(Path.Combine(Runner.Request.Cwd!, name), "");
        public string Read(string name) => File.Exists(Path.Combine(Runner.Request.Cwd!, name)) ? File.ReadAllText(Path.Combine(Runner.Request.Cwd!, name)) : "";
        public Task UntilAsync(Func<bool> reached, string what) => PhoneHomeLaunchRunner.UntilAsync(reached, what);

        public Task<IReadOnlyList<Guid>> SweepAsync() =>
            Runner.Runtime.SweepVanishedSessionsAsync(new SystemProcessLivenessProbe(), CancellationToken.None);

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
