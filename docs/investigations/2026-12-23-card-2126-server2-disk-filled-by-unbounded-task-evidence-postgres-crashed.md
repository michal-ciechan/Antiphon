# CARD-2126 | server2 disk filled by unbounded task evidence and Postgres crashed

**Confirmed shared-disk exhaustion.** On 23 December the standing runner's worktrees accounted for 347.97 GiB of 361.19 GiB in `/work`. They grew by 4.97 GiB during the 13-minute census. The five evidence roots plus Debug stayed at 1.39 GiB. Available space fell from 166.10 to 160.82 GiB, leaving 25.59 GiB before the configured first warning. The database was serving queries. The deployed storage layout and any dedicated Postgres reserve remain unverified from this runner.

## What happened

- Antiphon board `8988ca03-7414-47ad-b0b6-51556c701703`, CARD-2126 `35cf5692-eb99-4c55-9d93-d16e88f28d91`, description and history through revision 19. On 28 November around 10:15 UTC only 25 MiB remained on the 705 GB root. The card records one production Postgres crash, “Consistent recovery state has not been yet reached”, then “database system is ready to accept connections” at 10:24:58. A Merge failed with exit 134 and API writes returned 500. No loss was reported. This reconstructs the event from the operator's incident record, without an independent WAL or integrity check.
- The card's outer Docker census measured 568.5 GB of volumes, including 396.4 GB work and 137.5 GB runner temp. Review, general, Code and Merge evidence alone accounted for 150 + 69 + 50 + 8 GB. Removing 197 old directories increased available space to 98 GB. CARD-2119 also records the common LVM root and Postgres I/O contention on 27 November. CARD-2118 concerned a separate row lock.
- CARD-2269 `0339f715-5e6b-47f6-8319-fa20be512702`, description and revisions 1, 3 and 11. On 3 December a task saw 17 MB free. Extending the LV by 200 GiB bought time. The card records 248 GB of scratch and 142 GB of old evidence reclaimed on 4 December. Its fresh-clone diagnosis came from reports after cleanup. CARD-2274 subsequently changed task proof to tracked HEAD (`5016411bd67894506fcc7e0a98e41e698e224fdd`, `docs/testing-and-build.md:912-926`). Current leftover checkouts have independent evidence below.
- Triage at `b5f87da2eb58b14467b301a965df2962b09ace17`, `docs/investigations/2026-12-23-card-0cba44c5-triage-review-column-old-cards.md:7,10,26`. CARD-2126 revisions 2–18 cover investigation, clone families and heartbeat work. CARD-2269 revisions 4–11 cover the read-only census.

## Current measurements for CARD-2269

All times UTC on 2026-12-23. Runner `server2`, main volumes verified by `/proc/self/mountinfo`. Read-only observations during live work. No retention POST, cleanup, change of settings or load test. Counts and bytes do not authorize removal.

`df -B1 /work` at the start of each walk and at the end of the last one, all on ext4 device 253:0, `/dev/mapper/ubuntu--vg-ubuntu--lv`.

```text
UTC       total         used          available     df use
00:40:56  968012517376  750268030976  178343833600  81%
00:49:29  968012517376  752538832896  176073031680  82%
00:53:35  968012517376  755454308352  173157556224  82%
00:53:52  968012517376  755938000896  172673863680  82%
```

Available space fell 2.11 GiB over the first 8 min 33 s and 5.28 GiB over the full 12 min 56 s. Inodes stayed at 10% used. The 39,400,652,800 bytes outside used and available do not establish a Postgres reserve. Task `1fcc0995` (10 December, CARD-2126 revision 2) reported 424,148,123,648 available bytes on the same size root from **server2-temp**. The common filesystem lost 234.20 GiB net since then. Its private temp directories cannot serve as the standing runner's baseline.

