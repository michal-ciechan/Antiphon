Cards from this profile: CARD-2914.

# Second profile of the server2 session runner, 2027-01-01

Read-only profile of the live session runner, pid 392, image `47f2f8a085228f6420a13ceeb48d598f82b5ae8f`, started 2026-12-31T06:26:37Z. This process is that runner. The profiling session is left out of the per-session totals below. No restart, no setting change, no process kill, no database write, no gcdump. Health on `GET /health` stayed under 1 ms through both traces and the later disk reads.

The CPU trace is 25 seconds at about 02:30Z (`Microsoft-DotNETCore-SampleProfiler` plus exception and stack events, 16 MB buffer, dotnet-trace 9.0.661903). The allocation trace is the following 15 seconds (`gc-verbose`). Native leaf frames are mostly unresolved: exclusive samples are 90.6% `Missing Symbol`. The managed frames that did resolve are cited below. `cpu-sampling` via perf was not used.

## Baseline

These are already repaired on master and are not in this process. Measured again so the next rollout has something to compare.

| Item | Cards | Live on this process, 2027-01-01 |
|---|---|---|
| Five database queries | CARD-2906 | Not visible here. This process is the session runner. No database credential was used. |
| npm install at start | CARD-2907 | Not in this process. Startup has config-load, host-build, adoption, host-start, listeners, and runner registration. No npm phase. |
| Build output of released slots, and quarantine | CARD-2908, CARD-2910, CARD-2912 | Still the live behavior. The process environment sets `PhoneHome__WorkspaceSlots__PoolDiskBudgetGiB=200`. `SlotBytesEstimateGiB` is unset, so the code default of 3 applies (`PhoneHomeWorkspaceSlotSettings.cs:21`). `Allowance` floors `(budget − estimate) − quarantine` at 0, then divides by the greater of the active slot count and capacity plus headroom plus max overflow (`RunnerWorkspaceSlotPool.cs:503-508`). Open quarantine is 31 rows: 28 directories exist and their ledger bytes sum to 236,821,961,635; 3 are missing and the ledger still counts 24,441,327,203. That exist-ledger is already above (200 − 3) GiB, which matches today's trim lines (`allowance=0`). One open directory under 512 MiB was measured with `du`: ledger 276,872,442 bytes, on disk 321,105,920 bytes, 1 second, health unchanged. The large trees were not walked. At 02:45Z the ledger had 4 leased, 2 free, 30 retired. `du -s` of the leased trees: 17.19 GiB, 0.52 GiB (this session's worktree), 1.70 GiB, 1.82 GiB. |
| One frame per transcript line | CARD-2909 | Code is unchanged: `Prepare` deserializes the payload and serializes it again (`PhoneHomeContracts.cs:38-39`). In the 25s trace, `Utf8JsonReader.ConsumeStringAndValidate` is 0.05% exclusive and the socket send is 0.08% exclusive. In the 15s allocation trace, 937 `GC/AllocationTick` events attribute 150,200,520 bytes: `System.Byte[]` 102,941,888 (633 ticks) and `System.String` 32,723,488 (212 ticks). Named runner types are a thin slice (`HostSample[]` 16 ticks, `RunnerServerSentEvent` 7, `PhoneHomeFrame` 2, `RunnerSessionDto` 2). A tick attributes about 100 KB to whichever type crossed the threshold, so this is a sample, not a full heap profile. On pid 392, acknowledged send bytes were 18,746,849,957 at the start of a 66s window around the trace and 47,032,534 higher at the end (about 713 KB/s in that window). |
| Priority BelowNormal | CARD-2895 | This process has nice 0. That card is the desktop, which is a different machine. |

The first round's "38 GB freeable" figure is not repeated. Reset and cold-reset quarantine is the same class as CARD-2908: 6 open reset directories exist (ledger 40,524,692,814) and 1 cold-reset directory is already gone (ledger 8,306,020,184). Custody rows (unpushed, dirty, nested, lingering) are the rest of the open ledger. They are not a new mechanism, and they were not deleted.

## New costs

### 1. Orphan terminal logs: 13.14 GiB, of which 9.05 GiB is older than 7 days

Measured at 02:39Z under `/state/session-runner`, names matching `{32 hex}.ansi.log` only.

