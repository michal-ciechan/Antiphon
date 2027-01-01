> **Correction from task bfdcfe4f (CARD-2909 and CARD-2926).** The “bytes per transcript event” calculation divided socket bytes by terminal chunks. Screen snapshots accounted for the high traffic.

# Session runner after the 28b79c70 release, 2027-01-01

Read-only profile of the live session runner after the release. Pid 403, `dotnet Antiphon.SessionRunner.dll`, started 2027-01-01T06:19:59Z, image `28b79c703d706732dfc6ce0dc2802d3c40f59139`. The previous process was image `47f2f8a085228f6420a13ceeb48d598f82b5ae8f`. This process is that runner. The profiling session is left out of the per-session event split below. No restart, no setting change, no process kill, no database write, no gcdump. One 30 second CPU sample was taken. `GET /health` stayed at 0.5–0.8 ms through the counters, the trace, and the disk reads (0.80 ms at 09:08:02Z).

Line numbers are from image `28b79c703d`, not from this worktree. This worktree is ahead of that image.

The environment sets `PhoneHome__WorkspaceSlots__PoolDiskBudgetGiB=200` and `ScheduledExecute=false`. `SlotBytesEstimateGiB` and `AutoReleaseVerifiedQuarantines` are unset, so the code defaults apply: estimate 3 GiB (`PhoneHomeWorkspaceSlotSettings.cs:21`) and automatic recheck on (`:31`). The phone-home connection log says capacity 10. `TrimFreeAsync` still runs when scheduled retirement is off (`RunnerWorkspaceSlotPool.cs:3119-3120`).

## Before and after

Before is `docs/investigations/2026-12-31-profile-session-runner.md` and `docs/investigations/2027-01-01-profile2-session-runner.md`, plus the services socket in `docs/investigations/2027-01-01-profile2-services.md`. After is this process. A short window is marked.