| Allocated space | First GiB | Second GiB | Third GiB | Observed change |
|---|---:|---:|---:|---|
| Main work volume | 356.207 | 358.390 | 361.187 | +4.980 GiB |
| ↳ `worktrees` | 343.003 | 345.172 | 347.969 | +5,331,243,008 B |
| ↳ Five CARD-2126 evidence roots | 0.672 | 0.672 | 0.672 | 0 B |
| ↳ `debug-evidence` | 0.719 | 0.719 | 0.719 | 0 B |
| ↳ `retained` | 11.058 | 11.071 | 11.071 | +13,869,056 B, 1,457 → 1,459 directories |
| Runner `/tmp` | ≈118.923 | 118.923 | 118.923 | First walk raced seven vanished entries. Second to third +136 KiB |
| Protected `/state` | 17.947 | 17.955 | 17.960 | +13,881,344 B |
| Shared NuGet packages / scratch / npm | 5.330 / 0.071 / 2.816 | 5.330 / 0.071 / 2.816 | — | 0 / +16 KiB / 0 |
| Nested Docker, decimal GB | 1.608 | 1.608 | 1.608 | 25 volumes, 17 images (2.549 GB), 1 stopped container (518 B), zero build cache throughout |
| Outer Docker total, production PGDATA and WAL | unknown | unknown | unknown | Outside this daemon |

Reproduction transcript. GNU `du -x -B1 -0 --max-depth=2 /work`, depth 1 for `/tmp`, `du -xs -B1 /state`, and `docker system df`. The walks ended at 00:41:21/28/29, 00:49:42/46/47 and 00:53:47/52/52 respectively. Complete `/tmp` reads at 00:49:46 and 00:53:52 returned 127,692,341,248 and 127,692,480,512 B. Cache walks at 00:43:44 and 00:49:20 used the three mount targets in `docker-compose.server2-runner.yml:122-141`. The five roots in bytes were general 540,241,920, Review 118,243,328, Code 18,784,256, Merge 38,727,680 and Test 5,779,456. Debug was 771,653,632 B.

Rows marked ↳ are subsets. Docker reports decimal GB. The physical size of the nested daemon's data volume is unknown. About 197.37 GiB of used space falls outside the second work, temp, state and cache walks, including that daemon, outer host and unrelated workloads. The residual cannot be used to estimate Postgres size. The walks were sequential, so their changes need not sum to the filesystem delta. No hourly trend or exhaustion date follows from this window.

## Where the space stays after a task ends

At 00:44:10–49, a separate `find -xdev -ignore_readdir_race` walk counted allocated blocks (%b × 512), counted multiply linked files once by inode and assigned each path to the first matching component. All nine walks exited 0. Matching the 17 `ws-*` directories against `/work/workspace-slots/ledger.json` gave **7 Free, 122.84 GiB**, **5 Leased, 87.26 GiB**, and **5 open quarantines, 133.89 GiB**. The 152 closed quarantine rows were excluded. Across those trees, native `bin` was 280.85 GiB and `.antiphon` was 46.84 GiB.

The table joins the open ledger rows to `GET /api/agent-tasks/{id}` summary and result, read at 00:46:53–55. All five tasks succeeded on 22 December. The last column is a subset of the slot, measured with `du -xs -B1` at 00:45–46.

| Slot | Task, completion → quarantine UTC | Ledger reason | Whole slot B | Review scratch within `.antiphon` |
|---|---|---|---:|---|
| ws-29-d2 | bc129cf3 Merge 15:45 → 16:47 | unpushed | 17,166,352,384 | — |
| ws-12-d2 | f2529b5d Review 19:23 → 20:02 | nested_unpushed | 32,565,264,384 | `verify2531` 16,290,254,848 B |
| ws-21-d8 | e7043206 Review 19:54 → 20:04 | nested_unpushed | 39,040,233,472 | `r2667-final` 16,995,741,696 B |
| ws-06-d13 | 7992e90d Review 21:00 → 21:00 | reset, non-regular CLR pipe | 19,612,033,024 | — |
| ws-12-d3 | 7b3ed682 Review 21:25 → 21:27 | reset, esbuild changed since inventory | 35,384,721,408 | `round2-7b3ed682` 16,483,786,752 B |

