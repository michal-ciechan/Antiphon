Cards from this profile: TempSweep is an open operator decision.

# Profile of the smaller services, 2027-01-01

Read-only profile of the smaller Antiphon services on server2, plus the desktop server and runner log folders. Nothing was restarted, no setting was changed, no process was stopped, and nothing was written to the database. No heap dump was taken. Numbers below are measured unless the sentence says inferred.

The hosts are still on `47f2f8a085228f6420a13ceeb48d598f82b5ae8f` (2026-12-31 03:09Z, on `origin/rc/2026-12-30`). That commit is not contained in `origin/master`. The merge-base is `886848cee520617220d77cbe670f5cad3fd7d460`. `origin/master` at this fetch is `1328f07000b6b382684ac6b91f6a6c8b301f0651`. The repairs from the 2026-12-31 profiles are on `origin/master` and are not in the running commit. They are the baseline table, not new costs.

Samples in the first half of this pass were taken around 02:19Z to 02:38Z. The desktop log scan and the later health check ran after that. The Jan 1 server log was 1,414,599 bytes at last write 2027-01-01T02:44:59Z.

## Baseline, repaired on master and still running

| Item | This measurement | Repair on origin/master, not in the running commit |
|---|---|---|
| Five database probes | Still the hot shapes. Over 803 s from 02:24:57.738Z to 02:38:20.243748Z they used 124.3 ms of database time per second. See the rows under this table. | CARD-2906, `d889019818f919579f41df6188d1b1f9844f3f72` (serve the five probes from indexes and id lists) |
| npm install and AppHost build at desktop start | The desktop server process is still the one started 2026-12-31T05:14:41Z, so that boot was not repeated. The 2026-12-31 profile measured npm install 63.9 s with packages already up to date, AppHost build 154.1 s, logon-to-listen 4 min 44 s. | CARD-2907, `fe8ec351e64c950e0ab7e3619acf3531dd4025f6` (drop the prebuild and read node version) |
| Quarantine and released-slot build output | Open ledger rows now sum to 261,263,288,838 bytes. 28 directories are still on disk. Six leased trees sum to 68,783,374,336 bytes (64.06 GiB). | CARD-2908 `63f1591589d90598fa2b06dd428121632c0891c6`, CARD-2910 `d9459394a34a40b96eeb1afeacebbe34af392fca`, and the CARD-2912 series (newest on master in this fetch `7eee99f68663337ba73453ab725e06e4702ee10f`) |
| One frame per transcript line | One TLS socket had `bytes_acked` 18,731,817,167 (17.45 GiB) and `bytes_received` 1,412,323,094 since the runner start 2026-12-31T06:25:35Z. That is about 0.87 GiB/h. Seventeen other :443 sockets were under about 11 MB acked. Which process owns the large socket was not identified. | CARD-2909, `9647ff7dfcb4d530b5328102d657e77ed310b95c` (frame hub UTF-8 once and send bounded batches) |
| Desktop priority | `Antiphon.Server` pid 83048, `Antiphon.SessionRunner` pid 64268, and the AppHost `dotnet` parent pid 148564 are `BelowNormal`. Server CPU is 39,374 s since 05:14:41Z. Working set 1,046,151,168 bytes. | CARD-2895, `f3aa6f987deb7f9f17f0684fc14adc303d7e7258` (production at Normal, builds at BelowNormal) |

The five probes, lifetime at 02:38:20.243748Z, and the 803 s delta. Shapes are the ones recorded for these query ids on 2026-12-31. Query text was not printed.