| Set | Files | Bytes |
|---|---:|---:|
| All ansi logs | 3,623 | 14,608,969,405 |
| Orphans (id not in `GET /sessions`) | 3,504 | 14,102,725,667 |
| Orphans older than 7 days | 2,706 | 9,715,751,229 |
| Orphans 1–7 days | 783 | 4,343,147,903 |
| Orphans under 1 day | 15 | 43,826,535 |
| Exited sessions still in the table | 115 | 492,191,052 |
| Other running sessions | 3 | 6,602,541 |

This session's own log (7,450,145 bytes) is not in those rows. All 119 session ids in the table have a file. The 3,504 orphans are ids that have already left the table.

`SessionAnsi` is registered with `DefaultEnabled: false` and `MinAgeHours: 168` (`RunnerTempSweep.cs:138-140`). A disabled family is kept (`RunnerTempSweep.cs:451-455`). When the family is enabled, an id still in the session table is kept as `LiveProcess`, including an exited session (`RunnerTempSweep.cs:639-640`, and the assignment at line 227). Age uses the greater of the request and the 168h floor (`RunnerTempSweep.cs:505-508`). The sweep runs only when a phone-home request arrives (`PhoneHomeRuntimeAdapter.cs:53-55`). The files are still here, so nothing is deleting them.

Smallest repair: enable `session-ansi` on a dry-run sweep, then execute. Leave every file whose id is still in the session table. Expected gain: 9.05 GiB now, and about 4.05 GiB more as the 1–7 day orphans pass 7 days. The 469 MB of exited-but-still-tracked logs stay. Risk: a log whose session has already left the table and is still wanted. Easy. A flag with no sweep request deletes nothing.

### 2. Host-load history fsyncs on every sample

In the 25s trace, exclusive samples:

| Method | Exclusive |
|---|---:|
| Missing Symbol | 90.6% |
| `ManualResetEventSlim.Wait` | 5.77% |
| `Interop+Sys.FSync` | 3.08% |
| socket send | 0.08% |
| `Utf8JsonReader.ConsumeStringAndValidate` | 0.05% |

Inclusive, the fsync sits under `HostLoadCaptureService.ExecuteAsync` 3.26%, `HostLoadSpool.Append` 3.26%, and `FileStreamHelpers.FlushToDisk` 3.08%. `HostLoadSpool.Persist` is 1.31% inclusive. `Append` writes one jsonl line and then `stream.Flush(flushToDisk: true)` (`HostLoadSpool.cs:92-97`). `Persist` rewrites `cursor.tmp` and flushes that too (`HostLoadSpool.cs:252-256`). The sampler interval is 5 seconds (`HostStatsSettings.cs:14`). `du -s /state/host-load` is 252 KB. The sample profile includes blocked waits (`ManualResetEventSlim.Wait` at 5.77%), so the 3.08% is a share of thread samples, not a measured fsync duration and not 3% of the machine. Process CPU in the counter window was 0.55%, 0.82%, and 0.93% of the machine.

The same 25s trace has 3 `HttpRequestException` starts in `HostAdmissionSnapshotClient.ReadAsync` (`HostAdmissionSnapshotClient.cs:19`, called from `HostLoadCaptureService.cs:118`) and 2 `IOException` starts in `HostLoadSpool.ReadHistory` via `PhoneHomeCommandDispatcher.HostLoadHistoryResult` (`PhoneHomeCommandDispatcher.cs:1770`). Messages were not recorded. These are counted, not explained past the stack.

Smallest repair: do not flush to disk on every steady-state append; keep one durable boundary per chunk or per few samples. Expected gain: the capture thread leaves `FSync` for that 3% of samples, and the history lock is not held across two fsyncs. Risk: a crash drops the newest sample. The spool already records a gap for a lost sample (`HostLoadSpool.RecordLoss`). Easy.

### 3. Diagnostic sockets the sweep is not allowed to remove: 28,632, zero bytes

At 02:44Z, `/tmp/dotnet-diagnostic-*` was 28,632 sockets. 27,846 are older than this process (start epoch 1798698346). 786 are from this boot, about 39 per hour over 20.3 hours. Size is 0. `DeniedPrefixes` includes `dotnet-diagnostic-` (`RunnerTempSweep.cs:164`), and a denied name is kept (`RunnerTempSweep.cs:400-407`). A sweep cannot remove them even if temp sweep is turned on.

