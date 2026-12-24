# CARD-2696 interim — prune build output from finished desktop worktrees

- **Date** 2026-12-24
- **Card** CARD-2696 (interim slice, investigation option B)
- **Base** `6c39ea7cf7442e4f22e47cba62d01e6b01c5c9a1` (Investigate commit on master `ad3d2db134`)
- **Investigation** [2026-12-24 CARD-2696](../../investigations/2026-12-24-card-2696-reuse-a-few-worktrees-on-the-desktop-instead-of-one-per-task.md), option B
- **Authority** the operator's housekeeping rule (AGENTS.md, 2026-11-20): build output (`bin-*`, `obj`, `publish`) of a finished task about 24 to 48 hours old may be deleted without asking when no live holder has it open.

Add a second phase to the existing desktop legacy release tick. It deletes only git-ignored `bin`, `obj`, `bin-*` and `node_modules` folders from finished `card-task-*` worktrees, at least 24 hours after the task finished and 24 hours after the last write inside the folder. Source, `.git` and everything under `.antiphon` stay. The whole-tree release at 48 hours is unchanged.

Planned by reading only. server2 was kept quiet for a release run, so no build or test ran.

## Ground truth

Live reads on 2026-12-24 at about 07:12 UTC:
- `GET /api/version` returned `ba296189a7474b67865caabbe439722dfc591226` from `antiphon.desktop.codeperf.net`. The serving server runs on the desktop, so the job deletes `C:\Antiphon\worktrees` paths in its own process.
- `GET /api/runner-defaults`: revision 2, global `server2`, no kind overrides.
- `GET /api/session-runners`: `desktop` (Windows) eligible, 2/2 occupied, no `workspaceSlotV1`. `server2` (Linux) eligible, 4/10.