| Probe | queryid | Calls now | Mean ms now | Delta calls | Delta ms | Delta mean ms | Calls/s | db-ms/s |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| Delivered-spill load, 0 rows | -2185871777125623649 | 776,237 | 6.93 | 1,923 | 42,402 | 22.05 | 2.40 | 52.8 |
| Interrupted-sent load, 0 new rows | 4898062500333244076 | 493,526 | 6.56 | 940 | 24,614 | 26.18 | 1.17 | 30.7 |
| Released-seat scan, 0 rows | -2788275463497500607 | 252,391 | 131.08 | 106 | 16,824 | 158.7 | 0.132 | 21.0 |
| Short-id `Id::text LIKE`, 1 row/call | 8083665458927411775 | 230,392 | 69.41 | 160 | 9,528 | 59.6 | 0.20 | 11.9 |
| Slot owed load | 6123246052552756424 | 1,191 | 663.2 | 10 | 6,404 | 640 | 0.0125 | 8.0 |

Quarantine, from the camelCase ledger at `/work/workspace-slots/ledger.json`. 36 slots (6 leased, 30 retired, none free), 1,492 settlements, 267 quarantined directories, 236 closed, 31 open.

| Class / reason | Directories | Bytes |
|---|---:|---:|
| custody / unpushed | 12 | 152,543,152,565 |
| filesystem / reset | 7 | 54,411,954,559 |
| custody / nested_dirty | 3 | 19,401,803,398 |
| custody / lingering | 5 | 17,120,153,604 |
| filesystem / cold-reset | 1 | 8,306,020,184 |
| custody / nested_unpushed | 2 | 4,987,407,946 |
| custody / dirty | 1 | 4,492,796,582 |

On disk, 28 of the open directories are present (about 220.6 GiB) and 3 are absent (about 22.8 GiB) while the ledger still counts the absent ones. Unpushed and dirty rows are unpublished work. The reset rows are the same stuck removal the 2026-12-31 profile described (`unproven_content` above 256 MiB, and `worktree_removal_unconfirmed`). Compared with that profile, unpushed grew from 6 directories / 40.53 GiB to 12 / 142.1 GiB, and reset from 37.74 GiB to 50.7 GiB. That growth is the baseline, not a new finding.

Leased trees, `du -s -B1`, six results, sum 68,783,374,336 bytes: 18,446,770,176; 18,401,271,808; 17,395,576,832; 12,326,416,384; 1,653,932,032; 559,407,104. Three trees are about 16 to 17 GiB. The tests subdirectory was not measured again.

## Night load, kept out of the five

The server2 runner container `antiphon-runner-session-runner-1` (started 2026-12-31T06:25:35Z, restarts 0) was at about 1,844% CPU and 18.42 GiB at 02:20Z. `docker top` showed `dotnet` near 1,062% CPU and `VBCSCompiler` near 742% CPU. The build-slot broker had all 4 of 4 leases occupied (budget 4, max CPU count 6, no waiters, 106,582 MB available against a 16,384 MB floor). That CPU is the night analyzer load on those leases.

On the desktop, a `dotnet` tree running `Antiphon.Scripts.dll` started 2026-12-31T17:09Z and is still up. The busy child had 1,318 CPU-seconds and priority `BelowNormal`. The desktop server log has 0 errors in the 17:00Z hour of Dec 31. Health on the server2 runner stayed under 1 ms (`200` in 0.000854 s after the later checks).

## Five new costs

Ranked by bytes a repair can reclaim or stop, with the two sets whose safety is not proven placed last.

### 1. ANSI session logs grow with no deletion: 14,608,116,001 bytes

Measured on the runner at `/state/session-runner`, files only, names not recorded. 3,623 `*.ansi.log` files, 14,608,116,001 bytes (13.61 GiB). An earlier count in the same pass found 3,621 of those files and a max of 46,820,913 bytes. Mtime within 7 days: 917 files, 4,892,364,772 bytes (4.56 GiB). Within 1 day: 127 files, 503,747,150 bytes (0.47 GiB). Bytes older than 7 days: 9,715,751,229 (9.05 GiB).

The directory's other children are about 110 MB. The 13.6 GiB is the files. Docker's `runner-state` volume was 14.74 GB on Dec 25 and 22.02 GB at this `docker system df`. The 4.56 GiB written in 7 days is most of that volume's growth. A `du` of `/state` was 30,228,922,368 bytes, higher than docker's 22.02 GB label; the file counts above are the `du`/`find` walk.