| Number | Before | After | Better or worse |
|---|---|---|---|
| Phone-home upload, process lifetime | 0.84 GiB/h over 119 min (1.66 GiB by 08:25Z on 31 Dec). The services socket was 17.45 GiB, about 0.87 GiB/h, from 2026-12-31T06:25:35Z | 1.27 GiB/h. `bytes_acked` 3,832,997,805 at 09:08:36Z, 10,117 s after 06:19:59Z. | Worse. This process is 2.8 h old, not a full day |
| Phone-home upload, short window | Quiet 45 s on 31 Dec: 231 KiB/s (0.79 GiB/h). Busy 66 s on the old process: 47,032,534 bytes, about 713 KB/s (2.39 GiB/h) | 42.5 s at 09:00:01.479Z–09:00:43.991Z: `bytes_acked` 3,670,411,276 to 3,686,285,395, +15,874,119 bytes, 373 KB/s, 1.25 GiB/h | Worse than the quiet window, better than the busy window. 42.5 s is short |
| TCP bytes per transcript event | 1,751 bytes/event at 135 events/s (31 Dec, 45 s). This kind of session was 12% of those events | 2,986 bytes per `lastSequence` step. 5,316 events in the same 42.5 s (125 events/s). This session was 750 of them (14%). The other sessions were 4,566. One socket, so the bytes cannot be split | Worse. 42.5 s is short |
| Frames per transcript line | Old code sent one frame per line and serialized the payload twice | Not counted. The log does not record the negotiated subprotocol or a frame size. See CARD-2909 below | Not shown |
| Largest acknowledged send | One socket, 18,731,817,167 bytes (17.45 GiB) | This socket, 3,832,997,805 bytes (3.57 GiB) at 09:08:36Z. No per-frame size was logged | The total is lower because the process is younger. The hourly rate is worse |
| Acknowledgements | The 17.45 GiB had been acknowledged | Acknowledged bytes rose with the send. `retrans` stayed `0/1585` across the 42.5 s window and was still `0/1585` at 09:08:36Z (1,585 retransmissions over 4,366,166 data segments) | Same. The peer is acknowledging |
| Open quarantine | 28 directories existed, ledger 236,821,961,635 bytes (220.5 GiB). 3 missing directories still counted 24,441,327,203 bytes. Together that is the 261 GB figure | 3 open directories, all present, ledger 40,919,557,769 bytes (38.11 GiB) at 09:07Z | Better on the open total. The drop is the hand clear below, not the automatic recheck |
| Who closed quarantine since 06:20Z | The brief: the 236–262 GB was cleared by hand until 08:30Z | 38 rows closed, ledger 309,700,199,743 bytes. Hand task `d327177f-d89a-4ab0-9647-e63ac137127d`: 35 rows, 292,184,274,077 bytes, all in the 08:00Z hour. Automatic settled-task recheck: 3 rows, 17,515,925,666 bytes | The program did not remove the old set. It removed 17.5 GB of the 309.7 GB closed |
| `allowance=0` since 06:21Z | Trim lines were `allowance=0` while quarantine sat above the budget | 3 lines: 06:26:19 ws-31 (488,390,246 bytes, eligible 4), 06:26:25 ws-33 (512,835,973, eligible 4), 08:02:21 ws-38 (18,249,787,168, eligible 392). After 08:02 the allowance was 1.4–11.5 GiB | Better once the hand clear dropped quarantine. The two 06:26 trims selected 0 paths |
| Build output in a released slot | A live tree of this class was 17.9 GiB, 16.0 GiB under `tests/`. Released slots were not getting a useful trim while allowance was 0 | At 09:07:29Z, five Free slots: ws-34-d5 0.43 GiB, ws-38 1.22 GiB, ws-39-d3 0.30 GiB, ws-40 0.37 GiB, ws-41 1.12 GiB. Each `tests/` is 104.7 MiB. ws-34-d5 had been 18,177,241,972 bytes at 09:05:10Z (allowance 9,478,198,975, eligible 392) and `reset=trim selected=388` at 09:05:16Z | Better. Trim of a free slot did remove the test build output |
| Build output in open quarantine | Reset and custody rows were the whole open ledger. Large trees were not walked | `du -s -x` of the three `tests/` trees at 09:07:29Z, 2 seconds: 3,529,296 + 16,828,236 + 16,795,792 KiB = 35.43 GiB of the 38.11 GiB ledger | Worse than a trimmed slot. Two of the trees were quarantined after the hand clear |
| Runner CPU | 0.19 cores over 119 min. Counter window on the old process: 0.55%, 0.82%, 0.93% of the machine | Lifetime to 09:08:02Z: 2,226 s of CPU in 10,083 s, 0.22 cores, 0.92% of 24 cores. The 42.5 s window, with counters attached, was 0.45 cores (1.87% of the machine) | Similar on the lifetime. The 42.5 s figure is inflated by the counters |
| Allocations per second | 10–14 MB/s (31 Dec) and 11–16 MB/s (old process), counters attached | 57.7, 92.2, and 8.0 MB/s across three 5 s samples at 09:00:33–43Z (`total_allocated` 288,434,152, 461,092,296, 40,100,216). Counters attached | Worse in one burst. The quiet sample matches the old rate. 20 s is short |
| Runner memory | High-water 556 MiB. RSS 412–537 MB. LOH about 234 MB, generation 2 about 25 MB | High-water 675,988 kB (660 MiB), already set before the counters. RSS 443 MiB, then 468 MiB, then 483 MiB at 09:08Z. LOH 244–248 MB. Generation 2 39–40 MB. Counter working set about 468 MB | Slightly higher. RSS is the same class |
| Container working set (usage minus inactive file) | 8.5–12.0 GiB between 07:54 and 08:25Z on 31 Dec | 18.6 GiB at 09:00:01Z and 17.9 GiB at 09:00:44Z. `max_usage` still 76.1 GiB. Runner RSS is 0.47 GiB | Higher. The runner is not the difference. ws-34-d5 was still the 17 GiB lease at that instant; it was trimmed at 09:05Z. The cgroup was not sampled again after that trim |
| Git processes | One runner `git status` in a 50 s census on the old process | 0 `git` processes in 20 samples, one per second, 09:00:01–09:00:22Z | Not comparable. Twenty seconds with no prepare in view |
| Time to prepare a slot | No prepare during the watch, and the log did not split fetch, checkout, and reset | Since 06:20Z the workspace-mutation hold for `WorkspaceMirror` is the only prepare timing: n=26, mean 9,811 ms, median 7,386 ms, p95 23,433 ms, max 24,419 ms. Fetch, checkout, and reset are not separate lines | Measured. No before number to beat. The split the brief asked for is still not logged |
| Starts that failed since 06:21Z | Not a rate in the earlier profiles | 0 that never reached `Launched`. 26 pty hosts wrote `Launched` after 06:20Z (7 grok, 8 claude, 11 codex). Three of those were later `ProcessVanished`, and each pty log shows signal 9 `KilledByRequest` | No failed start. The reported 60 s Grok hang is not in this log |
| Dropped phone-home connections per hour | Today's log before the release: the 04:31Z end was `server_stopping`, then a reconnect. No other end | 0 from the epoch-3 connect at 06:20:26.763Z through 09:08Z (2.8 h). The 06:19:26Z end was the rollout shutdown (`fault=cancelled`), on the old process | None in this window. 2.8 h is shorter than a day |

## Repairs that did not fully work

### CARD-2909: the wire bytes did not fall

