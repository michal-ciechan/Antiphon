# Checkpoint builds are not warm (task bbee02b0)

No. On the server2 runner, checkpoint builds in the last 48 hours are not 100% warm. A row is warm only when it skips `dotnet build` (`build=reused`) or when a later `dotnet build` of the same sources compiles incrementally. Neither is the common case. The usual row is `build=ok` and pays for a full compile into a fresh `bin-<id>/`. NuGet restore is warm. The compile is not.

Desktop was not measured. The assigned checkout `C:\Antiphon\worktrees\card-task-bbee02b0` is not mounted here, and every receipt in the window reports `host.os` Debian GNU/Linux 12 (bookworm).

## Window and what was counted

Census clock 2026-12-10T07:05:00Z. Window 2026-12-08T07:05:00Z through that clock. No builds were started. Nothing was deleted.

Receipts read:

- `/work/retained/<task>/<generation>/.antiphon/checkpoints/**/report.json` (the copy taken before a slot wipe; `docs/docker-stack.md` lines 1128–1131)
- `/work/worktrees/ws-*/.antiphon/**/report.json`, which also picked up `ws-09/.antiphon/card-2243-resume/retained/`

60 `report.json` files, 59 runs after dedupe by `runId` (the live copy wins when `/work/retained` has the same run). No `c2370-cp*` directory and no `card-*-checkpoints` directory. 35 runs are scheduled plan runs (`builds[]` present). 24 are standalone `checkpoints row` runs (`builds: []`).

A producing build is a `builds[]` entry in state `ok` or `failed`, or, when `builds[]` has neither, a row whose `CHECKPOINT` line says `build=ok` or `build=failed`. Wall time is the receipt `wallSeconds` for a scheduled build. For a standalone row it is the last `Time Elapsed` in a surviving `build.log`. A standalone row with no `build.log` stays unknown: its run `wallSeconds` includes the tests.

## Numbers

72 `CHECKPOINT` lines:

| `build=` | rows |
|---|---:|
| `ok` | 55 |
| `reused` | 8 |
| `failed` | 4 |
| `n/a` | 5 |

`reused` is 8/72 rows (11%). `ok` is 55/72 (76%). The five `n/a` lines are command rows, not compiles.

63 producing build attempts (55 `ok`, 8 `failed`):

| Build wall | attempts |
|---|---:|
| under 2 min | 24 |
| 2–10 min | 24 |
| over 10 min | 4 |
| unknown (no `build.log`) | 11 |

Under 2 minutes is not an incremental compile. It is a small graph, or a refusal.

Scheduled builds, receipt wall:

| Project | n | min | median | max |
|---|---:|---:|---:|---:|
| `tests/Antiphon.Tests` | 22 | 194s | 415s | 739s |
| `tests/Antiphon.SessionRunner.Tests` | 18 | 3s | 43s | 76s |
| `tests/Antiphon.Tests.Invariants` | 2 | 28s | 28s | 31s |
| `tests/Antiphon.Tests.Scripts` | 2 | 114s | 114s | 127s |

`tests/Antiphon.Tests` never finished under 194s. Four of those 22 exceeded 10 minutes (the over-10 bucket). The 3s SessionRunner minimum is run `20261210-065239-2189`, `slotReason=refused: pre-existing-output`, not a compile.

14 `build.log` files survive under the trees above. None contain `up-to-date`. Eleven of them belong to in-window producing builds. Each of those eleven also has C# compiler warnings and a `->` line per project, including the sub-2-minute SessionRunner logs. Example, `/work/worktrees/ws-14/.antiphon/checkpoints/20261210-065516-a247/builds/bin-c2398-runner-green/build.log`: `Determining projects to restore...`, fifteen `Restored ... (in 750–868 ms)` lines, fifteen `Project -> .../bin-c2398-runner-green/*.dll` lines, `Time Elapsed 00:00:59.20`. The receipt for that build is `wallSeconds` 75.9, `waitedSeconds` 0, `buildSource=verified`. Restore is hitting the shared package cache (`/home/app/.nuget/packages`, 5.4G). No classified log had a restore of 5s or more. No surviving `executor.log` contains `checkpoint cache refused`.

Same commit, same fingerprint, same project, second build not cheaper:

| Worktree | Commit | Fingerprint | Project | Walls |
|---|---|---|---|---|
| `/work/worktrees/ws-02-d5` | `c3361defb8c138cac7587f1cdbd898dfef0e6ebd` | `ec7b5ef2747fa6975f2511bd0664de0a2501d4cad696d8d2a8bbcc73a40e7c13` | `tests/Antiphon.Tests` | 374s at 14:53Z, then 401s at 15:10Z (`20261208-145332-06dc`, `20261208-151028-caf2`) |
| `/work/worktrees/ws-02-d4` | `a23de796179f` | same on both receipts | `tests/Antiphon.SessionRunner.Tests` | 43s then 45s (`20261208-110553-1228`, `20261208-111430-c99d`) |
| `/work/worktrees/ws-03-d4` | `6dd0e0508bf9` | `e10f50cc7e03f689…` on both builds | `tests/Antiphon.Tests` | 365s and 413s in one run (`20261208-172409-f053`, output ids `bin-c2368-layout-green` and `bin-c2368-declared-green`) |

Those second builds are the closest thing in the window to a warm hit. They cost a full compile again. 11 worktree+commit pairs had a second run; the pairs above are the ones that repeated a project.

First build of a task versus later rows: 33 task groups (a `/work/retained/<task>` id, or the live worktree when the run was not retained). Later rows are usually another `build=ok`. The only rows that skipped the compiler are the 8 `build=reused` lines, in 7 runs. One of those runs, `20261208-165118-8b1e`, built `tests/Antiphon.Tests` once (369s) and reused it for two later rows.

