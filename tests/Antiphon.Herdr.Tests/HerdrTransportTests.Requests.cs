using System.Diagnostics;
using System.Net.Sockets;
using Antiphon.SessionRunner;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

public partial class HerdrTransportTests
{
    [Test]
    [Arguments("ping", false)]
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

        var outcome = CaptureAsync(() => method == "ping"
            ? client.ConnectAndValidateAsync(caller.Token) : SubscribeAsync());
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
    [Arguments(true)]
    [Arguments(false)]
    public async Task C872_RejectsSharedEndpointBeforeSending(bool directory)
    {
        await using var fake = new FakeHerdrServer();
        fake.Start();
        await fake.WaitUntilListeningAsync();
        var client = new HerdrClient(new HerdrSettings { Enabled = true, SocketPath = fake.EndpointPath });
        if (OperatingSystem.IsWindows())
        {
            (await client.ConnectAndValidateAsync(default)).Protocol.ShouldBe(20);
            return;
        }

        var path = directory ? Path.GetDirectoryName(fake.EndpointPath)! : fake.EndpointPath;
        var original = File.GetUnixFileMode(path);
        var shared = directory ? UnixFileMode.GroupWrite : UnixFileMode.OtherWrite;
        File.SetUnixFileMode(path, original | shared);
        try
        {
            File.GetUnixFileMode(path).HasFlag(shared).ShouldBeTrue();
            await Should.ThrowAsync<HerdrBackendUnavailableException>(() => client.ConnectAndValidateAsync(default));
            fake.Requests.ShouldBeEmpty();
        }
        finally { File.SetUnixFileMode(path, original); }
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