The double encode is gone in this image. `PhoneHomeEventPayload.Measure` reads `JsonMarshal.GetRawUtf8Value` (`PhoneHomeContracts.cs:42`). A transcript batch is capped at 32 KiB and 64 records (`:38-39`). `EventLoopAsync` adds already-queued transcript records for at most 10 ms when the socket subprotocol is `antiphon.transcripts.v1` (`PhoneHomeConnectionService.cs:618-646`), then `SendEventsAsync` writes one frame and compresses only `SessionTranscript` (`PhoneHomeConnectionWriter.cs:43-70`, `PhoneHomeFraming.cs:179-189`).

The connection log says `epoch=3 connected` and nothing about the subprotocol. Frame sizes are not logged. In the 42.5 s window the socket sent 17,630 data segments for 5,316 events, 3.3 segments and 2,986 TCP bytes per event, about 900 bytes of payload per segment against an MSS of 1,240. That is more bytes per event than the 1,751 measured when the payload was encoded twice. Removing the second encode does not cut the wire rate, and this window does not show the batch-and-compress path reducing it. Whether the lines are larger, or the batch never negotiated, is not in the log.

The 30 s thread-time trace (09:01:45–09:02:18Z, `dotnet-sampled-thread-time`, 16 MB) puts `WriteHeader` at 0.03% exclusive and `ConsumeStringAndValidate` at 0.01% exclusive. 96.84% of exclusive samples are `Missing Symbol`.

### CARD-2908: automatic removal is not what cleared the 236 GB

`RefreshOriginAsync` fetches with a 15 s cancel and returns `origin_unavailable` on a non-zero exit, on that timeout, or on an admission failure (`RunnerWorkspaceSlotPool.cs:2422-2443`). `PreservationRefusalAsync` then returns `origin refresh failed` (`:1719-1720`). Since 06:20Z the release log repeats `reason=origin refresh failed`. Task `7696b887-81dc-4ed5-b110-3cf8aa20ed24` (a Merge, not a Grok launch) was deferred at 07:06:59Z age 1 s, 07:08:01Z age 64 s, and 07:10:08Z age 191 s. The ledger row was closed by the hand task, outcome "Failed origin refresh. Path ws-37 is not the live lease ws-37-d3." The same hand task closed the other failed-refresh rows from that window (`783a6494`, `d14baa53`, `061840e9`, `eb77dcaf`, `95595b55`, `1b99a62b`, `fd001d45`).

The automatic recheck removed three rows: `831e94ec2d7e` filesystem/cold-reset, 8,306,020,184 bytes, 06:25:10Z; `cf202b62820d` custody/lingering, 2,248,045,274 bytes, 08:05:58Z; `47571c90361a` filesystem/reset, 6,961,860,208 bytes, 08:22:31Z. Recheck lines that did not remove a tree were `origin_unavailable`, plus `unproven_content` and `registration_busy_or_protected`.

`WorkspaceSlotQuarantineRelease` holds since 06:20Z: n=38, mean 11,180 ms, median 6,401 ms, p95 41,017 ms, max 84,621 ms. A 60 s figure in this window matches that deferral cadence. It does not match a Grok process start. `RunnerWorkspaceRetention.LsRemoteBudget` is 60 s (`RunnerWorkspaceRetention.cs:64`) and is a different cancel from the 15 s fetch above.

### CARD-2910: trim of a free slot did work

`Allowance` is `max(0, budget − estimate − quarantine) / max(configured capacity, active slots)` (`RunnerWorkspaceSlotPool.cs:505-510`). With quarantine above the 197 GiB remainder the allowance is 0, and a trim whose ignored paths are not in the measured output set selects nothing (`:1545-1577`). That is the 06:26Z pair: eligible 4, selected 0.

Once the hand clear dropped quarantine, trim selected real paths: 388, 264, 388, 122, 114, 120, 388, and the 09:05Z ws-34 trim of 388. Free slots at 09:07Z no longer hold a 17 GiB `tests/` tree. The repair works on a Free slot. It does not run on a leased slot, and it does not strip a tree that was quarantined as custody instead of released.

## New costs

### 1. Origin refresh blocks the automatic quarantine release

Measured: the 15 s fetch returns `origin_unavailable` (`RunnerWorkspaceSlotPool.cs:2427-2433`), and slot release is then deferred with `origin refresh failed`. The longest quarantine-release hold since 06:20Z is 84.6 s. Automatic recheck closed 3 rows and 17.5 GB; the hand task closed 35 rows and 292.2 GB.

### 2. Open quarantine is 38.11 GiB again, and 35.43 GiB of it is `tests/`

At 09:07Z the open ledger is three custody rows:

