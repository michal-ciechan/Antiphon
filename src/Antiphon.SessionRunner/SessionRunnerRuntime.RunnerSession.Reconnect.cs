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

        // After those the session is held, and the runner tries once a minute.
        private const int HeldReconnectDelayFactor = 240;

        // A launch waits this long for the session gate under the runner's lock (CARD-2786).
        private static readonly TimeSpan ReconnectStepLimit = TimeSpan.FromSeconds(1);

        // A pipe that lasted less long counts as the same loss, so a flapping pipe comes to an end.
        private static readonly TimeSpan StablePipe = TimeSpan.FromMinutes(1);

        // After a reconnect the host replays the missing output and then the exit.
        private static readonly TimeSpan ExitReplayLimit = TimeSpan.FromSeconds(5);

        private readonly SemaphoreSlim _attemptNow = new(0);
        private bool _exitAsked;
        private bool _exitNotGiven;
        private string? _pipeName;
        private bool _reconnecting;
        private bool _lostWhileReconnecting;
        private bool _resynced;
        private int _reconnectAttempts;
        private long _reconnectedAt;

        /// <summary>The session's gate and the first delay. Null, as in a bare test session: a lost pipe stays lost.</summary>
        internal (SemaphoreSlim SessionGate, TimeSpan Delay)? Reconnect { get; init; }

        /// <summary>Test seam: awaited in an attempt once a new client is "connected", and once it is "attached".</summary>
        internal Func<string, Task>? ReconnectStepForTest { get; set; }

        internal bool IsReconnecting { get { lock (_gate) return _reconnecting; } }

        internal HelloAckMessage HostHelloForTest => _client!.Hello;

        // Caller holds the gate.
        private bool LivesOnItsHost => _status == "Running" || _pendingReason == HostUnreachablePendingReason;

        /// <summary>
        /// Refuses an input before its first byte and before any record of it. The server defers it on the
        /// 503 that both transports make of the second one.
        /// </summary>
        internal void RefuseInput()
        {
            lock (_gate)
            {
                if (_stops != 0 && _herdrChild is null)
                    throw new StopRefusedInputException(_sessionId);
                if (_reconnecting || _pendingReason is not null)
                    throw Unavailable();
            }
        }

        private Exception Unavailable() => _pendingReason switch
        {
            null => IHerdrRunnerSessionState.PendingUnavailable(
                $"The runner has lost its connection to the terminal host of session {_sessionId} and connects again. Nothing was sent."),
            HostUnreachablePendingReason => IHerdrRunnerSessionState.PendingUnavailable(
                $"The terminal host of session {_sessionId} does not answer ({_pendingReason}). Nothing was sent. The runner "
                + "tries again once a minute while the host process lives; stop the session to end it."),
            PtyHostIdentityRefusedException.UnprovenPendingReason or PtyHostPeerPolicy.UnprovenPendingReason =>
                IHerdrRunnerSessionState.PendingUnavailable(
                    $"What answers for the terminal host of session {_sessionId} did not prove to be it ({_pendingReason}). Nothing "
                    + $"was sent. The session ends with host process {_hostPid}; a restart of the runner checks the host again."),
            _ => IHerdrRunnerSessionState.PendingUnavailable(),
        };

        /// <summary>
        /// CARD-2785: the agent is dead and its host lives, which alone knows the exit code and the last output.
        /// A held session gets one attempt at once for them. Caller holds the gate.
        /// </summary>
        private bool HostMayStillReportTheExit()
        {
            if (!_reconnecting)
                return _reconnectedAt != 0 && Environment.TickCount64 - _reconnectedAt < ExitReplayLimit.TotalMilliseconds;
            if (_pendingReason is not null && !_exitAsked)
            {
                _exitAsked = true;
                _attemptNow.Release();
            }

            return !_exitNotGiven;
        }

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
                if (!LivesOnItsHost || _deliveryDisposed)
                    return;
                if (_reconnecting)
                {
                    _lostWhileReconnecting = true;
                    return;
                }

                _reconnecting = true;
                _exitAsked = _exitNotGiven = false;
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
                for (; ; _reconnectAttempts++)
                {
                    var held = _reconnectAttempts >= MaxReconnectAttempts;
                    if (held)
                        Hold();
                    var asked = await _attemptNow.WaitAsync(delay * (held ? HeldReconnectDelayFactor
                        : Math.Min(1 << _reconnectAttempts, MaxReconnectDelayFactor)), disposed);
                    if (!HostProcessStillAlive())
                    {
                        // The sweep reports an agent that ended with its host. One that lives on is out of reach.
                        if (_childPid is int agent && _processLiveness.IsAlive(agent, _startedAt))
                            Hold();
                        lock (_gate) _exitNotGiven = true; // Nobody is left to ask, should the host live after all.
                        return;
                    }

                    await sessionGate.WaitAsync(disposed);
                    try
                    {
                        if (await TryReconnectAsync(disposed))
                        {
                            _reconnectAttempts++;
                            return;
                        }
                    }
                    catch (Exception ex) when (!disposed.IsCancellationRequested)
                    {
                        _logger.LogInformation("pty-host of session {SessionId} not reached, attempt {Attempt}: {Failure}",
                            _sessionId, _reconnectAttempts + 1, ex.GetType().Name);
                    }
                    finally { sessionGate.Release(); }

                    if (asked)
                        lock (_gate) _exitNotGiven = true;
                }
            }
            catch (Exception) when (disposed.IsCancellationRequested) { }
        }

        private void Hold()
        {
            lock (_gate)
            {
                if (_status != "Running" || _deliveryDisposed)
                    return;
                // Not Running, which promises that input arrives. Not Exited either: the agent may well work.
                _status = "Starting";
                _pendingReason = HostUnreachablePendingReason;
            }

            _logger.LogWarning(
                "{Reason}: session {SessionId} is held; the runner tries again once a minute while host {HostPid} lives, a stop ends it",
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
                if (!LivesOnItsHost)
                    return true;
                lost = _client;
                stopping = _hostWaits.Token;
            }

            if (lost is null)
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

            if (ReconnectStepForTest is { } connected)
                await connected("connected");
            long lastSequence;
            lock (_gate)
            {
                // A stop has already taken the lost client, and kills the host by its process.
                if (LivesOnItsHost && !_deliveryDisposed && _stops == 0)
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

            try
            {
                using var attach = CancellationTokenSource.CreateLinkedTokenSource(disposed);
                attach.CancelAfter(ReconnectStepLimit);
                await AttachAfterAsync(client, lastSequence, attach.Token);
                if (ReconnectStepForTest is { } attached)
                    await attached("attached");
            }
            catch
            {
                await client.DisposeAsync(); // A held session has no client that still reports.
                throw;
            }

            bool resynced;
            lock (_gate)
            {
                if (_lostWhileReconnecting)
                    return false;
                _reconnecting = false;
                _reconnectedAt = Environment.TickCount64;
                if (_pendingReason == HostUnreachablePendingReason)
                    (_status, _pendingReason) = ("Running", null);
                (resynced, _resynced) = (_resynced, false);
            }

            if (resynced) // Tells an open terminal to read the buffer again.
                _events.Publish(SessionRunnerEventNames.SessionAdopted,
                    new RunnerSessionAdoptedEvent(_sessionId, _childPid, _startedAt, LastSequence, _acceptedStartedAt));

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
            while (await client.AttachAsync(lastSequence, ct) is { } resync)
            {
                // Not from its oldest output, which a busy agent pushes out before the next attach arrives.
                lastSequence = resync.FirstAvailableSeq - 1 + (resync.LastSeq - resync.FirstAvailableSeq) / 4;
                lock (_gate)
                {
                    _packedBuffer = null;
                    _liveBuffer.Clear();
                    if (_screen is { } screen)
                        _screen = new TerminalScreen(screen.Cols, screen.Rows);
                    _lastSequence = lastSequence;
                    _resynced = true;
                }
            }
        }

        private static async Task DisposeLateAsync(Task<PtyHostClient> connecting)
        {
            try { await (await connecting).DisposeAsync(); }
            catch (Exception) { /* It never connected. */ }
        }
    }
}
