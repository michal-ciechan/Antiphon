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

1. `silent_socket_ends_when_the_clock_passes_the_deadline` — the S1 red witness. Deadline 60 seconds, no ack, advance 60 seconds, `RunConnectedAsync` completed, socket abort observed.
2. `slow_ack_inside_the_bound_keeps_the_socket` — enqueue `HeartbeatAck` at 45 seconds and again 45 seconds later. Advance no single gap by 60. The task is still running. Then stop acks, advance 60, and the task completes.
3. `advertised_deadline_reconnects_and_the_second_socket_stays_up` — registration JSON carries 60. First accepted socket never acks. Advance 60. `RegistrationAttempts` becomes 2. Second socket acks each heartbeat. Advance 30. Attempts stay 2.
4. `omitted_deadline_does_not_abort_a_silent_socket` — response omits the field (today's `TicketHandler` shape). Advance 60. The connected task is still running.
5. `abort_releases_unread_events_and_does_not_resend_them` — hold the first socket's send, publish more than one event, fire the deadline, then connect a second socket that acks. The second socket's sent frames contain no `Event` from the pre-abort burst. Publish one new event after the second connect and see that one event.

`PhoneHomeServerHeartbeatDeadlineTests` methods, six `[Test]` methods and no `[Arguments]` rows:

1. `silent_socket_aborts_inside_the_deadline` — the S3 red witness.
2. `heartbeats_inside_the_bound_do_not_abort` — enqueue a heartbeat at 50 seconds, advance to 59, socket open and `LastHeartbeatUtc` moved. Advance another 60 seconds with no further heartbeat and the reason is `heartbeat_deadline`.
3. `shipped_deadline_is_60_and_lease_seconds_stay_90` — `DefaultHeartbeatDeadlineSeconds` is 60, `DefaultLeaseSeconds` is 90, a new `PhoneHomeRunnerSettings` matches both, and `ValidateGlobal`'s caller accepts that object. 30 and 90 are rejected. 0 is accepted.
4. `zero_deadline_does_not_abort` — construct with a null deadline, advance 60 seconds, receive loop still running, reason still null.
5. `registration_advertises_the_deadline_and_acks_a_heartbeat` — `Register` on a settings object with 60 returns `HeartbeatDeadlineSeconds` 60. The same call with 0 returns null. A live connection with the deadline set, given one heartbeat frame, writes one `HeartbeatAck` for that epoch and request id, and a 45-second ack delay with the send gate free does not abort.
6. `superseded_reconnect_inside_the_lease_starts_a_new_window` — same boot registers again before 90 seconds, `AcceptConnectAsync` supersedes the old connection, the new epoch differs, and the new connection's event-window counters are not the old connection's released totals.

## Verification design

Code runs each row in this worktree through the checkpoint tool with `--expected-source-sha` set to that slice's commit. Lane is Unit. One isolated build and one filter per row. A passing CP-1 or CP-3 is a stub and does not count.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.SessionRunner.Tests -> bin-c2398-runner-red/` | red | `/*/Antiphon.SessionRunner.Tests/PhoneHomeHeartbeatDeadlineTests/silent_socket_ends_when_the_clock_passes_the_deadline` | D-3 red witness | 1 failed, 0 passed | 1 | 5 |
| CP-2 | S2 | `tests/Antiphon.SessionRunner.Tests -> bin-c2398-runner-green/` | green | `/*/Antiphon.SessionRunner.Tests/PhoneHomeHeartbeatDeadlineTests/*` | D-1, D-3, D-5 | 5 passed, 0 failed | 5 | 5 |
| CP-3 | S3 | `tests/Antiphon.Tests -> bin-c2398-server-red/` | red | `/*/Antiphon.Tests.Application/PhoneHomeServerHeartbeatDeadlineTests/silent_socket_aborts_inside_the_deadline` | D-3 server red witness | 1 failed, 0 passed | 1 | 8 |
| CP-4 | S4 | `tests/Antiphon.Tests -> bin-c2398-server-green/` | green | `/*/Antiphon.Tests.Application/PhoneHomeServerHeartbeatDeadlineTests/*` | D-2, D-3, D-4, D-6 | 6 passed, 0 failed | 6 | 8 |

The class filters are exact names in the method segment's parent, not a prefix. `PhoneHomeServerHeartbeatDeadlineTests` does not sit under the runner filter. No combined OR filter, so no trailing-star operand.

## Performance budget

Selection is the two new classes only. Five tests in `tests/Antiphon.SessionRunner.Tests` and six in `tests/Antiphon.Tests`. No sibling project beyond those two, no AppHost, no container, no migration, no network peer other than the in-memory `PhoneHomeTestWebSocket` and, for the one reconnect method, the loopback host the existing reconnect tests already start. No process spawn. Each test builds the connection types and a `FakeTimeProvider` or `ReconnectClock`. There is no per-test setup owner and no shared fixture. Data preparation, migrations, snapshot restore, and container readiness do not apply. Host startup for the reconnect method is one Kestrel loopback bind. Teardown is disposing that host and the socket.

The row cost is compilation. This dispatch did not remeasure it. The cited `tests/Antiphon.Tests` sample is one cold compile in `docs/investigations/2026-11-30-dev-loop-speed.md`: about 217 seconds, on that investigation's host, not a p95. CP-3 and CP-4 use EstimatedMinutes 8, about twice that sample. `tests/Antiphon.SessionRunner.Tests` is unmeasured here. CP-1 and CP-2 use provisional EstimatedMinutes 5 until CP-1 records a receipt. That 5 is not a p95. Test bodies advance a fake clock. They do not wait 60 real seconds. Body time is treated as under 2 seconds, which is not a measured p95 either. No test `[Timeout]` changes. Slot wait and BUILD SLOT time stay outside the estimate. The importer's derived row timeout is `max(15, 3 * EstimatedMinutes)`: 15 minutes for the runner rows and 24 minutes for the server rows. Both sit under the 45-minute advisory. A row that exceeds 30 minutes gets a Debug task with the receipt rather than a larger estimate.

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
