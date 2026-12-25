# CARD-2398 plan: abandon a blackholed phone-home socket within 60 seconds

Base `07f0c93afd9049e6ca3b2c64b962e25c2e56180a` on `feat/card-task-e38a1f68`. `origin/master` has no `CARD-2398` plan, no `HeartbeatDeadline`, and no `HeartbeatAck`. The only `KeepAliveTimeout` uses on that tip are Slack (`SlackChannelAdapter`) and the CARD-0716 measurement that phone-home never sets one.

Evidence: `docs/investigations/2026-12-09-task-20d38194-server2-temp-transport-abort.md` at `85871ff017262c0e5728550a555a29d782512520` on `origin/feat/card-task-20d38194`. Checked out here only to read. Not part of this branch.

Complexity M. One protocol constant, one optional registration field, one frame kind, a clock-driven abort on each socket, and the existing reconnect and catch-up paths. No migration, no new route, no operation ordinal, no `LeaseSeconds` edit, no host change.

Runner-defaults revision 2 was read (`updatedAt` 2026-09-26). The session-runner list was read: one windows row and two linux rows. These checkpoints are portable Unit tests. Omit `--runner` and `--platform`.

## Decisions

D-1. The deadline is an application heartbeat credit on `TimeProvider`, not `ClientWebSocketOptions.KeepAliveInterval` plus `KeepAliveTimeout`. On net9.0 both ends have the timeout property (`ClientWebSocketOptions.KeepAliveTimeout`, `WebSocketOptions.KeepAliveTimeout`). Both default to `Timeout.InfiniteTimeSpan`, which is why the client's 30-second keepalive and the server's two-minute keepalive do not abort an unreachable peer (CARD-0716 investigation table; the same defaults are still unset: `new ClientWebSocket()` at `PhoneHomeConnectionService.cs` lines 175-184, `AcceptWebSocketAsync()` with no options at `SessionRunnerEndpoints.cs` line 407). `SendAsync` completing is a kernel buffer copy, not a peer ack. The 2026-12-09 ended lines were `loop=receive` and `socketError=TimedOut` after `tcp_retries2` (~16 minutes), so a send-completion deadline would miss the failure that was logged. The witness is a fake socket plus the test clock. `ClientWebSocket`'s keepalive timer is not `TimeProvider`, and `ReconnectClock` cannot advance it. Slack keeps its own keepalive; this card does not change it.

Rejected: set `KeepAliveTimeout` to 60 seconds on the runner socket only. That would close the observed hole on a runner restart alone, because today's server stack already answers a WebSocket ping. It is not the missed application heartbeat, it does not move the server half off an infinite timeout, and the required clock witness cannot bind it.

Rejected: abort when `ReceiveAsync` has returned no frame for 60 seconds. A live server sends nothing during a quiet minute. Heartbeats are runner-to-server only (`HeartbeatLoopAsync`, lines 460-468). A receive-idle timer would drop that peer.

D-2. The server owns the number. `PhoneHomeProtocol.DefaultHeartbeatDeadlineSeconds` is 60. `PhoneHomeRunnerSettings.HeartbeatDeadlineSeconds` defaults to that constant. `LeaseSeconds` stays 90 (`PhoneHomeProtocol.DefaultLeaseSeconds`, `PhoneHomeRunnerSettings.LeaseSeconds`). `ValidateGlobal` (`PhoneHomeRunnerSettings.cs` lines 330-337) accepts 0, or a value at least twice `HeartbeatSeconds` and strictly below `LeaseSeconds`. 0 is the rollback: no advertisement, no ack, no server abort. 60 passes (15-second heartbeat, 90-second lease). The registration response gains optional `int? HeartbeatDeadlineSeconds` at the end, omitted from JSON when null (`JsonIgnoreCondition.WhenWritingNull`). Protocol version stays 1. A new version would make `Register` reject every current runner (`PhoneHomeRunnerDirectory.Register`, line 339).

Rejected: a runner-local `PhoneHomeSettings` deadline. The two processes would disagree, and the runner has no lease setting to stay under.

Rejected: shortening `LeaseSeconds`. The investigation's eligibility drop is already the server's `transport_abort`. The lease flip (`ReadSnapshot`, lines 1206-1210) only clears `DispatchEligible`. It does not abort the socket and does not make the runner reconnect.

D-3. The runner arms only when the ticket carries a positive `HeartbeatDeadlineSeconds`. `RunConnectedAsync` takes `TimeSpan? heartbeatDeadline = null`. Null and zero do not create a timer. `ReconnectClock.CreateTimer` records every due time (`PhoneHomeConnectionServiceTests.cs` lines 899-904); a timer that always exists would change the existing reconnect tests. Credit starts at connect. A `HeartbeatAck` (frame kind 7) for this epoch refreshes it. Any other inbound frame does not. When `now - lastAck >= deadline`, the runner calls `PhoneHomeConnectionWriter.Abort`, sets the same overflow-style flag so the ended line says `loop=liveness`, and returns normally. `ExecuteAsync` then uses the existing reconnect loop. A connection that lived past `ReconnectBackoffMaxMs` (5 seconds) resets backoff to `ReconnectBackoffMs` (1 second) before equal jitter (lines 90-92 and 103-129). The 60-second connection qualifies, so reconnect is that jitter plus registration, not the 16-minute kernel timeout.

The server watchdog runs inside `PhoneHomeLiveConnection.ReceiveLoopAsync` on `Clock`. It aborts when `HeartbeatDeadline` is positive and `now - LastHeartbeatUtc >= deadline`. `LastHeartbeatUtc` is already set at accept (line 102) and on each heartbeat (line 571). Before `TryAbortSocket`, `TryRecordDisconnect("heartbeat_deadline")` runs. `Disconnect` later calls `TryRecordDisconnect` again (directory lines 615-635) and the first writer wins, so the ended line and status `disconnectReason` stay `heartbeat_deadline` even though the endpoint's `WebSocketException` catch still names `transport_abort` locally. `LogEnded` prefers `LastDisconnectReason`.