Code, this checkout, which is the running SHA:

- The runner writes `{session id}.ansi.log` under `SessionLogPath` (`src/Antiphon.SessionRunner/SessionRunnerRuntime.RunnerSession.cs:461`, also 512, 776, and 980). The read is capped (`ReadAnsiLog` at line 2645). There is no delete on that path.
- Compose sets `SessionRunner__SessionLogPath: /state/session-runner` (`docker-compose.server2-runner.yml:107`).
- The temp sweep is built with that path (`src/Antiphon.SessionRunner/Program.cs:100`, `RunnerTempSweep.CreateForRunner`, root stored at `RunnerTempSweep.cs:225`). When the log root differs from `/tmp`, it walks the log root for `^[0-9a-f]{32}\.ansi\.log$` (`RunnerTempSweep.cs:415-432`).
- The `session-ansi` family is `DefaultEnabled: false` with `MinAgeHours: 168` (`RunnerTempSweep.cs:138-140`). A family that is off is kept (`RunnerTempSweep.cs:451-455`). A live session is kept (`RunnerTempSweep.cs:639`).
- `server/appsettings.json:276-284` sets `TempSweep.Execute` false and lists only `claude-scratch: false` and `review-clone: true`. `session-ansi` is absent, so the default off stands. The server sends DryRun unless Execute is set (`server/Application/Services/RunnerWorktreeRetentionService.cs:603`).

Smallest repair: set `TempSweep.Execute` true and add `"session-ansi": true` under `Families`. Expected gain: the 9.05 GiB already older than 7 days, then a cap near one week of writes (the last week is 4.56 GiB). Risk: Execute true also turns on every family that defaults on (`land-clone`, `master-clone`, `rc-checkout`, `card-wt`) and `review-clone`, which is already true in appsettings. Those families have their own age floors and holder checks. Screen replay older than 7 days goes away. Live sessions stay. Who: easy, if that side effect is accepted. A per-family execute switch is a larger change.

### 2. Docker build cache: 32.03 GB, none of it active

Measured `docker system df` at 2027-01-01T02:19Z: Build Cache 344 entries, 0 active, 32.03 GB, 32.03 GB reclaimable. The Dec 25 census was 0 B. Images moved from 28.24 GB to 28.68 GB, so this cache is not the retained images.

`docker system df -v` last-used ages for all 344 records: 59 at 9 hours, 48 at 21 hours, 36 at 22 hours, 16 at 23 hours, 72 at 40 hours, 72 at 2 days, 4 at 4 days, 37 at 5 days. The newest use is the same window as the night build. Which build wrote the cache was not proved. There is no source line. Nothing was pruned.

Smallest repair: `docker builder prune` after the night build is finished. Expected gain: 32.03 GB. Risk: the next image build is cold, and a prune during the running night build makes that build cold. Who: easy ops.

### 3. Review-demo log is an unlimited console-span dump: 7,946,194,315 bytes

`antiphon-review-demo-antiphon-1` has been up since 2026-11-24T15:05:43Z, restarts 0, about 1% CPU, 481.5 MiB, json-file log 7,946,194,315 bytes (7.40 GiB). The Dec 25 census was about 6.1 GiB, so about 1.3 GiB in 6.7 days, about 190 MB/day. `HostConfig.LogConfig` has empty options, so the json log is unlimited. This repository's compose files do not set `max-size`.

A 400-line tail is OpenTelemetry console span fields (`telemetry.sdk.language`, `Activity.TraceId`, `Activity.SpanId`, `Activity.Duration`, `http.request.method`), about 30 lines per span. The demo image was not matched to a commit. In this checkout the console exporter defaults off and the comment says it used to be always on (`server/Composition/ObservabilityComposition.cs:24-25`, switch at line 37, `AddConsoleExporter` at line 72 only when the switch is true). Inferred: the Nov 24 image predates that switch, because a current build would not print every span unless the switch was turned on. The running container's environment was not read, so an explicit on-switch was not ruled out.