Smallest repair: let the sweep remove a `dotnet-diagnostic-` socket only when no live process has it open. Expected gain: the 27,846 sockets that survived this process's start, and the ones that outlive the next restart. Disk bytes: none. The cost is inodes and a directory listing. Risk: removing a socket a live diagnostic client still holds. Easy if the opener check is the rule.

### Not ranked

Sampled allocation is 11–16 MB/s (`Allocation Rate` 61,007,216, 78,208,176, and 54,345,192 bytes per 5 seconds at 02:29:36–46Z). The type split is in the baseline row. GC heap was 281–304 MB, gen2 collections 0, time in GC 0%. A gcdump was not taken. Working set was 623 MB.

## What is fine

- Runner CPU is under one percent of the machine. The resolved managed methods other than the fsync are at or under 0.08% exclusive. 90.6% of samples have no native symbol, so a native hotspot is not ruled out by the trace; the counter is the CPU number.
- The steady `FileNotFoundException` is one per sample, not two. The 25s trace has 5 and the 15s trace has 4, every one `LinuxHostStatsProbe.EffectiveCoreLimit` (`LinuxHostStatsProbe.cs:97-116`) from `HostStatsSamplerService.SampleOnceAsync`. `/sys/fs/cgroup/cpu.max` is absent in this container; `/sys/fs/cgroup/cpu/cpu.cfs_quota_us` is present and is the fallback. The exception is caught. The 15s trace also has one `DirectoryNotFoundException` from `LinuxHostProcessTable.Read` on the census loop (`HostProcessTable.cs:366`, budget 10 ms at line 33). Counter `Exception Count` in the 15s before the CPU trace was 7, then 2, then 3 per 5 seconds; the 25s trace's 10 exception starts are the 5 file-not-found plus the 3 HTTP and 2 IO above.
- The holder probe at `/usr/local/lib/antiphon-workspace-holder-probe` returned in 0.053 seconds, exit 0, against an empty directory, with 37 process entries in this container and about 3,300 fds. Its budget is 5 seconds (`WorkspaceSlotSeams.cs:121`). It sees this container's pid namespace. The host load average's process count (about 3,200–3,500 during this window) is not the table it walks.
- A 50 second, 1 second git census saw one runner `git status --porcelain`. The other samples were one long-lived host `git maintenance` / `repack` / `gc`, not the runner. Sub-second runner git would be missed by a 1 second sample.
- Exited sessions do not keep a process, except one. At 02:45Z, 115 sessions were exited: 114 host pids were gone, and one still had a process whose comm starts with `Antiphon.Pty` and whose RSS was 85,084 KB. That pid was not a running session's host pid. Their ansi logs are the 469 MB in the table above. The runner heap did not grow with the 5 million exited transcript sequence numbers; those counters are not retained text.
- No slot prepare ran during the watch, and today's log has no fetch line and no holder-scan line. The trim lines that did run do not time fetch, checkout, reset, and the holder probe separately. Gaps of 18–37 seconds between successive warm-reset lines are the time between log lines.
- The desktop release run is another machine. Host load on this machine during the window (about 14–36) is other work in the container and on the host. It is not the runner's 0.2 cores. The runner's own write rate in the 66 second window was about 10 KB/s. Lifetime `write_bytes` of about 20.6 GB is the history of the process, not the current rate.
- `claude-1654` under `/tmp` remains the known disabled family. It is not a new runner cost.

## Measured and inferred

Measured: the trace percentages, the exception stacks and counts, the allocation-tick type split, the counter rates, ansi file sizes and ages joined to session ids, socket counts and ages, the cgroup file presence test, the holder-probe wall time, leased-slot `du`, and one small quarantine `du`.

Inferred: the byte[] and string ticks are the same phone-home and JSON path as CARD-2909, because the named phone-home objects are only a few ticks and the code still double-encodes. The 3.08% fsync share means the capture thread is blocked in `FSync` for a sizable part of the window if samples are spread across the thread pool; the trace does not time a single flush. Ledger bytes for the large quarantine trees are the ledger's claims; only the one small tree was checked with `du`, and it was 16% above the ledger.

Not observed: a slot prepare split into fetch, checkout, reset, and holder probe; a full walk of the large quarantine trees; native symbols for the 90.6%; whether the server sends a temp-sweep request.

## Not done, noted

No code change. Skipping the missing `/sys/fs/cgroup/cpu.max` would remove one caught exception per sample; it is not one of the costs above.
