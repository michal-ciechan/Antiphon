# Production PostgreSQL backup recovery, 2026-12-07

## Failure and repair

Windmill workspace `mc` ran both jobs on the desktop worker. All ten failures from December 3 through 7 exited 1 with `'powershell' is not recognized as an internal or external command, operable program or batch file.` The logs stop at this error immediately after SSH connects. The command that failed was `powershell -NoProfile -ExecutionPolicy Bypass -File C:\Users\lndco\antiphon-snapshot-runner\invoke-postgres-snapshot.ps1` (or `invoke-postgres-snapshot-stale.ps1`). The failing script hashes matched the last successful runs. The December 2 successes included `telegram=0` and `JOB STATUS fresh`, respectively.

| Start date (UTC) | 07:50 backup status and seconds | 08:00 stale-check status and seconds |
|---|---:|---:|
| Nov 28 | success, 592.593 | success, 0.955 |
| Nov 29 | success, 544.448 | success, 0.925 |
| Nov 30 | success, 999.099 | success, 0.897 |
| Dec 1 | success, 590.431 | success, 1.121 |
| Dec 2 | success, 430.660 | success, 0.601 |
| Dec 3 | failure, 0.696 | failure, 0.301 |
| Dec 4 | failure, 0.359 | failure, 0.333 |
| Dec 5 | failure, 0.318 | failure, 0.231 |
| Dec 6 | failure, 0.742 | failure, 0.225 |
| Dec 7 | failure, 0.439 | failure, 0.315 |

Last successes were `01a2309d-ffae-c8cf-54e1-efe550744107` and `01a2309e-93c1-c532-e615-626e440ea98d`. The first failures were `01a235c1-eb47-9d55-3f55-7480997ac5d0` at 07:50:00.029 UTC and `01a235c4-d183-792d-c40a-25b61221d6ef` at 08:00:00.982 UTC.

The SSH session inherited a 17,776-character `PATH`, exceeding `cmd.exe`'s 8,191-character limit. The persistent user part was 16,674 characters, including 81 clean checkpoint SDK tool paths and 42 other temporary .NET tool paths. Excluding both groups in memory gives 1,251 user-path characters. The failing SSH command reproduced exit 1. An absolute Windows PowerShell command with the 1,101-character machine `PATH` resolved `powershell.exe` in child `cmd.exe`, exited 0, and passed through a child exit of 7 in a separate probe. Both wrappers parsed with `bash -n`. The trusted Docker context returned server2 Engine 24.0.2 from the repaired bridge. Checkpoint commit `e95fc43857411b2411f12e02f527d3d44bdc8ce6` already prevents its clean SDK runs from adding more entries on master. The registry's existing entries predate this repair.

Deployed the two wrapper definitions at `d74e908812b81375f52e419d47153ff3197e8cf1`. They invoke Windows PowerShell by absolute path and set a process-local machine `PATH` before calling the existing Windows launchers. Windmill readback matched both definitions, and the December 8 queue contains the new versions `267568ca73da27e9` at 07:50 UTC and `3a87daaad4632b11` at 08:00 UTC. Both schedules remain enabled in Europe/London. The deployed SSH key, Windows PATH registry values, and PostgreSQL service were left in place. Temporary Windmill credentials were revoked and checked absent.

## Backup and restore

Before the run, Windows C: had 39.39 GB free and server2's Docker filesystem had at least 457.7 GB free. Read-only PostgreSQL measurements showed 7,098,006,551 database bytes and 4,619,665,408 bytes for `TranscriptEntries`. December 2's 1,069,525,124-byte dump and recent daily growth suggested a roughly 1.2 GB archive. Capacity covered two sequential archives, their local staging and OneDrive copies, and a roughly 7 GB scratch cluster plus WAL. The November 30 reference timings were 33 minutes for dump and copy and 14 minutes for restore. OneDrive tenant quota was unavailable.

The sanctioned online snapshot from the serving checkout at `5c0883bf203d122fdc7d4556e79087af2a683669` started at `2026-12-07 08:53:01 UTC`. The successful status was written at 09:07:50 UTC and recorded 833 seconds, server2 PostgreSQL 16.14, 153 tables and `oneDrive=ok`. The tool used a single `pg_dump` and ran its archive-list verification. Both files independently measured **1,097,157,270 bytes** and SHA-256 **`abdeb6078ff421c4f59bebc84bc6cc2c2e73accee18743e366be6fab013ae3e1`**. The OneDrive directory reported the same `System.StorageProviderState=2` as the previously synced copy. The new archive is 27,632,146 bytes (2.58%) larger than the December 2 archive, within the existing rehearsal disk budget.

