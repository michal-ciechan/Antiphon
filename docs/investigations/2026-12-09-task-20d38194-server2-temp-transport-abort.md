# server2-temp transport_abort flaps, 2026-12-09

`server2-temp` lost dispatch eligibility because the phone-home socket was blackholed, not because a heartbeat lease expired. The desktop logged `transport_abort` at the moment the Vite `/api` proxy saw the client side close. The runner did not notice until the kernel returned `ETIMEDOUT` about 16 minutes later (`tcp_retries2=15`), and only then reconnected. Standing `server2` died on the same instants and waited the same 16 minutes. Neither container restarted or was OOM-killed. At 00:02Z the host was CPU-saturated (load1 47.7 on 24 cores, iowait 0) by compilers inside the temp runner. That live load does not have a retained sample at 22:21Z, so it is not proven as the trigger of the blackhole.

Task `20d38194-a50f-44ff-a2f0-579a55f1d5b7` has no card. Nothing on server2 was changed.

## What was up

Read at 2026-12-09 23:58Z and again at 2026-12-10 00:09Z from `GET /api/session-runners/{id}/status` on the desktop server (`GET /api/version` `57d4ec4a22e205cd55f473aca6344f14b47f40f3`, `land-v2`).

| | server2 | server2-temp |
|---|---|---|
| Store | `f519bd08-e53a-47d1-adb1-2ab33475446f` | `f7e5f5a6-e4e2-4e23-8636-856025d23599` |
| Boot | `f2c0ef54-d802-41b7-812d-24afb96088a8` | `cb3a10eb-1606-4817-b93e-5220ea40f117` |
| Build | `ac8339c754a84ab53ca07708c091d4e79bd1fb5b` | `45a97f99ef4438523e20cafa1e1e716235cf133a` |
| Container start | `antiphon-runner-session-runner-1` 2026-11-22T14:02:20Z | `antiphon-runner-temp-session-runner-1` 2026-12-07T12:26:04Z |
| OOMKilled / restarts | false / 0 | false / 0 |
| Drain | since 2026-12-07T12:38:17Z, `redirectTo=server2-temp`, `acceptingNewWork=false` | accepting, not draining |
| At 00:09Z | available, eligible, epoch 9, 2 sessions, heartbeat 00:09:46Z | available, eligible, epoch 8, 10 sessions, heartbeat 00:09:40Z |
| Last disconnect | 2026-12-09T23:38:50Z | 2026-12-09T23:38:46Z |

`desktop-caddy-1` started 2026-12-08T21:24:52Z, restarts 0. `docker logs` for 22:15-22:45Z and 23:35-23:42Z was empty. `journalctl -u tailscaled` for 22:18-22:25Z returned no lines. `journalctl -k` from 18:00Z to 00:10Z had no OOM kill lines.

Line numbers below are this worktree (`feat/card-task-20d38194`), not the served build `57d4ec4a`. The log sentences match this code.

## What `transport_abort` is

The desktop receive loop records `transport_abort` when `ReceiveAsync` throws `WebSocketException` (`SessionRunnerEndpoints.cs:469-472`). The ended warning adds `wsError` / `socketError` from `PhoneHomeTransportFault.Describe` (`PhoneHomeTransportFault.cs:12-15`). Tonight every ended warning was `wsError ConnectionClosedPrematurely socketError none`, socket state `Aborted`, pending 0. Kestrel event 34 (`ApplicationAbortedConnection`) is the cleanup `Socket.Abort` at `PhoneHomeLiveConnection.cs:903`, 3 ms after the warning, not a separate server stop. `request_aborted` is only when the host is stopping (`SessionRunnerEndpoints.cs:575-576`). The host was not stopping.

