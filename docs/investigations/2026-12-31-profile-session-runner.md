# Profile of the server2 session runner, 2026-12-31

Read-only profile of the live `Antiphon.SessionRunner` container (process started 2026-12-31T06:25:47Z, image identity `47f2f8a085228f6420a13ceeb48d598f82b5ae8f`, confirmed by `GET /diagnostics/startup`). This session's own process tree is left out of the per-session figures. No process was stopped, no setting was changed, and no heap dump was taken: the runner's own high-water mark never moved, so a dump was not called for.

Samples of the container cgroup were taken at 07:54, 07:58, 08:02, 08:04, and 08:25Z. Health on `GET /health` stayed under 4 ms the whole time, including while `dotnet-counters` was attached for 20 seconds.

## The five biggest costs

### 1. Quarantined worktrees still on disk: 114.6 GiB

The slot ledger at `/work/workspace-slots/ledger.json` lists 23 open quarantines. Twenty of those directories still exist and the ledger's own byte counts for them sum to 123,077,695,900 bytes (114.6 GiB). Three directories are already gone; the ledger still counts 22.8 GiB for them.

Bytes still on disk, by the ledger class and reason:

| Class / reason | Directories | GiB |
|---|---:|---:|
| custody / unpushed | 6 | 40.53 |
| filesystem / reset | 6 | 37.74 |
| custody / nested_dirty | 3 | 18.07 |
| custody / lingering | 3 | 10.89 |
| custody / dirty | 1 | 4.18 |
| custody / nested_unpushed | 1 | 3.21 |

The pool budget is 64 GiB (`PhoneHomeWorkspaceSlotSettings.PoolDiskBudgetGiB`, `src/Antiphon.SessionRunner/PhoneHomeWorkspaceSlotSettings.cs:22`). Open quarantine alone is almost twice that. Automatic removal is on by default (`AutoReleaseVerifiedQuarantines`, same file, line 31) and 213 older rows are already closed, so the flag is not the block.

The 37.74 GiB reset set is stuck after a removal attempt. Four of those rows record `automatic: unproven_content` and three record `automatic: worktree_removal_unconfirmed`. `unproven_content` is the delete walk refusing any regular file larger than 256 MiB (`RunnerWorkspaceNoFollowDelete.HashAsync`, `src/Antiphon.SessionRunner.Abstractions/RunnerWorkspaceNoFollowDelete.cs:402`). `worktree_removal_unconfirmed` is an interrupted removal whose proof never recorded that the worktree directory was removed (`RunnerWorkspaceSlotPool.FinishInterruptedQuarantineAsync`, `src/Antiphon.SessionRunner/RunnerWorkspaceSlotPool.cs:2493`). Publication is checked before that delete (`CheckAndRemoveSettledQuarantineAsync`, same file, lines 2464-2478), so a tree that already matched origin can still remain because one build output is too big to hash.

Smallest repair: once publication has passed, do not fail the whole delete on an ignored file over 256 MiB, and retry a removal whose worktree is already gone. Expected gain: the 37.7 GiB reset set. Risk: a file over 256 MiB that is the only copy of something git does not have. The 40.5 GiB unpushed set and the dirty rows are not that repair; deleting them would drop commits that are not on origin.

### 2. A live slot keeps test build output: one leased tree is 17.9 GiB, 16.0 GiB of it under `tests/`

`du -s -x` at 08:06Z, this session's own worktree excluded:

| Slot | State | Bytes | GiB |
|---|---|---:|---:|
| ws-06-d22 | Leased 07:41Z | 19,239,604,224 | 17.92 |
| ws-21-d21 | Leased 07:36Z | 7,978,434,560 | 7.43 |
| ws-33-d4 | Free since 2026-12-26 | 4,732,612,608 | 4.41 |
| ws-34-d2 | Free since 2026-12-26 | 4,725,051,392 | 4.40 |
| ws-29-d11 | Free | 3,251,564,544 | 3.03 |
| ws-30-d10 | Free | 1,352,531,968 | 1.26 |
| ws-31-d5 | Free | 322,379,776 | 0.30 |
| ws-32-d3 | Free | 322,052,096 | 0.30 |
| ws-35 | Free since 2026-12-24 | 310,448,128 | 0.29 |

Nine slots, 39.3 GiB. Of ws-06-d22, `tests/` is 17,170,489,344 bytes (16.0 GiB) and the rest of the tree is under 2 GiB. The shared object store `/work/repos` is 2.03 GiB, so the extra size is build output in the worktree, not git objects. The configured estimate is 3 GiB per slot (`SlotBytesEstimateGiB`, `PhoneHomeWorkspaceSlotSettings.cs:21`). A warm reset keeps native build output on purpose (`RunnerWorkspaceSlotPool` class note, `src/Antiphon.SessionRunner/RunnerWorkspaceSlotPool.cs:20-22`).