Smallest repair: rebuild the demo from a tree where the exporter defaults off, and set a json-file `max-size`. Truncating the live json file reclaims the 7.40 GiB and does not stop the growth while the exporter stays on. Expected gain: 7.40 GiB now and about 190 MB/day. Risk: the demo restarts, and the old log history is gone. Who: easy ops. This checkout does not need a new exporter change for the default.

The demo's own Postgres (`antiphon-review-demo-postgres-1`, started 2026-11-27, 10 restarts) has a 5.6 MB json log and a 79.57 MB volume. It is not this cost.

### 4. Claude scratch under /tmp: 17,055,301,632 bytes, eligibility not measured

`/tmp/claude-1654` is 17,055,301,632 bytes (15.88 GiB). The walk saw 209 children, summing to 17,052,499,968 bytes, largest child 5,404,770,304 bytes (5.03 GiB). A later `Get-ChildItem` saw 253 entries and split their own mtimes into 152 older than 7 days and 101 newer. Those entry lengths were directory metadata (largest shown 746,422 bytes), so that listing did not remeasure the trees, and it did not show which child holds the 5.03 GiB. Content age inside the 15.88 GiB was not walked.

The family is intentionally off. `claude-scratch` matches `claude-1654/-work-worktrees-task-{8 hex}`, `DefaultEnabled: false`, and only when the named worktree mirror is gone (`RunnerTempSweep.cs:129-135`). Appsettings sets `claude-scratch` false (`server/appsettings.json:284`). `Execute` is false, so a dry-run is all the server sends today. Live pty hosts were a handful, so most of the 209 children are inferred leftovers. That inference was not checked with the holder scan.

Smallest repair: a dry-run with the family switched on, then enable it only for the eligible subset. Expected gain: unknown until that dry-run. The upper bound is 15.88 GiB. Risk: deleting scratch for a live session. Who: the dry-run is easy. Deleting before it is not.

The runner `/tmp` volume is 31.76 GB in `docker system df` (18.87 GB on Dec 25, about +13 GB). A completed class walk summed to 34,512,449,536 bytes (32.14 GiB). The two figures disagree; both are reported. The class walk's large pieces are this Claude directory and a 15,751,634,944 byte "other" set. Which subdirectory grew the +13 GB was not measured.

### 5. Unlabelled /tmp directories: 5,899,595,776 bytes, producer unknown

Inside the "other" set, one prefix bucket is 193 directories and 5,899,595,776 bytes (5.50 GiB). Their names share a first letter and then a non-letter, so they did not fall into the `antiphon…`, `card…`, or `aslot…` buckets. A later name-only count found 1,292 top-level entries of the shape letter-then-digit, out of 7,189 directories and 97,817 entries under `/tmp`. The 193 is the byte bucket, not all 1,292 names. They were not matched by running the sweep's own regexes.

The sweep deletes only a registered family, and only when Execute is on (`RunnerTempSweep.cs:46-53` and 451-455). These names are not in `RegisteredFamilies`. Turning Execute on does not remove them. Six-character SDK directories are a registered family and are not this bucket: that family was 5,660 directories and 23,203,840 bytes.

Smallest repair: name the producer, then register a family. Expected gain: up to 5.50 GiB if the producer is disposable. Risk: deleting live test scratch. Who: hard until the producer is known.

Registered clones in the same walk are smaller and are not in this five: `antiphon…` land/master-shaped names about 2.44 GiB across 170 directories, `c502-exit-cap` 214,863,872 bytes. `Execute` false means those are not being deleted either. They are inside cost 1's side effect if Execute is turned on, and they are under the clone families' own rules.

## What is fine