| Card or brief assumes | What the code does (base `6c39ea7cf7`) | Consequence |
|---|---|---|
| Reuse the legacy release job: its holds, its schedule and `WorktreeIgnoredContentClassifier` | `DesktopLegacyReleasePolicyService` runs from `DesktopLegacyReleasePolicyJob` (`15,45 * * * *`, `[DisableConcurrentExecution]`, no retry). Its holds are in `Classify` (`DesktopLegacyReleasePolicyService.cs:563-611`). The job never calls the classifier: only guarded whole-tree removal does, through `WorktreeIgnoredContentGate.Classify`. | The prune phase reuses `Classify`, the switches, `StopReason`, the cursor and backoff shapes, and calls the classifier itself. |
| bin and obj are "known kinds" | `WorktreeCleanupSettings.DefaultDisposableIgnored` already lists `**/bin/**`, `**/obj/**`, `**/bin-*/**`, `**/node_modules/**`, plus `dist`, `storybook-static`, `.tmp`, `out` and `.antiphon` spill names. Protected names (`IgnoredSecretFloor`, `logs/**`, `.claude/**`, `**/.antiphon/report.md` …) win over every rule. | A folder qualifies only if its name is one of the four kinds *and* every file in it classifies Disposable. Operator configuration of `WorktreeCleanup` then governs the prune too. |
| Delete only ignored content, never a tracked file | `git ls-files --others --ignored --exclude-standard --directory` collapses a wholly ignored directory to `dir/`. A directory holding an index entry is never collapsed: git's `treat_directory` recurses into it. A tracked file is never listed. | Candidates come only from that listing. A `bin/` with a tracked file inside is not a candidate (witness `tracked_inside`). |
| Never through a link or junction | `WorktreeNoFollowDelete` removes a reparse point as the link and never enumerates it. Git lists through a junction (`WorktreeIgnoredContentGate.cs:31-38`). `WorktreeIgnoredContentGate.ReparsePoints` checks every ancestor of a removable path. | `ReparsePoints` refuses a candidate under a link. The folder walk refuses a folder containing any link. |
| Age by the newest file inside, rechecked before deletion | No helper exists. `WorktreeNoFollowDelete.TryStamp` reads no-follow write ticks for one entry. | A new walk computes the newest `LastWriteTimeUtc` over every file and directory in the folder, including the folder itself. It runs once per folder, as the last read before that folder's rename and delete (D-3). |
| A file held open skips that folder | On Windows a directory cannot be renamed while a handle, mapped image or process cwd is open below it. `WorktreeNoFollowDelete.MoveAside` relies on this ("a lasting hold still refuses"), and `C0824DesktopLegacyReleaseNativeTests.Held_directory_defers_never_forces` proves it for `open-handle` and `cwd`. On Linux the rename succeeds. | Each folder is renamed aside before deletion. A refused rename leaves the folder intact and skips it. The guarantee holds only on Windows. The job is off on Linux servers (`WorktreeLegacyRelease__Enabled=false`, pinned by `Server2ProductionServerContractTests` and `Server2StagingServerContractTests`). |
| Never in a worktree whose task is open, blocked, awaiting a land or review adoption | `Classify` holds non-terminal tasks (Blocked included), `land_pending` (only the request's own `TaskId`), sync debt, shared path, live session, missing report, open dependents (parent, requested base, base refs) and leased slots. It does not hold a task named as `AgentTaskLandRequest.RecoverySourceTaskId` (adopt-reviewed-source land), or a task named as an open task's `ReviewSubjectTaskId` / `VerificationSubjectTaskId`. | Add those three relations to the facts (D-5). |
| Never in a worktree used by a live release run | No DB entity for release runs. rc qualification runs in `C:\Antiphon\releases\…` (rc-qualification skill), outside the managed root. `Classify` refuses any path that is not `<root>\card-task-<id8>` (`leaf_mismatch`, `outside_root`). | Release checkouts are never candidates. A release process holding files in a task's bin refuses the rename (D-4). |
| Never in a worktree used by any process | The server has no process census. The cwd census is `WindowsWorkspaceSlotProcessProbe` in the SessionRunner, and `Antiphon.HostCleanup.Diagnostics` is scripts-side. `WorkspaceUseAdmission` answers live consumers, live task workspaces and live session owners for a path (used by `TaskWorktreeRetirementService.cs:455-466`, in `TryRetireCoreAsync`). | Reuse `WorkspaceUseAdmission` once per worktree, and rely on the per-folder rename for processes (D-4). |
| Report counts and bytes | `WorktreeResidueRun` has counters. `WorktreeResidueRunCandidate` has no bytes column. The release logs `removedPayloadBytes` only. | Separate run plus rows for counts; log lines for bytes. No migration (D-7). |
| 24-hour age | `MinTerminalHours` validator floor is 48 (`WorktreeLegacyReleaseSettings.cs:67`), the H-6 whole-tree floor. | A separate `PruneMinTerminalHours` setting, floor 24. The 48-hour floor is untouched. |
| Measured example | The manual pass on 2026-12-24 freed 121 GB from eight worktrees: 15.1 GB per built tree on average. The investigation estimated 150 to 200 GB for the 24 to 48 hour share. | First executing ticks should approach those figures (see Activation). |

## Decisions

| ID | Decision and reason | Rejected alternatives |
|---|---|---|
| D-1 | **A second phase in the legacy tick.** After the release loop and before salvage pruning, `RunTickCoreAsync` runs a prune phase with its own `WorktreeResidueRun` (`Scope = desktop-legacy-prune`, rows `Lane = DesktopLegacyPrune`). It reuses the cron, `[DisableConcurrentExecution]`, `Enabled`, `Execute`, preview, `MaxTickMinutes` through `StopReason`, the batch facts and the cursor and backoff shapes. A separate run keeps the release run's counters and `AssertLog` fields unchanged. The run is created only when at least one task passes the prefilter. | A new Hangfire job would duplicate schedule, settings, holds and single-writer rules. The `Antiphon.HostCleanup` planner is scripts-side and knows no task facts. A partial mode in guarded removal (journal, claim, receipt, registration) is built for whole trees and would be the larger change. Lowering the 48-hour floor is the operator's H-6 call (investigation option C). |
| D-2 | **Kinds.** A candidate is an entry of `git -c core.longpaths=true ls-files -z --others --ignored --exclude-standard --directory` that is a directory (`/` suffix), whose last segment is `bin`, `obj`, `node_modules` or starts with `bin-` (ordinal, ignoring case), and with no `.antiphon` segment anywhere in its path. Every file found by the walk must classify Disposable. **`bin-*` is safe:** these are alternate and checkpoint build outputs. The checkpoint runner's own `builds/bin-<id>` sit under `.antiphon` and are excluded. **`node_modules` is safe:** the client has no npm `workspaces`, so no junctions are expected. A link anywhere inside skips the folder, and deleting an npm hard link removes only that name. | `dist`, `out`, `storybook-static`, `.tmp`: small, and not asked for. Deleting by classifier alone, without the name list, would reach any future disposable pattern. |
| D-3 | **Age.** The task must have `CompletedAt` at least `PruneMinTerminalHours` (default 24) ago. That is checked in the prefilter and again in the per-worktree admission. The folder's newest `LastWriteTimeUtc` over its files and directories must also be at least that old. The walk that reads it also counts bytes, finds links, nested `.git` and unreadable entries, and collects the paths for the classifier. It runs once per folder, immediately before that folder's rename and delete. That one read is the brief's "recheck just before deletion". A second walk after the rename is dropped under CARD-2590: only an unsupported outside writer could change a renamed folder. Creation time is not used: copies get a fresh creation time, and on Linux it is birth time, which tests cannot set. A new directory updates its own write time. | Task age alone: does not protect a tree someone built in after the task finished. Walking before and after the rename: a repeat with no in-model writer. |
| D-4 | **Holders.** Each accepted folder is renamed to the sibling `bin-antiphon-prune-<run8>-<leaf>` with `WorktreeNoFollowDelete.MoveAside` before anything is deleted. `MoveAside` waits out a brief scanner hold through `WorktreeRenames`. A lasting refusal (an open handle, a mapped image, or a cwd below the folder) leaves the folder intact and marks it `folder_held`. The renamed folder is then deleted by `WorktreeNoFollowDelete.DeleteSettled(aside, preserveNestedRepositories: false)`, because the walk has already refused nested `.git`. The aside name matches the repository's `bin-*/` ignore rule, so an aside left by an incomplete delete is git-ignored. A later pass prunes it as a `bin-*` folder once its newest entry is 24 hours old. A process that uses the worktree but holds nothing in the folder is unaffected by the folder's deletion, so no worktree-wide process census is added. | Porting `WindowsWorkspaceSlotProcessProbe` (cwd census plus Restart Manager) into the server: new native code that protects no extra byte. Deleting in place: a held file stops the walk after its siblings are gone, against the brief. |
| D-5 | **Owner holds, once per worktree, before the first rename.** <br>Prefilter: `Classify(task, facts, settings, root, now, minTerminalHours: PruneMinTerminalHours)`. `Classify` gains the hours parameter, and the release passes `MinTerminalHours` unchanged. <br>Admission, per worktree: fresh `FindTaskAsync`; `Classify` over `Facts.LoadAsync(store, id)`; the same `WorktreePath`; the same `ConcurrencyToken` as the candidate row; no active release (`FindActiveReleaseAsync`, any caller); and `WorkspaceUseAdmission.HasLiveUseAsync` false. That last method is new: the three reads `TryRetireCoreAsync` already makes, extracted so both callers share them. A null admission service fails closed (`live_use_unverified`). <br>New facts, in `Classify` for both phases: `land_pending` also covers a pending request's `RecoverySourceTaskId`, and `dependent_open` also covers an open task's `ReviewSubjectTaskId` and `VerificationSubjectTaskId`. For the release this only adds holds. | Taking the repository mutation lease: it would stall lands and dispatch while folders are walked and deleted, and it guards nothing the threat model covers (see Known issues). New holds in the prune only: two `Classify` variants for one rule. |
| D-6 | **Switch.** `WorktreeLegacyRelease:PruneBuildOutput`, a bool. **Code default `false`, shipped `server/appsettings.json` `true`**, so it is on for the desktop. <br>The operator rule already authorizes this content class and age, and C: had 17 GB free. Shipping it off would add a second activation step on a nearly full disk. <br>A false code default means a host that does not load the shipped file never deletes, and existing test worlds stay unchanged. <br>Kill switch: `false`, hot-reloaded and re-read before every worktree and folder. `Execute=false` means scheduled ticks run no prune at all. The preview route runs a dry prune: walks, `would_prune` rows, bytes, no rename, no cursor writes. <br>`PruneMinTerminalHours`: int, default 24, validator 24 to 8760, shipped 24. | Shipped off: see above. Code default on: every construction without configuration would delete, including all DesktopLegacyWorld classes (`AssertNoGit` would fail). A per-tick prune cap: `MaxTickMinutes` already bounds the phase, and the measured rate fits (Performance budget). |
| D-7 | **Reporting.** One row per admitted worktree: `Removed`/`pruned` when at least one folder went, else `Held` with the first skip reason in folder order, `Held`/`nothing_to_prune`, or `Preview`/`would_prune`. Prefilter holds write no prune row; the release row already records them. Stops write `Deferred`/`tick_stopped_*` or `tick_budget_exhausted`. Each worktree logs `prunedFolders`, `prunedBytes` (logical, summed by the walk, counted only once the aside is gone) and skips by reason. Each run logs `worktrees`, `pruned`, `folders`, `bytes`, `skipped` and `elapsedMs`. The preview HTTP response shape is unchanged; the prune run id is in the log. | A bytes column (migration), or extending the preview DTO (public route change): neither is needed to read the outcome. |
| D-8 | **Cursor** `desktop-legacy-prune:<id:N>`, using the existing `RecordCheck`/`CheckState` encoding. `RecordCheck` gains a key parameter. <br>*Settled* (never walked again at this fingerprint): every candidate pruned, none found, or only permanent skips left (`folder_protected`, `folder_link`, `nested_repository`). <br>*Held*: the existing backoff (`RefusedRecheckMinutes` doubling to `RefusedRecheckMaxHours`) for `folder_held`, `folder_young`, `inspection_error`, `delete_incomplete`, `listing_untrusted`, `live_use`, `live_use_unverified` and `task_changed`. <br>Order: never-pruned first, oldest `CompletedAt` first, then due held by last evaluation. A preview writes no cursor. | Re-walking every tick: costly on node_modules trees whose permanent skips cannot change. |
| D-9 | **Scope.** Every finished tree that passes D-5, including trees over 48 hours that the release holds (`source_dirty`, `unpushed`, `retry_exhausted`, `worktree_path_too_long`). Their source stays and only their build output goes. Trees the release removed earlier in the tick are absent and are skipped with one stat and no row. | Limiting the prune to the 24 to 48 hour window would leave held trees' build output forever. |

## Known issues

- **Linux has no holder refusal.** The rename succeeds under an open handle, so D-4 protects only on Windows. The job is disabled on every Linux server (compose pins), as is the whole-tree release today.
- **A concurrent guarded removal of the same tree** (post-land cleanup or an operator release starting after the prune's admission) may find a renamed folder. Its receipt drift check then refuses and the sweep retries, or the prune finds its paths gone and records `delete_incomplete`. Nothing outside build output is at risk either way. No lease is taken (CARD-2590). Outside writers into a finished task's tree are unsupported under the [threat model](../../project-context.md#threat-model-operator-decision-2026-11-29), so a write between the walk and the rename is a NOTE, not a recheck.
- **A process that uses the worktree outside the pruned folder is not detected.** Examples are a shell with its cwd at the root, or a script that later runs `bin\x.exe`. Deleting the folder cannot disturb that process's open state. A later use of the deleted output fails like any missing build, and the task is finished.
- **A partly deleted aside** (`delete_incomplete`) looks young, because deletions update its directory write time. It is pruned 24 hours later.
- **The time budget is checked between folders.** One large folder delete can run past `MaxTickMinutes` by its own duration. The next tick then waits on `[DisableConcurrentExecution(600)]`.
- **Secret-named files inside a folder keep the whole folder** (`folder_protected`). An example is a `*.pem` fixture inside a node_modules package. This is the existing protected-name floor.
- **A preview walks every eligible folder.** It is bounded by `MaxTickMinutes`, and an HTTP client may time out first. Rows and logs still record it.
- **A reopened task rebuilds** cold, about 491 s on the desktop (dev-loop investigation). That cost is accepted.

## Slices

| Slice | Change | Files | Tests |
|---|---|---|---|
| **S0 — scaffold and red witnesses** (45 min) | Add `PruneBuildOutput` (default false) and `PruneMinTerminalHours` (default 24) with no validator rule and no appsettings key. Add constants `PruneScope = "desktop-legacy-prune"` and `PruneLane = "DesktopLegacyPrune"`, and an empty prune phase. Write all witnesses. Commit red (CP-1). | `WorktreeLegacyReleaseSettings.cs`, `DesktopLegacyReleasePolicyService.cs` | new `C2696BuildOutputPruneTests.cs`, new `C2696BuildOutputPruneNativeTests.cs`, one new method in `C0824DesktopLegacyReleaseSettingsTests.cs` |
| **S1 — settings and facts** (45 min) | Validator rule `PruneMinTerminalHours` 24 to 8760. Shipped keys `"PruneBuildOutput": true, "PruneMinTerminalHours": 24`. `Classify` gains the hours parameter. `DesktopLegacyOpenTaskRow` gains trailing `Guid? ReviewSubjectTaskId = null, Guid? VerificationSubjectTaskId = null`. `ListOpenTasksAsync` selects both. `ListPendingLandTaskIdsAsync` returns non-null `RecoverySourceTaskId` too, with its task filter matching either id. `dependent_open` and `land_pending` use them. | `WorktreeLegacyReleaseSettings.cs`, `server/appsettings.json`, `DesktopLegacyReleasePolicyService.cs`, `IDesktopLegacyReleaseStore.cs`, `DesktopLegacyReleaseStore.cs` | same |
| **S2 — pruner and phase** (100 min) | New `WorktreeBuildOutputPrune` (server/Infrastructure/Git), registered scoped. It takes the classifier, `ILandingGit` and `TimeProvider`. It lists candidates with `StatusWithStandardErrorAsync`: any stderr or a failed listing gives `listing_untrusted`. It drops candidates found by `WorktreeIgnoredContentGate.ReparsePoints`. Per folder it walks, then (when executing) re-reads the switch, renames, deletes, and returns per-folder outcomes. Add `WorkspaceUseAdmission.HasLiveUseAsync`, with `TryRetireCoreAsync` calling it unchanged in behaviour. The policy takes `WorktreeBuildOutputPrune? prune = null, WorkspaceUseAdmission? admission = null` as trailing optional constructor parameters; a null `prune` skips the phase with one log line. Add the prune phase, cursor, rows and log lines per D-1 and D-5 to D-8. | new `server/Infrastructure/Git/WorktreeBuildOutputPrune.cs`, `DesktopLegacyReleasePolicyService.cs`, `WorkspaceUseAdmission.cs`, `TaskWorktreeRetirementService.cs`, `server/Composition/AntiphonComposition.cs` | CP-2, CP-3 |
| **S3 — docs** (20 min) | Add a "Build-output prune (CARD-2696)" paragraph under "Automatic desktop worktree release": kinds, ages, holds, switch, rows and logs, kill switch. Note in the preview row that it includes a dry prune run. | `docs/orchestration-loop.md`, `docs/ops-http.md` | none |

## Existing tests affected (CARD-1782)

No migration, public DTO or route, operation label, remote script function or statement budget changes.

| Class | Effect | Run? |
|---|---|---|
| `C0824DesktopLegacyReleaseSettingsTests` | One new method. Existing methods are unchanged: the new keys are known to the binder, so `ErrorOnUnknownConfiguration` still passes the shipped file. | CP-1/CP-2 run the new method only |
| `DesktopLegacyReleasePolicyUnitTests` | Unchanged. Prune is off by code default, and the phase reads nothing without a prefiltered candidate, so call sequences, `Runs.Single()` and `AssertLog` hold. | no |
| `C0824DesktopLegacyReleasePolicyTests` and other DesktopLegacyWorld classes | Unchanged: code default off. The two new `Classify` relations are seeded by no existing case. | no |
| `Phase9DesktopLegacyReleaseStoreTests` | Compiles unchanged (new record members default null). Its open-row equality and pending-land list hold, because the seeded rows carry neither relation. | no |
| `Server2ProductionServerContractTests`, `Server2StagingServerContractTests`, `DockerStackDocumentationTests` | No compose key changes. | no |

## Verification design

Folded into this dispatch (the brief asks for TestDesign here).

### Witnesses

All new methods carry the prefix `C2696_`. The class `C2696BuildOutputPruneTests` lives in `tests/Antiphon.Tests/Application/`: `[Category("Integration")]`, `[ParallelLimiter<GitProcessSpawnLimit>]`, `[Timeout(90_000)]`, built on `DesktopLegacyWorld` with `PruneBuildOutput = true`.

Seeding:
- The fixture's common `info/exclude` adds `bin/`, `bin-*/`, `node_modules/` and `.antiphon/`. `obj/` is already ignored. Nothing tracked changes, so trees stay clean.
- Every seeded entry's write time is set to `Clock.Now − 30 h`, files first and then directories bottom-up.
- Task age defaults to 30 h.

Every case has an in-tick **positive control**: an eligible folder or tree that must be pruned. A missing implementation therefore fails each case on its control, so every witness is red first.

| ID | Method `[Arguments]` | Proves | Red at S0 because |
|---|---|---|---|
| V-1 | `C2696_prunes_old_build_output_and_keeps_source_and_evidence` | Old `obj/` (two files, known bytes) is gone. The tracked file, `git status` clean, `.antiphon/task-<id8>.md` and `.antiphon/checkpoints/r1/builds/bin-x/a.dll` are intact. One prune run (`Scope desktop-legacy-prune`, `Removed=1`), one row `pruned`. The log fields `Folders=1` and `Bytes=<seeded>` are read through `RecordingLogger` (the `DesktopDisk.AssertLog` pattern). | nothing deleted, no prune run |
| V-2 | `C2696_owner_facts_hold_the_tree` `working`, `blocked`, `land_pending`, `recovery_source`, `review_subject`, `live_session`, `path_shared`, `reserved` (a live `WorkspaceUseAdmission` consumer), `young_task` (23 h), `active_release` (operator-filed) | The held tree's `obj/` is byte-identical, no git process reached it (`AssertNoGit`), and no prune row exists for it. A second eligible tree in the same tick is pruned. | control tree not pruned |
| V-3 | `C2696_folder_checks_keep_the_folder` `young_entry` (one file written at `Clock.Now`), `link` (symlink, or junction on Windows, inside `node_modules/` to an outside dir with a sentinel), `secret_name` (`obj/credentials.json`), `nested_repo` (`node_modules/p/.git/HEAD`), `tracked_inside` (`tools/bin/keep.txt` force-added and committed, ignored `tools/bin/x.dll`) | That folder, and the outside sentinel, are intact with reasons `folder_young`, `folder_link`, `folder_protected` and `nested_repository`. For `tracked_inside`, `keep.txt` and `x.dll` are intact and no `tools/bin` row exists. The same tree's `obj/` is pruned, and the cursor state matches D-8: held for young, settled otherwise. | control `obj/` not pruned |
| V-4 | `C2696_kinds_bin_obj_bin_dash_node_modules_only` | `server/bin/`, `server/obj/`, `tests/x/bin-cp1/` and `client/node_modules/` go. Ignored `client/dist/` and protected `logs/` stay. | nothing deleted |
| V-5 | `C2696_switch_execute_and_preview` `switch_off`, `execute_off`, `preview` | `switch_off`: no prune run and the folder is intact; then the switch flips on and the next tick prunes it. `execute_off`: no prune run. `preview`: a `Preview` run with a `would_prune` row, the folder intact, and no cursor written. | `switch_off` second tick not pruned; no preview run |
| V-6 | `C2696_settled_cursor_never_rewalks` | Tick 1 prunes tree A. Tick 2 (+31 min) runs no git process on A and writes no new A row. | tick 1 prunes nothing |
| V-7 | `C0824DesktopLegacyReleaseSettingsTests.C2696_prune_settings_defaults_and_ranges` | Code defaults are false and 24. Shipped file values are true and 24, and they bind. `PruneMinTerminalHours` 23 and 8761 are refused naming the key, and 24 and 8760 pass. | no validator rule, no shipped key |

Windows-native class `C2696BuildOutputPruneNativeTests` (`tests/Antiphon.Tests/Application/`): `[Category("Integration")]`, `[ParallelLimiter<ProcessSpawnLimit>]`, `[Timeout(60_000)]`, the same pattern as `C0824DesktopLegacyReleaseNativeTests`. Each method skips off Windows, and every child is killed in `finally`.

| ID | Method `[Arguments]` | Proves |
|---|---|---|
| N-1 | `C2696_held_folder_is_skipped_intact` `open_handle` (child pwsh opens `obj\deep\held.dll`, share Read), `cwd` (child pwsh with its cwd in `obj\deep`) | Every file of `obj/` is still present, with reason `folder_held` and a held cursor. `bin/` in the same tree is pruned. After the child is killed and the backoff has passed, the next tick prunes `obj/`. |
| N-2 | `C2696_junction_inside_folder_is_never_followed` | `node_modules\linked` is a junction to an outside dir with a sentinel. The folder is kept (`folder_link`) and the sentinel is intact. `obj/` is pruned. |

N-1 and N-2 are green-only in CP-3: their hold assertions cannot fail while nothing deletes. Their red evidence is PC-1 and PC-2 below, executed at Mutation.

### Positive controls for Mutation (not run by Code)

| PC | Mutation | Must turn red |
|---|---|---|
| PC-1 | Delete the folder in place, without `MoveAside` | N-1 both arguments (Windows) |
| PC-2 | Drop the link refusal in the walk | V-3 `link`, N-2 |
| PC-3 | Skip the classifier check | V-3 `secret_name` |
| PC-4 | Use task age only (no newest-entry check) | V-3 `young_entry` |
| PC-5 | Drop the `ReviewSubjectTaskId`/`VerificationSubjectTaskId` relation | V-2 `review_subject` |
| PC-6 | Drop `RecoverySourceTaskId` from pending land | V-2 `recovery_source` |
| PC-7 | Drop the `.antiphon` segment exclusion | V-1 |
| PC-8 | Skip `HasLiveUseAsync` | V-2 `reserved` |

### Checkpoints

Lanes:
- CP-1 and CP-2 run on the default Linux lane (server2 through the global default; no `--runner` or `--platform`), one row per committed revision in the Code worktree.
- CP-3 needs Windows. Run it on the desktop lane (`--platform Windows`) against the Code tip: either a Windows Custom checkpoint task, or the Code task itself if it was placed there. A Linux run of CP-3 would skip every method (`row_failed`), so never import it into a Linux run.

```sh
scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-24-card-2696-desktop-build-output-prune-plan.md --rows CP-1 --expected-source-sha "$(git rev-parse HEAD)"
```

Use CP-2 on the S1–S3 tip. Use CP-3 on the desktop. The importer derives the row and total timeouts from the estimates (Code 37d150a6: an explicit total of 25 minutes was refused as `checkpoint-total-below-derived`). On exit 75, repeat `checkpoints wait --run <id>`. Slot exit 4 means the row did not run. Inspect each fresh `run.trx`. Require exactly the named methods and counts, no other prefix matches and no skips.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | EstimatedMinutesWindows |
|---|---|---|---|---|---|---|---:|---:|---:|
| CP-1 | S0 | `tests/Antiphon.Tests -> bin-c2696-red/` | prune-red | `/*/Antiphon.Tests.Application/(C2696BuildOutputPruneTests*)\|(C0824DesktopLegacyReleaseSettingsTests*)/(C2696_*)` | V-1..V-7 | 22 executed, 22 failed on their control or settings assertions, 0 skipped; no build, fixture or discovery failure | 22 | 10 | n/a |
| CP-2 | S1-S3 | `tests/Antiphon.Tests -> bin-c2696-green/` | prune-green | `/*/Antiphon.Tests.Application/(C2696BuildOutputPruneTests*)\|(C0824DesktopLegacyReleaseSettingsTests*)/(C2696_*)` | V-1..V-7 | 22 passed, 0 failed or skipped | 22 | 10 | n/a |
| CP-3 | all | `tests/Antiphon.Tests -> bin-c2696-native/` | prune-native | `/*/Antiphon.Tests.Application/C2696BuildOutputPruneNativeTests/*` | N-1, N-2 | 3 passed, 0 failed or skipped (Windows only) | 3 | 14 | 14 |

Roster check: `C2696BuildOutputPruneTests*` does not match `C2696BuildOutputPruneNativeTests`, and no other class starts with either operand. CP-1/CP-2 count: V-1 1 + V-2 10 + V-3 5 + V-4 1 + V-5 3 + V-6 1 + V-7 1 = 22.

## Performance budget

Applies [testing-and-build.md#performance-standards](../../testing-and-build.md#performance-standards) and [test-performance-standards.md](../../test-performance-standards.md).

**Selection.** One `Antiphon.Tests` build per row, with its server graph (Server, Core, Persistence and GitOperations, transitively). No client, E2E or full-assembly run. Wider coverage stays with the rc.

**Expected durations (Linux, from CARD-2672's DesktopLegacyWorld basis; nothing measured for these new methods yet):**

| Phase | Budget |
|---|---|
| Build | about 6 min (CARD-2672 Linux) |
| Container start and readiness | 15 s |
| Migration and template restore | 10 s |
| Per-case schema clone and seed | 1 to 2 s |
| Host discovery | 10 s |
| Bodies | V-7 under 1 s; 21 integration results at 5 to 25 s each, overlapping inside `GitProcessSpawnLimit` (2 to 4), about 2 to 3 min |
| Teardown | 15 s |
| Row | about 10 min |

**Windows CP-3:**
- Build 231 s warm to 491 s cold (desktop dev-loop investigation).
- 3 results at 20 to 40 s each: about 10 s of git at 115 to 140 ms per call, plus 1 to 2 s per child pwsh.
- Row about 14 min.

**Shared setup.**
- The assembly's PostgreSQL readiness, migrations and database template, and DesktopLegacyWorld's git template, are shared once per process.
- Each case owns its schema, repo, clock, DI scope and fault state.

**Child processes per case.**
- Setup: one `git worktree add` per tree, with commits and pushes in process (LibGit2Sharp, as DesktopLegacyWorld does).
- Product: one `git ls-files` per admitted worktree. V-2 control trees need one; held trees need none.
- Teardown: none beyond the world's.
- Windows: up to three processes per git call (launcher), plus one pwsh per N-1 argument.

**Fake clock.** `DesktopLegacyWorld.Clock` drives task age, folder cutoff, backoff and V-6's +31 min. Write times are set relative to it. `PauseBetweenSeconds=0`. `MaxTickMinutes` is not exercised. No sleeps.

**Timeouts.**
- Class default 90 s. The basis is `C0824DesktopLegacyReleasePolicyTests` (same world): class p90 30 s and heaviest case about 46 s on the cut, so 2× is about 90 s.
- Native 60 s, provisional, matching `C0824DesktopLegacyReleaseNativeTests`.
- Row timeouts are 20 min (Linux) and 30 min (Windows), about 2× the estimates. Totals are 25 and 35 min.
- These are provisional until Code records per-method durations from the CP-2 and CP-3 TRX. Any row over 30 min goes to Debug with SHA, roster, host and load.

**Product-side budget.**
- Deletion runs at disk speed. The manual pass's duration was not recorded, so the first executing tick's `elapsedMs` and bytes are the first measurement.
- Planning figure: about 176 new desktop trees a day reach 24 h. That is 3.7 per tick, of which about 0.7 a tick carry build output (35.3/day) at about 15 GB each. Each tree costs one `git ls-files`, about 0.2 to 1 s on Windows.
- Over the first few ticks the initial backlog of roughly 60 built trees is bounded by `MaxTickMinutes` (25).

**Recording.**
- Rows and run counters are in `WorktreeResidueRun`/`WorktreeResidueRunCandidate` (`Scope desktop-legacy-prune`).
- Bytes and elapsed time are in the server log (`Desktop build-output prune run …`; [docs/logs.md](../../logs.md)).
- Checkpoint evidence goes to `.antiphon/checkpoints/<run>/rows/<CP-n>/`.

## Activation

1. Land on master by the normal Review then land path. The desktop serves only the current `rc/YYYY-MM-DD` tip, so the change activates with the first rc that contains it and a desktop AppHost restart (`scripts/antiphon restart-apphost` from the canonical checkout). Verify `GET /api/version` against that rc's full SHA.
2. Optional before the first executing tick: run the preview, `POST /api/agent-tasks/worktree-residue/desktop-legacy-release/preview` (operator token). Read the prune run id from the log and its `would_prune` rows. Expect bytes per built tree near 15 GB, matching the manual pass (121 GB / 8).
3. Observe the first scheduled tick at :15 or :45. Read the run log line (`worktrees`, `pruned`, `folders`, `bytes`, `skipped` by reason, `elapsedMs`), then spot-check three pruned trees: source clean, `.antiphon` present, no `bin`/`obj`/`node_modules` left except kept folders. Read C: free space from the desktop disk reading.
4. Kill switch: set `WorktreeLegacyRelease:PruneBuildOutput=false`. It is hot-reloaded, re-read before every worktree and folder, and also stops a running tick's prune. Rollback needs no restore: build output is regenerated by the next build.

No session that waits for input is added or changed (CARD-1083 checklist not applicable).

## What remains for CARD-2140 S2–S4 (two reusable desktop worktrees)

- **S1 is on master:** `DirectWorkspaceSlotRoutes.cs`, and `SessionRunnerHttpClient : IDirectWorkspaceSlotClient`.
- **S2** (about 135 min): durable direct admission and pinned-baseline preparation in `AgentTaskDispatcher`, `DelegationWorktreeService`, `WorkspaceSlotRoleGate`, `RefOnlyDesktopProvisioner` and `RemoteWorkspace*`, using the D-3 bindings, behind a default-off direct role setting that starts with `Investigate`.
- **S3** (about 120 min): settlement, debt, late land and release derived from the saved binding.
- **S4** (about 100 min): provisioning (`DesktopSlotProvision.cs`) and the runbook.
- Then Review, an rc, and the S5 canary.
- The investigation's narrowing to exactly two `ws-NN` trees (`TaskCapacity=2, Headroom=0, MaxOverflowSlots=0`) is an S4/S5 setting choice, not code.

**Nothing blocks starting S2.**
- No operator decision is needed to start it. Route A is recommended and S5-0's reopen condition is met.
- Its files do not overlap this plan's (`DesktopLegacyReleasePolicyService`, `WorkspaceUseAdmission`, `TaskWorktreeRetirementService` extraction, store, settings).
- CARD-2140 D-6 leaves `card-task-*` retirement to this job, and `Classify` already refuses `ws-*` leaves (`slot_managed`).

**S5 activation, not S2, needs disk headroom:** two built slots plus a clone are 35 to 50 GB, and base creation bypasses the overflow check. This prune, and investigation option A, are what provide that headroom.