Smallest repair: when a slot is over the 3 GiB estimate, delete ignored `tests/**/bin` and `obj` on release. Expected gain: about 15 GiB on the one leased tree measured here, and the same class of weight stops being quarantined later. Risk: the next test build in that slot is cold.

No slot was prepared during this watch (the three current leases started at 07:36, 07:41 and 07:51Z, and the in-process build-slot broker granted nothing). A prepare duration was therefore not measured. Repository git (fetch, worktree add/remove) is serialized (`RunnerWorkspaceSlotPool.cs:54`).

### 3. Phone-home sends every transcript line, and re-encodes it

The runner's TLS connection to the phone-home origin (port 443) had acknowledged 1,782,280,300 bytes sent and 204,611,675 bytes received by 08:25:00Z, about 119 minutes after process start. That is 1.66 GiB uploaded. From 08:04:36Z to 08:25:00Z it sent another 359 MiB, 301 KiB/s, with this session still on the same socket. A second connection, to port 8080 on the docker network, had moved only a few hundred bytes and is not this stream.

Over a quiet 45 seconds (08:03:51Z to 08:04:36Z) the 443 connection sent 10,650,397 more bytes (231 KiB/s) while three running sessions appended 6,084 transcript events (135 events/s, 1,751 bytes of TCP payload per event). This session was 757 of those events (12 percent). The other two sessions were 2,723 and 2,604 events. The byte split cannot be tighter than that: there is one socket.

Each line becomes a `SessionTranscript` event that includes the line text (`TranscriptTailer.EmitLine`, `src/Antiphon.SessionRunner/TranscriptTailer.cs:944-977`). `SessionRunnerEventHub.Publish` serializes it (`src/Antiphon.SessionRunner.Abstractions/SessionRunnerEventHub.cs:48-54`). `PhoneHomeEventPayload.Prepare` deserializes that JSON and serializes it again (`src/Antiphon.SessionRunner.Contracts/PhoneHomeContracts.cs:38-39`) before `PhoneHomeConnectionService.EventLoopAsync` writes the frame (`src/Antiphon.SessionRunner/PhoneHomeConnectionService.cs:625-628`). Heartbeats are every 15 seconds (`PhoneHomeProtocol.DefaultHeartbeatSeconds`, same contracts file, line 20) and are not this volume.

While `dotnet-counters` was attached (20 s at 08:06Z) the runner allocated 48-72 MB per 5 seconds (about 10-14 MB/s), collected generation 0 seven or eight times per 5 seconds, and paused 13-15 ms per 5 seconds. The large-object heap stayed at 233,796,000 bytes for all four samples; generation 2 stayed near 25 MB. The allocation rate is an upper bound because the counters session was attached. The heap size is not an artifact of that: it matches the process working set.

Smallest repair: stop the second JSON serialize in `Prepare`, and coalesce or compress the transcript frames. Expected gain: the second copy is CPU and allocations (part of the 10-14 MB/s), not fewer wire bytes; compression or coalescing is what cuts the 231 KiB/s. Risk: a server that depends on the re-serialized element shape, or on one frame per line.

### 4. The container's memory climb is test builds and page cache, not the runner

The cgroup has no memory limit. Docker's usual working set is `memory.usage_in_bytes` minus `inactive_file`.

| UTC | usage | cache | anon rss | inactive file | working set (usage − inactive file) |
|---|---:|---:|---:|---:|---:|
| 07:54 | 32.75 GiB | 26.22 GiB | 5.27 GiB | 22.76 GiB | 9.99 GiB |
| 07:58 | 33.23 GiB | 28.07 GiB | 3.75 GiB | 24.71 GiB | 8.53 GiB |
| 08:02 | 38.29 GiB | 31.34 GiB | 4.87 GiB | 27.55 GiB | 10.74 GiB |
| 08:04 | 39.79 GiB | 31.91 GiB | 5.17 GiB | 27.77 GiB | 12.02 GiB |
| 08:25 | 31.67 GiB | 26.29 GiB | 3.63 GiB | 22.45 GiB | 9.22 GiB |

`memory.max_usage_in_bytes` was 46.28 GiB at 07:54 and 52.58 GiB at 08:25Z. That high water includes cache. Usage then fell from 39.8 GiB to 31.7 GiB as cache was reclaimed and the `Antiphon.Tests` processes exited (they were 5.4 GiB RSS at 08:06Z and gone at 08:25Z). Anonymous rss moved both down and up with those build processes. Cache is not a one-way leak. Host `MemAvailable` was still about 108 GiB at 07:54, and `GET /build-slots` reported 111,177 MB available against a 16,384 MB floor, so the host is not short of memory. `LinuxHostStatsProbe` reads host `/proc/meminfo` (`src/Antiphon.SessionRunner/LinuxHostStatsProbe.cs:169-184`); inside this container that is the host figure, as `HostMemoryProbe` already notes (`src/Antiphon.SessionRunner/HostMemoryProbe.cs:36-38`).