**Direct link to retention.** The two nested rows name `verify2531/s1` at `e03ae1531c74332d7668045417517069e20db1f1` and `r2667-final/s1` at `7755083a75ad6062e50abe8733c400a8bab5e855`. Both still had `.git` directories. Both task results give those exact CP-1 commits and TRX roots. The runner checks each nested repository's own remote-tracking refs, classifies a remaining commit as `nested_unpushed`, locks the directory and rehomes the slot. That preserves 66.69 GiB including 31.00 GiB of nested scratch. This is a local custody refusal, insufficient to decide actual publication or safe deletion. Both filesystem rows recorded `automatic: origin_unavailable` at 00:38. The ledger does not distinguish a fetch failure from a timeout.

Source under `src/Antiphon.SessionRunner/` — `WorkspaceSlotNestedRepositories.cs:147-157`, `RunnerWorkspaceSlotPool.cs:691-710,1178-1193,1437-1454,1747-1764,1854-1872`. Review `7b3ed682` explicitly names the diagnostic checkout under `round2-7b3ed682`. These three subtrees total 46.35 GiB outside the five roots.

**Temp coverage.** Of 118.92 GiB, 66.78 GiB was under `bin`, 25.74 GiB under `bin-*` or `obj-*`. By top-level name, Claude scratch held 18.70 GiB and 11 `antiphon-<8hex>-*` children held 20.27 GiB. Zero children matched the four new historical clone expressions. Succeeded task results and matching paths included Debug `1f38be41` (21 December 22:33, `/tmp/antiphon-1f38be41-master`, 15.20 GiB) and Review `36404b5a` (17 December 19:37, `/tmp/antiphon-36404b5a-s1-MMedzmA0`, 2.07 GiB). Across temp, 52.57 GiB lay in children whose newest regular file was at least 48 hours old. Age alone says nothing about ownership or holders.

**Evidence coverage.** Only 25 of 119 immediate children in the five roots matched the runner's task-name expression. The other 94 accounted for 557,273,088 B. Debug alone included 708,190,208 B under `node_modules`. In `retained`, 630 task-shaped children (5.62 GiB) had no regular file newer than seven days. Task `09d46cb1` reports multiple packs under its retained root (13 December). It measured 1,088,053,248 allocated bytes, 7,934 files and 1,059,018,618 logical bytes. Only 6,091,651 logical bytes matched the slot copier's generation/report paths. A per-copy or per-pack limit cannot bound this tree.

**CARD-2269 reproduction.** Master includes the census at `62a5e1ca0ee6c246b021fbf782214f00595e6c59`. `scripts/antiphon disk-census --root /work --temp /tmp` without proof at 00:47:27 returned exit 1, `complete=false`, **zero stdout bytes**. Diagnostics counted 851 keep, 111 owner unproven, 11 too young, 3 symlink, 1 non-directory, 9 unclassified and 4 individually eligible. The helper executable exists. The 52,667 direct temp children exceed 10,000 before name filtering. Unclassified names independently prevent completion. No usable deletion list resulted. See `scripts/lib/Antiphon.Scripts/DiskCensus.cs:59-63,97-102,121-127,157-175,260-277` and `DiskCensusCommand.cs:101-118`. This is a read-only classifier with a different population from the scheduled sweep.

## Which guards apply

Source references throughout use `origin/master` at `8c1b984d9ce5fb26b9ef8c108764f09be3e30de2` unless marked live. The assigned source at `2a799bef58352d3980296b25bbca85f85482a80f` has the same census code. `GET /api/version` and `GET /api/session-runners/server2/status` both reported **`f7201d37f7ac3a994164026e3bc4c2aa92e5abd0`** at 00:41:51. The runner was available and dispatch eligible. Live environment values for the runner were slots enabled, scheduled execution false and pool budget 200 GiB. Server-side overrides and actual last scheduled sweep mode remain unverified.

