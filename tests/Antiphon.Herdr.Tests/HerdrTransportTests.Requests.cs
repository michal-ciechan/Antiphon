using System.Diagnostics;
using System.Net.Sockets;
using Antiphon.SessionRunner;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

public partial class HerdrTransportTests
{
    [Test]
    [Arguments("ping", false)]
    [Arguments("workspace.get", false)]
    [Arguments("workspace.list", false)]
    [Arguments("tab.get", false)]
    [Arguments("tab.list", false)]
    [Arguments("pane.get", false)]
    [Arguments("pane.list", false)]
    [Arguments("pane.process_info", false)]
    [Arguments("pane.read", false)]
    [Arguments("agent.list", false)]
    [Arguments("events.subscribe", false)]
    [Arguments("ping", true)]
    public async Task C872_SilentPeer(string method, bool cancelCaller)
    {
        await using var fake = new FakeHerdrServer();
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.BeforeRequest = name => { if (name == method) received.TrySetResult(); };
        var gate = fake.GateMethod(method);
        fake.Start();
        await fake.WaitUntilListeningAsync();
        var clock = new FakeTimeProvider();
        var client = new HerdrClient(new HerdrSettings
        {
            Enabled = true, SocketPath = fake.EndpointPath, ConnectTimeoutMs = 100
        }, clock: clock);
        using var caller = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        async Task SubscribeAsync()
        {
            await using var events = client.SubscribeEventsAsync([new HerdrSubscription("pane.closed")], caller.Token)
                .GetAsyncEnumerator();
            await events.MoveNextAsync();
        }

        var outcome = CaptureAsync(() => method switch
        {
            "ping" => client.ConnectAndValidateAsync(caller.Token),
            "events.subscribe" => SubscribeAsync(),
            _ => client.SendRequestAsync(method, new { }, caller.Token)
        });
        try
        {
            await received.Task.WaitAsync(caller.Token);
            if (cancelCaller)
            {
                caller.Cancel();
                (await outcome is OperationCanceledException).ShouldBeTrue();
            }
            else
            {
                clock.Advance(TimeSpan.FromMilliseconds(100));
                (await outcome).ShouldBeOfType<HerdrBackendUnavailableException>()
                    .Message.ShouldContain(fake.EndpointPath);
                caller.IsCancellationRequested.ShouldBeFalse();
            }
        }
        finally { gate.Drop(); }
    }

    [Test]
    [Arguments("pane.send_keys")]
    [Arguments("tab.create")]
    [Arguments("workspace.create")]
    [Arguments("pane.split")]
    [Arguments("agent.start")]
    [Arguments("future.get")]
    public async Task C872_Changes_wait_for_the_correlated_reply_even_after_the_connect_budget(string method)
    {
        await using var fake = new FakeHerdrServer();
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.BeforeRequest = name => { if (name == method) received.TrySetResult(); };
        var gate = fake.GateMethod(method);
        fake.FailMethod(method, "late_answer");
        fake.Start();
        await fake.WaitUntilListeningAsync();
        var clock = new FakeTimeProvider();
        var client = new HerdrClient(new HerdrSettings { Enabled = true, SocketPath = fake.EndpointPath }, clock: clock);
        using var caller = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var outcome = CaptureAsync(() => client.SendRequestAsync(method, new { }, caller.Token));
        try
        {
            await received.Task.WaitAsync(caller.Token);
            clock.Advance(TimeSpan.FromMinutes(2));
        }
        finally { gate.Release(); }
        (await outcome).ShouldBeOfType<HerdrApiException>().Code.ShouldBe("late_answer");
    }