Rejected: arm the runner whenever the local process is new, before the server advertises. A new runner against today's server would reconnect every 60 seconds, because no ack would ever arrive.

D-4. The server writes `HeartbeatAck` on the existing send gate as soon as it has parsed the heartbeat, and before the capacity-reconciliation `Task.Run` (lines 586-588). The ack carries the heartbeat's epoch and `RequestId` and no payload. The runner treats any ack for its epoch as credit, including a late ack for the previous beat. One socket allows one send. An application write that holds the server gate for the whole deadline delays the ack, and the runner then aborts. That abort is the same signal as a blackhole: the peer could not put a frame on the socket. A healthy path finishes a frame inside the 16 MB cap well within 60 seconds. The slow-peer witness delays the ack itself by less than the deadline, with the gate free. It does not require a send that blocks for 60 seconds to stay up.

D-5. Abort uses today's connection end. No replay buffer. On the runner, cancel releases the event subscription and `ReleaseUnread` drops queued hub events (`PhoneHomeConnectionService.EventLoopAsync` lines 498-502; hub comment at `SessionRunnerEventHub.cs` lines 65-68). The stuck `SendAsync` is what held depth in the 23:43 log (`pending=7887` of `DefaultMaxPendingEvents` 8192, `loop=events`, overflow, 4 minutes 18 seconds after the desktop had already closed). Abort unblocks that send at 60 seconds. At that incident's rate the hub stays under 8192. The cap is unchanged. A burst that fills 8192 inside the deadline still overflows and reconnects; overflow remains the backstop, not the liveness check.

A new registration mints a new epoch (directory lines 393-397) and, when the runner advertises `phoneHomeEventWindowV1`, a new `PhoneHomeEventWindowOptions` (lines 399-400). Old credits die with the old epoch. The same boot may register while the previous lease is unexpired (lines 386-390). `AcceptConnectAsync` marks the previous connection `superseded` and not dispatch-eligible (lines 450-472). Catch-up on the new connection is the existing List plus `PersistTranscriptAsync`. Stored transcript uuids are skipped (`AgentSessionRuntime.cs` lines 1556-1559). Live output and exit frames still in the hub are not rewritten onto the new socket. That is the same drop every disconnect already performs. Catch-up does not call `ObserveOutputAsync` or `ObserveExitAsync`. This card does not add that replay. Transcript entries the tailer published from disk are recovered by the catch-up read. Incident frames keep `TranscriptIncidentReplayWindowSeconds` (900).

In-flight server waiters fail in `DisposeAsync` with the recorded reason. `LaunchTransportRetries` (2) and `LaunchReattachWaitSeconds` (90, the lease default) stay as they are. The new connection starts not dispatch-eligible until catch-up calls `MarkRecovered`. The 90-second lease rule remains for a socket whose deadline is 0. With the deadline at 60, a silent socket ends before that rule would have flipped eligibility.

D-6. Both processes have to be running this build before the 16-minute hole closes. A new runner against a server that omits the field does not arm (D-3). A new server against an old runner sends acks the old receive loop ignores (`Kind != Request` falls through) and aborts only its own half when heartbeats stop. Old runners still send a heartbeat every 15 seconds, so a live old runner is not aborted. Neither deploy order flaps a healthy pair. Neither order alone makes the runner leave a blackholed socket.

## Ground truth

| What the card assumes | What the code does |
|---|---|
| The runner notices a dead phone-home socket about 16 minutes late | `PhoneHomeConnectionService` builds a `ClientWebSocket` and sets no keepalive (lines 175-184). `RunConnectionAsync` does not return until receive, heartbeat, or events ends (lines 198 and 244). A blackhole surfaces as `SocketError.TimedOut` when `tcp_retries2` expires. Reconnect backoff is 1-5 seconds and runs only after that return (lines 103-129). |
| A missed heartbeat should abandon the socket in about 60 seconds | Heartbeats are sent every `HeartbeatSeconds` (15) and never acknowledged. The server records `LastHeartbeatUtc`. The lease (90) clears `DispatchEligible` on a later status read and does not abort. |
| Both sockets go silent together | In the 2026-12-09 log the desktop already classified `transport_abort` (proxy closed). The runner half stayed up. A blackhole that delivers no close to either side leaves the server on the infinite `KeepAliveTimeout` as well. |
| LeaseSeconds is the wrong knob | Confirmed. Leave the constant and the setting at 90. |
| The 23:43 runner overflow (7887 of 8192) is the socket being dead | The event loop releases hub depth after `SendAsync` returns. One blocked send plus a live session filled the hub in about four minutes and cancelled the connection. That was faster than `tcp_retries2` and is not a liveness mechanism. |
| Reconnect must not lose or duplicate session events | Durability is catch-up transcript persist, which dedups uuids. The hub is per connection and is drained on end. There is no outbound replay log today. |
| A slow live peer must stay up | Nothing in the current loops measures liveness beyond the kernel. A deadline that treats a quiet receive, or `SendAsync` returning, as death would fail this. |

## Slices

S1. Red runner witness. Add optional `TimeSpan? heartbeatDeadline = null` to `RunConnectedAsync`. Do not read it. Add `tests/Antiphon.SessionRunner.Tests/PhoneHomeHeartbeatDeadlineTests.cs`, namespace `Antiphon.SessionRunner.Tests`, `[Category("Unit")]`. The red method drives a `PhoneHomeTestWebSocket` that accepts the heartbeat and never writes a frame, passes a 60-second deadline and a `ReconnectClock`, advances 60 seconds, and asserts the connected task has completed. Today the task is still blocked in `ReadFrameAsync`. Commit this red.

