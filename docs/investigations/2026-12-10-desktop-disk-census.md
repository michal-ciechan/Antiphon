# Desktop disk census, 2026-12-10

Task d49acaac (Custom, read-only). Measured 2026-12-10 08:07-08:13Z on the desktop. Nothing outside the task worktree was modified. Sizes are file lengths in GB of 2^30 bytes (GiB). The main checkout is 74.1e9 bytes, which is 69.0 GiB.

## Method

A single PowerShell script (`.antiphon/census/census.ps1` in the task worktree, gitignored) ran under `scripts/antiphon build-slot --label disk-census` and wrote CSV output to that directory. It sums file lengths with `DirectoryInfo.EnumerateFiles` (the FileInfo form of `Directory.EnumerateFiles`), with `EnumerationOptions.AttributesToSkip = ReparsePoint` and `IgnoreInaccessible`, so junctions and symlinks are neither counted nor followed. No reparse points were found at the walked levels. It walked:

- `C:\src\Antiphon` at depth 2: each child, and each of that child's children summed recursively.
- Each child of `C:\Antiphon\worktrees`, one recursive size per child.
- Each top-level child of `C:\Antiphon`.

A second pass of the same script (`-Extra`) went one level deeper into the four largest unexplained roots: `C:\Antiphon\releases`, `C:\src\Antiphon\.git\antiphon`, `C:\src\Antiphon\.antiphon` and `C:\src\Antiphon\tests\Antiphon.Tests`. The main pass took 257 s and the extra pass 40 s. Task status comes from `scripts/antiphon delegate status <id>` and `GET /api/agent-tasks/<id>`, both queried at about 08:08Z. Registration comes from `git worktree list --porcelain` in each worktree's owning repository, which is read from the worktree's `.git` file (`C:\src\Antiphon`, `C:\src\markdown-package`, `C:\src\torquay-leander`). The 48-hour cutoff is 2026-12-08T08:10Z.

## Headline

- `C:\src\Antiphon` totals **69.01 GB** (354,431 files). About 57 GB had been unaccounted for. Nearly all of it is **`.git\antiphon\land-verify\v1` at 40.77 GB**: the land verifier's persistent warm build outputs (`server/Application/Services/LandVerificationArtifacts.cs`, root `<common>/antiphon/land-verify/v1/<sha256(toolchain)>/<generation>`). It holds three generations: `d62cbf9e…` is `current` and state `ready` (19.1 GB, 2026-12-10 08:02Z), `2967c738…` is `quarantined` (19.1 GB, 2026-12-10 06:08Z) and `426c6205…` is `building` (3.6 GB, 2026-11-18 12:44Z, a stale generation from a killed build). The code keeps 2 set-aside generations and prunes the rest itself. Each warm generation is about 19 GB, so one quarantine roughly doubles the footprint. This sits under `.git` and is owned by the land path, so it is **not** a manual cleanup candidate. It is an input for a follow-up card on generation size and quarantine retention.
- The rest of the main checkout: `.antiphon` 12.74 GB (`rolling-server2` alone is 8.61 GB in 389 rollout run directories), `tests` 9.47 GB (build outputs, mostly `tests\Antiphon.Tests\bin-compaction` at 4.21 GB), `server` 1.93 GB, `.git\objects` 1.06 GB.
- `C:\Antiphon\worktrees` totals **104.08 GB** in 224 directories (3,077,502 files). 153 of them belong to tasks that ran on server2 or server2-temp. Each is a full desktop source checkout of about 0.25 GB and 14k files, 38.4 GB in all. The desktop worktree is created and left behind even though the work ran on Linux. All 206 identified tasks show `Publication: Unconfirmed; cleanup: NotStarted`, so desktop worktree cleanup is not running for settled tasks.
- `C:\Antiphon\releases` is **85.73 GB**: three rc qualification checkouts of about 19.5 GB each (`checkout-9d694af1` is the live rc27 run; `checkout-2dc8cd09` is rc25 and `checkout-7314ab9f` is rc26, both finished 2026-12-09 and so younger than 48 h), plus `candidates` at 26.98 GB of per-rc evidence (46 rc lines). `ReleaseGateCredit` reads that evidence.

Worktree totals by class:

| Class | Dirs | GB |
|---|---:|---:|
| Finished task, completed and last written more than 48 h ago, no live task | 13 | 17.98 |
| Live (Dispatched, Queued, Blocked, running session) or owned by a live task | 15 | 24.10 |
| Finished, but younger than 48 h | 182 | 60.02 |
| Set-aside `.card-task-*.removing-*` trees owned by the guarded removal path | 10 | 1.66 |
| Unidentified (no task id) | 4 | 0.32 |

Of the 60.02 GB that is finished but younger than 48 h, tasks completed on 2026-12-08 account for 9.37 GB and turn 48 h old during 2026-12-10. Tasks completed on 2026-12-09 account for 40.87 GB and become eligible on 2026-12-11; the largest is `card-task-aa1e3e1a` at 10.25 GB. Tasks completed on 2026-12-10 account for 9.78 GB.

## 1. The 25 largest directories under C:\src\Antiphon

Depth-2 rows, with sizes summed recursively.

| # | Path | GB | Files | Dir last write | Newest file | Written by |
|---:|---|---:|---:|---|---|---|
| 1 | `C:\src\Antiphon\.git\antiphon` | 41.38 | 72,135 | 2026-12-10T08:02Z | 2026-12-10T08:02Z | Antiphon server: land verification, set-aside records, child journals |
| 2 | `C:\src\Antiphon\.antiphon\rolling-server2` | 8.61 | 8,195 | 2026-12-07T12:38Z | 2026-12-07T12:38Z | Server2RollingDeploy / RetireRunnerVolumes evidence (scripts/lib/Antiphon.Nightly), one dir per rollout run id c727* |
| 3 | `C:\src\Antiphon\tests\Antiphon.Tests` | 4.62 | 9,487 | 2026-12-09T23:25Z | 2026-12-10T06:03Z | build outputs (bin-compaction custom output plus bin/obj), last built 2026-12-09 23:25-23:53Z |
| 4 | `C:\src\Antiphon\.antiphon\retirement-tooling` | 1.11 | 21,637 | 2026-11-16T12:43Z | 2026-11-16T12:50Z | runner-volume retirement tooling builds (2026-11-16) |
| 5 | `C:\src\Antiphon\.git\objects` | 1.06 | 92,267 | 2026-10-30T10:12Z | 2026-12-10T08:05Z | git objects (packs + loose) |
| 6 | `C:\src\Antiphon\.antiphon\deliverables` | 0.89 | 15,223 | 2026-12-10T07:40Z | 2026-12-10T07:45Z | runtime-owned delegate deliverables store |
| 7 | `C:\src\Antiphon\tests\Antiphon.LiveClaude.Tests` | 0.81 | 763 | 2026-12-09T23:25Z | 2026-12-09T23:48Z | build outputs (bin-compaction custom output plus bin/obj), last built 2026-12-09 23:25-23:53Z |
| 8 | `C:\src\Antiphon\server\bin` | 0.80 | 725 | 2026-06-12T18:51Z | 2026-12-10T06:07Z | server default build output (AppHost restart build, live) |
| 9 | `C:\src\Antiphon\tests\Antiphon.DockerStack.Fixture` | 0.76 | 849 | 2026-12-09T23:28Z | 2026-12-09T23:48Z | build outputs (bin-compaction custom output plus bin/obj), last built 2026-12-09 23:25-23:53Z |
| 10 | `C:\src\Antiphon\server\bin-compaction` | 0.75 | 558 | 2026-12-09T23:48Z | 2026-12-09T23:48Z | build outputs (bin-compaction custom output plus bin/obj), last built 2026-12-09 23:25-23:53Z |
| 11 | `C:\src\Antiphon\tests\Antiphon.HostLoad.Probe` | 0.75 | 557 | 2026-12-09T23:25Z | 2026-12-09T23:48Z | build outputs (bin-compaction custom output plus bin/obj), last built 2026-12-09 23:25-23:53Z |
| 12 | `C:\src\Antiphon\tests\Antiphon.ChannelOutbound.Probe` | 0.75 | 512 | 2026-12-09T23:25Z | 2026-12-09T23:48Z | build outputs (bin-compaction custom output plus bin/obj), last built 2026-12-09 23:25-23:53Z |
| 13 | `C:\src\Antiphon\client\node_modules` | 0.54 | 33,193 | 2026-12-07T11:28Z | 2026-12-10T06:07Z | npm install |
| 14 | `C:\src\Antiphon\.antiphon\server2-rescue-20261016` | 0.47 | 127 | 2026-10-17T06:28Z | 2026-10-17T08:21Z | gitignored evidence or scratch from past tasks |
| 15 | `C:\src\Antiphon\tests\Antiphon.E2E` | 0.45 | 1,722 | 2026-12-07T11:27Z | 2026-12-07T11:27Z | test project: bin/obj build outputs |
| 16 | `C:\src\Antiphon\.antiphon\investigations` | 0.42 | 16,816 | 2026-10-19T17:04Z | 2026-10-19T17:12Z | gitignored evidence or scratch from past tasks |
| 17 | `C:\src\Antiphon\.git\worktrees` | 0.34 | 1,227 | 2026-12-10T08:05Z | 2026-12-10T08:06Z | git worktree admin dirs |
| 18 | `C:\src\Antiphon\tests\Antiphon.Tests.Checkpoints` | 0.32 | 914 | 2026-12-09T23:26Z | 2026-12-09T23:47Z | test project: bin/obj build outputs |
| 19 | `C:\src\Antiphon\server\logs` | 0.30 | 6 | 2026-12-10T00:00Z | 2026-12-10T08:01Z | server Serilog files (live) |
| 20 | `C:\src\Antiphon\tests\Antiphon.Server.Persistence.Tests` | 0.20 | 614 | 2026-12-09T23:26Z | 2026-12-09T23:52Z | test project: bin/obj build outputs |
| 21 | `C:\src\Antiphon\src\Antiphon.SessionRunner` | 0.14 | 494 | 2026-12-09T23:26Z | 2026-12-09T23:47Z | project bin/obj build outputs |
| 22 | `C:\src\Antiphon\bin-launcher\antiphon-scripts` | 0.11 | 383 | 2026-12-08T00:00Z | 2026-12-08T00:00Z | scripts/antiphon CLI launcher builds |
| 23 | `C:\src\Antiphon\tests\Antiphon.Messaging.Tests` | 0.11 | 293 | 2026-12-07T11:27Z | 2026-12-07T11:27Z | test project: bin/obj build outputs |
| 24 | `C:\src\Antiphon\tests\Antiphon.Agents.Pty.Tests` | 0.11 | 682 | 2026-12-07T11:27Z | 2026-12-07T11:27Z | test project: bin/obj build outputs |
| 25 | `C:\src\Antiphon\.antiphon\review-927ba091` | 0.11 | 350 | 2026-09-15T20:14Z | 2026-09-15T20:14Z | gitignored evidence or scratch from past tasks |