Messaging. `am-service` has been up 7 weeks, restarts 0, about 0.55% CPU, 173 MiB. Its json log is 1,300,926 bytes over that whole life. A count of the substrings `socket mode connection` and `ManagedWebSocket` over the last 24 hours was 0. An earlier 400-line tail, not limited to 24 hours, did contain Slack socket and websocket frames. That tail is not a rate. The log is too small to rank.

Redpanda (`am-redpanda`, up since 2026-12-25T18:36:42Z, one core, 1 GB) is about 1% CPU and the data volume is 252.6 MB. Topics are 1 partition and 1 replica, `retention.ms` 604800000. High watermarks: inbound start equals end at 531 (nothing retained), outbound 866 to 1046 (180 messages), ops at 28. `rpk group describe -s` for `antiphon-messaging-service-inbox`, `antiphon-messaging-service-outbound`, `antiphon-server-bridge`, and `antiphon-server-bridge-ops-unconsumed`: each is Stable with TOTAL-LAG 0. Dev-container mode is how it was started. It is not a measured CPU cost.

The build-slot broker (`antiphon-runner-build-slots-1`, image from Dec 7, older than the runner image) answered, and its 17,527,972 byte log tail is grant and release lines. The image skew is drift. It is not a measured slowdown. `/build-slots/metrics` returned 405.

Postgres. Database `antiphon` is 11,822,398,487 bytes, flat since the Dec 31 morning profile (the volume label is 11.99 GB; it was 8.616 GB on Dec 25 and had already reached about 11.8 GB by Dec 31). At 02:38Z there were 14 backends: 9 idle, 4 active, 1 idle in transaction. The idle-in-transaction age was not read. There is no `hangfire` schema. Cgroup at 02:24Z: cache 8,120,008,704 bytes, rss 169,021,440. Docker's roughly 7 GiB of the 8 GiB limit is page cache. That is not a new cost.

Hangfire on the desktop has no `Storage` key (`server/appsettings.json:192-195`). Unset storage is in-memory (`server/Application/Settings/HangfireSettings.cs:33`), so job history dies with the process and durations are not in a table. The retained desktop server logs contain 37 lines mentioning Hangfire. That is not a cost.

Desktop server logs, `C:\src\Antiphon\server\logs`, five files, 156,136,908 bytes at the scan. Retention in this checkout is 100 MB files, 5 days, 14 files (`server/Infrastructure/Logging/FileLogRetentionPolicy.cs:37-43`). Present dates are Dec 28 (37,699,350), Dec 29 (57,464,674), Dec 30 (37,802,958), Dec 31 (21,755,327), Jan 1 (1,414,599 at 02:44:59Z). Dec 25 through Dec 27 are not in the folder.

459,014 leveled lines. Top templates: GET requests 264,401; capacity scans about 34,489 each; delegation admission 33,338. Warnings over the five files are led by `LIVE_SLOW_CALL` database 4,425 (the baseline probes), context-fullness 3,599, and `LIVE_SLOW_CALL` HTTP 2,889. Errors: 505, fatal 0. The largest error hour is Dec 30 04:00Z with 93. The common error templates are a database save exception (55), a delegation sweep cancelled at its 60 s budget (54), a connection error (51), a query-iteration exception (47), a transaction error (46), and a sweep failure (39). The rest are mostly failed `DbCommand` lines. None of this is a disk or CPU cost beyond the baseline probes. The Jan 1 night is quiet (2 errors in the 02:00Z hour).

Desktop runner. Dated files in the temp `antiphon-logs` folder run from Dec 24 through Jan 1, 4,060,877 bytes. Top template is `Session {id} was not found` (3,590). The main warning is the host-load collector append failure (489 over those days). Errors are single digits per day. `C:\src\Antiphon\logs\session-runner.log` is 6,706,132 bytes, last write 2027-01-01T02:13:08Z. Its dated-looking inner lines have a clock and no date, so they mix days: the same "session was not found" template is 11,230 there, and the host-load warning is 1,611. The outer wrapper in that file records 31 Debug builds and 22 restarts across the file's life. The current runner process itself has not restarted since 05:31Z on Dec 31. `C:\Antiphon\runner\state\logs` and `C:\Antiphon\runner\app\logs` are absent. Server2 `/state/runner-logs` is 204,582,912 bytes, and the runner container json log is 8,480,848 bytes.

