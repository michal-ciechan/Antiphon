using Antiphon.Agents.Pty;
using Antiphon.PtyHost.Client;
using Antiphon.PtyHost.Protocol;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.SessionRunner;

public sealed partial class SessionRunnerRuntime
{
    internal sealed partial class RunnerSession
    {
        /// <summary>CARD-2785: the host's process may live, but this runner has no pipe to it.</summary>
        internal const string HostUnreachablePendingReason = "pty_host_unreachable";

        // 250 ms, doubled up to 8 s: about 32 s of waiting, plus at most the limits of the attempts.
        private const int MaxReconnectAttempts = 8;
        private const int MaxReconnectDelayFactor = 32;

        // A launch waits this long for the session gate under the runner's lock (CARD-2786).
        private static readonly TimeSpan ReconnectStepLimit = TimeSpan.FromSeconds(1);

        // A pipe that lasted less long counts as the same loss, so a flapping pipe comes to an end.
        private static readonly TimeSpan StablePipe = TimeSpan.FromMinutes(1);

        private string? _pipeName;
        private bool _reconnecting;
        private bool _lostWhileReconnecting;
        private int _reconnectAttempts;
        private long _reconnectedAt;

        /// <summary>The session's gate and the first delay. Null, as in a bare test session: a lost pipe stays lost.</summary>
        internal (SemaphoreSlim SessionGate, TimeSpan Delay)? Reconnect { get; init; }

        /// <summary>
        /// CARD-2785: the pipe of a running session is gone, but its host lives on and serves the next
        /// client. A tracked execution is left out, because its custody evidence belongs to one connection.
        /// No command is sent again: those under way at the loss have failed, with their effect unknown.
        /// </summary>
        private void BeginReconnect()
        {
            if (Reconnect is not { } policy || VerificationBinding is not null)
                return;
            lock (_gate)
            {
                if (_status != "Running" || _deliveryDisposed)
                    return;
                if (_reconnecting)
                {
                    _lostWhileReconnecting = true;
                    return;
                }

                _reconnecting = true;
                if (Environment.TickCount64 - _reconnectedAt > StablePipe.TotalMilliseconds)
                    _reconnectAttempts = 0;
            }

            _ = Task.Run(() => ReconnectAsync(policy.SessionGate, policy.Delay));
        }

        private async Task ReconnectAsync(SemaphoreSlim sessionGate, TimeSpan delay)
        {
            // Cancelled by DisposeAsync: a release, a relaunch, or a runner that leaves the host to the next one.
            var disposed = _custodyLifetime.Token;
            try
            {
                for (; _reconnectAttempts < MaxReconnectAttempts; _reconnectAttempts++)
                {
                    await Task.Delay(delay * Math.Min(1 << _reconnectAttempts, MaxReconnectDelayFactor), disposed);
                    await sessionGate.WaitAsync(disposed);
                    try
                    {
                        if (!await TryReconnectAsync(disposed))
                            continue;
                        _reconnectAttempts++;
                        return;
                    }
                    catch (Exception ex) when (!disposed.IsCancellationRequested)
                    {
                        _logger.LogInformation("pty-host of session {SessionId} not reached, attempt {Attempt} of {Attempts}: {Failure}",
                            _sessionId, _reconnectAttempts + 1, MaxReconnectAttempts, ex.GetType().Name);
                    }
                    finally { sessionGate.Release(); }
                }
            }
            catch (Exception) when (disposed.IsCancellationRequested) { return; }

            lock (_gate)
            {
                _reconnecting = false;
                if (_status != "Running" || _deliveryDisposed)
                    return;
                // Not Running, which promises that input arrives. Not Exited either: the agent may well work.
                _status = "Starting";
                _pendingReason = HostUnreachablePendingReason;
            }

            _logger.LogWarning(
                "{Reason}: session {SessionId} is held; stop it, or restart the runner to adopt host {HostPid} again",
                HostUnreachablePendingReason, _sessionId, _hostPid);
        }