Depth-1 children over 50 MB:

| Path | GB | Dir last write | Newest file |
|---|---:|---|---|
| `C:\src\Antiphon\.git` | 42.80 | 2026-12-10T08:06Z | 2026-12-10T08:06Z |
| `C:\src\Antiphon\.antiphon` | 12.74 | 2026-12-10T07:30Z | 2026-12-10T08:02Z |
| `C:\src\Antiphon\tests` | 9.47 | 2026-12-07T23:59Z | 2026-12-10T06:03Z |
| `C:\src\Antiphon\server` | 1.93 | 2026-12-09T23:25Z | 2026-12-10T08:01Z |
| `C:\src\Antiphon\src` | 0.78 | 2026-12-07T11:27Z | 2026-12-10T06:06Z |
| `C:\src\Antiphon\client` | 0.56 | 2026-12-07T11:27Z | 2026-12-10T06:07Z |
| `C:\src\Antiphon\bin-launcher` | 0.20 | 2026-12-07T11:11Z | 2026-12-08T00:00Z |
| `C:\src\Antiphon\tools` | 0.12 | 2026-11-03T07:47Z | 2026-12-09T23:46Z |
| `C:\src\Antiphon\logs` | 0.11 | 2026-12-10T08:06Z | 2026-12-10T08:06Z |
| `C:\src\Antiphon\docs` | 0.07 | 2026-12-07T23:59Z | 2026-12-07T23:59Z |
| `C:\src\Antiphon\scripts` | 0.07 | 2026-12-07T11:27Z | 2026-12-09T23:26Z |
| `C:\src\Antiphon\samples` | 0.06 | 2026-08-23T17:48Z | 2026-10-13T19:42Z |
| `C:\src\Antiphon\backups` | 0.06 | 2026-09-02T09:53Z | 2026-09-02T09:53Z |

Deeper breakdown from the extra pass:

| Path | GB | Files | Dir last write | Newest file |
|---|---:|---:|---|---|
| `C:\src\Antiphon\.git\antiphon\land-verify` | 40.77 | 63,288 | 2026-10-20T19:42Z | 2026-12-10T08:02Z |
| `C:\src\Antiphon\.git\antiphon\evidence` | 0.36 | 1,214 | 2026-09-15T08:11Z | 2026-09-15T08:36Z |
| `C:\src\Antiphon\.git\antiphon\review` | 0.20 | 7,094 | 2026-09-25T10:01Z | 2026-09-25T11:54Z |
| `C:\src\Antiphon\.git\antiphon\verification` | 0.04 | 446 | 2026-09-21T12:39Z | 2026-09-21T12:58Z |
| `C:\src\Antiphon\.antiphon\rolling-server2` | 8.61 | 8,195 | 2026-12-07T12:38Z | 2026-12-07T12:38Z |
| `C:\src\Antiphon\.antiphon\retirement-tooling` | 1.11 | 21,637 | 2026-11-16T12:43Z | 2026-11-16T12:50Z |
| `C:\src\Antiphon\.antiphon\deliverables` | 0.89 | 15,223 | 2026-12-10T07:45Z | 2026-12-10T07:45Z |
| `C:\src\Antiphon\.antiphon\server2-rescue-20261016` | 0.47 | 127 | 2026-10-17T06:28Z | 2026-10-17T08:21Z |
| `C:\src\Antiphon\.antiphon\investigations` | 0.42 | 16,816 | 2026-10-19T17:04Z | 2026-10-19T17:12Z |
| `C:\src\Antiphon\.antiphon\review-927ba091` | 0.11 | 350 | 2026-09-15T20:14Z | 2026-09-15T20:14Z |
| `C:\src\Antiphon\.antiphon\review-f4617673` | 0.10 | 311 | 2026-09-15T18:36Z | 2026-09-15T18:36Z |
| `C:\src\Antiphon\.antiphon\c481r5-evidence` | 0.10 | 321 | 2026-09-15T22:07Z | 2026-09-15T22:07Z |
| `C:\src\Antiphon\.antiphon\c96105a77-windows` | 0.05 | 189 | 2026-11-30T03:22Z | 2026-11-30T03:22Z |
| `C:\src\Antiphon\.antiphon\task-4692ec26-evidence` | 0.04 | 800 | 2026-09-08T22:25Z | 2026-09-08T22:25Z |
| `C:\src\Antiphon\tests\Antiphon.Tests\bin-compaction` | 4.21 | 5,484 | 2026-12-09T23:50Z | 2026-12-09T23:53Z |
| `C:\src\Antiphon\tests\Antiphon.Tests\bin` | 0.24 | 1,217 | 2026-06-12T18:51Z | 2026-07-16T20:56Z |
| `C:\src\Antiphon\tests\Antiphon.Tests\obj` | 0.12 | 48 | 2026-12-09T23:25Z | 2026-12-09T23:50Z |

Build outputs: `tests\Antiphon.Tests\bin-compaction` (4.21 GB), `server\bin-compaction` (0.75 GB) and the sibling test and probe project folders (`LiveClaude.Tests`, `DockerStack.Fixture`, `HostLoad.Probe` and `ChannelOutbound.Probe`, about 0.75-0.81 GB each) were all last written 2026-12-09 23:25-23:53Z, so they are live. No writer for `bin-compaction` was found in the source at `bdf56a11`. `tests\Antiphon.Tests\bin` (0.24 GB, newest file 2026-07-16) is a stale default output. No `publish` or `TestResults` directory over 20 MB exists at these depths. Other `bin-*` directories: `bin-launcher` (0.20 GB, CLI launcher builds, newest 2026-12-08 00:00Z).

## 2. C:\Antiphon top level

| Path | GB | Files | Dir last write | Newest file |
|---|---:|---:|---|---|
| `C:\Antiphon\worktrees` (section 3) | 104.08 | 3,077,502 | 2026-12-10T08:05Z | 2026-12-10T08:09Z |
| `C:\Antiphon\releases` | 85.73 | 630,295 | 2026-12-10T02:21Z | 2026-12-10T04:18Z |
| `C:\Antiphon\nightly` | 1.71 | 39,797 | 2026-09-04T16:56Z | 2026-09-04T16:56Z |
| `C:\Antiphon\evidence` | 1.22 | 12,443 | 2026-12-07T09:43Z | 2026-12-07T10:34Z |
| `C:\Antiphon\traces` | 0.61 | 38 | 2026-11-14T00:40Z | 2026-11-14T00:51Z |
| `C:\Antiphon\repair-evidence` | 0.15 | 306 | 2026-11-29T21:44Z | 2026-11-29T23:29Z |
| `C:\Antiphon\code-evidence` | 0.08 | 90 | 2026-11-30T07:33Z | 2026-11-30T08:57Z |
| `C:\Antiphon\checkpoints` | 0.04 | 3,132 | 2026-10-14T06:26Z | 2026-09-23T02:25Z |
| `C:\Antiphon\cleanup` | 0.00 | 2 | 2026-09-23T22:54Z | 2026-09-24T09:51Z |
| `C:\Antiphon\review-evidence` | 0.00 | 9 | 2026-11-27T23:39Z | 2026-11-27T23:39Z |
| `C:\Antiphon\.antiphon` | 0.00 | 0 | 2026-10-14T06:26Z |  |
| `C:\Antiphon\audit` | 0.00 | 0 | 2026-12-09T23:22Z |  |
| `C:\Antiphon\herdr-test` | 0.00 | 0 | 2026-08-24T05:35Z |  |
| `C:\Antiphon\herdr-test2` | 0.00 | 0 | 2026-08-24T05:38Z |  |
| `C:\Antiphon\merge-evidence` | 0.00 | 0 | 2026-10-14T06:26Z |  |
| `C:\Antiphon\review-artifacts` | 0.00 | 0 | 2026-10-14T06:26Z |  |
| `C:\Antiphon\scratch` | 0.00 | 0 | 2026-12-09T23:24Z |  |
| `C:\Antiphon\verification` | 0.00 | 0 | 2026-12-10T04:18Z |  |

`review-artifacts`, `merge-evidence`, `scratch`, `audit`, `verification`, `herdr-test` and `herdr-test2` are empty. `C:\Antiphon\releases` breakdown:

| Path | GB | Files | Dir last write | Newest file |
|---|---:|---:|---|---|
| `C:\Antiphon\releases\candidates` | 26.98 | 373,004 | 2026-12-09T17:38Z | 2026-12-10T04:18Z |
| `C:\Antiphon\releases\checkout-9d694af1` | 19.69 | 92,025 | 2026-12-10T03:25Z | 2026-12-10T04:12Z |
| `C:\Antiphon\releases\checkout-2dc8cd09` | 19.53 | 90,174 | 2026-12-09T10:49Z | 2026-12-09T14:08Z |
| `C:\Antiphon\releases\checkout-7314ab9f` | 19.43 | 74,652 | 2026-12-09T15:01Z | 2026-12-09T15:08Z |
| `C:\Antiphon\releases\task-7314ab9f` | 0.05 | 181 | 2026-12-09T15:09Z | 2026-12-09T15:13Z |
| `C:\Antiphon\releases\task-9d694af1` | 0.03 | 104 | 2026-12-10T04:18Z | 2026-12-10T04:18Z |
| `C:\Antiphon\releases\task-2dc8cd09` | 0.03 | 96 | 2026-12-09T14:34Z | 2026-12-09T14:34Z |
| `C:\Antiphon\releases\restart-plan-2dc8cd09-rc25` | 0.00 | 4 | 2026-12-09T08:36Z | 2026-12-09T08:36Z |
| `C:\Antiphon\releases\state-7314ab9f` | 0.00 | 2 | 2026-12-09T15:09Z | 2026-12-09T15:09Z |
| `C:\Antiphon\releases\state-9d694af1` | 0.00 | 2 | 2026-12-10T04:18Z | 2026-12-10T04:18Z |
| `C:\Antiphon\releases\state-2dc8cd09` | 0.00 | 3 | 2026-12-09T09:03Z | 2026-12-09T09:03Z |
| `C:\Antiphon\releases\restart-plan-7314ab9f-rc26` | 0.00 | 3 | 2026-12-09T14:35Z | 2026-12-09T14:35Z |
| `C:\Antiphon\releases\restart-plan-9d694af1-rc27` | 0.00 | 3 | 2026-12-09T17:01Z | 2026-12-09T17:01Z |
| `C:\Antiphon\releases\.antiphon-test-evidence` | 0.00 | 0 | 2026-12-09T23:13Z |  |

In each `checkout-*`, about 17.2 GB is `tests` (build outputs). The rc candidate evidence directories range from 0 to 1.63 GB each; the full list of 46 is in the CSV.

## 3. C:\Antiphon\worktrees

Sorted by size. Status is from the task API at about 08:08Z. Registered means the worktree is listed by `git worktree list` in its owning repository.