| Category | Bound on master | What can still grow |
|---|---|---|
| Checkpoint packs | Defaults of 25 MiB/file, 256 MiB/pack, 100,000 entries, content restrictions on outputs, dependencies and checkouts. `tools/Antiphon.Checkpoints/Evidence/EvidenceContentPolicy.cs:14-35,67-121`, `Execution/RowRunner.cs:505-519`, `CheckpointApp.cs:449` in that project. | The pack check occurs after output exists. Rejected files remain. No aggregate per-task limit across packs or arbitrary scratch. `docs/testing-and-build.md:871-894`. |
| Task evidence and retained copies | Five roots, exact task names and 32-hex retained IDs. Terminal owner, newest file, exemption, content and holder gates. Recognized heavy children wait 24 h and receipts at least 168 h. Slot release separately limits selected report copies to 25 MiB/file and 256 MiB/task, with truncation notice. | No volume cap. Debug, other names and slot-local copies fall outside those five roots. `src/Antiphon.SessionRunner/RunnerEvidenceRetention.cs:19-28,79-92,138-176,219-237`, `PhoneHomeWorkspaceSlotSettings.cs:45-48`, `RunnerWorkspaceSlotPool.cs:1386-1432`. |
| Temp and legacy mirrors | Retention runs every 30 min for server2 by default. Legacy finished `task-<8hex>` mirrors wait 12 h, max 25/tick. Both mirror and temp execution flags default false. Temp/evidence preview has 128 entries and 12 GiB per pass, raised to 200 and 20 GiB in emergency. | Pass limits govern possible removal. Emergency does not flip Execute. Legacy retention excludes slots. `server/appsettings.json:257-281`, `docker-compose.server2-server.yml:111-112`, `server/Application/Services/RunnerWorktreeRetentionService.cs:342-369,603-610,619-661`, `docs/docker-stack.md:1361-1382`. |
| Temp names | Registered families only. Default inventory ceiling 1 GiB. The four historical forms require 48 h of age, allow a 20 GiB inventory, and require live-owner information. Claude scratch is disabled. | The current `-master` example lacks the required dot and six-character suffix. The `-s1-` example is also outside those families. `src/Antiphon.SessionRunner/RunnerTempSweep.cs:29-36,129-154,607-624`. |
| Warm slots and quarantines | Warm reset keeps native outputs. New leases stop above 100 open quarantines or, with any open, below max(20 GiB, 10%) = 90.15 GiB here. Overflow creation also checks the floor plus twice a 3 GiB estimate and projected pool bytes against the budget. | Free/base slots and subsequent writes bypass the overflow budget. Automatic verified quarantine release is independent of scheduled cold resets. No hard byte cap. `src/Antiphon.SessionRunner.Contracts/WorkspaceSlotContracts.cs:131-154`, `src/Antiphon.SessionRunner/RunnerWorkspaceSlotPool.cs:281-335,403-414,1808-1824`, `PhoneHomeWorkspaceSlotSettings.cs:20-34`, `docs/docker-stack.md:1245-1255`. |
| Docker and state | Cache checks during deployment at 10 GiB packages, 256 MiB scratch, 4 GiB npm, 80% warning, 20 GiB backing floor. Runner file log rolls at 50 MiB, 14 files/14 days. | No continuous volume quota in runner Compose. Temp retirement and optional main recycle are guarded operations. The state volume, other logs, nested Docker and unrelated workloads lack an aggregate limit here. `scripts/c590-remote.sh:2862-2880`, `src/Antiphon.SessionRunner/Program.cs:29-43`, `docker-compose.server2-runner.yml:214-227`, `docs/docker-stack.md:418-420,443-467`. |

### Disk watch and admission