    [Test]
    [Arguments("deadline")]
    [Arguments("disconnect")]
    [Arguments("cancel")]
    public async Task C872_Written_input_with_no_reply_is_never_refundable(string cause)
    {
        await using var fake = new FakeHerdrServer();
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.BeforeRequest = name => { if (name == "pane.send_text") received.TrySetResult(); };
        var gate = fake.GateMethod("pane.send_text");
        fake.Start();
        await fake.WaitUntilListeningAsync();
        var clock = new FakeTimeProvider();
        var client = new HerdrClient(new HerdrSettings { Enabled = true, SocketPath = fake.EndpointPath }, clock: clock);
        await using var child = new HerdrPaneChild(client, new(), NullLogger.Instance, () => [], new SystemProcessLivenessProbe());
        await child.AttachExistingAsync(new HerdrPaneSidecar
        {
            SessionId = Guid.NewGuid(), WorkspaceKey = "test", WorkspaceId = "w1", TabId = "w1:t1", PaneId = "w1:p1"
        }, default);
        using var caller = new CancellationTokenSource();
        var outcome = CaptureAsync(() => child.WriteAsync("one message", cause == "cancel" ? caller.Token : default));
        try
        {
            await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (cause == "cancel") caller.Cancel();
            else if (cause == "disconnect") gate.Drop();
            else clock.Advance(TimeSpan.FromSeconds(30));

            var error = await outcome.WaitAsync(TimeSpan.FromSeconds(5));
            if (cause == "cancel") (error is OperationCanceledException).ShouldBeTrue();
            else
            {
                error.ShouldBeAssignableTo<IOException>();
                error.Message.ShouldContain("result unknown");
                IHerdrRunnerBackend.IsResultUnknown(error).ShouldBeTrue();
                IHerdrRunnerBackend.IsUnavailable(error).ShouldBeFalse();
            }
            fake.Requests.ShouldHaveSingleItem();
        }
        finally { gate.Drop(); }
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task C872_ConnectsThroughLinkedOrUmask002Directory(bool linked)
    {
        await using var fake = new FakeHerdrServer();
        fake.Start();
        await fake.WaitUntilListeningAsync();
        var path = fake.EndpointPath;
        var directory = Path.GetDirectoryName(path)!;
        var link = Path.Combine(directory, "alias");
        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(path).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
            if (linked)
            {
                Directory.CreateSymbolicLink(link, directory);
                new DirectoryInfo(link).LinkTarget.ShouldBe(directory);
                path = Path.Combine(link, Path.GetFileName(path));
            }
            else
            {
                // Materialize 0775 without changing the process-wide umask for other cases.
                var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                    | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
                    | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
                File.SetUnixFileMode(directory, mode);
                File.GetUnixFileMode(directory).ShouldBe(mode);
            }
        }

        try
        {
            var client = new HerdrClient(new HerdrSettings { Enabled = true, SocketPath = path });
            var pong = await client.ConnectAndValidateAsync(default);
            pong.Protocol.ShouldBe(20);
            pong.InstanceId.ShouldNotBeNull().ShouldStartWith(Environment.ProcessId + ":");
        }
        finally
        {
            if (!OperatingSystem.IsWindows() && linked) Directory.Delete(link);
        }
    }