S2. Runner watchdog (D-1, D-3, D-5). Add `PhoneHomeFrameKind.HeartbeatAck = 7` and `PhoneHomeProtocol.DefaultHeartbeatDeadlineSeconds = 60`. Parse optional `HeartbeatDeadlineSeconds` on `PhoneHomeRegistrationResponse` (null when absent). `RunConnectionAsync` passes the ticket value into `RunConnectedAsync`. The watchdog and the ack refresh behave as D-3. Abort, then the existing `finally`. Log `loop=liveness`. Do not throw, so backoff reset stays on the normal path. Commit green.

S3. Red server witness. Add optional `TimeSpan? heartbeatDeadline = null` to `PhoneHomeLiveConnection`, stored and unread. Add `tests/Antiphon.Tests/Application/PhoneHomeServerHeartbeatDeadlineTests.cs`, namespace `Antiphon.Tests.Application`, `[Category("Unit")]`. The red method runs `ReceiveLoopAsync` on a `PhoneHomeTestWebSocket` with a fake clock and a 60-second deadline, enqueues nothing, advances 60 seconds, and asserts `LastDisconnectReason` is `heartbeat_deadline` and the socket is no longer open. Today the loop is still waiting. Commit this red.

S4. Server ack, watchdog, advertisement, validator (D-2, D-3, D-4, D-6). `PhoneHomeRunnerSettings.HeartbeatDeadlineSeconds` defaults to the protocol constant. `ValidateGlobal` gains the 0 / at-least-twice-heartbeat / below-lease rule. `Register` copies a positive value onto the response and leaves it null at 0. The directory passes the deadline into the live connection. The receive loop writes `HeartbeatAck` and runs the watchdog. Commit green.

`PhoneHomeHeartbeatDeadlineTests` methods, five `[Test]` methods and no `[Arguments]` rows:

1. `silent_socket_ends_when_the_clock_passes_the_deadline` — the S1 red witness. Deadline 60 seconds, no ack, advance 60 seconds, `RunConnectedAsync` completed as `RanToCompletion`, the ended line says `loop=liveness`, and the socket abort is observed.
2. `slow_ack_inside_the_bound_keeps_the_socket` — three connections. A non-ack frame at 30 seconds still completes at 60. A wrong-epoch `HeartbeatAck` at 30 seconds still completes at 60. A same-epoch `HeartbeatAck` at 45 seconds and again 45 seconds later keeps that connection running, then stopping acks and advancing 60 completes it.
3. `advertised_deadline_reconnects_and_the_second_socket_stays_up` — registration JSON carries 60. First accepted socket never acks. Advance 60. `RegistrationAttempts` becomes 2 and the second ticket epoch differs. Second socket acks each heartbeat. Advance 30. Attempts stay 2.
4. `omitted_deadline_does_not_abort_a_silent_socket` — response omits the field (today's `TicketHandler` shape). The same quiet socket with a null deadline and with `TimeSpan.Zero` is the other two calls. Advance 60. Each connected task is still running.
5. `abort_releases_unread_events_and_does_not_resend_them` — hold the first socket's send, publish more than one event, fire the deadline, then connect a second socket that acks. The second socket's sent frames contain no `Event` from the pre-abort burst. Publish one new event after the second connect and see that one event.

`PhoneHomeServerHeartbeatDeadlineTests` methods, six `[Test]` methods and no `[Arguments]` rows:

1. `silent_socket_aborts_inside_the_deadline` — the S3 red witness. After the loop ends, `LastDisconnectReason` is `heartbeat_deadline` and a later `TryRecordDisconnect("transport_abort")` leaves that reason in place. The socket is no longer open.
2. `heartbeats_inside_the_bound_do_not_abort` — enqueue a heartbeat at 50 seconds, advance to 100, socket open, reason null, and `LastHeartbeatUtc` is that heartbeat time. Advance to 110 with no further heartbeat and the reason is `heartbeat_deadline`.
3. `shipped_deadline_is_60_and_lease_seconds_stay_90` — `DefaultHeartbeatDeadlineSeconds` is 60, `DefaultLeaseSeconds` is 90, and a new `PhoneHomeRunnerSettings` matches both. `PhoneHomeRunnerSettingsRules.Validate` on an enabled object accepts 0, 30 and 60 and rejects 29 and 90. Assertion order is the two constants, the settings defaults, then the validator samples.
4. `zero_deadline_does_not_abort` — construct with a null deadline, advance 60 seconds, receive loop still running, reason still null.
5. `registration_advertises_the_deadline_and_acks_a_heartbeat` — `Register` on a settings object with 60 returns `HeartbeatDeadlineSeconds` 60. The same call with 0 returns null. A live connection with the deadline set, given one heartbeat frame, writes one `HeartbeatAck` for that epoch and request id, and a 45-second ack delay with the send gate free does not abort.
6. `superseded_reconnect_inside_the_lease_starts_a_new_window` — same boot registers again before 90 seconds, `AcceptConnectAsync` supersedes the old connection, the new epoch differs, and the new connection's event-window counters are not the old connection's released totals.

## Verification design

Code runs each row in this worktree through the checkpoint tool with `--expected-source-sha` set to that slice's commit. Lane is Unit. One isolated build and one exact filter per row. A passing CP-1 or CP-3 is a stub and does not count. CP-1 and CP-3 are the red witnesses: tool exit 1 with the stated failed count is the passing witness. Exit 0, a zero count, or a compile error is not red.

The clock is `Microsoft.Extensions.TimeProvider.Testing.FakeTimeProvider`. `ReconnectClock` in `PhoneHomeConnectionServiceTests` stays private and keeps recording `CreateTimer` for the existing reconnect tests. The new tests pass `FakeTimeProvider` straight through. `Advance` fires the watchdog. A five-second real `WaitAsync`, the bound already used by `RunConnectedAsync` in that class, only joins the in-memory continuation. It is not the product deadline. Pass and fail do not depend on host speed.

### Inspection

| Bodies read | Boundary |
|---|---|
| `PhoneHomeConnectionService.ExecuteAsync`, `RunConnectionAsync`, `RunConnectedAsync`, `HeartbeatLoopAsync`, `EventLoopAsync`; `PhoneHomeConnectionWriter.Abort` | Runner credit, abort, `loop=liveness`, backoff reset after a connection that lived past `ReconnectBackoffMaxMs`. V-1 through V-5, R-1 through R-5. |
| `PhoneHomeTestWebSocket` (`Enqueue`, `HoldNextSend`, `Sent`, `Abort`); `PhoneHomeConnectionServiceTests.TicketHandler` and `First_retry_after_a_normal_websocket_close_waits_for_equal_jitter` | Scripted peer and the existing timer observation that goes red if a deadline timer is created when the ticket omits the field. V-4, R-4. |
| `PhoneHomeLiveConnection` constructor (`LastHeartbeatUtc` at accept), `ReceiveLoopCoreAsync` heartbeat branch, `TryRecordDisconnect`, `TryAbortSocket`, `AccountingSnapshot` | Server clock, sticky `heartbeat_deadline`, ack order. V-6 through V-10, R-6 through R-10. |
| `PhoneHomeRunnerDirectory.Register`, `AcceptConnectAsync`, `Disconnect`, `RecordDisconnect` | Advertisement, superseded epoch, first writer. V-10, V-11, R-10, R-11. |
| `PhoneHomeProtocol` constants, `PhoneHomeFrameKind` (ends at `EventWindow = 6`), `PhoneHomeRegistrationResponse`, `PhoneHomeRunnerSettings.ValidateGlobal`, `PhoneHomeRunnerSettingsRules.Validate`, `PhoneHomeRunnerSettingsValidatorTests.Settings` | 60/90 defaults and the enabled-object samples. V-8, R-8. |
| `SessionRunnerEventHub` subscriber release and `ReleaseUnread` | Pre-abort burst is dropped with the subscription. V-5, R-5. |
| `docs/investigations/2026-11-30-dev-loop-speed.md` build census; `PlanTableImporter` and `RowTimeout` | Cost provenance and the derived ceilings. |

Excluded from V/R: catch-up transcript persist, hub replay, `LeaseSeconds` as a product edit, Slack keepalive, `tcp_retries2`, and a desktop restart. D-1 already rejects binding the witness to `ClientWebSocket` keepalive. A two-process pair of old and new binaries is not a unit row. The substitute is below.

### Delivery inventory

No new queue, session input, or durable log. `PhoneHomeTestWebSocket` is the wire substitute in each process. A `Sent` frame alone is not receipt. There is no single-process producer-to-recipient hop across the two assemblies, so the runner test and the server test are both required. Busy, already-eligible, and enqueue-failure queue cases do not apply. The held send in V-5 is the crash substitute.

| Delivery | Producer and destination | Receipt |
|---|---|---|
| `HeartbeatAck` (kind 7), same epoch and `RequestId`, no payload | Server receive loop, on the existing send gate, before the capacity-reconciliation `Task.Run`. Runner receive loop. | V-2: a same-epoch ack at 45 seconds keeps the runner task running. V-10: the server writes one matching ack, and the reconciliation delegate has not been entered while `HoldNextSend` still holds that write. |
| Armed abort, then the existing reconnect | Runner watchdog to `ExecuteAsync`, then a new registration and socket. No hub replay. | V-3: `RegistrationAttempts` is 2, the second ticket epoch differs, and 30 more seconds of acks leave the count at 2. |
| Unread hub events on abort | `ReleaseUnread` on the old subscription. The next socket is a new subscription. | V-5: the second socket's sent frames contain no `Event` from the held burst, and they contain the one event published after the second connect. |
| Server `heartbeat_deadline` | `TryRecordDisconnect` before `TryAbortSocket`. `Disconnect` may record `transport_abort` later. First writer wins. | V-6: reason is `heartbeat_deadline`, the socket is not open, and a following `TryRecordDisconnect("transport_abort")` leaves the reason. |

### Proves it works now

- V-1: An armed runner with no ack completes at 60 seconds on the fake clock, `RanToCompletion`, ended line `loop=liveness`, abort observed. `silent_socket_ends_when_the_clock_passes_the_deadline`. CP-1 is this assertion red (task still blocked in `ReadFrameAsync`). CP-2 is the same assertion green.
- V-2: A same-epoch `HeartbeatAck` at 45 seconds, and another 45 seconds later, keeps the runner running. Stopping acks and advancing 60 then completes it. `slow_ack_inside_the_bound_keeps_the_socket`. CP-2.
- V-3: Registration JSON carries 60. The first socket never acks. At 60 seconds `RegistrationAttempts` is 2 and the second epoch differs. The second socket acks each heartbeat. Thirty more seconds leave the count at 2. `advertised_deadline_reconnects_and_the_second_socket_stays_up`. CP-2. In-process Kestrel on `127.0.0.1:0`, the same shape as `First_retry_after_a_normal_websocket_close_waits_for_equal_jitter`.
- V-4: Omitted JSON, a null deadline, and `TimeSpan.Zero` each leave the runner running after 60 seconds. `omitted_deadline_does_not_abort_a_silent_socket`. CP-2. This is the old-server half of the mixed pair: the runner stays unarmed, so a blackholed socket is not abandoned by this card.
- V-5: Hold the first socket's send, publish more than one event, fire the deadline, then connect a second socket that acks. The second socket sends no `Event` from that burst, and it sends the one event published after the second connect. `abort_releases_unread_events_and_does_not_resend_them`. CP-2.
- V-6: A server socket with no heartbeat aborts at 60 seconds. Reason `heartbeat_deadline` survives a later `transport_abort` record. Socket not open. `silent_socket_aborts_inside_the_deadline`. CP-3 red (loop still waiting). CP-4 green.
- V-7: A heartbeat at 50 seconds leaves the server open at 100 seconds, reason null, `LastHeartbeatUtc` at that heartbeat. At 110 seconds with no further heartbeat the reason is `heartbeat_deadline`. `heartbeats_inside_the_bound_do_not_abort`. CP-4. This is the live half of the mixed pair: an old runner still sends a heartbeat every 15 seconds, and that traffic keeps the new server up. The 45-second free-gate gap in V-10 is the same server clock with an ack write that is not held.
- V-8: `DefaultHeartbeatDeadlineSeconds` is 60, `DefaultLeaseSeconds` is 90, and a new `PhoneHomeRunnerSettings` matches both. On an enabled object built with the fields `PhoneHomeRunnerSettingsValidatorTests.Settings` sets, `Validate` accepts 0, 30 and 60 and rejects 29 and 90. `shipped_deadline_is_60_and_lease_seconds_stay_90`. CP-4. A disabled object validates nothing, so it is not this witness. Samples follow D-2: 0, or at least twice `HeartbeatSeconds` (15) and strictly below `LeaseSeconds` (90).
- V-9: A null server deadline leaves the receive loop running and the reason null after 60 seconds. `zero_deadline_does_not_abort`. CP-4.
- V-10: `Register` with 60 returns `HeartbeatDeadlineSeconds` 60. The same call with 0 returns null. One heartbeat on a live connection writes one `HeartbeatAck` for that epoch and request id before the capacity delegate runs. A 45-second advance with the send gate free leaves the socket open. `registration_advertises_the_deadline_and_acks_a_heartbeat`. CP-4.
- V-11: The same boot registers again before 90 seconds. `AcceptConnectAsync` supersedes the old connection. The new epoch differs. `AccountingSnapshot().ReleasedEvents` and `ReleasedPayloadBytes` on the new connection are not the old connection's released totals. `superseded_reconnect_inside_the_lease_starts_a_new_window`. CP-4.

The old runner binary is not in the unit lane. CP-1 shows today's `RunConnectedAsync` still blocks when the new parameter is passed and unread. After S2, V-4 shows an omitted field leaves the new runner unarmed. V-7 shows heartbeats keep the new server. Neither side's restart alone makes the runner leave a blackholed socket. A healthy pair does not flap: the old server omits the field, and a live old runner keeps sending heartbeats.

### Guards the regression

| ID | Decisive assertion |
|---|---|
| R-1 | V-1 completes at 60 seconds. The kernel `tcp_retries2` wait is not the end of an armed socket. |
| R-2 | V-2's non-ack frame at 30 seconds, and its wrong-epoch ack at 30 seconds, each complete at 60. |
| R-3 | V-2's same-epoch acks keep that connection running across the 45-second gaps. |
| R-4 | V-4's three unarmed calls are still running at 60 seconds. |
| R-5 | V-5's second socket has none of the pre-abort `Event` frames. |
| R-6 | V-6's reason stays `heartbeat_deadline` after `TryRecordDisconnect("transport_abort")`. |
| R-7 | V-7 is still open at 100 seconds, past a connect-only 60-second bound. |
| R-8 | V-8's constants stay 60 and 90, and 29 and 90 fail validation. |
| R-9 | V-9 is still running at 60 seconds. |
| R-10 | V-10's ack matches the heartbeat, and the capacity delegate is not entered while that send is held. |
| R-11 | V-11's epoch differs and the new released counters are not the old totals. |

### Guard inventory

| Guard | Plan boundary | PC |
|---|---|---|
| G-1 | D-3. Armed silence aborts at 60 seconds, returns normally, and logs `loop=liveness`. | PC-1 |
| G-2 | D-3. A non-ack frame does not refresh runner credit. | PC-2 |
| G-3 | D-3. A wrong-epoch `HeartbeatAck` does not refresh runner credit. | PC-3 |
| G-4 | D-3, D-4. A same-epoch ack inside the bound keeps the runner socket. | PC-4 |
| G-5 | D-3, D-6. Omitted, null, and zero deadlines do not arm the runner. | PC-5 |
| G-6 | D-3, D-5. The armed blackhole reconnects, and the second acking socket stays up. | PC-6 |
| G-7 | D-5. The next socket does not send the pre-abort hub burst. | PC-7 |
| G-8 | D-3. The server records `heartbeat_deadline` and a later `transport_abort` does not replace it. | PC-8 |
| G-9 | D-6. A heartbeat moves `LastHeartbeatUtc` and holds the server past the connect-only bound. | PC-9 |
| G-10 | D-2. `DefaultHeartbeatDeadlineSeconds` is 60. | PC-10 |
| G-11 | D-2. `DefaultLeaseSeconds` stays 90. | PC-11 |
| G-12 | D-2. The validator accepts 0, 30 and 60, and rejects 29 and 90. | PC-12 |
| G-13 | D-2, D-3. A null server deadline does not abort. | PC-13 |
| G-14 | D-2, D-6. `Register` copies a positive deadline and returns null at 0. | PC-14 |
| G-15 | D-4. The ack carries that heartbeat's epoch and `RequestId` and is written before capacity reconciliation. | PC-15 |
| G-16 | D-5. A superseded reconnect mints a new epoch and fresh window counters. | PC-16 |
| G-17 | D-3. Silence after the last same-epoch ack still aborts 60 seconds later. | PC-17 |

17 guards, 17 PCs, none untested, no guard mapped twice.

### Positive controls

Code runs V/R only. Review judges this design before land. SourceLanding Mutation runs every variant after land, one variant at a time, method-scoped:

`--treenode-filter "/*/*/ClassName/ExactTestMethod"`

Each cycle is baseline, one compiling defect, the named red, restore, fresh green. Zero tests, a compile error, or an extra failed method is not red. All 23 variants are `higher-tier-required` with reason `binding-missing`. Binding required after Code, against the landed SHA, per `docs/mechanical-pc-contract.md`: exact file, context, preimage, and the assertion text below. Line numbers in this plan are navigation only.

| PC | Variant | Case | Compiling defect | Reachability | Oracle |
|---|---|---|---|---|---|
| PC-1 | omit-abort | V-1 | Delete the deadline comparison so the watchdog never calls `Abort`. | Advance 60 seconds with no inbound frame. | `silent_socket_ends_when_the_clock_passes_the_deadline`: the task is not completed. |
| PC-1 | throw | V-1 | Throw `PhoneHomeTransportException` from the watchdog instead of returning. | Same silent socket. | The task is faulted, or the ended line does not contain `loop=liveness`. |
| PC-2 | any-frame | R-2 | Treat every inbound frame as credit. | Enqueue one `Event` at 30 seconds and advance to 60. | `slow_ack_inside_the_bound_keeps_the_socket`: that connection is still running. |
| PC-3 | any-epoch | R-2 | Ignore the ack epoch. | Enqueue a wrong-epoch `HeartbeatAck` at 30 seconds and advance to 60. | Same method: that connection is still running. |
| PC-4 | early-abort | R-3 | Compare against `HeartbeatSeconds` (15) instead of the armed deadline. | Enqueue the same-epoch ack at 45 seconds. | Same method: the connection has already completed. |
| PC-5 | arm-anyway | R-4 | Create the watchdog when the ticket omits the field. | Omitted JSON, advance 60 seconds. | `omitted_deadline_does_not_abort_a_silent_socket`: the task has completed. |
| PC-6 | stay-on-first | V-3 | Do not leave `RunConnectedAsync` after the abort. | First socket never acks, advance 60 seconds. | `advertised_deadline_reconnects_and_the_second_socket_stays_up`: `RegistrationAttempts` is still 1. |
| PC-7 | replay | R-5 | Send the held burst on the next connection's event loop. | Hold the first send, publish two events, fire the deadline, ack the second socket. | `abort_releases_unread_events_and_does_not_resend_them`: the second socket's sent frames contain a pre-abort `Event`. |
| PC-8 | omit-server-abort | V-6 | Delete the server deadline comparison. | No heartbeat, advance 60 seconds. | `silent_socket_aborts_inside_the_deadline`: the socket is still open or the reason is null. |
| PC-8 | overwrite | R-6 | Let a later `TryRecordDisconnect` replace the first reason. | After the abort, call `TryRecordDisconnect("transport_abort")`. | Same method: the reason is `transport_abort`. |
| PC-9 | ignore-heartbeat | R-7 | Leave `LastHeartbeatUtc` at accept. | Heartbeat at 50 seconds, advance to 100. | `heartbeats_inside_the_bound_do_not_abort`: the socket is already closed, or `LastHeartbeatUtc` is still the accept time. |
| PC-10 | deadline-constant | V-8 | Set `DefaultHeartbeatDeadlineSeconds` to 90. | Read the constant first. | `shipped_deadline_is_60_and_lease_seconds_stay_90`: the constant is not 60. |
| PC-11 | lease-constant | R-8 | Set `DefaultLeaseSeconds` to 60. | Read the lease constant before the validator samples. | Same method: the constant is not 90. |
| PC-12 | accept-29 | R-8 | Remove the twice-heartbeat check. | Enabled object, deadline 29. | Same method: `Validate` returns an empty list. |
| PC-12 | accept-90 | R-8 | Remove the below-lease check. | Enabled object, deadline 90. | Same method: `Validate` returns an empty list. |
| PC-13 | null-means-60 | R-9 | Treat a null server deadline as 60 seconds. | Construct with null, advance 60 seconds. | `zero_deadline_does_not_abort`: the loop has ended or the reason is set. |
| PC-14 | always-null | V-10 | Leave `HeartbeatDeadlineSeconds` null when the setting is 60. | `Register` with 60. | `registration_advertises_the_deadline_and_acks_a_heartbeat`: the response field is null. |
| PC-14 | always-60 | V-10 | Copy 60 onto the response when the setting is 0. | `Register` with 0. | Same method: the response field is 60. |
| PC-15 | wrong-id | R-10 | Write the ack with `Guid.Empty` as `RequestId`. | One heartbeat, gate free. | Same method: the ack's `RequestId` differs from the heartbeat. |
| PC-15 | reconcile-first | R-10 | Start the capacity `Task.Run` before the ack send. | Heartbeat changes capacity. `HoldNextSend` holds the ack. | Same method: the reconciliation delegate has been entered while the hold is unreleased. |
| PC-16 | reuse-epoch | R-11 | Stop incrementing `slot.Epoch` on the second register. | Same boot, second register before 90 seconds. | `superseded_reconnect_inside_the_lease_starts_a_new_window`: the epochs are equal. |
| PC-16 | copy-counters | R-11 | Seed the new connection's released counters from the old snapshot. | Release one event on the old connection, then supersede. | Same method: the new `ReleasedEvents` equals the old total. |
| PC-17 | ack-disables | V-2 | On ack, set the runner deadline to `Timeout.InfiniteTimeSpan`. | Same-epoch acks, then 60 seconds of silence. | `slow_ack_inside_the_bound_keeps_the_socket`: the third connection is still running. |

Runner filters use class `PhoneHomeHeartbeatDeadlineTests`. Server filters use class `PhoneHomeServerHeartbeatDeadlineTests`. PC-2, PC-3, PC-4 and PC-17 share one method and fail different phases. Each phase builds its own connection, so an earlier phase stays green. PC-10, PC-11 and PC-12 share one method. Assertion order is the deadline constant, the lease constant, the settings defaults, then the validator samples, so each variant fails at its own line.

### Out of scope

Hub replay, catch-up changes, `LeaseSeconds` or `HeartbeatSeconds` edits, backoff changes, the 8192 cap, Kestrel HTTP keepalive, Slack keepalive, `tcp_retries2`, build-slot compose budget, and restarting a runner or the accepting server. The existing reconnect class stays out of the closed table. Code runs `First_retry_after_a_normal_websocket_close_waits_for_equal_jitter` only when it goes red, and reports that unlisted run with the reason that a deadline timer was created while the ticket omitted the field.

### Existing tests affected

No migration, public DTO, route, operation label, remote script, or statement budget. The CARD-1782 `contracts` row does not select `PhoneHomeRegistrationResponse`. Classes named for the callers, not added to the closed list unless one goes red:

- `PhoneHomeConnectionServiceTests`, in particular `First_retry_after_a_normal_websocket_close_waits_for_equal_jitter`. Its `TicketHandler` omits the new field. A timer that always exists changes `ReconnectClock.NextDelayAsync`.
- `PhoneHomeRunnerSettingsValidatorTests`, including `Defaults_are_the_documented_server2_shape` and every `Settings(...)` call that expects an empty failure list. The shipped 60 validates on an enabled object.
- `PhoneHomeRegistrationResponse` constructors at `PhoneHomeRunnerDirectory.cs`, `PhoneHomeConnectionServiceTests.cs`, and `PhoneHomeBackpressureTests.Protocol.cs`. The new argument is optional and last.
- `PhoneHomeFrameKind` readers. The current receive loops are `if` chains. `HeartbeatAck` is handled on the runner and ignored on the server.

### Checkpoints

One row, one project, one fresh `bin-c2398-*` output. Red and green are different commits, so they do not reuse a build. No combined OR filter. Class filters are exact namespace and class names. `Min` is the TUnit executed count. There are no `[Arguments]` rows, so the count is the method count. Failed tests count as executed.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.SessionRunner.Tests -> bin-c2398-runner-red/` | runner-red | `/*/Antiphon.SessionRunner.Tests/PhoneHomeHeartbeatDeadlineTests/silent_socket_ends_when_the_clock_passes_the_deadline` | V-1, R-1 | 1 executed, 0 passed, 1 failed, 0 skipped, exit 1 | 1 | 8 |
| CP-2 | S2 | `tests/Antiphon.SessionRunner.Tests -> bin-c2398-runner-green/` | runner-green | `/*/Antiphon.SessionRunner.Tests/PhoneHomeHeartbeatDeadlineTests/*` | V-1, V-2, V-3, V-4, V-5, R-1, R-2, R-3, R-4, R-5 | 5 executed, 5 passed, 0 failed, 0 skipped, exit 0 | 5 | 8 |
| CP-3 | S3 | `tests/Antiphon.Tests -> bin-c2398-server-red/` | server-red | `/*/Antiphon.Tests.Application/PhoneHomeServerHeartbeatDeadlineTests/silent_socket_aborts_inside_the_deadline` | V-6, R-6 | 1 executed, 0 passed, 1 failed, 0 skipped, exit 1 | 1 | 14 |
| CP-4 | S4 | `tests/Antiphon.Tests -> bin-c2398-server-green/` | server-green | `/*/Antiphon.Tests.Application/PhoneHomeServerHeartbeatDeadlineTests/*` | V-6, V-7, V-8, V-9, V-10, V-11, R-6, R-7, R-8, R-9, R-10, R-11 | 6 executed, 6 passed, 0 failed, 0 skipped, exit 0 | 6 | 14 |

Code runs one invocation per slice, from this worktree, after that slice is committed:

`dotnet run --project tools/Antiphon.Checkpoints -- run --plan docs/superpowers/plans/2026-12-10-card-2398-phone-home-heartbeat-deadline-plan.md --after S1 --expected-source-sha <slice sha>`

and the same for S2, S3 and S4. The tool takes the build slot. A direct `dotnet build` stays on native `bin/` and `obj/` and does not pass `OutputPath`. The checkpoint outputs above are the row outputs.

### Cost

Ordinary Code floor is the sum of `EstimatedMinutes`: 8+8+14+14 = 44 minutes. That is four invocations, not one 44-minute run. A single runner invocation derives `max(30, 2*8+10)` = 30 minutes, and its row ceiling is `max(15, 3*8)` = 24 minutes. A single server invocation derives 38 minutes, which is tighter than its 42-minute row ceiling. A whole-table invocation would derive 98 minutes. Code does not run the whole table at once.

`docs/investigations/2026-11-30-dev-loop-speed.md` measured `Antiphon.Tests` checkpoint builds at median 507 seconds and p90 784 seconds (n=105), flat from load 15 through 45+. Load 40-70 overlaps that band. There is no separate cohort above 45, so this design does not add another multiplier. The desktop one-line csc sample of about 217 seconds in that note is not this row. CP-3 and CP-4 use 14 minutes, which covers that p90 plus the census startup median of 12 seconds for a row of at most 20 tests. Two times that p90 is 26.2 minutes. The server invocation ceiling of 38 minutes is wider because `RowTimeout` uses `max(15, 3 * EstimatedMinutes)` and `max(30, 2 * sum + 10)`. Those importer defaults are not the R5 formula. CARD-1404 owns that gap. The 3×14 product is 42, which stays under the 45-minute advisory.

`tests/Antiphon.SessionRunner.Tests` has no checkpoint sample. Eight minutes is provisional, inside the monolith's 57-second incremental p10 and 784-second p90, and it is not a p95. The CP-1 receipt replaces it. The derived runner ceiling of 24 minutes covers the monolith p90.

Slot wait stays outside `EstimatedMinutes`. The same census reports `Antiphon.Tests` slot-wait median 45 seconds and p90 421 seconds. The default slot budget is 45 minutes. Exit 4 is reported and is not retried unleased. Body time is an in-memory clock advance. It was not measured. No test `[Timeout]` changes. Record TRX, phase lines, and slot lines under the row results root. No external-call span.

R10. Every new test starts zero child processes. V-3 starts one in-process Kestrel bind and no git, dotnet, or shell. The seam is `FakeTimeProvider` plus `PhoneHomeTestWebSocket`, both already in the fixture. No shared setup, no database, no container, no migration. No seam or budget gap to return to Plan.

Mutation floor, after land, is 23 method-scoped cycles (PC-1 and PC-8 and PC-12 and PC-14 and PC-15 and PC-16 have two variants each; the other eleven PCs have one). Each cycle is a red run and a green run, 46 phases. The first runner phase and the first server phase use the cold row estimates, 8 and 14 minutes. Later phases are one-line incremental rebuilds: provisional 3 minutes on the runner project and 8 minutes on `Antiphon.Tests`, between the census incremental p10 and the cold median, not a p95. The first PC receipt replaces them. Runner: 8 + 17×3 = 59 minutes (9 cycles, 18 phases). Server: 14 + 27×8 = 230 minutes (14 cycles, 28 phases). PC floor 289 minutes. Code plus Mutation is 333 minutes before slot wait. One lease per build. A batch over 30 minutes gets a Debug task with the receipt.

## Performance budget

Selection is the two new classes only: five tests in `tests/Antiphon.SessionRunner.Tests` and six in `tests/Antiphon.Tests`. No sibling project beyond those two, no AppHost, no container, no migration. The peer is the in-memory `PhoneHomeTestWebSocket`. V-3 also binds one in-process Kestrel loopback, the host the existing reconnect test already starts. Zero child processes per test. No per-test setup owner and no shared fixture. Data preparation, migrations, snapshot restore, and container readiness do not apply. Teardown disposes that host and the socket.

Row walls and ceilings are the `### Cost` figures. CP-1 and CP-2 are provisional EstimatedMinutes 8. CP-3 and CP-4 are EstimatedMinutes 14 from the checkpoint-build p90 of 784 seconds at load 15 through 45+, which covers the stated server2 load of 40-70. Slot wait is recorded separately and is not part of the estimate. The CP-1 receipt replaces the runner provisional. A row whose granted build exceeds 30 minutes gets a Debug task with that receipt.

Record the checkpoint TRX, phase lines, and slot lines under the row's results root. No external-call span.

## Existing tests affected

No migration, no new route, no operation label, no remote script, and no statement budget. [CARD-1782 impacted-classes table](../../../tests/impacted-classes.json): the `contracts` row matches `server/**/Dtos/**`, `server/**/*Endpoints*.cs`, and `client/src/api/**`. This plan does not edit those. `SessionRunnerEndpoints.cs` stays the caller of `ReceiveLoopAsync`; the watchdog starts inside the connection. The registration field is an optional property on `PhoneHomeRegistrationResponse` in `src/Antiphon.SessionRunner.Contracts`, which that row does not select.

Code still checks these callers, and does not add them to the closed list unless one goes red:

- `PhoneHomeConnectionServiceTests` reconnect cases that read `ReconnectClock.NextDelayAsync`. They keep today's delay sequence only while the ticket omits the field. `TicketHandler` (line 937) constructs the response without the new argument. The new parameter is last and defaults to null.
- `PhoneHomeRunnerSettingsValidatorTests`, including `Defaults_are_the_documented_server2_shape` and every `Settings(...)` call that expects an empty failure list. The shipped 60 must validate. A helper that was building an illegal pair would have to change in S4, and that class would then be run before calling the row done.
- Constructors of `PhoneHomeRegistrationResponse` at `PhoneHomeRunnerDirectory.cs` line 417, `PhoneHomeConnectionServiceTests.cs` line 937, and `PhoneHomeBackpressureTests.Protocol.cs` line 149. The new argument is optional and last.
- Switches on `PhoneHomeFrameKind`. The current receive loops are `if` chains, not exhaustive switches. `HeartbeatAck` is handled on the runner and ignored on the server.

## Cost

A blackholed client today holds dispatch ineligible for about 16 minutes after the server has already ended its half, then spends registration timeouts (8 seconds) getting back. After both processes run this build, the runner aborts at 60 seconds from the last ack and reconnects with backoff reset to about 1 second of equal jitter, then the existing registration and catch-up. In-flight requests fail at that abort instead of their operation timer (`RequestTimeoutFor`: 60 seconds for ordinary calls, up to 15 minutes for `TempSweep`) or `tcp_retries2`. The 90-second lease, the 15-second heartbeat, the 8192 event cap, and the host's `tcp_retries2` are unchanged. Build-slot budget is unchanged. The investigation's load note is a separate knob and is not this card.

## Activation

The client watchdog runs only in a phone-home client that received a positive deadline. Shipped `src/Antiphon.SessionRunner/appsettings.json` has `PhoneHome.Enabled` false. `docker-compose.server2-runner.yml` sets `PhoneHome__Enabled` true, and the temp compose file inherits that while setting its runner id. Those client processes need the new runner binary and a restart. The server2 runner restart is operator-held. The desktop catalogue row is the direct windows runner, with phone-home disabled in that appsettings file. It does not run this client watchdog and does not need a restart for it.

The ack, the advertisement, and the server watchdog run in the process that accepts `/api/session-runners/{id}/connect`. That process needs a restart as well. A master land does not restart it. D-6: one side's restart leaves the 16-minute runner hold in place. This dispatch changes nothing on the hosts.

## Out of scope

Changing `LeaseSeconds`, `HeartbeatSeconds`, reconnect backoff, registration or connect timeouts, the 8192 cap, or Kestrel's HTTP `KeepAliveTimeout`. Setting `tcp_retries2`. Build-slot compose budget. Replaying hub events onto the next epoch. Restarting a runner or the accepting server. Slack keepalive.