- Linux samples now arrive. The `GET /api/hosts/stats` sample for 00:49:52 reported server2 live, 5 in flight, 0 held and **176,072,798,208 / 968,012,517,376 B available** on each of `/work`, `/state`, `/tmp` and `/`. This is one pool. The runner sends host stats (`45525060d8c1f906388394f474447665e7ee33d4`), and the server records the current connection's sample (`277440a2c5bc256206d3a5296a63ba35238370c1`). See `src/Antiphon.SessionRunner/PhoneHomeConnectionService.cs:501-509` and `server/Infrastructure/Agents/SessionRunner/PhoneHomeRunnerDirectory.cs:1159-1168`.
- The configured watch covers work, root and temp. The percentage uses available bytes, giving 81.81% used. Warn at ≥85% used (135.23 GiB free here) or <60 GiB, emergency/error <40 GiB, hold new runner dispatch before claim/preparation <20 GiB. A previous low reading can keep a hold past the 15 min freshness window. The disk check alone cannot establish a hold without a reading. Running writers continue. No corresponding disk floor was found in the checkpoint or build-slot admission path. See `server/appsettings.json:199-212`, `server/Application/Services/WorkspaceDiskPressure.cs:97-140`, `AttentionService.Alarms.cs:124-180,218-227`, `AgentTaskDispatcher.cs:1129-1145,1536-1539,1581-1582`, `src/Antiphon.SessionRunner/BuildSlotBroker.cs:95-128`.
- Master adds critical at ≥92% used or hold and persists alert crossings for replay (`04443887c8e21426e79cffa3352adcda2ec7566d`, `WorkspaceDiskPressure.cs:15,78-86`, `HostStatsPollService.cs:135-191`, `server/Infrastructure/Data/WorkspaceDiskAlertStore.cs:19-86`). **Live** `HostStatsPollService.cs:30-36,136-180` keeps pending alerts in memory and escalates to critical only on hold. Live `AgentTaskDispatcher.cs:1560-1561` already has the hold. Attention and subscribed Telegram delivery are separate from dispatch (`docs/docker-stack.md:1443-1448`). Attention GETs timed out. No threshold crossing or notification delivery was tested.
- Raw `GET /api/hosts/server2/load/history` for 22 December 00:42 to 23 December 00:42 returned 200, zero items, `complete=false`, `binding-unknown` (`server/Infrastructure/HostLoad/HostLoadHistoryService.cs:60-73`). Current heartbeats do not fill this gap.

## Postgres exposure and remaining uncertainty

The host daemon's named `antiphon-server2-postgres_pgdata` maps to `/var/lib/postgresql/data`. Compose specifies CPU, memory, shared memory, block I/O weight and a readiness probe. It declares no separate backing device, capacity quota or space reserved for Postgres (`docker-compose.server2-postgres.yml:22-49,59-61`). The host inspection in `docs/investigations/2026-11-24-server2-db-backup-verification.md:17-19` recorded that volume and a 4,845,394,967-byte database **before** the crash. The incident record establishes shared exposure then. None of the runner controls guarantees space for WAL or database writes now.

At 00:47:51, `GET /api/diagnostics/db-rate?minutes=60` returned `available=true`, 60 samples and zero gaps from 23:48:08 to 00:47:08, last 239.07 queries/s. The five-minute read at 00:42:12 reported 4.85 commits/s. See `docs/logs.md:48-56`. The API origin served HTML for `/health`, so its HTTP 200 supplies no database evidence. Throughput proves activity only.

The only Docker context here was `default` on the nested daemon. Exact filters found zero production containers and zero production volumes. No production SQL connection or host filesystem view was available. Current PGDATA size, WAL growth, live device isolation, restarts, recovery status and integrity remain unverified. A host-side read-only sample pair would resolve size and placement — outer `docker system df -v`, volume mountpoint plus `findmnt` and `df -B1`, PGDATA and `pg_wal` allocated bytes, `pg_database_size(current_database())`, `pg_is_in_recovery()`, `pg_postmaster_start_time()`, restart counters and relevant server logs. A database integrity conclusion would require separate evidence.

## Not done, noted

Ranked by measured recurrence and impact — 1. Bound secondary Review checkouts in slots, preserving custody. 2. Cover unmatched scratch and aggregate task evidence in CARD-2269, keeping execution off. 3. Protect Postgres headroom independently of task admission.