    [Test, Category("Integration")]
    public async Task C872_OtherUserListenerReceivesNoRequestBytes()
    {
        if (OperatingSystem.IsWindows())
        {
            await C872_ConnectedPeerMustMatchTheEffectiveUser();
            return;
        }
        Skip.Unless(HerdrPeerIdentity.EffectiveUid() == 0, "Requires root to launch an owned Unix listener as nobody.");
        var start = new ProcessStartInfo("/usr/bin/perl")
        {
            UserName = "nobody", WorkingDirectory = "/tmp", UseShellExecute = false, RedirectStandardOutput = true
        };
        start.Environment.Clear();
        start.ArgumentList.Add("-MIO::Socket::UNIX");
        start.ArgumentList.Add("-MFile::Temp");
        start.ArgumentList.Add("-e");
        start.ArgumentList.Add("die if $> == 0; $|=1; alarm 15; " +
            "my $d=File::Temp->newdir(DIR=>'/tmp'); my $p=\"$d/s\"; " +
            "my $s=IO::Socket::UNIX->new(Local=>$p,Listen=>1) or die $!; print \"$p\\n\"; " +
            "my $c=$s->accept or die $!; my $n=sysread($c,my $buf,1); die $! unless defined $n; print \"$n\\n\";");
        using var listener = Process.Start(start)!;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            var path = await listener.StandardOutput.ReadLineAsync(limit.Token);
            path.ShouldNotBeNullOrWhiteSpace();
            var client = new HerdrClient(new HerdrSettings { Enabled = true, SocketPath = path });
            var error = await Should.ThrowAsync<HerdrBackendUnavailableException>(() => client.ConnectAndValidateAsync(limit.Token));
            error.Message.ShouldContain("Unix peer user");
            (await listener.StandardOutput.ReadLineAsync(limit.Token)).ShouldBe("0");
            await listener.WaitForExitAsync(limit.Token);
            listener.ExitCode.ShouldBe(0);
        }
        finally
        {
            if (!listener.HasExited) listener.Kill();
            await listener.WaitForExitAsync();
        }
    }

    [Test, Category("Integration")]
    public async Task C801_ConnectedPeerIdentity()
    {
        await using var endpoint = new FakeHerdrEndpoint();
        await using (var child = await HerdrTestProcess.StartAsync(endpoint.Path))
        {
            var client = new HerdrClient(new HerdrSettings { Enabled = true, SocketPath = endpoint.Path, ConnectTimeoutMs = 500 });
            var first = await client.ConnectAndValidateAsync(CancellationToken.None);
            var second = await client.ConnectAndValidateAsync(CancellationToken.None);
            first.InstanceId.ShouldBe(child.Identity, "C801_PEER_IS_CHILD");
            second.InstanceId.ShouldBe(first.InstanceId, "C801_SAME_PEER_STABLE");
            using var parent = Process.GetCurrentProcess();
            first.InstanceId.ShouldNotBeNull().ShouldNotStartWith(parent.Id + ":");
        }
        if (!OperatingSystem.IsWindows()) File.Delete(endpoint.Path);
    }

    [Test]
    public async Task C872_ConnectedPeerMustMatchTheEffectiveUser()
    {
        await using var endpoint = new FakeHerdrEndpoint();
        await using var listener = new FakeHerdrTransport(endpoint);
        listener.Bind();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var accepting = listener.AcceptAsync(deadline.Token, () => { });
        await using var connection = await HerdrTransport.ConnectAsync(endpoint.Path, deadline.Token);
        await using var peer = await accepting;
        connection.InstanceId.ShouldNotBeNull().ShouldStartWith(Environment.ProcessId + ":");
        if (connection.Stream is NetworkStream network)
        {
            var uid = HerdrPeerIdentity.EffectiveUid();
            Should.Throw<HerdrBackendUnavailableException>(() =>
                HerdrPeerIdentity.FromSocket(network.Socket, uid ^ 1u));
        }
    }

    [Test]
    public async Task C872_AcknowledgedEventsCanOutliveTheRequestDeadline()
    {
        await using var fake = new FakeHerdrServer();
        fake.Start();
        await fake.WaitUntilListeningAsync();
        var clock = new FakeTimeProvider();
        var client = new HerdrClient(new HerdrSettings
        {
            Enabled = true, SocketPath = fake.EndpointPath, ConnectTimeoutMs = 100
        }, clock: clock);
        using var caller = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var events = client.SubscribeEventsAsync([new HerdrSubscription("pane.closed")], caller.Token, _ =>
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            fake.EnqueueEvent("pane_closed", new { pane_id = "w1:p1" });
            return Task.CompletedTask;
        }).GetAsyncEnumerator();
        (await events.MoveNextAsync()).ShouldBeTrue();
        events.Current.Name.ShouldBe("pane_closed");
    }
}