Provider state under `/state` was measured as sizes only and not opened: `codex` 8,019,972,096 bytes, `grok` 4,690,702,336, `claude` 2,557,198,336. No retention bug was proved for those directories. They are not a delete recommendation.

Disk, so the 492 GB figure is not repeated as a volume total. At 02:19Z: images 28.68 GB (421.9 MB reclaimable), containers 57.73 GB (0 reclaimable), local volumes 385.4 GB (6.375 GB reclaimable), build cache 32.03 GB. The 492 GB figure is in the neighborhood of the sum, and it is not the volume total. Volumes on Dec 25 were 281.8 GB. The large volume moves are `antiphon-runner_work` 217.2 GB to 306.8 GB, `runner-tmp` 18.87 GB to 31.76 GB, `runner-state` 14.74 GB to 22.02 GB, and the build cache above. `openclaw-state` is still 6.275 GB with 0 links, the same unlinked volume as Dec 25. It is part of the 6.375 GB docker already marks reclaimable. It is not a new 38 GB.

Host filesystem at 02:38Z: 968,012,517,376 bytes, used 618,996,211,712 (67% of used plus available), available 309,615,652,864. Dec 25 used was 456,343,855,104. Used grew about 151.5 GiB in about 6.7 days (about 22.6 GiB/day). Most of that is the quarantine baseline (work volume about +90 GB, and unpushed quarantine from 40.5 GiB to 142 GiB) plus the build cache. Free space is still above the 40 GiB admission floor. At that rate the remaining about 288 GiB would last about 13 days. That rate includes the quarantine growth, which the master repairs have not reached yet.

`/work` pieces that were measured: `retained` 21,542,211,584 bytes across 2,708 entries, `evidence` 540,241,920, `review-evidence` 118,243,328, `test-evidence` 5,779,456, `repos` 982,175,744 (partial). `/work/worktrees` was not finished; the walk was stopped past 20 s with no byte total. Quarantine present (about 237 GB by the ledger) plus leased (64 GiB) plus retained (20 GiB) accounts for the 306.8 GB work volume. The Dec 25 inference that retained was the bulk of `/work` does not match this measurement.

Containers with no useful traffic, from `docker stats` network counters over their lifetime: slides-caddy at 0, rustdesk at 0, slides decks around 100 KB, traefik-whoami with a 112 byte log, portainer tiny. The schoolrevision test stack has hundreds of MB and is in use. `playwright-vnc` shows `OOMKilled=true` in inspect while status is running and `RestartCount` is 0. That pair was not reconciled. One-shot `antiphon-runner-state-init-1` is Exited 0. No Antiphon service is in a restart loop. The largest json logs on the host are Windmill (native worker 12,037,512,856 bytes), which is not an Antiphon service.

`/work/retained`'s 20 GiB and 2,708 entries were not classified past the directory count. The temp sweep's `Execute` false also leaves the registered clone families in place. Both are smaller than the five and were not given a producer-level repair.

## What was not measured

- Idle-in-transaction age, and which backend it was.
- Which process owns the 17.45 GiB TLS socket.
- Content age inside `claude-1654`, and which child is the 5.03 GiB one.
- The producer of the 5.50 GiB `/tmp` bucket.
- A finished `du` of `/work/worktrees`.
- A line rate for the whole 7.40 GiB review-demo log. The size, the growth since Dec 25, and a 400-line tail are what was read.
- Hangfire job durations. There is no table, and the desktop log does not carry them as a frequent line.
- Per-hour error templates. The hour counts and the overall templates are above.
- A second `du` of `tests/` inside a leased slot.

## Not done, noted

No code was changed. The repairs are the one-liners under the five costs. Unpushed quarantine stays until the master slot repairs are what the hosts run.