- Clone rehearsal input for task `019b45d2` is `C:\Users\lndco\antiphon-backups\antiphon-20261207T085301Z.dump`.
- Its matching OneDrive copy is `C:\Users\lndco\OneDrive\Backups\antiphon-postgres\antiphon-20261207T085301Z.dump`.
- The `--plain --restore-drill` command restored that archive with `pg_restore --exit-on-error` in 585 seconds. It counted **153 public tables** in `antiphon_drill_c5aeb942` and exited 0. The tool created its own network-isolated container and volume and removed both after the drill.

Read-only `pg_stat_statements` observations averaged **7.19 ms/call** before the first dump (cumulative statistics since November 28), **16.09 ms/call** over the first dump and copy interval (145,158 calls), and **11.35 ms/call** over a 27-second sample after the manual backup (5,016 calls). These are aggregate means across different observation windows and query mixes. Production PostgreSQL was healthy with 11 idle client sessions in the final sample.

The manual Windmill backup `01a24fcc-fa4c-8b20-3c8d-d6f4962a552e` passed in **605.199 seconds** and reported `telegram=0`. It wrote `antiphon-20261207T091927Z.dump` with **1,097,295,535 bytes**, 153 tables, checksum prefix `f2bdb6082eaf` and `oneDrive=ok`. The stale check `01a24fd6-a91a-64a7-b821-edc1a0759303` passed in **0.780 seconds** with `JOB STATUS fresh`. Both backup invocations used their normal single-dump settings and temporarily higher retention limits to keep all previous archives. The deployed manual launcher was restored to its pre-run SHA-256 `f3e436b8cbe2189424029b0c3ab5cd38ad5b4976b08225dd88d228a2eedaa753` after the job.

## Archive inventory

Local `C:\Users\lndco\antiphon-backups` and OneDrive `C:\Users\lndco\OneDrive\Backups\antiphon-postgres`.

| Archive | Bytes | OneDrive copy |
|---|---:|---|
| `antiphon-20261116T075001Z.dump` | 689,054,947 | |
| `antiphon-20261117T075002Z.dump` | 708,090,331 | |
| `antiphon-20261118T075002Z.dump` | 728,483,286 | |
| `antiphon-server2-20261118T175127Z.dump` | 736,469,405 | |
| `antiphon-20261124T090703Z.dump` | 905,456,635 | |
| `antiphon-20261124T193429Z.dump` | 916,334,606 | |
| `desktop-leftover-20261124.dump` | 735,276,428 | |
| `antiphon-20261125T075004Z.dump` | 928,276,015 | |
| `antiphon-20261126T075008Z.dump` | 959,055,242 | |
| `antiphon-20261127T075004Z.dump` | 986,302,617 | yes |
| `antiphon-20261128T075011Z.dump` | 1,012,636,440 | yes |
| `antiphon-20261129T075006Z.dump` | 1,025,022,075 | yes |
| `antiphon-20261130T075004Z.dump` | 1,035,397,972 | yes |
| `antiphon-20261130T075014Z.dump` | 1,035,402,216 | yes |
| `antiphon-20261201T075004Z.dump` | 1,054,021,433 | yes |
| `antiphon-20261202T075004Z.dump` | 1,069,525,124 | yes |
| `antiphon-20261207T085301Z.dump` | 1,097,157,270 | yes |
| `antiphon-20261207T091927Z.dump` | 1,097,295,535 | yes |

All 16 prior local archives and seven prior OneDrive copies were verified by name and size after the run. The inventory now contains 18 local files totaling 16,719,257,577 bytes and nine OneDrive files totaling 9,412,760,682 bytes. Windows C: ended with 34,933,129,216 free bytes.

## Alerting

Both Telegram sends run inside the desktop scripts and can be bypassed by the same launch error. The two schedules had no `on_failure` handler, workspace `mc` had no error handler, and Windmill's critical-error channel list was empty. Windmill job history was the only observed failure record. Configure a server2-side failure handler for both schedules to send a Telegram message with the job path and ID through `u/lndcobra/telegram_notify`. This covers executed-job failures before desktop PowerShell starts. A separately scheduled server2 freshness check would also catch a desktop job that stays queued without executing. No alert configuration changed.

--- next stage ---
next: none
handoff: Give clone rehearsal task 019b45d2 the 08:53:01 UTC archive that passed the full isolated restore.
artifact: docs/investigations/2026-12-07-backup-failure-since-12-03.md
