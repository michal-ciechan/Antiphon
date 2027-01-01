# CARD-2923 · Release finished workspaces after publication

**The missing tip is unproven.** Running build `28b79c703d` includes CARD-2908/2910 and predates 2912/2917. Its `RefreshOriginAsync` discards stderr and returns on failure **before** the history walk. CARD-2917 traced six missing ancestors to GC. Its census cannot identify or exclude a fetch cause.

Read-only recount of `session-runner-*.log`, windows ending January 1 UTC. Neither named a missing object.

* 72 h to 05:42 (`15719d02`) reproduced 684 rechecks of 17 directories, including 25 `origin_unavailable` on six.
* 24 h to 08:29 gave 272 rechecks, 45 unavailable on 11. All 106 “origin refresh failed” lines were separate release deferrals of 37 tasks (seven for `783a6494`, first at 2 s).

## Ground truth

| Card assumption | Master `66cf7351d0` and evidence |
|---|---|
| Every refresh failure quarantines | CARD-2912 keeps the requested lease pending across restart and records the cause. The 15 s atomic fetch and prune of all heads still gates settlement and rechecks. Lease acquisition already fetches the exact task ref. |
| Clean HEAD means saved | `RunnerWorkspaceService.InspectUnpublishedAsync` uses patch equivalence for reporting. `RunnerWorkspaceSlotPool.PreservationRefusalAsync` requires exact ancestry. CARD-2917 protects promisor packs and retries the offline walk after fetching one missing commit. |
| 38 folders held 262 GB | 262 GB was the earlier 35-row census. Joining the 38 entries in `d327177f` to the ledger gives 11 private histories (124.6 GB, all rescued), eight refresh errors (78.8 GB), eight resets, five lingering, five nested and one dirty. Two of 37 closures were automatic. |
| 43 abandoned locks | 43 registration refusals across retained logs, 39 in that day on three paths. Modules or **any** `.lock` suffice. `WorktreeOutputLock.Dispose` normally leaves the empty file. |

## Decisions

**D-1. Zero automatic rescue refs.** The SSH deploy key and dry-run probe establish capability only. Settlement permits a requested fast-forward of the bound task ref. A public rescue could expose discarded secrets, private data, autostashes, messages and ancestors. Reject patch matches, subject allowlists and timed deletion. Only an explicitly authorized operator reviews the entire outgoing range, creates at most one create-only ref per independent approved tip, confirms its exact OID with `ls-remote` and records ownership. That owner deletes it only after closure and verified reachability from another durable published ref. Otherwise retain it.

