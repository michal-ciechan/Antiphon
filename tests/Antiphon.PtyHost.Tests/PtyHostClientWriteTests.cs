using System.IO.Pipes;
using System.Text;
using Antiphon.PtyHost.Client;
using Antiphon.PtyHost.Protocol;
using Shouldly;
using TUnit.Core;

namespace Antiphon.PtyHost.Tests;

/// <summary>
/// CARD-2780: the caller of a host command may give up at any moment, for example when the phone-home
/// connection that brought it drops. The host pipe is shared by every later command of the session.
/// </summary>
[Category("PtyHost")]
[ParallelLimiter<ProcessSpawnLimit>]
public class PtyHostClientWriteTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    // Larger than any socket or pipe buffer, so its write cannot finish before the peer reads it.
    private static readonly string Large = new('x', 4 * 1024 * 1024);

    [Test]
    [Arguments("input")]
    [Arguments("resize")]
    [Arguments("clear")]
    public async Task C2780_A_command_cancelled_after_its_header_leaves_the_host_usable(string command)
    {
        await using var host = HostHarness.Start(options => options with { PipeName = PtyHostProtocol.PipeNameFor(options.SessionId) });
        await using var pipe = new CancelAfterFirstWrite(await ConnectAsync(host.Options.PipeName));
        await PtyHostFraming.WriteAsync(pipe, new HelloMessage(PtyHostProtocol.Version), CancellationToken.None);
        var hello = (await PtyHostFraming.ReadAsync(pipe, CancellationToken.None).AsTask().WaitAsync(Wait)).ShouldBeOfType<HelloAckMessage>();
        await using var client = new PtyHostClient(pipe, hello);
        // Straight to the session, because a cut frame also breaks the pipe that a kill would use.
        await using var child = new Cleanup(() => host.Session.KillAsync(TimeSpan.FromSeconds(5)));
        using var caller = new CancellationTokenSource();
        var output = new StringBuilder();
        client.OnOutput += (_, chunk) => { lock (output) output.Append(chunk); };
        await client.LaunchAsync(OperatingSystem.IsWindows() ? host.InteractiveCmdLaunch()
            : new LaunchMessage("/bin/cat", [], new Dictionary<string, string>(), host.TempDir, 120, 30,
                MemoryLimitMb: 0, TranscriptEnabled: false, host.AnsiLogPath), CancellationToken.None);
        await client.AttachAsync(0, CancellationToken.None);
        pipe.Caller = caller;

        try
        {
            await (command switch
            {
                "input" => client.InputAsync("first-", caller.Token),
                "resize" => client.ResizeAsync(100, 40, caller.Token),
                _ => client.ClearLiveBufferAsync(caller.Token),
            }).WaitAsync(Wait);
        }
        catch (OperationCanceledException) { /* The caller has gone; the host must not notice. */ }
        caller.IsCancellationRequested.ShouldBeTrue("the header was written");

        // Longer than what a cut frame still owes, so the host would parse this one as its body.
        await client.InputAsync(new string('y', 100), CancellationToken.None);
        var status = client.GetStatusAsync(CancellationToken.None);
        await Task.WhenAny(status, host.RunTask).WaitAsync(Wait);
        if (status.IsFaulted) // Name the host's own end, not only the pipe's.
            await Task.WhenAny(host.RunTask, Task.Delay(TimeSpan.FromSeconds(2)));
        host.RunTask.IsCompleted.ShouldBeFalse($"the host ended: {host.RunTask.Exception?.InnerException}");
        var reply = await status;
        reply.Status.ShouldBe(PtyHostStatus.Running);
        if (command == "resize")
            (reply.Cols, reply.Rows).ShouldBe((100, 40));
        if (command == "input") // The terminal echoes what was typed: once, and before the next input.
        {
            using var waiting = new CancellationTokenSource(Wait);
            while (!Typed().Contains("yyy")) await Task.Delay(20, waiting.Token);
            Typed().Split("first-").Length.ShouldBe(2, Typed());
            Typed().IndexOf("first-", StringComparison.Ordinal).ShouldBeLessThan(Typed().IndexOf("yyy", StringComparison.Ordinal));
        }

        string Typed() { lock (output) return output.ToString(); }
    }

    [Test]
    public async Task C2780_A_command_cancelled_inside_its_write_arrives_whole_and_keeps_the_order()
    {
        await using var peer = Peer();
        await using var client = await peer.ConnectAsync();
        using var caller = new CancellationTokenSource();
        using var waiter = new CancellationTokenSource();
        var input = client.InputAsync(Large, caller.Token);
        input.IsCompleted.ShouldBeFalse("the peer does not read yet");
        var neverStarted = client.InputAsync("never", waiter.Token);

        waiter.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => neverStarted.WaitAsync(Wait));
        caller.Cancel();
        // The caller does not wait for a host that is slow to read.
        await Should.ThrowAsync<OperationCanceledException>(() => input.WaitAsync(Wait));
        var next = client.ResizeAsync(100, 40, CancellationToken.None);

        (await peer.ReadAsync()).ShouldBeOfType<InputMessage>().Data.Length.ShouldBe(Large.Length);
        (await peer.ReadAsync()).ShouldBe(new ResizeMessage(100, 40));
        await next.WaitAsync(Wait);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task C2780_A_host_that_stops_reading_loses_its_connection(bool callerLeaves)
    {
        await using var peer = Peer();
        await using var client = await peer.ConnectAsync(TimeSpan.FromMilliseconds(200));
        var disconnected = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.OnDisconnected += failure => disconnected.TrySetResult(failure);
        using var caller = new CancellationTokenSource();
        var input = client.InputAsync(Large, caller.Token);
        var behind = client.ResizeAsync(100, 40, CancellationToken.None);
        if (callerLeaves)
            caller.Cancel();

        var failed = await Should.ThrowAsync<Exception>(() => input.WaitAsync(Wait));
        if (callerLeaves) failed.ShouldBeAssignableTo<OperationCanceledException>();
        else failed.ShouldBeAssignableTo<IOException>();
        // Nothing may follow a frame that was cut.
        await Should.ThrowAsync<IOException>(() => behind.WaitAsync(Wait));
        await Should.ThrowAsync<IOException>(() => client.KillAsync(TimeSpan.Zero, CancellationToken.None).WaitAsync(Wait));
        (await disconnected.Task.WaitAsync(Wait)).ShouldBeAssignableTo<IOException>();

        // The host drops the cut frame, so its text can never be typed later.
        await Should.ThrowAsync<EndOfStreamException>(peer.ReadAsync);
    }

    private static async Task<NamedPipeClientStream> ConnectAsync(string pipeName)
    {
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync((int)Wait.TotalMilliseconds);
        return pipe;
    }

    private static ManualPeer Peer() => new(PtyHostProtocol.PipeNameFor(Guid.NewGuid()));

    private sealed class Cleanup(Func<Task> run) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await run();
    }

    /// <summary>A host end that reads only when the test asks.</summary>
    private sealed class ManualPeer(string pipeName) : IAsyncDisposable
    {
        private readonly NamedPipeServerStream _pipe = new(
            pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

        public async Task<PtyHostClient> ConnectAsync(TimeSpan? writeLimit = null)
        {
            var accepted = _pipe.WaitForConnectionAsync();
            var pipe = await PtyHostClientWriteTests.ConnectAsync(pipeName);
            await accepted.WaitAsync(Wait);
            return new PtyHostClient(pipe, new HelloAckMessage(PtyHostProtocol.Version, "test", Guid.NewGuid(), PtyHostStatus.Running))
            {
                FrameWriteLimit = writeLimit ?? Wait,
            };
        }

        public async Task<PtyHostMessage?> ReadAsync() =>
            await PtyHostFraming.ReadAsync(_pipe, CancellationToken.None).AsTask().WaitAsync(Wait);

        public ValueTask DisposeAsync() => _pipe.DisposeAsync();
    }

    /// <summary>The real pipe, whose caller leaves as soon as the first write after <see cref="Caller"/> is set returns.</summary>
    private sealed class CancelAfterFirstWrite(NamedPipeClientStream pipe) : Stream
    {
        public CancellationTokenSource? Caller { get; set; }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            await pipe.WriteAsync(buffer, ct);
            Caller?.Cancel();
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => pipe.ReadAsync(buffer, ct);
        public override Task FlushAsync(CancellationToken ct) => pipe.FlushAsync(ct);
        public override ValueTask DisposeAsync() => pipe.DisposeAsync();
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => pipe.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