The peer on every accept line is `::1`. The Vite `/api` proxy (`client/scripts/proxy-trace.mjs:57-69`, `C:\src\Antiphon\logs\client-proxy.log`) is the hop in front of Kestrel. On each flap it logged `ws client socket closed hadError=false` and then `ws target socket closed hadError=false`. The client side (Caddy's connection into the proxy) closed first, without a socket error. Accept lines in that file match the server accept lines within 15 ms, so the clocks agree.

This is not `lease_expired`. The lease default is 90 s and the heartbeat default is 15 s (`PhoneHomeContracts.cs:20-21`). A lease expiry is a status read while the socket is still the live one. These rows ended the socket.

It is not event overflow on the server. Server pending counts at the ended warnings were 0. The one runner-side overflow is the 23:43 exception below.

## Timeline (UTC, 2026-12-09)

Server lines are `C:\src\Antiphon\server\logs\antiphon-20261209.log` and `antiphon-20261209_001.log`. Runner lines are `/state/runner-logs/session-runner-20261209.log` in each container. "Runner notice" is when that runner logged `Phone-home connection ended`.

| Server end | Who | Server lifetime | Proxy client close | Runner notice | Runner socketError | Delay |
|---|---|---:|---|---|---|---:|
| 20:04:19.724 | server2 epoch 1 | 6646.8 s | 20:04:19.705 | 20:04:19.541 | ConnectionReset | ~0 |
| 20:04:23.910 | server2-temp epoch 1 | 6651.0 s | 20:04:23.863 | (reset delivered; reconnect 20:05:58) | | ~0 |
| 22:21:28.254 | both, same millisecond | temp 8129.7 s, server2 8227.4 s | 22:21:17.479 and .680 | temp 22:37:32.341 epoch 3; server2 22:37:56.916 epoch 4 | TimedOut | 16 m 4 s / 16 m 29 s |
| 22:39:27.297 / .298 | both, 1 ms apart | server2 89.3 s, temp 112.7 s | 22:39:22.624 and .842 | server2 22:55:15.252 epoch 5; temp 22:55:21.397 epoch 4 | TimedOut | 15 m 48 s / 15 m 54 s |
| 22:56:36.409 / .513 | both, 104 ms apart | 49.9 s / 50.7 s | 22:56:27.901 and 22:56:28.304 | server2 23:12:11.059 epoch 6; temp 23:12:29.492 epoch 5 | TimedOut | 15 m 35 s / 15 m 53 s |
| 23:12:35.599 | server2 only | 23.9 s | 23:12:35.098 | 23:28:27.956 epoch 7 | TimedOut | 15 m 52 s |
| 23:14:26.114 | server2-temp only | 102.2 s | 23:14:19.183 | 23:31:19.988 epoch 6 | TimedOut | 16 m 54 s |
| 23:38:46.681 | server2-temp epoch 7 | 445.3 s | 23:38:46.678 | 23:43:04.688 epoch 7 | overflow, not TimedOut | 4 m 18 s |
| 23:38:50.040 | server2 epoch 8 | 621.5 s | 23:38:49.794 | 23:55:01.303 epoch 8 | TimedOut | 16 m 11 s |

The brief's "down again from 22:38:53Z" is 34 s before the 22:39:27 ended warnings. There is no server, proxy, or runner line at 22:38:53. The socket death for that flap is 22:39:27.

The 22:21 recovery matches the brief's 16.1 min. Next accepts: temp 22:37:34.569 (proxy 22:37:34.559), server2 22:37:57.987 (proxy 22:37:57.972). After each TimedOut the runner logged two or three `registration_timeout` warnings (the 8 s registration deadline, `PhoneHomeSettings.cs:130`) and then the proxy recorded a new websocket. Reconnect backoff caps at 5 s (`PhoneHomeSettings.cs:135-138`). The 16 minutes are not that backoff.

Runner day counts in that file: temp 9 ended, 4 TimedOut, 0 ConnectionReset, 513 registration failures; server2 9 ended, 5 TimedOut, 1 ConnectionReset, 437 registration failures. Most registration failures are an earlier 00:26-04:47 and 18:08-18:13 storm (`http_502`, then `connect_OperationAborted`), not the evening flaps. That storm was not investigated past those reason strings.

During 22:21-22:37 the temp runner log has 8 lines. The only one in the sample is repository maintenance at 22:31:17 (`outcome=skipped reason=not_due`). The process was not dead. The phone-home receive was blocked.

## Why eligibility stays down for ~16 minutes

`sysctl` on the host: `net.ipv4.tcp_retries2=15`, `tcp_keepalive_time=7200`, `tcp_keepalive_intvl=75`, `tcp_keepalive_probes=9`. With `tcp_retries2=15`, a TCP connection that stops receiving ACKs and never gets a FIN or RST fails with `ETIMEDOUT` after about 15-16 minutes. The runner's `socketError=TimedOut` is that `SocketError` (`PhoneHomeTransportFault.cs:15`).

The runner builds `new ClientWebSocket()` and sets no keepalive (`PhoneHomeConnectionService.cs:175-184`). The receive loop is what the ended line names (`loop=receive`). Until that task faults, `RunConnectionAsync` does not return and the reconnect loop does not start (`PhoneHomeConnectionService.cs:90-128`).

The 20:04 pair is the control. `socketError=ConnectionReset` was logged by the runner in the same second as the desktop, and server2's next accept was 20:04:20.836. When the RST arrives, reconnect is immediate. When the path blackholes, the desktop has already classified `transport_abort` and withdrawn eligibility, and the runner keeps the dead socket until `tcp_retries2`.

Both runners ending on the same millisecond (22:21:28.254, and again 22:39:27) means one shared path event, not two heartbeat timers. Lifetimes on that pair were 8129 s and 8227 s, so it is not a fixed idle timeout. Later pairs died 1-100 ms apart with lifetimes of 24 s to 10 min, which is the same shape: the new socket is cut, then each runner waits out the kernel timeout alone.

## 23:38 was the same cut, then temp unblocked itself

Server2-temp's 23:38:46.681 warning still says `transport_abort`, `ConnectionClosedPrematurely`, pending 0, and 7000 received events / 2,596,228 bytes, all from session `a585e1c6-3fc4-432c-832b-90f480abb5a8`. The runner did not log TimedOut for that epoch. At 23:43:04.688 it logged `loop=events fault=cancelled overflow=true pending=7887 pendingBytes=2999746 lifetimeMs=703486`. The cap is 8192 (`PhoneHomeContracts.cs:18`). The socket was already dead on the desktop; the runner kept queueing session output until the hub cancelled the connection. The next accept is 23:43:40.726. Standing server2 had `received total 0` on its 23:38:50 warning, so nothing overflowed, and it waited until 23:55:01.303.

## Load, disk, slots

Measured on the host at 2026-12-10 00:02:04Z. No `iostat`.

- `/proc/loadavg`: `47.73 34.08 19.77` (24 cores). The brief's ~23:53Z reading was 27.8 / 16.4 / 8.6.
- `vmstat 1 3`: runnable 43-92, `wa` 0, `us` 85-93, `bi`/`bo` a few hundred blocks. `ps` D-state count 0 of 888.
- Memory: 128919 MB total, 34398 used, 85846 available. Swap 114 MB of 529 MB.
- Disk: one ext4 LV, 902 G, 412-417 G free, 52-53% used, mounted on `/`, `/work`, `/tmp`, and `/state`.
- Temp `/tmp` is 37 G: `antiphon-d3005598-land.bIYSW6` 12 G, `antiphon-rc25-9e44e4dd` 11 G, `antiphon-1a73c408-land.gAPY9n` 11 G, `antiphon-77ea6da9-master.zN4vha` 4.8 G, plus small review and pty dirs. That is the CARD-2269 scratch shape. It is not full, and iowait is 0, so it did not abort these sockets.
- Top CPU is `VBCSCompiler` (~500%) and `dotnet` in container `dc95cab34c98`, which is `antiphon-runner-temp-session-runner-1`. Next is `postgres` in `antiphon-server2-postgres-postgres-1`. Host `tailscaled` (pid 31368, not in a container cgroup) was at ~41%.

`GET http://127.0.0.1:8080/build-slots` inside `antiphon-runner-build-slots-1` (up since 2026-12-07T12:25:39Z, not OOM): `enabled=true`, `budget=4`, `maxCpuCount=6`, `occupied=2`, `waiters=[]`, `availableMb=85491`, `floorMb=16384`. Leases: `CP-1@tests/Antiphon.Tests` task `e2d52a5c` granted 23:55:48Z, and `CP-2@tests/Antiphon.Tests` task `95fd94d0` granted 23:57:57Z. Those two starts are after 23:38. They explain load rising from 27.8 at ~23:53 to 47.7 at 00:02. They do not explain 22:21 or 22:39. The broker was not out of slots and was not refusing on the 16 GB floor. The compose budget is 4 builds, 6 MSBuild nodes, 16384 MB (`docker-compose.server2-runner.yml:73-75`). The operator load-16 rule (`docs/docker-stack.md` "Server2 load before builds") is not enforced by that broker.

`GET /api/hosts/server2/load` at 00:03:39Z returned `current: null`, `coverage: 0`, decision reasons `sample_stale`. The standing runner's spool at `/state/host-load` was a single 3-line chunk being rotated (the filename moved from `chunk-00000000000000324150` to `chunk-00000000000000324260` within a minute). Incident-time samples are gone. Temp sets `SessionRunner__HostStats__HistoryEnabled: "false"` (`docker-compose.server2-runner.temp.yml:9`), so it keeps no spool. There is no retained load number for 22:21 or 22:39.

## Recommendation

The flap that lasts ~16 minutes is the runner holding a blackholed `ClientWebSocket` until `tcp_retries2`. Shortening `LeaseSeconds` or `HeartbeatSeconds` does not close it: the desktop already drops eligibility at the `transport_abort`. The registration and connect deadlines (8 s) run only after the runner has given up the old socket.

Minimum change that removes the 16-minute hole: abandon the phone-home socket when a heartbeat send or the receive does not complete within a small multiple of the 15 s heartbeat, then use the existing reconnect loop. That is a runner code change. It is not operator-only. A host-wide `tcp_retries2` cut would shorten every TCP timeout on server2, including Postgres, and is the wrong knob.

Operator-only, and only for how often the path dies: do not start a second heavy `Antiphon.Tests` build while load1 is already high. Two slot leases in the temp container were enough to put load1 at 47 with iowait at 0. Dropping `SessionRunner__BuildSlots__MaxConcurrent` below 2, or `MaxCpuCount` below 6, is a build-slots compose change and a recreate (`docs/docker-stack.md` build-slot budget). It does not reconnect a socket that is already blackholed, and this investigation did not retain a load sample at 22:21, so it is not shown to be the cause of that cut.

Leave the in-flight leases (`e2d52a5c`, `95fd94d0`) and the other temp sessions alone. Temp is at 10/10 sessions.

## Not done, noted

No keepalive or heartbeat deadline was added, and no build-slot budget was changed.

## Uncertainties

- No load, iowait, or tailscale sample was retained for 22:21:28 or 22:39:27. CPU saturation is proven at 00:02Z only.
- The desktop proxy saw a clean client close 5-11 s before some server warnings (clocks match on accept). The 23:38 pair matched within 3 ms. The seconds of lag are unexplained.
- Caddy produced no access lines, and `tailscaled` produced no journal lines, so the blackhole is located only as "the path in front of the Vite proxy", not as a named tailscale error.
- The 00:26-04:47 `http_502` / `connect_OperationAborted` registration storm is a separate outage.