The runner process did not follow that climb. From 07:54 through 08:25 its `VmHWM` stayed 569,744 kB (556 MiB). RSS moved between 412 and 537 MB and was 449 MB at 08:25, of which 318 MB was anonymous. CPU over the whole 119 minutes was 1,385 seconds, 0.19 cores. That anonymous size matches the managed heap: 272 MB committed, of which 223 MB is the large-object heap and 25 MB is generation 2. Generation 2 is too small to be holding the transcript events (one exited session had `lastSequence` 176,184). Exited tailers drop those entries after the file has been quiet for 30 seconds (`TranscriptTailer.FallAsleepIfFinished`, `TranscriptTailer.cs:712-736`).

At 08:06Z, process RSS in this container, this session excluded:

| Group | RSS |
|---|---:|
| `Antiphon.Tests` and its children | 5.4 GiB |
| `VBCSCompiler` | 2.1 GiB |
| other `dotnet` (build drivers, not under a pty host) | 1.1 GiB |
| `Antiphon.Server` | 0.55 GiB |
| postgres | 0.31 GiB |
| two other pty hosts plus their children | 1.1 GiB |
| the runner itself | 0.40 GiB |

The runner's own disk reads from 06:25Z to 08:02Z were 290 MB (`/proc/392/io` `read_bytes`) against 2.29 GB of logical reads, so its file IO is served from the page cache. A 10-second sample at 08:02Z was 281 read syscalls, 90 KB logical, 0 bytes from disk. The cache growth is the test builds reading and writing trees, not the runner.

The 14.5 GB figure from before 06:25Z is not in this cgroup. A new cgroup starts empty, so the restart dropped anonymous memory; it does not drop the host page cache, which this container has since faulted back in. Nothing in the current process table is a 9 GB runner. The previous container's process mix was not recoverable from here.

Smallest repair: none in the runner. Expected gain of a runner heap change: none of the working-set climb. Risk of treating the climb as a runner leak: a fix aimed at the wrong process.

### 5. A working session is about 0.5 GiB; an idle one does not keep a process

At 07:58Z the two other pty-host trees were 504 MB and 525 MB, host included (about 70 MB for `Antiphon.PtyHost`, the rest the agent and its children). At 08:25Z two other hosts and their children summed to 1.95 GiB (one of those sessions had started during the window). Exited sessions stay in `GET /sessions` (16 exited beside the 3 running at 07:59Z) but their pty-host pids were gone at 08:03Z. One recorded host pid had been reused by an unrelated `.NET` process; the comm was not `Antiphon.PtyHost`. The tailer stops polling 30 seconds after the child exits and the file goes quiet (`DefaultExitedSleepAfter`, `TranscriptTailer.cs:73`).

Smallest repair: none for idle sessions. The 0.5 GiB is the agent CLI. Risk of killing idle hosts faster: they are already gone.

## What is fine

- The in-process build-slot broker has granted zero leases since 06:26:37Z, still zero at 08:25Z (`GET /build-slots/metrics`: grants 0, releases 0, busy refusals 0, memory-floor refusals 0, budget 4). The compilers above were not admitted by this broker. The broker is not the CPU or the memory.
- Runner GC is keeping up. No generation-2 collection during the 20-second trace. Pause time about 0.3 percent. The large-object heap did not grow.
- `GET /health` stayed under 4 ms.
- Transcript tailing reads only the new bytes, at most 1 MiB per poll (`TranscriptTailer.cs:74` and the read at lines 605-616). Bound polls are 300 ms while the file grows and back off to 2 seconds when it is quiet (lines 48-49). That is not where the memory went.
- Phone-home heartbeats are not the upload. The upload is transcript events.
- `/tmp` holds 27,934 `dotnet-diagnostic-*` sockets (0 bytes each). Eighty-seven of them are newer than the 06:25Z restart, so this boot is not accumulating them at the historical rate. Pty-host files under `/tmp/antiphon-pty-hosts` are 7,468 files, 7.6 MB, 24 of them since the restart.

## What was not measured

- The process mix inside the container that was using 14.5 GB before 06:25Z. That cgroup is gone.
- How long a slot prepare takes. No clone, fetch, or cleanup ran during the watch.
- Which files sit in the page cache. Walking the 115 GiB of quarantines would have faulted them in and changed the cache number under measurement. The ledger byte counts and a `du` of the nine live slots (metadata was already cached; `du` returned in 3 seconds and health stayed under 1 ms) are the disk numbers.
- A byte split of the phone-home socket per session. Only the event-count split above.
- Stacks for the `FileNotFoundException` rate of about 2 per 5 seconds seen during the counters trace. The site was not identified, so it is not ranked.

## Not done, noted

No code was changed. The repairs named above are not implemented.