| Dir | GB | Files | Dir last write | Newest file | Task | Status | Completed | Runner | Repo | Registered | Class |
|---|---:|---:|---|---|---|---|---|---|---|---|---|
| `card-task-3e1e0da1` | 10.29 | 32,966 | 2026-12-09T01:19Z | 2026-12-09T02:24Z | 3e1e0da1 | Blocked | 2026-12-09T02:24 | desktop | Antiphon | yes | live |
| `card-task-aa1e3e1a` | 10.25 | 29,983 | 2026-12-08T23:58Z | 2026-12-09T00:19Z | aa1e3e1a | Succeeded | 2026-12-09T00:20 | desktop | Antiphon | yes | young/finished<48h |
| `.c2379-baseline-3e1e0da1` | 10.00 | 27,956 | 2026-12-09T02:10Z | 2026-12-09T02:21Z |  | (baseline of Blocked 3e1e0da1) |  |  | Antiphon | yes | live |
| `card-task-0726e42d` | 5.02 | 6,191 | 2026-10-05T22:42Z | 2026-10-05T23:23Z | 0726e42d | Canceled | 2026-10-10T09:59 | desktop | markdown-package | yes | finished>48h |
| `card-task-f9b2fba6` | 4.85 | 21,332 | 2026-12-08T07:08Z | 2026-12-08T07:21Z | f9b2fba6 | Succeeded | 2026-12-08T07:21 | desktop | Antiphon | yes | finished>48h |
| `card-task-e3922461` | 3.35 | 4,588 | 2026-10-05T20:14Z | 2026-10-05T20:50Z | e3922461 | Succeeded | 2026-10-05T20:51 | desktop | markdown-package | yes | finished>48h |
| `card-task-0bc4046e` | 1.87 | 19,096 | 2026-12-09T16:37Z | 2026-12-09T16:55Z | 0bc4046e | Canceled | 2026-12-09T16:58 | desktop | Antiphon | yes | young/finished<48h |
| `card-task-f72abf47` | 1.71 | 18,100 | 2026-12-09T00:26Z | 2026-12-09T00:43Z | f72abf47 | Succeeded | 2026-12-09T00:44 | desktop | Antiphon | yes | young/finished<48h |
| `card-task-a7b2b64a-rc` | 1.60 | 12,278 | 2026-10-23T22:28Z | 2026-10-23T22:48Z | a7b2b64a | Succeeded | 2026-10-23T22:54 | desktop | Antiphon | no | finished>48h |
| `card-task-a6fe70f2` | 1.47 | 4,634 | 2026-10-05T22:42Z | 2026-10-05T23:07Z | a6fe70f2 | Succeeded | 2026-10-05T23:08 | desktop | markdown-package | yes | finished>48h |
| `card-task-c490e425` | 1.21 | 43,893 | 2026-10-29T11:13Z | 2026-10-29T11:51Z | c490e425 | Succeeded | 2026-10-29T11:52 | desktop | Antiphon | no | finished>48h |
| `card-task-e46d262a` | 0.68 | 15,832 | 2026-12-09T02:45Z | 2026-12-09T03:02Z | e46d262a | Blocked | 2026-12-09T03:03 | desktop | Antiphon | yes | live |
| `card-task-a5524215` | 0.68 | 15,820 | 2026-12-09T02:30Z | 2026-12-09T02:37Z | a5524215 | Succeeded | 2026-12-09T02:39 | desktop | Antiphon | yes | young/finished<48h |
| `card-task-d49acaac` | 0.33 | 14,736 | 2026-12-10T08:06Z | 2026-12-10T08:09Z | d49acaac | Dispatched |  | desktop | Antiphon | yes | live |
| `card-task-4cc0cc10` | 0.32 | 14,494 | 2026-12-09T23:41Z | 2026-12-10T00:05Z | 4cc0cc10 | Succeeded | 2026-12-10T00:07 | desktop | Antiphon | yes | young/finished<48h |
| `card-task-3419bfd4` | 0.32 | 14,472 | 2026-12-09T17:37Z | 2026-12-09T17:38Z | 3419bfd4 | Succeeded | 2026-12-09T17:49 | desktop | Antiphon | yes | young/finished<48h |
| `card-task-99d1043f` | 0.32 | 14,464 | 2026-12-09T16:59Z | 2026-12-09T17:00Z | 99d1043f | Succeeded | 2026-12-09T18:24 | desktop | Antiphon | yes | young/finished<48h |
| `card-task-7314ab9f` | 0.32 | 14,448 | 2026-12-09T14:27Z | 2026-12-09T14:28Z | 7314ab9f | Succeeded | 2026-12-09T15:14 | desktop | Antiphon | yes | young/finished<48h |
| `card-task-2dc8cd09` | 0.32 | 14,404 | 2026-12-09T08:34Z | 2026-12-09T08:35Z | 2dc8cd09 | Succeeded | 2026-12-09T09:44 | desktop | Antiphon | yes | young/finished<48h |
| `card-task-bcea2303` | 0.32 | 14,390 | 2026-12-09T17:00Z | 2026-12-09T17:00Z | bcea2303 | Canceled | 2026-12-09T17:01 | desktop | Antiphon | yes | young/finished<48h |
| `card-task-f737ca44` | 0.32 | 14,387 | 2026-12-09T16:29Z | 2026-12-09T16:30Z | f737ca44 | Canceled | 2026-12-09T16:32 | desktop | Antiphon | yes | young/finished<48h |
| `card-task-b5954c9f` | 0.32 | 14,294 | 2026-12-08T09:00Z | 2026-12-08T09:17Z | b5954c9f | Succeeded | 2026-12-08T09:18 | desktop | Antiphon | yes | young/finished<48h |
| `card-task-7eed9df5` | 0.32 | 14,293 | 2026-12-08T09:00Z | 2026-12-08T09:01Z | 7eed9df5 | Succeeded | 2026-12-08T13:59 | desktop | Antiphon | yes | young/finished<48h |
| `card-task-9ecba343` | 0.32 | 14,293 | 2026-12-08T16:52Z | 2026-12-08T16:53Z | 9ecba343 | Succeeded | 2026-12-08T17:00 | desktop | Antiphon | yes | young/finished<48h |
| `card-task-86b1a003` | 0.31 | 14,067 | 2026-12-09T18:01Z | 2026-12-09T18:03Z | 86b1a003 | Succeeded | 2026-12-09T18:06 | desktop | Antiphon | yes | young/finished<48h |
| `land` | 0.26 | 14,796 | 2026-10-05T22:37Z | 2026-12-10T07:54Z |  | (land worktree root) |  |  |  | no | live |
| `card-task-d30ec95a` | 0.26 | 14,196 | 2026-12-10T07:13Z | 2026-12-10T07:13Z | d30ec95a | Succeeded | 2026-12-10T07:53 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-0ee32f9e` | 0.26 | 14,212 | 2026-12-10T07:47Z | 2026-12-10T07:47Z | 0ee32f9e | Failed | 2026-12-10T07:50 | desktop | Antiphon | yes | young/finished<48h |
| `card-task-93029717` | 0.26 | 14,212 | 2026-12-10T07:55Z | 2026-12-10T07:55Z | 93029717 | Succeeded | 2026-12-10T08:02 | desktop | Antiphon | yes | young/finished<48h |
| `card-task-c4a862c4` | 0.26 | 14,212 | 2026-12-10T07:51Z | 2026-12-10T07:51Z | c4a862c4 | Failed | 2026-12-10T07:54 | desktop | Antiphon | yes | young/finished<48h |
| `card-task-5174700b` | 0.26 | 14,208 | 2026-12-10T07:27Z | 2026-12-10T07:27Z | 5174700b | Queued |  | server2-temp | Antiphon | yes | live |
| `card-task-817b2d84` | 0.26 | 14,208 | 2026-12-10T07:09Z | 2026-12-10T07:26Z | 817b2d84 | Succeeded | 2026-12-10T07:26 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-89c607f1` | 0.26 | 14,208 | 2026-12-10T07:18Z | 2026-12-10T07:32Z | 89c607f1 | Succeeded | 2026-12-10T07:32 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-fea017d5` | 0.26 | 14,210 | 2026-12-10T07:44Z | 2026-12-10T07:44Z | fea017d5 | Queued |  | server2-temp | Antiphon | yes | live |
| `card-task-a921a5db` | 0.26 | 14,212 | 2026-12-10T07:32Z | 2026-12-10T07:38Z | a921a5db | Succeeded | 2026-12-10T07:40 | desktop | Antiphon | yes | young/finished<48h |
| `card-task-bbee02b0` | 0.26 | 14,208 | 2026-12-10T06:56Z | 2026-12-10T07:08Z | bbee02b0 | Succeeded | 2026-12-10T07:08 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-d6738f19` | 0.26 | 14,208 | 2026-12-10T07:18Z | 2026-12-10T08:06Z | d6738f19 | Succeeded | 2026-12-10T07:38 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-5f12aed8` | 0.26 | 14,207 | 2026-12-10T07:13Z | 2026-12-10T07:13Z | 5f12aed8 | Dispatched |  | server2-temp | Antiphon | yes | live |
| `card-task-aa554801` | 0.26 | 14,207 | 2026-12-10T06:53Z | 2026-12-10T07:12Z | aa554801 | Succeeded | 2026-12-10T07:12 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-63b58d9c` | 0.26 | 14,207 | 2026-12-10T07:31Z | 2026-12-10T07:31Z | 63b58d9c | Queued |  | server2-temp | Antiphon | yes | live |
| `card-task-92260c5b` | 0.26 | 14,207 | 2026-12-10T07:31Z | 2026-12-10T07:31Z | 92260c5b | Queued |  | server2-temp | Antiphon | yes | live |
| `card-task-6932e395` | 0.26 | 14,207 | 2026-12-10T06:39Z | 2026-12-10T06:52Z | 6932e395 | Succeeded | 2026-12-10T06:51 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-f9f235e2` | 0.26 | 14,206 | 2026-12-10T06:49Z | 2026-12-10T06:49Z | f9f235e2 | Succeeded | 2026-12-10T07:00 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-b97490a7` | 0.26 | 14,204 | 2026-12-10T06:35Z | 2026-12-10T06:35Z | b97490a7 | Succeeded | 2026-12-10T06:58 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-c3fcb7bb` | 0.26 | 14,204 | 2026-12-10T06:20Z | 2026-12-10T06:20Z | c3fcb7bb | Succeeded | 2026-12-10T06:31 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-f16a66d3` | 0.26 | 14,204 | 2026-12-10T06:36Z | 2026-12-10T06:36Z | f16a66d3 | Succeeded | 2026-12-10T06:18 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-1a3ddc72` | 0.26 | 14,204 | 2026-12-10T07:10Z | 2026-12-10T07:10Z | 1a3ddc72 | Succeeded | 2026-12-10T07:33 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-369a6e1a` | 0.26 | 14,203 | 2026-12-10T06:19Z | 2026-12-10T06:19Z | 369a6e1a | Succeeded | 2026-12-10T06:48 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-cd7c1286` | 0.26 | 14,203 | 2026-12-10T06:09Z | 2026-12-10T06:09Z | cd7c1286 | Succeeded | 2026-12-10T06:16 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-da500b4f` | 0.26 | 14,203 | 2026-12-10T05:59Z | 2026-12-10T05:59Z | da500b4f | Succeeded | 2026-12-10T06:13 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-77f40e4c` | 0.26 | 14,202 | 2026-12-10T07:46Z | 2026-12-10T07:46Z | 77f40e4c | Queued |  | server2-temp | Antiphon | yes | live |
| `card-task-b6eb5014` | 0.26 | 14,202 | 2026-12-10T06:16Z | 2026-12-10T07:44Z | b6eb5014 | Succeeded | 2026-12-10T07:44 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-ac50d241` | 0.26 | 14,201 | 2026-12-10T06:16Z | 2026-12-10T06:33Z | ac50d241 | Succeeded | 2026-12-10T06:33 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-656d9175` | 0.26 | 14,201 | 2026-12-10T00:44Z | 2026-12-10T01:04Z | 656d9175 | Succeeded | 2026-12-10T01:03 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-cce4b545` | 0.26 | 14,201 | 2026-12-10T05:56Z | 2026-12-10T05:56Z | cce4b545 | Succeeded | 2026-12-10T06:10 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-c0b84c75` | 0.26 | 14,200 | 2026-12-10T05:46Z | 2026-12-10T06:35Z | c0b84c75 | Succeeded | 2026-12-10T06:11 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-e38a1f68` | 0.26 | 14,200 | 2026-12-10T00:27Z | 2026-12-10T00:52Z | e38a1f68 | Succeeded | 2026-12-10T00:43 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-20d38194` | 0.26 | 14,200 | 2026-12-09T23:56Z | 2026-12-10T00:11Z | 20d38194 | Succeeded | 2026-12-10T00:13 | desktop | Antiphon | yes | young/finished<48h |
| `card-task-2fe9729c` | 0.26 | 14,199 | 2026-12-10T00:19Z | 2026-12-10T00:19Z | 2fe9729c | Succeeded | 2026-12-10T00:39 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-4cb9d96c` | 0.26 | 14,199 | 2026-12-10T00:09Z | 2026-12-10T00:09Z | 4cb9d96c | Succeeded | 2026-12-10T00:27 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-97d1e4c3` | 0.26 | 14,199 | 2026-12-10T00:08Z | 2026-12-10T00:08Z | 97d1e4c3 | Succeeded | 2026-12-10T00:16 | desktop | Antiphon | yes | young/finished<48h |
| `card-task-191d246b` | 0.26 | 14,185 | 2026-12-10T05:48Z | 2026-12-10T05:48Z | 191d246b | Succeeded | 2026-12-10T06:00 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-93562f88` | 0.26 | 14,184 | 2026-12-09T19:55Z | 2026-12-09T20:19Z | 93562f88 | Succeeded | 2026-12-09T20:10 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-8a774feb` | 0.26 | 14,184 | 2026-12-10T05:48Z | 2026-12-10T05:48Z | 8a774feb | Succeeded | 2026-12-10T06:40 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-214673ff` | 0.26 | 14,184 | 2026-12-09T19:28Z | 2026-12-09T19:42Z | 214673ff | Succeeded | 2026-12-09T19:41 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-e77398ac` | 0.26 | 14,184 | 2026-12-09T19:42Z | 2026-12-09T20:27Z | e77398ac | Succeeded | 2026-12-09T20:06 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-9a3eef3c` | 0.26 | 14,184 | 2026-12-09T19:28Z | 2026-12-09T19:45Z | 9a3eef3c | Succeeded | 2026-12-09T19:44 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-f272647e` | 0.26 | 14,182 | 2026-12-09T23:46Z | 2026-12-09T23:46Z | f272647e | Succeeded | 2026-12-10T00:19 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-709bd8c2` | 0.26 | 14,183 | 2026-12-09T19:53Z | 2026-12-09T19:53Z | 709bd8c2 | Succeeded | 2026-12-09T20:08 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-7253659c` | 0.26 | 14,184 | 2026-12-09T19:43Z | 2026-12-09T19:43Z | 7253659c | Succeeded | 2026-12-09T20:08 | desktop | Antiphon | yes | young/finished<48h |
| `card-task-64952dc5` | 0.26 | 14,183 | 2026-12-09T19:58Z | 2026-12-09T19:58Z | 64952dc5 | Succeeded | 2026-12-09T20:14 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-d14560bf` | 0.26 | 14,182 | 2026-12-10T05:49Z | 2026-12-10T05:49Z | d14560bf | Succeeded | 2026-12-10T06:10 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-83aae4d6` | 0.26 | 14,182 | 2026-12-09T23:55Z | 2026-12-09T23:55Z | 83aae4d6 | Succeeded | 2026-12-10T00:26 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-b4874849` | 0.26 | 14,182 | 2026-12-09T20:16Z | 2026-12-09T20:45Z | b4874849 | Succeeded | 2026-12-09T20:44 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-0d0cc54a` | 0.26 | 14,182 | 2026-12-09T19:39Z | 2026-12-09T19:39Z | 0d0cc54a | Succeeded | 2026-12-09T19:53 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-c13b5cd7` | 0.26 | 14,182 | 2026-12-09T19:13Z | 2026-12-09T19:27Z | c13b5cd7 | Succeeded | 2026-12-09T19:27 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-1fede724` | 0.26 | 14,182 | 2026-12-09T23:56Z | 2026-12-09T23:56Z | 1fede724 | Succeeded | 2026-12-10T00:28 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-373dbb74` | 0.26 | 14,182 | 2026-12-09T19:10Z | 2026-12-09T19:24Z | 373dbb74 | Succeeded | 2026-12-09T19:24 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-28850e2c` | 0.26 | 14,182 | 2026-12-09T19:09Z | 2026-12-09T19:22Z | 28850e2c | Succeeded | 2026-12-09T19:22 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-23b5bb04` | 0.26 | 14,182 | 2026-12-09T18:51Z | 2026-12-09T19:07Z | 23b5bb04 | Succeeded | 2026-12-09T19:06 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-10253e1b` | 0.26 | 14,181 | 2026-12-09T18:46Z | 2026-12-09T18:46Z | 10253e1b | Succeeded | 2026-12-09T19:03 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-414c82f8` | 0.26 | 14,181 | 2026-12-09T19:17Z | 2026-12-09T19:17Z | 414c82f8 | Succeeded | 2026-12-09T19:38 | desktop | Antiphon | yes | young/finished<48h |
| `card-task-fdcb78d1` | 0.26 | 14,181 | 2026-12-09T19:10Z | 2026-12-09T19:10Z | fdcb78d1 | Succeeded | 2026-12-09T19:26 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-657f90e6` | 0.26 | 14,178 | 2026-12-09T23:48Z | 2026-12-09T23:48Z | 657f90e6 | Succeeded | 2026-12-10T00:53 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-5dfb9ff8` | 0.26 | 14,177 | 2026-12-09T18:29Z | 2026-12-09T19:04Z | 5dfb9ff8 | Succeeded | 2026-12-09T18:44 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-95fd94d0` | 0.26 | 14,177 | 2026-12-09T23:45Z | 2026-12-09T23:45Z | 95fd94d0 | Succeeded | 2026-12-10T00:58 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-db98a91f` | 0.26 | 14,177 | 2026-12-09T19:01Z | 2026-12-09T20:17Z | db98a91f | Succeeded | 2026-12-09T20:17 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-e59f4168` | 0.26 | 14,177 | 2026-12-09T18:34Z | 2026-12-09T19:04Z | e59f4168 | Succeeded | 2026-12-09T18:55 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-3b72fd5c` | 0.26 | 14,179 | 2026-12-09T19:45Z | 2026-12-09T19:45Z | 3b72fd5c | Succeeded | 2026-12-09T19:56 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-2e1b8799` | 0.26 | 14,177 | 2026-12-09T18:33Z | 2026-12-09T19:08Z | 2e1b8799 | Succeeded | 2026-12-09T18:49 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-3782ad51` | 0.26 | 14,177 | 2026-12-09T18:22Z | 2026-12-09T19:02Z | 3782ad51 | Succeeded | 2026-12-09T18:38 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-3fa25081` | 0.26 | 14,177 | 2026-12-09T18:07Z | 2026-12-09T18:26Z | 3fa25081 | Succeeded | 2026-12-09T18:25 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-1a9ee638` | 0.26 | 14,176 | 2026-12-09T18:47Z | 2026-12-09T18:47Z | 1a9ee638 | Succeeded | 2026-12-09T19:10 | desktop | Antiphon | yes | young/finished<48h |
| `card-task-b245f2e2` | 0.26 | 14,176 | 2026-12-09T18:21Z | 2026-12-09T18:21Z | b245f2e2 | Succeeded | 2026-12-09T18:23 | desktop | Antiphon | yes | young/finished<48h |
| `card-task-be7c67d3` | 0.26 | 14,176 | 2026-12-09T18:47Z | 2026-12-09T18:47Z | be7c67d3 | Failed | 2026-12-09T18:51 | desktop | Antiphon | yes | young/finished<48h |
| `card-task-caa921ec` | 0.26 | 14,176 | 2026-12-09T19:03Z | 2026-12-09T19:03Z | caa921ec | Succeeded | 2026-12-09T19:15 | desktop | Antiphon | yes | young/finished<48h |
| `card-task-cf477751` | 0.26 | 14,176 | 2026-12-09T18:22Z | 2026-12-09T18:22Z | cf477751 | Succeeded | 2026-12-09T18:39 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-a2adf1b9` | 0.26 | 14,172 | 2026-12-09T19:06Z | 2026-12-09T19:06Z | a2adf1b9 | Succeeded | 2026-12-09T19:52 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-46bb4031` | 0.26 | 14,172 | 2026-12-09T18:23Z | 2026-12-09T18:23Z | 46bb4031 | Blocked | 2026-12-09T18:55 | server2-temp | Antiphon | yes | live |
| `card-task-d217ca67` | 0.26 | 14,172 | 2026-12-09T17:14Z | 2026-12-09T18:23Z | d217ca67 | Succeeded | 2026-12-09T18:15 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-0fc8c9c4` | 0.26 | 14,171 | 2026-12-09T17:56Z | 2026-12-09T17:56Z | 0fc8c9c4 | Succeeded | 2026-12-09T18:15 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-29a4d838` | 0.26 | 14,171 | 2026-12-09T17:16Z | 2026-12-09T17:16Z | 29a4d838 | Canceled | 2026-12-09T17:16 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-79f23e23` | 0.26 | 14,171 | 2026-12-09T17:22Z | 2026-12-09T17:22Z | 79f23e23 | Succeeded | 2026-12-09T17:58 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-b3cdcadd` | 0.26 | 14,171 | 2026-12-09T17:55Z | 2026-12-09T17:55Z | b3cdcadd | Succeeded | 2026-12-09T18:05 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-bea930b9` | 0.25 | 14,160 | 2026-12-09T17:20Z | 2026-12-09T17:20Z | bea930b9 | Succeeded | 2026-12-09T18:24 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-c5c66041` | 0.25 | 14,159 | 2026-12-09T16:10Z | 2026-12-09T16:21Z | c5c66041 | Succeeded | 2026-12-09T16:20 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-c82f55b5` | 0.25 | 14,158 | 2026-12-09T15:58Z | 2026-12-09T15:58Z | c82f55b5 | Succeeded | 2026-12-09T16:08 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-e8539a13` | 0.25 | 14,158 | 2026-12-09T15:58Z | 2026-12-09T15:58Z | e8539a13 | Succeeded | 2026-12-09T16:07 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-caa4a9e0` | 0.25 | 14,147 | 2026-12-09T16:20Z | 2026-12-09T16:20Z | caa4a9e0 | Succeeded | 2026-12-09T16:30 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-3cc9eed7` | 0.25 | 14,139 | 2026-12-09T13:53Z | 2026-12-09T13:53Z | 3cc9eed7 | Succeeded | 2026-12-09T14:03 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-65ce4c1a` | 0.25 | 14,139 | 2026-12-09T13:19Z | 2026-12-09T13:19Z | 65ce4c1a | Succeeded | 2026-12-09T13:22 | desktop | Antiphon | yes | young/finished<48h |
| `card-task-c1cd2d0c` | 0.25 | 14,111 | 2026-12-09T12:49Z | 2026-12-09T12:49Z | c1cd2d0c | Succeeded | 2026-12-09T13:02 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-0a0d504f` | 0.25 | 14,108 | 2026-12-09T11:46Z | 2026-12-09T11:46Z | 0a0d504f | Failed | 2026-12-09T11:49 | desktop | Antiphon | yes | young/finished<48h |
| `card-task-3cd749ca` | 0.25 | 14,108 | 2026-12-09T11:46Z | 2026-12-09T11:46Z | 3cd749ca | Failed | 2026-12-09T11:50 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-52535250` | 0.25 | 14,108 | 2026-12-09T12:07Z | 2026-12-09T12:07Z | 52535250 | Failed | 2026-12-09T12:12 | desktop | Antiphon | yes | young/finished<48h |
| `card-task-83f6ce20` | 0.25 | 14,108 | 2026-12-09T11:51Z | 2026-12-09T11:51Z | 83f6ce20 | Succeeded | 2026-12-09T11:54 | desktop | Antiphon | yes | young/finished<48h |
| `card-task-e012a0d5` | 0.25 | 14,108 | 2026-12-09T12:07Z | 2026-12-09T12:07Z | e012a0d5 | Succeeded | 2026-12-09T12:09 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-8dd99220` | 0.25 | 14,102 | 2026-12-09T10:22Z | 2026-12-09T10:22Z | 8dd99220 | Succeeded | 2026-12-09T10:27 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-1d3914c5` | 0.25 | 14,102 | 2026-12-09T09:19Z | 2026-12-09T09:19Z | 1d3914c5 | Succeeded | 2026-12-09T09:24 | desktop | Antiphon | yes | young/finished<48h |
| `card-task-3451c0c0` | 0.25 | 14,102 | 2026-12-09T07:51Z | 2026-12-09T07:51Z | 3451c0c0 | Succeeded | 2026-12-09T08:05 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-cf3239aa` | 0.25 | 14,102 | 2026-12-09T08:07Z | 2026-12-09T08:07Z | cf3239aa | Succeeded | 2026-12-09T08:18 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-468669a4` | 0.25 | 14,103 | 2026-12-09T03:59Z | 2026-12-09T03:59Z | 468669a4 | Succeeded | 2026-12-09T04:10 | desktop | Antiphon | yes | young/finished<48h |
| `card-task-579316c6` | 0.25 | 14,102 | 2026-12-09T07:52Z | 2026-12-09T07:52Z | 579316c6 | Succeeded | 2026-12-09T08:02 | desktop | Antiphon | yes | young/finished<48h |
| `card-task-77777fc2` | 0.25 | 14,102 | 2026-12-09T04:43Z | 2026-12-09T04:43Z | 77777fc2 | Succeeded | 2026-12-09T04:48 | desktop | Antiphon | yes | young/finished<48h |
| `card-task-9e44e4dd` | 0.25 | 14,102 | 2026-12-09T04:52Z | 2026-12-09T04:52Z | 9e44e4dd | Succeeded | 2026-12-09T07:30 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-ee4d269f` | 0.25 | 14,102 | 2026-12-09T03:57Z | 2026-12-09T03:57Z | ee4d269f | Failed | 2026-12-09T04:43 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-f1e8317f` | 0.25 | 14,102 | 2026-12-09T08:10Z | 2026-12-09T08:10Z | f1e8317f | Succeeded | 2026-12-09T08:12 | desktop | Antiphon | yes | young/finished<48h |
| `card-task-3b29a5ad` | 0.25 | 14,094 | 2026-12-09T03:33Z | 2026-12-09T03:33Z | 3b29a5ad | Succeeded | 2026-12-09T03:42 | desktop | Antiphon | yes | young/finished<48h |
| `card-task-0ca2f00c` | 0.25 | 14,087 | 2026-12-09T01:49Z | 2026-12-09T02:14Z | 0ca2f00c | Succeeded | 2026-12-09T02:13 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-1a73c408` | 0.25 | 14,087 | 2026-12-09T02:55Z | 2026-12-09T02:55Z | 1a73c408 | Succeeded | 2026-12-09T03:07 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-45c08d1d` | 0.25 | 14,087 | 2026-12-09T02:20Z | 2026-12-09T02:20Z | 45c08d1d | Succeeded | 2026-12-09T02:35 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-a0fbfe40` | 0.25 | 14,087 | 2026-12-09T16:45Z | 2026-12-09T16:45Z | a0fbfe40 | Canceled | 2026-12-09T16:55 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-1a538239` | 0.25 | 14,087 | 2026-12-09T16:41Z | 2026-12-09T16:41Z | 1a538239 | Canceled | 2026-12-09T16:42 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-5bbb3e63` | 0.25 | 14,087 | 2026-12-09T01:15Z | 2026-12-09T01:15Z | 5bbb3e63 | Blocked | 2026-12-09T01:24 | server2-temp | Antiphon | yes | live |
| `card-task-80bdcfa4` | 0.25 | 14,087 | 2026-12-09T16:19Z | 2026-12-09T16:19Z | 80bdcfa4 | Succeeded | 2026-12-09T16:37 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-9f9030e4` | 0.25 | 14,087 | 2026-12-09T01:31Z | 2026-12-09T01:31Z | 9f9030e4 | Succeeded | 2026-12-09T01:46 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-e12fe877` | 0.25 | 14,089 | 2026-12-09T03:00Z | 2026-12-09T03:00Z | e12fe877 | Succeeded | 2026-12-09T03:17 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-1ea477af` | 0.25 | 14,085 | 2026-12-08T23:57Z | 2026-12-09T00:08Z | 1ea477af | Succeeded | 2026-12-09T00:07 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-9bf9f368` | 0.25 | 14,085 | 2026-12-09T00:14Z | 2026-12-09T00:14Z | 9bf9f368 | Failed | 2026-12-09T00:46 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-13b09ed6` | 0.25 | 14,089 | 2026-12-09T02:15Z | 2026-12-09T02:15Z | 13b09ed6 | Succeeded | 2026-12-09T02:32 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-7ca11390` | 0.25 | 14,089 | 2026-12-09T01:14Z | 2026-12-09T01:14Z | 7ca11390 | Failed | 2026-12-09T02:08 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-d3005598` | 0.25 | 14,089 | 2026-12-09T02:36Z | 2026-12-09T02:36Z | d3005598 | Succeeded | 2026-12-09T02:48 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-afe881fa` | 0.25 | 14,089 | 2026-12-09T00:13Z | 2026-12-09T00:13Z | afe881fa | Failed | 2026-12-09T00:46 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-6e5fd2f8` | 0.25 | 14,085 | 2026-12-08T23:09Z | 2026-12-09T00:07Z | 6e5fd2f8 | Succeeded | 2026-12-09T00:06 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-9929b447` | 0.25 | 14,089 | 2026-12-09T03:14Z | 2026-12-09T03:14Z | 9929b447 | Succeeded | 2026-12-09T03:32 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-a797cceb` | 0.25 | 14,089 | 2026-12-09T03:05Z | 2026-12-09T03:05Z | a797cceb | Succeeded | 2026-12-09T03:10 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-bb65a7e1` | 0.25 | 14,089 | 2026-12-09T17:01Z | 2026-12-09T17:01Z | bb65a7e1 | Canceled | 2026-12-09T17:03 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-641492bd` | 0.25 | 14,085 | 2026-12-08T23:44Z | 2026-12-08T23:53Z | 641492bd | Succeeded | 2026-12-08T23:52 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-bfcefd0a` | 0.25 | 14,085 | 2026-12-08T23:45Z | 2026-12-08T23:52Z | bfcefd0a | Succeeded | 2026-12-08T23:51 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-5bf02718` | 0.25 | 14,086 | 2026-12-09T16:26Z | 2026-12-09T16:26Z | 5bf02718 | Canceled | 2026-12-09T16:28 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-30cb60e0` | 0.25 | 14,084 | 2026-12-09T00:11Z | 2026-12-09T00:36Z | 30cb60e0 | Succeeded | 2026-12-09T00:17 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-6419de2d` | 0.25 | 14,085 | 2026-12-09T00:31Z | 2026-12-09T00:31Z | 6419de2d | Succeeded | 2026-12-09T01:17 | desktop | Antiphon | yes | young/finished<48h |
| `card-task-65caf96b` | 0.25 | 14,084 | 2026-12-08T23:05Z | 2026-12-08T23:05Z | 65caf96b | Succeeded | 2026-12-08T23:05 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-a81d5203` | 0.25 | 14,001 | 2026-12-08T10:45Z | 2026-12-08T10:45Z | a81d5203 | Succeeded | 2026-12-08T10:45 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-62a94bfe` | 0.25 | 13,999 | 2026-12-09T02:25Z | 2026-12-09T02:25Z | 62a94bfe | Succeeded | 2026-12-09T02:34 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-65fa6428` | 0.25 | 13,999 | 2026-12-09T02:04Z | 2026-12-09T02:25Z | 65fa6428 | Succeeded | 2026-12-09T02:21 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-457b9513` | 0.25 | 13,999 | 2026-12-09T01:27Z | 2026-12-09T01:46Z | 457b9513 | Succeeded | 2026-12-09T01:46 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-f529b95c` | 0.25 | 13,999 | 2026-12-09T01:49Z | 2026-12-09T01:49Z | f529b95c | Succeeded | 2026-12-09T01:57 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-013eacf4` | 0.25 | 13,997 | 2026-12-09T03:40Z | 2026-12-09T03:40Z | 013eacf4 | Succeeded | 2026-12-09T03:46 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-736e2893` | 0.25 | 13,997 | 2026-12-09T03:15Z | 2026-12-09T03:49Z | 736e2893 | Succeeded | 2026-12-09T03:36 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-e50dd438` | 0.25 | 13,997 | 2026-12-09T03:48Z | 2026-12-09T03:48Z | e50dd438 | Succeeded | 2026-12-09T03:54 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-f53f8fdc` | 0.25 | 13,997 | 2026-12-09T03:47Z | 2026-12-09T03:47Z | f53f8fdc | Canceled | 2026-12-09T03:48 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-0494891c` | 0.25 | 13,997 | 2026-12-09T03:00Z | 2026-12-09T03:00Z | 0494891c | Succeeded | 2026-12-09T03:09 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-800170d6` | 0.25 | 13,997 | 2026-12-09T02:38Z | 2026-12-09T02:54Z | 800170d6 | Succeeded | 2026-12-09T02:54 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-5e05535e` | 0.25 | 13,998 | 2026-12-08T23:37Z | 2026-12-09T00:21Z | 5e05535e | Succeeded | 2026-12-09T00:18 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-f7620681` | 0.25 | 13,998 | 2026-12-09T01:12Z | 2026-12-09T01:12Z | f7620681 | Succeeded | 2026-12-09T01:19 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-63d9efe8` | 0.25 | 13,995 | 2026-12-08T17:07Z | 2026-12-08T17:39Z | 63d9efe8 | Succeeded | 2026-12-08T17:39 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-7ddc862e` | 0.25 | 13,995 | 2026-12-08T17:42Z | 2026-12-08T17:42Z | 7ddc862e | Succeeded | 2026-12-08T18:02 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-7ba9fb66` | 0.25 | 13,994 | 2026-12-08T19:12Z | 2026-12-08T19:12Z | 7ba9fb66 | Succeeded | 2026-12-08T19:25 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-81d1e59b` | 0.25 | 13,994 | 2026-12-08T18:07Z | 2026-12-08T19:07Z | 81d1e59b | Succeeded | 2026-12-08T19:07 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-127b4e3c` | 0.25 | 13,994 | 2026-12-08T22:38Z | 2026-12-08T22:38Z | 127b4e3c | Succeeded | 2026-12-08T22:50 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-1b52c178` | 0.25 | 13,994 | 2026-12-08T19:59Z | 2026-12-08T20:19Z | 1b52c178 | Succeeded | 2026-12-08T20:18 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-b8d651c7` | 0.25 | 13,994 | 2026-12-08T21:55Z | 2026-12-08T21:55Z | b8d651c7 | Failed | 2026-12-08T22:18 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-646baa6e` | 0.25 | 13,994 | 2026-12-08T15:22Z | 2026-12-08T15:45Z | 646baa6e | Succeeded | 2026-12-08T15:44 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-f88572a5` | 0.25 | 13,994 | 2026-12-08T15:47Z | 2026-12-08T15:47Z | f88572a5 | Succeeded | 2026-12-08T15:59 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-fd16ef9f` | 0.25 | 13,994 | 2026-12-08T16:02Z | 2026-12-08T16:02Z | fd16ef9f | Canceled | 2026-12-09T16:17 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-495f8416` | 0.25 | 13,994 | 2026-12-08T16:46Z | 2026-12-08T16:46Z | 495f8416 | Succeeded | 2026-12-08T16:45 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-85f3c8b8` | 0.25 | 13,994 | 2026-12-08T16:47Z | 2026-12-08T16:47Z | 85f3c8b8 | Succeeded | 2026-12-08T17:01 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-bef51f8c` | 0.25 | 13,994 | 2026-12-08T14:27Z | 2026-12-08T15:02Z | bef51f8c | Succeeded | 2026-12-08T15:01 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-c6603400` | 0.25 | 13,994 | 2026-12-08T15:07Z | 2026-12-08T15:07Z | c6603400 | Succeeded | 2026-12-08T15:20 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-24ec6363` | 0.25 | 13,994 | 2026-12-08T14:01Z | 2026-12-08T14:01Z | 24ec6363 | Succeeded | 2026-12-08T14:00 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-cbbb803b` | 0.25 | 13,994 | 2026-12-08T14:07Z | 2026-12-08T14:07Z | cbbb803b | Succeeded | 2026-12-08T14:23 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-79c45815` | 0.25 | 13,995 | 2026-12-08T22:49Z | 2026-12-08T22:59Z | 79c45815 | Succeeded | 2026-12-08T22:58 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-81483f12` | 0.25 | 13,995 | 2026-12-08T23:02Z | 2026-12-08T23:02Z | 81483f12 | Failed | 2026-12-08T23:15 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-97ab86b1` | 0.25 | 13,993 | 2026-12-08T12:33Z | 2026-12-08T12:44Z | 97ab86b1 | Succeeded | 2026-12-08T12:43 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-586779f5` | 0.25 | 13,995 | 2026-12-08T22:38Z | 2026-12-08T22:47Z | 586779f5 | Succeeded | 2026-12-08T22:46 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-779d8299` | 0.25 | 13,994 | 2026-12-08T11:42Z | 2026-12-08T11:42Z | 779d8299 | Failed | 2026-12-08T11:55 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-d3764681` | 0.25 | 13,994 | 2026-12-08T12:02Z | 2026-12-08T12:02Z | d3764681 | Succeeded | 2026-12-08T12:08 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-038a9281` | 0.25 | 13,994 | 2026-12-08T11:26Z | 2026-12-08T11:26Z | 038a9281 | Failed | 2026-12-08T11:36 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-47c6f936` | 0.25 | 13,994 | 2026-12-08T10:56Z | 2026-12-08T11:09Z | 47c6f936 | Succeeded | 2026-12-08T11:09 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-5e4f7f5e` | 0.25 | 13,994 | 2026-12-08T11:11Z | 2026-12-08T11:11Z | 5e4f7f5e | Succeeded | 2026-12-08T11:20 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-05565256` | 0.25 | 13,994 | 2026-12-08T10:44Z | 2026-12-08T10:44Z | 05565256 | Succeeded | 2026-12-08T10:51 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-5d560c38` | 0.25 | 13,994 | 2026-12-08T10:23Z | 2026-12-08T10:47Z | 5d560c38 | Succeeded | 2026-12-08T10:39 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-1d996717` | 0.25 | 13,993 | 2026-12-08T12:12Z | 2026-12-08T12:29Z | 1d996717 | Succeeded | 2026-12-08T12:28 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-10519c44` | 0.25 | 13,994 | 2026-12-08T20:20Z | 2026-12-08T20:28Z | 10519c44 | Succeeded | 2026-12-08T20:28 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-b0de8b38` | 0.25 | 13,994 | 2026-12-08T21:55Z | 2026-12-08T21:55Z | b0de8b38 | Failed | 2026-12-08T22:19 | server2-temp | Antiphon | yes | live |
| `card-task-0311d4ac` | 0.25 | 13,993 | 2026-12-08T10:08Z | 2026-12-08T10:47Z | 0311d4ac | Succeeded | 2026-12-08T10:18 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-8cb6891d` | 0.25 | 13,992 | 2026-12-08T21:44Z | 2026-12-08T21:44Z | 8cb6891d | Blocked | 2026-12-08T21:49 | desktop | Antiphon | yes | live |
| `card-task-5fa4bdaf` | 0.24 | 13,720 | 2026-12-07T23:04Z | 2026-12-07T23:04Z | 5fa4bdaf | Succeeded | 2026-12-08T09:25 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-f84036d4` | 0.24 | 13,719 | 2026-12-07T21:50Z | 2026-12-07T21:50Z | f84036d4 | Succeeded | 2026-12-07T23:07 | desktop | Antiphon | yes | finished>48h |
| `.card-task-19c11d61.removing-27b56b2ccfd31164` | 0.24 | 11,787 | 2026-11-26T01:10Z | 2026-11-26T01:28Z | 19c11d61 | not-found |  |  | Antiphon | no | set-aside (removal in progress) |
| `.card-task-4211133c.removing-8c6981102db3ba25` | 0.23 | 13,573 | 2026-12-06T22:24Z | 2026-12-06T22:24Z | 4211133c | not-found |  |  | Antiphon | no | set-aside (removal in progress) |
| `.card-task-86091155.removing-30adafde343f74f1` | 0.23 | 13,377 | 2026-12-06T20:40Z | 2026-12-06T22:06Z | 86091155 | not-found |  |  | Antiphon | no | set-aside (removal in progress) |
| `.card-task-2d922043.removing-7fbe08b04acc19fd` | 0.23 | 13,377 | 2026-12-06T20:57Z | 2026-12-06T20:57Z | 2d922043 | not-found |  |  | Antiphon | no | set-aside (removal in progress) |
| `card-task-5ab3812c` | 0.22 | 12,488 | 2026-12-09T03:13Z | 2026-12-09T03:13Z | 5ab3812c | Canceled | 2026-12-09T03:20 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-d87bfc7e` | 0.22 | 12,488 | 2026-12-09T03:21Z | 2026-12-09T03:21Z | d87bfc7e | Canceled | 2026-12-09T03:25 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-6251f6fc` | 0.22 | 12,487 | 2026-12-09T03:07Z | 2026-12-09T03:07Z | 6251f6fc | Canceled | 2026-12-09T03:12 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-task-7666ab8d` | 0.22 | 12,487 | 2026-12-09T02:58Z | 2026-12-09T02:58Z | 7666ab8d | Canceled | 2026-12-09T03:04 | server2-temp | Antiphon | yes | young/finished<48h |
| `card-CARD-0004` | 0.17 | 10,796 | 2026-09-06T06:33Z | 2026-09-06T06:28Z |  | n/a |  |  | torquay-leander | yes | unidentified |
| `.retained` | 0.14 | 1,165 | 2026-12-09T10:19Z | 2026-12-09T10:19Z |  | n/a |  |  |  | no | unidentified |
| `.card-task-5fcba512.removing-ec201e2d085b1894` | 0.12 | 6,777 | 2026-10-03T21:12Z | 2026-10-04T00:04Z | 5fcba512 | not-found |  |  | Antiphon | no | set-aside (removal in progress) |
| `.card-task-d493e467.removing-8302484fa7c3c828` | 0.12 | 6,810 | 2026-10-04T05:21Z | 2026-10-04T05:47Z | d493e467 | not-found |  |  | Antiphon | no | set-aside (removal in progress) |
| `.card-task-9888335c.removing-c972aef0726f2b9a` | 0.12 | 6,810 | 2026-10-04T04:28Z | 2026-10-04T04:50Z | 9888335c | not-found |  |  | Antiphon | no | set-aside (removal in progress) |
| `.card-task-ffc7e9ad.removing-79405ad685d2cf98` | 0.12 | 6,806 | 2026-10-04T00:45Z | 2026-10-04T01:07Z | ffc7e9ad | not-found |  |  | Antiphon | no | set-aside (removal in progress) |
| `.card-task-608ed47c.removing-07bc3fac8dc6f57f` | 0.12 | 6,797 | 2026-10-04T02:53Z | 2026-10-04T03:52Z | 608ed47c | not-found |  |  | Antiphon | no | set-aside (removal in progress) |
| `.card-task-fa69124f.removing-e8a88f3848672c76` | 0.12 | 6,797 | 2026-10-04T01:26Z | 2026-10-04T02:14Z | fa69124f | not-found |  |  | Antiphon | no | set-aside (removal in progress) |
| `card-task-1893101c` | 0.07 | 1,580 | 2026-10-05T20:06Z | 2026-10-05T20:33Z | 1893101c | Succeeded | 2026-10-05T20:35 | desktop | markdown-package | yes | finished>48h |
| `card-task-e6f03caf` | 0.07 | 1,580 | 2026-10-05T08:21Z | 2026-10-05T08:48Z | e6f03caf | Succeeded | 2026-10-05T08:49 | desktop | markdown-package | yes | finished>48h |
| `card-task-cf18faac` | 0.07 | 1,576 | 2026-10-05T23:25Z | 2026-10-05T23:35Z | cf18faac | Succeeded | 2026-10-05T23:38 | desktop | markdown-package | yes | finished>48h |
| `card-task-18d59e3e` | 0.03 | 1,243 | 2026-10-04T22:05Z | 2026-10-04T22:18Z | 18d59e3e | Succeeded | 2026-10-04T22:18 | desktop | markdown-package | yes | finished>48h |
| `card-task-704c7117` | 0.01 | 363 | 2026-09-11T15:45Z | 2026-09-11T15:46Z | 704c7117 | Succeeded | 2026-09-11T15:47 | desktop | markdown-package | yes | finished>48h |
| `.antiphon` | 0.01 | 20,693 | 2026-09-09T17:43Z | 2026-12-10T08:05Z |  | n/a |  |  |  | no | unidentified |
| `card-task-66eec4dd` | 0.01 | 360 | 2026-09-11T15:37Z | 2026-09-11T15:52Z | 66eec4dd | Succeeded | 2026-09-11T15:53 | desktop | markdown-package | yes | finished>48h |
| `.antiphon-test-evidence` | 0.00 | 0 | 2026-11-29T11:10Z |  |  | n/a |  |  |  | no | unidentified |

## Totals (worktrees)

| Bucket | Dirs | GB |
|---|---:|---:|
| Finished tasks older than 48 h with no live task (Tier A below) | 13 | 17.98 |
| Live or younger than 48 h (live 24.10 GB plus finished under 48 h 60.02 GB) | 197 | 84.12 |
| Set-aside removal trees (owned by the guarded removal path) | 10 | 1.66 |
| Unidentified (`.antiphon` 0.01, `.antiphon-test-evidence` 0.00, `.retained` 0.14, `card-CARD-0004` 0.17, registered in `C:\src\torquay-leander`) | 4 | 0.32 |
| **Total** | **224** | **104.08** |

## Cleanup candidates

### Tier A: owner finished, older than 48 h, clean and published

Every path is an exact literal path. For each one: the task is terminal (Succeeded or Canceled), completedAt and the newest file are both before 2026-12-08T08:10Z, and no live task uses the path. For the registered worktrees, `git --no-optional-locks status --porcelain` is empty and HEAD is contained in at least one remote branch.

Remove registered worktrees through their owning repository with `git -C <repo> worktree remove <path>`. Do not delete them by hand: a plain delete leaves stale admin entries in `<repo>\.git\worktrees`. The two unregistered orphans have no admin directory, so a guarded `Remove-Item -LiteralPath` is the only route.

| Path | GB | Task / status / completed | Owning repo, registered | Publication check |
|---|---:|---|---|---|
| `C:\Antiphon\worktrees\card-task-0726e42d` | 5.02 | 0726e42d Canceled 2026-10-10 | `C:\src\markdown-package`, yes | clean; HEAD on 1 remote branch |
| `C:\Antiphon\worktrees\card-task-f9b2fba6` | 4.85 | f9b2fba6 Succeeded (Review) 2026-12-08T07:21Z, just past 48 h | `C:\src\Antiphon`, yes | clean; HEAD on 4 remote branches (subject `origin/feat/card-task-5fa4bdaf`) |
| `C:\Antiphon\worktrees\card-task-e3922461` | 3.35 | e3922461 Succeeded 2026-10-05 | `C:\src\markdown-package`, yes | clean; HEAD on 1 remote branch |
| `C:\Antiphon\worktrees\card-task-a7b2b64a-rc` | 1.60 | a7b2b64a Succeeded 2026-10-23 | `C:\src\Antiphon`, **no** (admin dir absent; orphan) | `origin/feat/card-task-a7b2b64a-master` matches local (ahead 0); local tip also contained in `origin/feat/card-task-87928ecc` |
| `C:\Antiphon\worktrees\card-task-a6fe70f2` | 1.47 | a6fe70f2 Succeeded 2026-10-05 | `C:\src\markdown-package`, yes | clean; HEAD on 2 remote branches |
| `C:\Antiphon\worktrees\card-task-c490e425` | 1.21 | c490e425 Succeeded 2026-10-29 | `C:\src\Antiphon`, **no** (admin dir absent; orphan) | `origin/feat/card-task-c490e425` matches local (ahead 0) |
| `C:\Antiphon\worktrees\card-task-f84036d4` | 0.24 | f84036d4 Succeeded 2026-12-07T23:07Z | `C:\src\Antiphon`, yes | clean; HEAD on 10 remote branches |
| `C:\Antiphon\worktrees\card-task-1893101c` | 0.07 | 1893101c Succeeded 2026-10-05 | `C:\src\markdown-package`, yes | clean; HEAD on 6 remote branches |
| `C:\Antiphon\worktrees\card-task-e6f03caf` | 0.07 | e6f03caf Succeeded 2026-10-05 (Landed) | `C:\src\markdown-package`, yes | clean; HEAD on 6 remote branches |
| `C:\Antiphon\worktrees\card-task-cf18faac` | 0.07 | cf18faac Succeeded 2026-10-05 | `C:\src\markdown-package`, yes | clean; HEAD on 2 remote branches |
| `C:\Antiphon\worktrees\card-task-18d59e3e` | 0.03 | 18d59e3e Succeeded 2026-10-04 | `C:\src\markdown-package`, yes | clean; HEAD on 7 remote branches |
| `C:\Antiphon\worktrees\card-task-704c7117` | 0.01 | 704c7117 Succeeded 2026-09-11 | `C:\src\markdown-package`, yes | clean; HEAD on 1 remote branch |
| `C:\Antiphon\worktrees\card-task-66eec4dd` | 0.01 | 66eec4dd Succeeded 2026-09-11 | `C:\src\markdown-package`, yes | clean; HEAD on 1 remote branch |
| `C:\src\Antiphon\tests\Antiphon.Tests\bin` | 0.24 | stale default build output, newest file 2026-07-16 (current builds use `bin-compaction`) | main checkout, gitignored | n/a |

Tier A total is **18.2 GB**. The census was taken at 08:07-08:13Z; re-verify every path at deletion time (expected parent, exact leaf, not a link, not held open, task still terminal).

### Tier B: old, owner finished, but evidence (operator retention decision, not listed for automatic cleanup)

| Path | GB | Why it is not Tier A |
|---|---:|---|
| `C:\Antiphon\releases\candidates\rc-*` up to `rc-2026-12-07.22-cb252b851eac` (41 directories, the oldest dated 2026-11-14) | 23.56 | rc qualification evidence read by `ReleaseGateCredit`. Keep rc23 and later: production runs rc23 and rc27 is the activation candidate. |
| `C:\src\Antiphon\.antiphon\rolling-server2\c727*` run directories older than 48 h (389 dirs, newest 2026-12-07 12:38Z) | 8.61 | server2 rollout evidence; `RetireRunnerVolumes` reads this as its default `-EvidenceDirectory` |
| `C:\src\Antiphon\.antiphon\retirement-tooling` | 1.11 | 2026-11-16 retirement tooling builds and an attempt record |
| `C:\src\Antiphon\.antiphon\server2-rescue-20261016`, `investigations`, `review-927ba091`, `review-f4617673`, `c481r5-evidence` | 1.20 | September-October investigation and review evidence |
| `C:\Antiphon\evidence` (2026-12-07), `C:\Antiphon\traces` (2026-11-14), `C:\Antiphon\repair-evidence` (2026-11-29) | 1.98 | shared evidence roots; owners not individually identified |

### Not candidates (owned elsewhere, live, or too young)

- `C:\src\Antiphon\.git\antiphon\land-verify\v1\…` (40.77 GB): this is under `.git` and owned by `LandVerificationArtifacts.Prune`, which keeps the `current` generation plus two set-aside generations. The stale `building` generation from 2026-11-18 (3.6 GB) and the `quarantined` one (19.1 GB) are that code's job to prune. A follow-up card on generation size and retention would recover about 23 GB safely.
- `C:\Antiphon\worktrees\.card-task-*.removing-*` (10 dirs, 1.66 GB; 7 of them have been stuck since 2026-10-04): owned by the guarded removal path (`WorktreeSetAside`, records in `.git\antiphon\worktree-removal`). Let a removal pass finish them, because a hand delete strands the record.
- `C:\Antiphon\releases\checkout-2dc8cd09` (rc25) and `checkout-7314ab9f` (rc26), 39 GB together: those runs finished 2026-12-09, so they are younger than 48 h. They become eligible on 2026-12-11 about 15:10Z, provided the restart planner no longer needs them. `checkout-9d694af1` is the live rc27 run.
- `C:\Antiphon\nightly` (1.71 GB): the Windmill nightly checkout.
- `C:\Antiphon\worktrees\land`: the land worktree root.
- `C:\Antiphon\worktrees\.c2379-baseline-3e1e0da1` (10.00 GB, registered): the baseline of Blocked task 3e1e0da1.
- All Blocked, Queued, Dispatched and running-session worktrees.
- Finished worktrees younger than 48 h (60.02 GB): 9.37 GB of these turn 48 h old later on 2026-12-10, and 40.87 GB on 2026-12-11.

## Follow-ups worth a card

1. Desktop worktrees for server2-run tasks: 153 directories totalling 38.4 GB. They are never cleaned, and all 206 tasks show `cleanup: NotStarted`.
2. Land-verify warm generations are about 19 GB each and a quarantined generation is kept: 40.8 GB inside `.git`.
3. Seven set-aside removal trees have been stuck since 2026-10-04.

--- next stage ---
next: none
handoff: Report only. Tier A cleanup (18.2 GB) needs a separate Custom delegate on the desktop with explicit authority, using `git worktree remove` for registered paths.
artifact: docs/investigations/2026-12-10-desktop-disk-census.md