Host load on the receipt (`host.loadAvg`, first field, 24 cores, n=59): min 1.88, median 8.65, p90 25.53, max 43.46. The tail is saturated. It does not turn a 415s median `Antiphon.Tests` build into a warm one; the logs of the builds that still have them show the compiler ran.

## Why a build is cold

1. The binary output is a new directory every build. `docs/testing-and-build.md` (checkpoint runner, around the fresh-output paragraph at line 878 and the preflight paragraph at line 1021) says to choose a fresh `bin-<name>/` when the previous output is still present, and that a pre-existing stamp refuses `pre-existing-build-source` while any existing compiler-output directory refuses `pre-existing-output`. The window has one such refusal (`20261210-065239-2189`). Native `bin/` and `obj/` that a warm slot reset keeps are not the directories these rows compile into.

2. A standalone `checkpoints row` does not attach the intermediate cache. `tools/Antiphon.Checkpoints/Execution/RowRunner.cs` line 148 calls `BuildStep.AppendSharedLayout` with no intermediate root. `BuildStep.AppendSharedLayout` (`tools/Antiphon.Checkpoints/Execution/BuildStep.cs` lines 57–72) adds `AntiphonCheckpointIntermediateRoot` only when that argument is set. 24 of the 59 runs are this shape. They compile into a fresh artifacts directory.

3. A scheduled run does open `.antiphon/checkpoint-obj`. The partition key is the project, the MSBuild property set, the commit, and the source fingerprint (`CheckpointIntermediateCache.PathFor`, `tools/Antiphon.Checkpoints/Execution/CheckpointIntermediateCache.cs` lines 148–160). A new task commit is a new key, so the first build of that SHA compiles cold and then seals. `Invalidate` (same file, lines 439–459) replaces a 32-byte seal with an empty seal before the next build and leaves the obj files in place. An empty or mismatched seal builds cold (`docs/testing-and-build.md` lines 966–967). On `ws-14` at census time there were four partitions: two 32-byte seals (~19MB, with `CoreCompileInputs.cache`, dlls, and pdbs) and two 0-byte seals. The 0-byte seal is not reusable. No other live slot had `.antiphon/checkpoint-obj`.

4. A repeated key still did not get cheaper. The table above is the same commit and the same fingerprint, 17 minutes apart on the same worktree, 374s then 401s. The intermediate cache has been in the tree since `7315616512` (2026-11-25), and `git cat-file` shows `CheckpointIntermediateCache.cs` at `c3361defb8c138cac7587f1cdbd898dfef0e6ebd`. The receipt does not record a cache hit (`BuildProgress.CachePartition` is internal and is absent from `report.json`). The wall time is the evidence that this second build was not incremental.

5. Warm slot reset keeps ignored `obj`, `bin`, `node_modules`, and `client/dist` (`WorkspaceSlotResetPolicy.KeepList`, `src/Antiphon.SessionRunner.Contracts/WorkspaceSlotContracts.cs` line 122). That keep-list matches a path segment `obj`, so `.antiphon/checkpoint-obj/obj/` can survive. It does not keep `bin-<id>/` or `.antiphon/checkpoints/` (those are copied under `/work/retained` first). The ledger at census time has 18 slots, `lastResetKind` warm on 16 and rehome on 2. That is the current ledger, not a count of resets inside the window. A cold reset keeps nothing.

6. Compiler servers are not the cold compile. `Directory.Build.rsp` line 4 and `BuildStep.BuildArguments` (`BuildStep.cs` line 96) pass `-nodeReuse:false`. `docs/testing-and-build.md` line 1746: `UseSharedCompilation` stays on and `VBCSCompiler` idles out after ten minutes. That can shorten a second small-graph build inside the idle window (one SessionRunner run compiled three output ids at 68s, 38s, and 40s) without any `up-to-date` line. Windows turns shared compilation off in `BuildDriverEnvironment`; these receipts are Linux.

7. NuGet is shared across slots. The cold time is `csc`, not package download.

## What would raise the warm share

Not done, noted: no code change. The lever already in the tool is one `dotnet build` per project per `After` group and `build=reused` on later rows; each avoided `tests/Antiphon.Tests` rebuild is about 7 minutes at this window's median (415s), and the source-proof gate on that path is the existing seal plus `buildSource=verified`. Reusing a `bin-<id>` across commits would trip `pre-existing-output` / `pre-existing-build-source`, which is the fresh-output proof. A prebuilt base per master SHA would miss task-branch commits, and the same-SHA repeats in this window did not get cheaper when the obj partition was eligible to survive a warm reset.

## Uncertainties

- 52 of 63 producing attempts have no `build.log` (retention keeps `report.json`). Their compile-vs-incremental class is inferred from wall time and from the 14 logs that do survive, all of which are full compiles.
- 11 standalone rows have no `Time Elapsed`. Their run walls (72s–798s on the ones listed in the census) mix build and tests, so they are not in the buckets above.
- The two `Antiphon.Tests` output ids inside `20261208-172409-f053` may not share a partition key. Their property sets were not in the retained receipt. They are cited as same-run cost, not as a proven same-key miss. The 374s/401s pair is the same commit and the same fingerprint.
- Why that same-key second build stayed at 401s is not in a surviving `build.log`. The 65-byte `CoreCompileInputs.cache` on the live `ws-14` seal is a hash, not a path list, so this note does not show whether the fresh `ArtifactsPath` is an incremental input.
- Ledger reset kinds are current state. They do not say how many warm versus cold resets ran inside the 48 hours.
- Desktop share is unknown.
