using System.IO.Pipes;
using System.Numerics;
using System.Reflection;
using System.Text.Json;
using System.Threading.Channels;
using Antiphon.PtyHost.Protocol;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.PtyHost;

/// <summary>
/// Named-pipe server for one host: accepts one runner connection at a time, dispatches frames to
/// the <see cref="HostSession"/>, and pumps host->client messages through a per-connection channel
/// so replies and live output stay strictly ordered. A dropped pipe (runner restarting) is normal:
/// the session keeps running and the server loops back to accept the next runner.
/// </summary>
public sealed class PtyHostServer(PtyHostOptions options, HostSession session, HostLog log)
{
    private static readonly string HostVersion =
        Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion ?? "0.0.0";

    private static readonly TimeSpan BadPeerDelay = TimeSpan.FromMilliseconds(250);

    public async Task RunAsync(CancellationToken ct)
    {
        session.StartLaunchTimeout();

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _ = session.ExitRequested.ContinueWith(_ => lifetime.Cancel(), TaskScheduler.Default);

        // CARD-2785: consecutive connections that ended in a frame the host could not read.
        var unreadable = 0;
        while (!lifetime.IsCancellationRequested)
        {
            // The first one costs a runner nothing; a peer that only sends such frames must not spin the host.
            if (unreadable > 1)
                await Task.Delay(BadPeerDelay, lifetime.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

            // CurrentUserOnly on Unix runs SO_PEERCRED after accept. In Docker that check
            // can hang or reject the same-UID runner, so the client Connect waits out the
            // 15s timeout while the host sits in WaitForConnection (CARD-0490 V-7). Windows
            // keeps the ACL. Same-container Linux phone-home is already UID-isolated.
            var pipeOptions = PipeOptions.Asynchronous;
            if (OperatingSystem.IsWindows())
                pipeOptions |= PipeOptions.CurrentUserOnly;
            var pipe = new NamedPipeServerStream(
                options.PipeName,
                PipeDirection.InOut,
                maxNumberOfServerInstances: 1,
                PipeTransmissionMode.Byte,
                pipeOptions);
            try
            {
                await pipe.WaitForConnectionAsync(lifetime.Token);
            }
            catch (OperationCanceledException)
            {
                // CARD-0594: the listening stream has to be disposed on the way out. Left open it
                // holds the only allowed instance of the pipe name on Windows, and on Unix the
                // bound socket file is never unlinked — so a runner connecting late finds a file
                // with nothing listening and retries ECONNREFUSED for its whole connect budget.
                await pipe.DisposeAsync();
                break;
            }

            // Nor may it flood the log: such a run is logged at 1, 2, 4, 8, ... connections.
            var quiet = unreadable > 0 && !BitOperations.IsPow2(unreadable + 1);
            if (!quiet)
                log.Info("Runner connected");
            var before = unreadable;
            unreadable = 0;
            try
            {
                await ServeConnectionAsync(pipe, lifetime.Token);
            }
            catch (OperationCanceledException)
            {
            }
            catch (InvalidDataException ex)
            {
                unreadable = before + 1;
                if (!quiet)
                    log.Error($"Connection dropped, unreadable frame ({unreadable} in a row)", ex);
            }
            catch (IOException ex)
            {
                log.Error("Connection dropped", ex);
            }
            finally
            {
                await pipe.DisposeAsync();
                if (!quiet || unreadable == 0)
                    log.Info($"Runner disconnected{HostContext()}");
            }
        }

        var reason = session.ExitRequested.IsCompleted ? await session.ExitRequested : "cancelled";
        log.Info($"Host exiting: {reason}{HostContext()}");
    }

    private string HostContext() => OperatingSystem.IsLinux()
        ? $", session {options.SessionId}, {LinuxHostDiagnostics.Describe(Environment.ProcessId)}"
        : "";

    /// <summary>
    /// CARD-2785: a frame that is no known message costs the peer its connection, not the session its host.
    /// It gets no error frame: that names no request, so the client would fail another one with it.
    /// </summary>
    private static async Task<PtyHostMessage?> ReadFrameAsync(Stream pipe, CancellationToken ct)
    {
        try
        {
            return await PtyHostFraming.ReadAsync(pipe, ct);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw new InvalidDataException("The frame is not a pty-host message.", ex);
        }
    }

    private async Task ServeConnectionAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        using var connectionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var outbound = Channel.CreateUnbounded<PtyHostMessage>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
        });

        var pump = Task.Run(async () =>
        {
            try
            {
                await foreach (var message in outbound.Reader.ReadAllAsync(connectionCts.Token))
                    await PtyHostFraming.WriteAsync(pipe, message, connectionCts.Token);
            }
            catch (OperationCanceledException)
            {
            }
            catch (IOException)
            {
                // Peer vanished mid-write; the read loop notices and tears down.
            }
        }, connectionCts.Token);

        try
        {
            var hello = await ReadFrameAsync(pipe, connectionCts.Token);
            if (hello is not HelloMessage clientHello)
            {
                outbound.Writer.TryWrite(new ErrorMessage("protocol", "First frame must be hello."));
                return;
            }

            if (clientHello.ProtocolVersion != PtyHostProtocol.Version)
                log.Info($"Client protocol v{clientHello.ProtocolVersion}, host v{PtyHostProtocol.Version} - continuing (append-only protocol)");

            outbound.Writer.TryWrite(session.GetHelloAck(HostVersion));

            while (true)
            {
                var message = await ReadFrameAsync(pipe, connectionCts.Token);
                if (message is null)
                    return;

                try
                {
                    if (await DispatchAsync(message, outbound.Writer, pipe, connectionCts.Token))
                        return;
                }
                catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
                {
                    // A bad command must not cost the runner its connection to a live session.
                    outbound.Writer.TryWrite(new ErrorMessage("commandFailed", ex.Message));
                }
            }
        }
        finally
        {
            session.Detach(outbound.Writer);
            outbound.Writer.TryComplete();
            // Give the pump a moment to flush queued frames (replies, final Exited) before teardown.
            try
            {
                await pump.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch
            {
                // Pump teardown failures are connection-local; the session lives on.
            }
            connectionCts.Cancel();
        }
    }

    /// <summary>Handles one frame; returns true when the connection should close (shutdown).</summary>
    private async Task<bool> DispatchAsync(
        PtyHostMessage message,
        ChannelWriter<PtyHostMessage> outbound,
        NamedPipeServerStream pipe,
        CancellationToken ct)
    {
        switch (message)
        {
            case LaunchMessage launch when LinuxPlacementLaunch.AppliesTo(launch):
            {
                await using var watch = new LinuxLaunchPeerWatch(pipe, ct);
                outbound.TryWrite(await session.LaunchAsync(launch, watch.Token));
                return false;
            }

            case LaunchMessage launch:
                outbound.TryWrite(await session.LaunchAsync(launch, ct));
                return false;

            case AttachMessage attach:
                if (session.Attach(attach.LastSeq, outbound) is { } resyncOrError)
                    outbound.TryWrite(resyncOrError);
                return false;

            case InputMessage input:
                await session.WriteInputAsync(input.Data, ct);
                return false;

            case SendLineMessage sendLine:
                await session.SendLineAsync(sendLine.Line, ct);
                return false;

            case ResizeMessage resize:
                session.Resize(resize.Cols, resize.Rows);
                return false;

            case KillMessage kill:
                await session.KillAsync(TimeSpan.FromMilliseconds(kill.TimeoutMs));
                return false;

            case ClearLiveBufferMessage:
                session.ClearLiveBuffer();
                return false;

            case StatusRequestMessage:
                outbound.TryWrite(session.GetStatus());
                return false;

            case CustodyRequestMessage custody:
                try
                {
                    outbound.TryWrite(new CustodyReplyMessage(await session.GetCustodyAsync(custody.Binding, custody.Seal, ct)));
                }
                catch (VerificationCustodyException ex)
                {
                    outbound.TryWrite(new ErrorMessage(ex.Code, ex.Message));
                }
                return false;

            case ShutdownMessage:
                session.Shutdown();
                return true;

            default:
                outbound.TryWrite(new ErrorMessage(
                    "unexpectedMessage", $"Host cannot handle {message.GetType().Name}."));
                return false;
        }
    }
}