**D-2. Original decision, narrowed after S3 by task `42eafe6b`.** Ignored directories can contain work. The sole exception to deleting output only with the proved tree is the [verified open-quarantine trim](../../session-runtime-invariants.md#runner-workspace-slots-card-0824-s1). CARD-2908 discounts whole Git-ignored bin/obj roots during inventory and trims oversized settled test builds. CARD-2910 resumes interrupted disposal with proof. Blocked tasks never grant settlement. Preserve their entire workspace including `.antiphon/`. Leave dirty notes (`df47bf802326`), nested work, pipes, unknown custody, persistent inventory or permission failures and loss decisions to a person.

**D-3. Keep the full proof first.** Another branch may contain the only published copy. A targeted lookup can prove success when an unrelated ref fails. It cannot prove work is unpublished.

## Independent landings

Each takes at most one day. Files below are under `src/Antiphon.SessionRunner/` and `tests/Antiphon.SessionRunner.Tests/`. Update [runtime rules](../../session-runtime-invariants.md) and [rollout](../../docker-stack.md#runner-workspace-slots-on-the-volume-card-0824-s1) with each change.

1. **S1 · Revisit saved history** (largest group, 19 rows totalling 203.4 GB historically). In `RunnerWorkspaceSlotPool.cs`, have `PrepareQuarantineAsync` save `SettledLeaseGeneration` for Linux phone-home `custody/unpushed` when `WorkspaceSlotReleaseService` grants settled release. Extend `IsAutoRecheckable` only for positive generations with task, branch, recorded HEAD and lock. All 19 historical rows lack this field. Never backfill from age or error text. In `C2541QuarantineAutoReleaseTests.cs`, preserve a reflog-only commit through restart, publish it later and require one automatic Pushed receipt, retained evidence and untouched successor. Refuse unstamped, stale, dirty and occupied cases.
2. **S2 · Survive an unrelated ref failure.** In the pool and `RunnerWorkspaceSlotPool.Origin.cs`, only on degraded `git` failure, spend the remaining 15 s refresh budget under the repository lease on one `ls-remote --refs origin` for task and configured published heads. Limit to settled Linux phone-home releases and fresh automatic checks. Require both exact names once, full commit IDs and published tip matching the local reset target. Use only these live IDs as `^OID` exclusions on stdin to `AuditHistoryAsync`, omitting `--not --remotes=origin`. Only a complete empty walk passes. Otherwise preserve deferral or hold. Keep warnings, cancellation, one-object recovery and operator paths. `C2912WorkspaceRefreshTests.cs` covers saved versus stale/deleted tips, private reflogs, malformed replies, timeout and subsequent reuse.
3. **S3 · Admit the idle checkpoint lock.** At pool registration admission allow only root `antiphon-build-output.lock`, regular, empty, single-link, same mount, no-follow and held with nonblocking exclusive flock. Keep the descriptor through journalled disposal. Reacquire on resume if present. Never unlink separately. Keep other locks, holder tokens, modules and ambiguous probes protected. In `C2541QuarantineAutoReleaseTests.cs` contrast shared/exclusive holds, links and bytes with idle success, crash recovery and exactly one close.

**Automatic disposal proof.** Use `CheckAndRemoveSettledQuarantineAsync` with auto-release enabled, clear qualification fence and use gate, inactive exact path, matching registration, directory, lease and task. Require complete empty holder scan, published HEAD, recorded HEAD, ORIG_HEAD, refs, both reflog sides, branch history and autostashes, clean index and tree, nested custody, evidence retention and bounded no-follow inventory. In S2 pass this admission to `DisposeScheduledWorktreeAsync` to drop duplicate Git checks. Keep idle retirement's independent admission.

**Limits.** S1 checks at most four least-recently checked rows per active 15 min pass, at most one unpushed. S3 raises the unpushed limit to three within those four after review `86a46c21` measured five Git calls per unsuccessful history check. Test rotation with a fake clock. Keep 1/2/4 min holder delays, 100-directory default and max(20 GiB, 10%) floor. Overflow requires two estimates above floor and active plus open bytes ≤ budget less one estimate. Compare unique holds, bytes, age and refresh causes for 24 h after activation. Disable auto-release on unsafe disposal.

## Known issues

Idle pools wait for activity. Remote refs can move after observation. Outside writes after admission are unsupported and can invalidate proof.

## Performance budget

Linux, serial, native outputs. SessionRunner integration uses one scratch Git template per process, private copies, fake clock, phase cuts and width-one process limiter. Budget 0.3/2/0.2 s setup/body/cleanup per new case, 0/16–48/0 children including helpers (CARD-2908 Linux trace `53d2d99974`). Windows would cost ~29 s at 48 starts before launcher overhead. No DB, containers or app startup.

Linux custody proxy `388ff48204`, n=10, load unknown, reflog p95 1.17 s. Keep CARD-1722's 60 s Git floor. Row limits provisional at twice estimates. Reprice to 2× p95 from five ordinary runs under CARD-2923. Save SHA, host/load, roster, per-test TRX, Git/I/O phases, wall, build (~1 min warm) and queue separately under `.antiphon/checkpoints/`. Cap admission at 15 min via `build.slotWaitMinutes` or `--slot-wait-minutes`. Debug any run over 30 min.

### Checkpoints

Commit and push red then green per slice. Use SHA-bound rows with automatic slots and `TUNIT_DISABLE_JSON_REPORT=true` throughout. R-1 covers repository guards. Before each green commit regenerate the index via `scripts/antiphon build-slot --label index -- scripts/antiphon regenerate-derived-impact-index`. Commit any change. Run CP-7–9 on the final tip. Gate one `dotnet build Antiphon.sln -p:RunAnalyzers=true` likewise. Budget 6 min per slice including index, 15 min final checks including 10 min solution.

**Existing tests affected.** [CARD-1782](../../testing-and-build.md#impacted-classes-card-1782) selects fixture cleanup. Preserve rehome, promisor history and warm retention assertions. No migration, wire, label, script or statement budget changes. No Windows-only filter.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | TimeoutMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---:|---|
| CP-1 | S1-red | tests/Antiphon.SessionRunner.Tests | history-red | `/*/*/C2541QuarantineAutoReleaseTests/C2923_History*` | S1 | saved stays open | 2 | 2 | 4 | true |
| CP-2 | S1 | tests/Antiphon.SessionRunner.Tests | history | `/*/*/C2541QuarantineAutoReleaseTests/*` | S1 | all pass | 79 | 3 | 6 | true |
| CP-3 | S2-red | tests/Antiphon.SessionRunner.Tests | refs-red | `/*/*/C2912WorkspaceRefreshTests/C2923_Refs*` | S2 | saved defers | 2 | 2 | 4 | true |
| CP-4 | S2 | tests/Antiphon.SessionRunner.Tests | refs | `/*/*/C2912WorkspaceRefreshTests/*` | S2 | all pass | 40 | 3 | 6 | true |
| CP-5 | S3-red | tests/Antiphon.SessionRunner.Tests | lock-red | `/*/*/C2541QuarantineAutoReleaseTests/C2923_Lock*` | S3 | idle refused | 2 | 2 | 4 | true |
| CP-6 | S3 | tests/Antiphon.SessionRunner.Tests | lock | `/*/*/C2541QuarantineAutoReleaseTests/*` | S3 | all pass | 81 | 3 | 6 | true |
| CP-7 | S3 | CP-6 | runner | `/*/*/(C0824WorkspaceSlotTimeoutBudgetTests*)\|(TestClassificationGuardTests*)/*` | R-1 | all pass | 86 | 1 | 2 | true |
| CP-8 | S3 | tests/Antiphon.Tests.Invariants | index | `/*/*/(DerivedImpactIndexInvariantTests*)\|(TestFixtureCleanupGuardTests*)\|(DockerStackDocumentationTests*)/*` | R-1 | all pass | 28 | 2 | 4 | true |
| CP-9 | S3 | tests/Antiphon.Tests | plan | `/*/*/PlanCheckpointClassSelectionGuardTests/*` | R-1 | all pass | 4 | 2 | 4 | true |