| Directory | Reason | Opened | Ledger bytes | `tests/` |
|---|---|---|---|---|
| ws-06-d20 | dirty | 2026-12-28T22:10:50Z | 4,492,796,582 | 3.37 GiB |
| ws-35-d3 | unpushed | 2027-01-01T08:37:16Z | 18,251,331,936 | 16.05 GiB |
| ws-39-d2 | unpushed | 2027-01-01T08:55:58Z | 18,175,429,251 | 16.02 GiB |

The two unpushed trees were opened after the 08:30Z hand window. Trim-on-release did not run on them before they were quarantined. Slot states at the same read: Retired 33, Leased 3 (ws-35 is this session, ws-36, ws-37), Free 5.

### 3. Phone-home bytes per event are higher with the batching code in the process

2,986 TCP bytes per `lastSequence` step, and 1.27 GiB/h for the life of this process, against 1,751 bytes/event and 0.84–0.87 GiB/h before. The batch and compress flags are in the binary, as cited under CARD-2909. The largest frame was not measured.

## Sessions

The first Grok in this container is session `a671752c-c638-45a8-89b8-415d6c79f84d`. Its expected generation is 07:02:33.076Z and the pty log says `Launched grok` at 07:02:48.938Z (16 s). It was signal 9 `KilledByRequest` at 07:04:53Z; the liveness sweep's `ProcessVanished` is the line immediately before that kill. Later Grok launches were 07:07:45Z, 07:16:22Z, 08:18:07Z, 08:26:35Z, and 08:31:08Z. This session launched at 08:50:46Z and is not in the other-session totals.

The long hold nearest 07:03Z is Codex, not Grok. `LaunchPlatformConstrained` held the workspace-mutation lock for 89,515 ms, logged at 07:04:40.118Z, wait 0. Session `2cec217d-bd05-42bf-8ff6-2166316d5cb1` has expected generation 07:03:10.218Z and `Launched /usr/local/bin/codex` at 07:04:36.542Z. `LaunchPlatformConstrainedAsync` calls `LaunchAsync` (`PhoneHomeCommandDispatcher.cs:815-825`). The runner log has no line that names the work inside that hold. The cause is not confirmed.

The other two `ProcessVanished` rows are the same shape: `e2278fcc` launched Claude at 06:25:32Z and was signal 9 at 06:26:01Z; `a084f390` launched Grok at 07:07:45Z and was signal 9 at 07:47:10Z.

## What is fine

- Lifetime CPU is 0.22 cores. The resolved managed methods in the 30 s trace are at or under 0.04% exclusive. 96.84% of samples have no native symbol, so a native hotspot is not ruled out; the counter and the `/proc` ticks are the CPU number.
- `retrans` did not increase. The phone-home connection that opened at 06:20:26Z was still up at 09:08Z.
- Free slots after trim are 0.30–1.22 GiB, with `tests/` at 105 MB. The 09:05Z trim took ws-34-d5 from 16.9 GiB to 0.43 GiB.
- Health stayed under 1 ms. Build-slot grants are a different process; this profile did not change them.
- `FileNotFoundException` is still about two per 5 s, and one sample showed 12. That exception was already explained on the old process as the missing `/sys/fs/cgroup/cpu.max` read. It is not a new cost. One `IOException` and two `HttpRequestException` increments appeared in the 20 s counter window. Generation 0 collections were 44, 71, and 6 per 5 s, with one generation 2 collection in the first sample.

`HostLoadSpool` still flushes to disk on append (`HostLoadSpool.cs:97`), on the quarantine rewrite (`:203`), and on the cursor (`:256`). `FSync` is not in the top 15 of this trace (exclusive share under 0.01%). The old process showed `FSync` at 3.08% exclusive. The mechanism is unchanged; this sample did not catch it. That is not a repair.

Ansi orphan logs and `dotnet-diagnostic-` sockets were not measured again.

## Measured and inferred

Measured: the 42.5 s socket delta and the lifetime `bytes_acked` at 09:08:36Z, the `lastSequence` sums, the counter rates, the 30 s trace percentages, `/proc` CPU and RSS, the cgroup snapshot at 09:00Z, the ledger split at 09:07Z, `du` of the five free slots and of the three quarantine `tests/` trees, the lock-hold lines since 06:20Z, the trim lines, and the pty `Launched` lines.

Inferred: the higher bytes per event are not explained by the removed double encode. The trace cannot say whether compression ran. The 89.5 s Codex hold is time inside the launch that takes the mutation lock; the log does not name a git command or a probe as the cause.

Not observed: a websocket frame count, the largest frame, a negotiated subprotocol, a slot prepare split into fetch, checkout, and reset, a git process during the 20 s census, and the container working set after the 09:05Z trim.

## Not done, noted

No code change. A quiet minute that counts websocket frames against new transcript bytes would separate larger lines from a batch that never negotiated; that count was not taken.