        /// <summary>
        /// One attempt, under the session's gate. True when none is needed after it. This object is one
        /// generation: a release, a relaunch and a runner that ends dispose it, so its own state is the check.
        /// </summary>
        private async Task<bool> TryReconnectAsync(CancellationToken disposed)
        {
            PtyHostClient? lost;
            CancellationToken stopping;
            lock (_gate)
            {
                if (_status != "Running")
                    return true;
                lost = _client;
                stopping = _hostWaits.Token;
            }

            if (lost is null || !HostProcessStillAlive())
                return false;
            await lost.DisposeAsync(); // The host serves one client at a time, and the loss may be ours alone.

            PtyHostClient client;
            using (var step = CancellationTokenSource.CreateLinkedTokenSource(disposed, stopping))
            {
                step.CancelAfter(ReconnectStepLimit);
                var connecting = ConnectProvenAsync("reconnect", _hostStartTimeUtc, _processLiveness, ReconnectStepLimit,
                    hello => hello.SessionId == _sessionId && hello.HostInstanceId == lost.Hello.HostInstanceId, step.Token);
                try { client = await connecting.WaitAsync(step.Token); }
                catch (OperationCanceledException)
                {
                    _ = DisposeLateAsync(connecting); // A connect to a host that does not accept cannot be cancelled.
                    throw;
                }
            }

            long lastSequence;
            lock (_gate)
            {
                // A stop has already taken the lost client, and kills the host by its process.
                if (_status == "Running" && !_deliveryDisposed && _stops == 0)
                {
                    client.OnOutput += HandleOutput;
                    client.OnExited += HandleExited;
                    client.OnDisconnected += HandleDisconnected;
                    _client = client;
                    _lostWhileReconnecting = false;
                }

                lastSequence = _lastSequence;
            }

            if (!ReferenceEquals(_client, client))
            {
                await client.DisposeAsync();
                return false;
            }

            using var attach = CancellationTokenSource.CreateLinkedTokenSource(disposed);
            attach.CancelAfter(ReconnectStepLimit);
            await AttachAfterAsync(client, lastSequence, attach.Token);
            lock (_gate)
            {
                if (_lostWhileReconnecting)
                    return false;
                _reconnecting = false;
                _reconnectedAt = Environment.TickCount64;
            }

            _logger.LogInformation("pty-host of session {SessionId} reconnected at output {LastSequence}", _sessionId, lastSequence);
            return true;
        }

        /// <summary>
        /// The host replays exactly what came after <paramref name="lastSequence"/>, then the exit if there was
        /// one. If it no longer keeps all of that, the runner's mirror starts again from what the host does keep,
        /// which is as much as the mirror holds. The log would not do: it can already hold later output.
        /// </summary>
        private async Task AttachAfterAsync(PtyHostClient client, long lastSequence, CancellationToken ct)
        {
            var resynced = false;
            while (await client.AttachAsync(lastSequence, ct) is { } resync)
            {
                resynced = true;
                // Not from its oldest output, which a busy agent pushes out before the next attach arrives.
                lastSequence = resync.FirstAvailableSeq - 1 + (resync.LastSeq - resync.FirstAvailableSeq) / 4;
                lock (_gate)
                {
                    _packedBuffer = null;
                    _liveBuffer.Clear();
                    if (_screen is { } screen)
                        _screen = new TerminalScreen(screen.Cols, screen.Rows);
                    _lastSequence = lastSequence;
                    _ptyContentEpoch++;
                }
            }

            if (resynced) // Tells an open terminal to read the buffer again.
                _events.Publish(SessionRunnerEventNames.SessionAdopted,
                    new RunnerSessionAdoptedEvent(_sessionId, _childPid, _startedAt, lastSequence, _acceptedStartedAt));
        }

        private static async Task DisposeLateAsync(Task<PtyHostClient> connecting)
        {
            try { await (await connecting).DisposeAsync(); }
            catch (Exception) { /* It never connected. */ }
        }
    }
}
