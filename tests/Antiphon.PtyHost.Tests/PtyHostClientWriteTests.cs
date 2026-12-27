using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Text;
using Antiphon.PtyHost.Client;
using Antiphon.PtyHost.Protocol;
using Antiphon.SessionRunner.Contracts;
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

    /// <summary>The replies carry no request id, so only their order says whose they are.</summary>
    [Test]
    public async Task C2780_The_late_reply_of_an_abandoned_request_does_not_answer_the_next_one()
    {
        await using var peer = Peer();
        await using var client = await peer.ConnectAsync();
        var binding = new VerificationExecutionBinding(Guid.NewGuid(), new(Guid.NewGuid(), Guid.NewGuid(), new string('a', 40)),
            new(Guid.NewGuid(), SessionGeneration.Normalize(DateTime.UtcNow)),
            new("/tmp", "/tmp/.git", "/tmp/snapshot", "/tmp/.git/worktrees/snapshot", "feat/c2780", Guid.NewGuid()),
            VerificationCustodyBackends.LinuxCgroup, Guid.NewGuid());
        using var caller = new CancellationTokenSource();
        var unsealed = client.GetCustodyAsync(binding, seal: false, caller.Token);
        (await peer.ReadAsync()).ShouldBeOfType<CustodyRequestMessage>().Seal.ShouldBeFalse();
        caller.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => unsealed.WaitAsync(Wait));
        var sealing = client.GetCustodyAsync(binding, seal: true, CancellationToken.None);
        (await peer.ReadAsync()).ShouldBeOfType<CustodyRequestMessage>().Seal.ShouldBeTrue();

        await peer.WriteAsync(new CustodyReplyMessage(new(binding, VerificationCustodyState.Unknown, "first")));
        await peer.WriteAsync(new CustodyReplyMessage(new(binding, VerificationCustodyState.Unknown, "second")));

        (await sealing.WaitAsync(Wait)).Reason.ShouldBe("second");
    }

    [Test]
    public async Task C2780_An_abandoned_request_that_is_never_answered_does_not_hold_back_the_next_one()
    {
        await using var peer = Peer();
        await using var client = await peer.ConnectAsync();
        using var caller = new CancellationTokenSource();
        var attach = client.AttachAsync(0, caller.Token);
        (await peer.ReadAsync()).ShouldBeOfType<AttachMessage>();
        caller.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => attach.WaitAsync(Wait));
        var status = client.GetStatusAsync(CancellationToken.None);
        (await peer.ReadAsync()).ShouldBeOfType<StatusRequestMessage>();

        await peer.WriteAsync(Status(lastSeq: 7));

        (await status.WaitAsync(Wait)).LastSeq.ShouldBe(7);
    }

    /// <summary>A rejected input also answers with an error, which the request under way takes for its own.</summary>
    [Test]
    public async Task C2780_A_reply_that_comes_after_a_stray_error_does_not_answer_the_next_request()
    {
        await using var peer = Peer();
        await using var client = await peer.ConnectAsync();
        var status = client.GetStatusAsync(CancellationToken.None);
        (await peer.ReadAsync()).ShouldBeOfType<StatusRequestMessage>();
        await peer.WriteAsync(new ErrorMessage("commandFailed", "of an input"));
        await Should.ThrowAsync<InvalidOperationException>(() => status.WaitAsync(Wait));
        var attach = client.AttachAsync(3, CancellationToken.None);
        (await peer.ReadAsync()).ShouldBeOfType<AttachMessage>();

        await peer.WriteAsync(Status(lastSeq: 7));
        await peer.WriteAsync(new AttachedMessage(4, 7));

        (await attach.WaitAsync(Wait)).ShouldBeNull();
    }

    [Test]
    public async Task C2780_A_command_behind_an_unfinished_one_ends_with_the_client()
    {
        var pipe = new HeldPipe();
        var client = new PtyHostClient(pipe, new HelloAckMessage(PtyHostProtocol.Version, "test", Guid.NewGuid(), PtyHostStatus.Running));
        var unfinished = client.InputAsync("held", CancellationToken.None);
        var behind = client.ResizeAsync(100, 40, CancellationToken.None);
        var request = client.GetStatusAsync(CancellationToken.None);
        var behindRequest = client.GetStatusAsync(CancellationToken.None);

        // The write notices the closed pipe only after the client is gone.
        await client.DisposeAsync();
        pipe.Fail(new IOException("closed"));

        foreach (var command in new[] { unfinished, behind, request, behindRequest })
            await Should.ThrowAsync<IOException>(() => command.WaitAsync(Wait));
    }

    [Test]
    public async Task C2780_The_failure_of_a_write_whose_caller_left_is_observed()
    {
        var unobserved = new ConcurrentBag<string>();
        void Record(object? _, UnobservedTaskExceptionEventArgs e) => unobserved.Add(e.Exception.ToString());
        var ours = Guid.NewGuid().ToString("N");
        var control = Guid.NewGuid().ToString("N");
        TaskScheduler.UnobservedTaskException += Record;
        try
        {
            await FailAbandonedWriteAsync(ours);
            LeaveUnobserved(control);
            // The control shows that the collector has reached tasks of this age.
            for (var i = 0; i < 100 && !unobserved.Any(text => text.Contains(control)); i++)
            {
                await Task.Delay(20);
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
        }
        finally { TaskScheduler.UnobservedTaskException -= Record; }

        unobserved.ShouldContain(text => text.Contains(control));
        unobserved.ShouldNotContain(text => text.Contains(ours));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task FailAbandonedWriteAsync(string message)
    {
        var pipe = new HeldPipe();
        await using var client = new PtyHostClient(pipe, new HelloAckMessage(PtyHostProtocol.Version, "test", Guid.NewGuid(), PtyHostStatus.Running));
        using var caller = new CancellationTokenSource();
        var input = client.InputAsync("held", caller.Token);
        caller.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => input.WaitAsync(Wait));
        pipe.Fail(new IOException(message));
        // The next command gets the gate only when the failed write has ended.
        await Should.ThrowAsync<IOException>(() => client.ResizeAsync(100, 40, CancellationToken.None).WaitAsync(Wait));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void LeaveUnobserved(string message) => _ = Task.FromException(new IOException(message));

    private static StatusReplyMessage Status(long lastSeq) =>
        new(PtyHostStatus.Running, 1, DateTime.UtcNow, 120, 30, lastSeq, null, null);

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

        public async Task<PtyHostClient> ConnectAsync()
        {
            var accepted = _pipe.WaitForConnectionAsync();
            var pipe = await PtyHostClientWriteTests.ConnectAsync(pipeName);
            await accepted.WaitAsync(Wait);
            return new PtyHostClient(pipe, new HelloAckMessage(PtyHostProtocol.Version, "test", Guid.NewGuid(), PtyHostStatus.Running,
                ["verificationCustodyV1"], Guid.NewGuid()));
        }

        public async Task<PtyHostMessage?> ReadAsync() =>
            await PtyHostFraming.ReadAsync(_pipe, CancellationToken.None).AsTask().WaitAsync(Wait);

        public Task WriteAsync(PtyHostMessage message) =>
            PtyHostFraming.WriteAsync(_pipe, message, CancellationToken.None).AsTask().WaitAsync(Wait);

        public ValueTask DisposeAsync() => _pipe.DisposeAsync();
    }

    /// <summary>A pipe whose writes end when the test says so, even after it was closed.</summary>
    private sealed class HeldPipe : TestPipe
    {
        private readonly TaskCompletionSource _write = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<int> _read = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Fail(Exception failure) => _write.SetException(failure);
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => await _write.Task;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => await _read.Task;
        public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;

        public override ValueTask DisposeAsync()
        {
            _read.TrySetResult(0);
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>The real pipe, whose caller leaves as soon as the first write after <see cref="Caller"/> is set returns.</summary>
    private sealed class CancelAfterFirstWrite(NamedPipeClientStream pipe) : TestPipe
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
    }

    private abstract class TestPipe : Stream
    {
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
