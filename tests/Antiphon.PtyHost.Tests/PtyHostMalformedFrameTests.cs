using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using Antiphon.PtyHost.Protocol;
using Shouldly;
using TUnit.Core;

namespace Antiphon.PtyHost.Tests;

/// <summary>
/// CARD-2785: a frame the host cannot read costs the peer its connection, never the session its host.
/// </summary>
[Category("PtyHost")]
[ParallelLimiter<ProcessSpawnLimit>]
public class PtyHostMalformedFrameTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    [Test]
    [Arguments("not json")]
    [Arguments("{\"data\":\"no type\"}")]
    [Arguments("{\"$type\":\"fromTheFuture\"}")]
    [Arguments("{\"$type\":\"attach\",\"lastSeq\":\"text\"}")]
    [Arguments("{\"$type\":\"sendLine\"}")]
    public async Task C2785_A_malformed_frame_drops_the_connection_and_keeps_the_session(string payload)
    {
        await using var host = Start();
        // Straight to the session: it must end even where the host already has.
        await using var child = new Cleanup(() => host.Session.KillAsync(TimeSpan.FromSeconds(5)));
        await using (var first = await ConnectAsync(host))
        {
            await PtyHostFraming.WriteAsync(first, OperatingSystem.IsWindows() ? host.InteractiveCmdLaunch()
                : new LaunchMessage("/bin/cat", [], new Dictionary<string, string>(), host.TempDir, 120, 30,
                    MemoryLimitMb: 0, TranscriptEnabled: false, host.AnsiLogPath), CancellationToken.None);
            (await ReadAsync(first)).ShouldBeOfType<LaunchedMessage>();

            await WriteRawAsync(first, payload);

            // Not an error frame: it could not name the command it answers, so the client would fail another one.
            (await ReadAsync(first)).ShouldBeNull("the host closes the connection");
        }

        host.RunTask.IsCompleted.ShouldBeFalse("the host listens again");
        await using var second = await ConnectAsync(host);
        await PtyHostFraming.WriteAsync(second, new AttachMessage(0), CancellationToken.None);
        await PtyHostFraming.WriteAsync(second, new InputMessage("still-here"), CancellationToken.None);
        var output = new StringBuilder();
        while (!output.ToString().Contains("still-here", StringComparison.Ordinal))
            if ((await ReadAsync(second)).ShouldNotBeNull() is OutputMessage chunk)
                output.Append(chunk.Chunk);
    }

    [Test]
    public async Task C2785_A_peer_that_only_sends_malformed_frames_neither_spins_the_host_nor_floods_its_log()
    {
        await using var host = Start();
        var elapsed = Stopwatch.StartNew();
        const int connections = 12;
        for (var i = 0; i < connections; i++)
            await SendMalformedFrameAsync(host);

        elapsed.Elapsed.ShouldBeGreaterThan(TimeSpan.FromSeconds(2), "the host waits before it listens again");
        host.RunTask.IsCompleted.ShouldBeFalse();
        var log = await File.ReadAllLinesAsync(host.Options.LogFile!);
        log.Count(line => line.Contains("Connection dropped", StringComparison.Ordinal)).ShouldBeInRange(1, 5);
        log.Count(line => line.Contains("Runner ", StringComparison.Ordinal)).ShouldBeInRange(1, 10);

        elapsed.Restart();
        await using var healthy = await ConnectAsync(host);
        elapsed.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(3), "a healthy runner is not locked out");
    }

    private sealed class Cleanup(Func<Task> action) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => new(action());
    }

    private static HostHarness Start() =>
        HostHarness.Start(options => options with { PipeName = PtyHostProtocol.PipeNameFor(options.SessionId) });

    private static async Task<NamedPipeClientStream> ConnectAsync(HostHarness host, bool hello = true)
    {
        // The previous listener can still accept while it closes; such a connection ends at the hello.
        for (var deadline = DateTime.UtcNow + Wait; ; await Task.Delay(20))
        {
            var pipe = new NamedPipeClientStream(".", host.Options.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                using var bound = new CancellationTokenSource(Wait);
                await pipe.ConnectAsync(bound.Token);
                if (!hello)
                    return pipe;
                await PtyHostFraming.WriteAsync(pipe, new HelloMessage(PtyHostProtocol.Version), bound.Token);
                if (await ReadAsync(pipe) is HelloAckMessage)
                    return pipe;
            }
            catch (IOException) when (DateTime.UtcNow < deadline) { }
            await pipe.DisposeAsync();
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("The host accepted no connection.");
        }
    }

    /// <summary>
    /// The host must read the frame and close the connection. One that reached the previous listener while it
    /// closed fails instead, because nobody accepted it; it is made again while the host still runs.
    /// </summary>
    private static async Task SendMalformedFrameAsync(HostHarness host)
    {
        for (var deadline = DateTime.UtcNow + Wait; ; await Task.Delay(20))
        {
            await using var bad = await ConnectAsync(host, hello: false);
            try
            {
                await WriteRawAsync(bad, "not json");
                (await ReadAsync(bad)).ShouldBeNull();
                return;
            }
            catch (IOException) when (!host.RunTask.IsCompleted && DateTime.UtcNow < deadline) { }
        }
    }

    private static async Task<PtyHostMessage?> ReadAsync(Stream pipe) =>
        await PtyHostFraming.ReadAsync(pipe, CancellationToken.None).AsTask().WaitAsync(Wait);

    private static async Task WriteRawAsync(Stream pipe, string payload)
    {
        var frame = new byte[4 + Encoding.UTF8.GetByteCount(payload)];
        BinaryPrimitives.WriteInt32LittleEndian(frame, frame.Length - 4);
        Encoding.UTF8.GetBytes(payload, frame.AsSpan(4));
        await pipe.WriteAsync(frame);
    }
}
