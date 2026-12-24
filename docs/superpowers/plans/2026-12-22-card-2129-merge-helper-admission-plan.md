# CARD-2129 — Make the Merge helper admission test reliable under load

Only the CP-10 test needs repair. Measure the delay before admission, prove PostgreSQL blocks the worker and finish it before dropping its database on every exit. No production edits.

## Ground truth

The sole card move dispatched this Plan. Filtering 13,399 Antiphon project tasks by `cardIdentifier == CARD-2129` returned canceled Merge `8fc16619` and this Plan `01cb21e9`. Unbound Merge `7f7cbb0f` published `e12d7bddbc23822e0fa20eca15723bc0df97c03d` on November 29. Git confirms it is an ancestor of requested master `3a1e9a0d8c3865e0394073df569719f84321fe68`. The assigned base `657669571a2068d1655c3398252bc761354d395b` differs only in land graph records.

| Card assumption | What master does | Disposition |
|---|---|---|
| 1. Real admission timeouts erase the lease clock. | `RemoteWorkspaceService.cs:690–779` starts one attempt clock, limits admission to the remainder and classifies PostgreSQL timeouts and linked cancellation before generic failures. `SettlementSyncDebtPolicy.IsWaiting` keeps the clock and report open before expiry. `RunnerSettlementSyncTests.AdmissionDeferralKeepsTheOriginalRepositoryLeaseDeadline` uses a real holder between lease passes. `RunnerTaskSettlementTests.C2397_sustained_admission_settles_with_pending_debt_and_no_reply` exercises two sweeps. | Landed. Preserve immediate probing at expiry and the later [conditional debt policy](../../session-runtime-invariants.md#settlement-sync-debt). |
| 2. Reconciliation can fail an unowned direct resume. | `AgentSessionService.ResumeAsync` registers before saving Starting, checks the generation after admission and conditionally publishes Running. `SessionReconciliationService.cs:304` respects that owner. `AgentSessionLaunchFailureTests.ContendedDirectResumeAsync` advances past grace under a real lock and covers replacement with zero starts. | Landed. No session or Reply change. |
| 3. The Merge helper test can outlive its fixture. | `AgentTaskLandBoundaryControlledTests.cs:18–64` waits 15 s for interceptor entry. A timeout, observer failure or assertion can bypass `await land` before `LandingProtocolHarness.DisposeAsync` drops the clone. Review `e32af353` reports 94/95 at default parallelism, 95/95 at four-way and 1/1 isolated. | Still present. Each case owns a separate database. |
| 4. Earlier verification was incomplete. | Review CP-21 selected the wrong project for `tests/Antiphon.E2E/ContractSnapshotTests.cs`. CP-23 timed out in `C519_Converter_handoff`, CP-24 was cut off and CP-25–35 were unrun. The card records CP-18's inherited size failure as fixed. | No retroactive credit. Wider and native Windows checks belong to rc under [rule 8](../../orchestration-loop.md#standing-operating-rules). SourceLanding controls require separate commissioning. |

## Decisions

- **D-1. Keep the existing conflict and real lock.** Reuse `LandingProtocolHarness`, controlled Git and `WorkspaceAdmissionWaitProbe`. Reset the probe after request creation. Write monotonic timings to test output for worker start, injected conflict, observed command entry, confirmed PostgreSQL block, rollback and worker completion. Include the last phase, elapsed time and worker outcome even on failure. Entry observation includes scheduling delay.
- **D-2. Synchronize on the worker and the database.** Under one bounded cancellation token linked to TUnit, start `h.RunAsync(ct)` and observe command entry or early worker completion. Surface an early exit immediately, including the original error if routed through `h.FailAsync`. Use `WaitForPostgresAsync` to prove this holder blocks the backend. Keep the existing 500 ms check beyond the 100 ms interactive limit, starting it only after blocking is confirmed. Using entry alone could let an interactive timeout pass. No retry, exclusive lane, reduced parallelism or longer sleep.
- **D-3. Keep teardown local to the class that starts the worker.** Finish observation while held, roll back with an uncanceled token in `finally`, then await the actual worker even if rollback fails. An expired observation token cannot cancel the join. Preserve the primary failure and report cleanup failures too. No shared harness or probe changes.

## Slices and existing tests affected

Only `tests/Antiphon.Tests/Application/AgentTaskLandBoundaryControlledTests.cs` changes. Commit and push each step before running its row.

1. **S1 red (V-1)** — Extract the existing observe, release and join sequence unchanged. Add `C2129_TimeoutReleasesHolderAndJoinsWorker` against the same private helper. Supply an immediately faulted observation, a counted release and a worker held by a completion source. Capture whether release happened once and the helper stayed incomplete until the worker finished. Always open the gate, then check the original timeout propagates. Expect the missing release assertion to fail without a real timeout.
2. **S2 green (V-1, R-1)** — Apply D-1 through D-3 to `ContendedMergeHelperKeepsTheSameLandRequestPending` and the helper. While blocked, the same request must remain pending with no child and no NeedsResolution state. After release and join, require that request in NeedsResolution, exactly one Merge child and no LandRefused event. Keep both C448 matrices unchanged to reproduce the original parallel load.

[CARD-1782 lookup](../../testing-and-build.md#impacted-classes-card-1782) for this file also names `LandingSourceBoundaryControlTests`, `TestFixtureCleanupGuardTests` and `TestLaneCategoryGuardTests`. Leave those to rc. No migration, public DTO, route, operation label, remote script or statement budget changes.

## Known issues

The earlier 15 s failure does not distinguish slow preparation, scheduling or a worker that ended before admission. If the new row fails, use its phase times and worker error for Debug before changing budgets. Outside writes to owned test paths are [unsupported](../../project-context.md#threat-model-operator-decision-2026-11-29) and can corrupt fixture state. Add no repeated path or Git checks.

## Performance budget

Both rows are portable Server Integration in `Antiphon.Tests` → `Antiphon.Server`. No graph change or downstream task batch. One native build and one driver per committed SHA. Expect **9 min red, 11 min green**, about 20 min total excluding slot waits.

Retained checkpoint reports, December 18–22, Debian 12, 24 cores, analyzers off, distinct run IDs, granted successful builds and green zero-skip rows paired by build ID. Nearest-rank seconds exclude slot waits. These are proxies for the new selections.

| Sample | Load | Median / p95 | p95 reference |
|---|---|---|---|
| 323 builds | 2.61–56.01 | 470 / 782 | `20261218-213306-02c2` at `b4122b9ac7359eca36f3489c70c5116db17db81f` |
| 18 single cases in this class, other methods | 7.28–11.51 | test wall 10.2 / 22.1 | `20261222-092244-de6c` CP-4 at `ee10a521b660a47de900127dbd5745ee91710cd8` |
| 71 mixed rows of 70–120 results | 3.55–40.14 | driver 147 / 261, paired 655 / 892 | paired `20261219-024107-ac4b` CP-6 at `b6e962f25a68e28d5bc484eee360379324b0d2c3` |

- Allow 8 min build, 25 s discovery/host, 15 s container/readiness, 20 s migrations and template, 90 s parallel clone, seed and body work, 20 s teardown. Share `TestDbFixture` once per assembly. One isolated clone per landing case. Budget 1–2 s clone/seed and 5–22 s per loaded case within parallel wall time. S1's in-memory case needs no clone and under 1 s body. Zero per-case child starts in setup, product and cleanup on Linux and Windows. No web host, real Git, runner or verifier.
- Provisional CARD-2129 liveness guard **45 s** for the entire worker observation, about twice 22.1 s. Remove the unrelated 15 s entry cutoff. Real PostgreSQL drives the lock wait. No product clock or timeout changes. Use 27 min build and 30 min combined execution limits, near twice 782 and 892 s. The row override also controls the build. Track driver targets of 2 min red and 9 min green against p95 of 54 and 261 s. Allow 7 min extra hard wall for admission, twice 60 s build plus 150 s row wait p95.
- Keep fresh TRX, SHA, host/load, membership, phase output and receipts under ignored `.antiphon/checkpoints/<run-id>/`. Separate slot, build, database and filesystem waits from wall time. Mark missing spans unknown. TestDesign should refine these [budgets](../../testing-and-build.md#performance-standards) with available measurements. Compare the first green and next three matching rc observations per OS. Route any forecast or actual selection, batch, row or run over 30 min to Debug with timings.

## TestDesign handoff

Separate TestDesign is needed to specify the failure ordering and PostgreSQL assertions. Preserve the two rows below.

### Checkpoints

**Any lane**, default placement and default TUnit parallelism. Runner defaults and catalogue checked. CP-2 selects the historical 1 + 90 + 4 cases and the new case. No prefix collisions on the checked base or with CARD-2605's six proposed methods in the same file.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c2129-red/` | cleanup-red | `/*/Antiphon.Tests.Application/AgentTaskLandBoundaryControlledTests/C2129_TimeoutReleasesHolderAndJoinsWorker` | V-1 | 1 cleanup assertion failure, 0 skipped | 1 | 9 |
| CP-2 | S2 | `tests/Antiphon.Tests -> bin-c2129-green/` | contention-green | `/*/Antiphon.Tests.Application/AgentTaskLandBoundaryControlledTests/(C2129_TimeoutReleasesHolderAndJoinsWorker*)\|(ContendedMergeHelperKeepsTheSameLandRequestPending*)\|(C448_V10_EachAcknowledgedBoundaryRechecksSource*)\|(C448_V10_VerificationCannotFreezeOldTaskCoordinates*)` | V-1, R-1 | 96 passed, 0 failed or skipped | 96 | 11 |

Use `scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-22-card-2129-merge-helper-admission-plan.md --rows <CP-n> --expected-source-sha <full-HEAD> --row-timeout 27m --total-timeout 30m --total-timeout-override-reason "CARD-2129 twice paired p95" --hard-wall-timeout 37m`. Continue `wait` on exit 75. Slot timeout 4 is unrun. Verify exact TRX identities and retain the original CHECKPOINT lines. Setup errors and unrelated failures cannot satisfy S1.

## Verification design

### Inspection

Read at `3360ff6bd17abfa954446286c83a7ad0fdce8bf8`. Review `e32af353` saw the same 15 s entry failure as two Code runs. The isolated pass and the four-way pass leave default parallelism red.

| Bodies inspected | Boundary and witness |
|---|---|
| [AgentTaskLandBoundaryControlledTests](../../../tests/Antiphon.Tests/Application/AgentTaskLandBoundaryControlledTests.cs#L331), including the local worker and both C448 bodies | An entry timeout bypasses explicit rollback and join. Even a held-state assertion after rollback can bypass the join. V-1 exercises that sequence. R-1 keeps the 94 load cases. |
| [LandingProtocolHarness](../../../tests/Antiphon.Tests.Support/TestHelpers/LandingProtocolHarness.cs) initialization, request, run, failure and disposal, ControlledLandingGit command hooks and disposal, TestDbFixture, SharedStoreWarmup and TestDbFixtureLifecycle clone/drop | Run releases its queue entry in `finally`. Failure handling uses another scope. Harness disposal can force-drop the clone while either scope is live. V-1 and R-1 must join the outer worker first. |
| [WorkspaceAdmissionWaitProbe](../../../tests/Antiphon.Tests/TestHelpers/WorkspaceAdmissionWaitProbe.cs) and the neighboring `ContendedDirectResumeAsync` holder pattern | Reset replaces only the entry signal. The interceptor records the backend PID **before** execution. Only the holder's blocker query establishes the wait for R-1. |
| AgentTaskLandService request, RunLeasedAsync conflict branch and FailRequestAsync, AgentTaskService.CreateMergeTaskAsync and AdmitWorkspaceAsync, WorkspaceUseAdmission.RequireConsumerAsync, WorkspaceReservationJournal.TryAdmitConsumerAsync and AdmissionLock.AcquireAsync | The request itself takes admission. Later the conflict creates the helper through Background admission before saving the child and NeedsResolution together. Failure can commit LandRefused and return normally to the wrapper. R-1 distinguishes these outcomes. |

### Delivery inventory

Zero new or changed asynchronous deliveries. R-1 calls the worker directly through `h.RunAsync(ct)` on the persisted request. It reads committed rows by request and parent task ID. Controlled Git supplies the conflict, the event bus is a fake and V-1 substitutes local tasks for the worker and rollback. No hosted queue consumer, recipient, session input or recovery path changes. No claim of delivery, crash recovery or transcript coverage.

### Proves it works now

V-1 `AgentTaskLandBoundaryControlledTests.C2129_TimeoutReleasesHolderAndJoinsWorker` exercises the **same private helper** as R-1 in memory. One parameterless Integration result covers these two sequences in order.

**Timeout with successful cleanup.** Supply an already faulted observation with a specific `TimeoutException`, a release callback that increments a counter and returns a completed task, and an incomplete worker from a completion source with asynchronous continuations. Call the helper directly. Both callbacks settle inline, so the only suspension is the worker join. Save the counter and helper completion state **before** opening the gate. Open it in the witness's own `finally`, capture the helper's exception and observe the worker even on a broken implementation. No assertion, sleep, scheduling yield or wait for a release signal before opening.

Assert the saved release count **first**, then the final count (both 1), helper completed before worker (false), and the original timeout by reference. S1 retains the old ordering. CP-1 must execute just this method and fail at the saved count, expected 1, actual 0. The helper already faulted before the gate opened. A thrown timeout on its own earns no red credit.

**Timeout with failed cleanup.** With fresh tasks and counters, let release return an already faulted task and fault the worker when opening its gate. Use distinct exception instances. Require the same counts and incomplete helper, then all three errors in order, observation first, rollback second, worker third. Check identities in the aggregate. S2 must pass both sequences in CP-2.

### Guards the regression

R-1 `AgentTaskLandBoundaryControlledTests.ContendedMergeHelperKeepsTheSameLandRequestPending` exercises the real service and PostgreSQL in CP-2. One execution at default TUnit parallelism must show all of the following.

- **Before contention.** Use the existing fenced harness, 100 ms interactive setting, one added source and one accepted request. Save its ID and the fixture task ID, then reset the probe. Leave refusal and command-timeout injection off. Retain the controlled rebase conflict and single conflict path. Hold key (1017, 459) in a separate transaction on this clone before starting the worker.
- **Observation.** Use the single 45 s bound linked to `TestContext.Current!.Execution.CancellationToken` for the worker and observation, including held reads. Observe fresh entry or worker completion, then `WaitForPostgresAsync(holder, transaction, ct)` or worker completion. An early worker exit fails immediately, even a successful return. Retain the original worker error before calling `h.FailAsync`. If the worker wins during the query, cancel and drain the outstanding probe before reusing the holder for rollback. A canceled or faulted probe cannot count as success.
- **While held.** Require this holder's PID among `pg_blocking_pids` for the intercepted backend. The existing probe supplies that evidence once. Only then run `StillWaitingAsync(land)` for 500 ms and require true. With a separate observer, read the single original request untracked. Require IsPending true, state different from NeedsResolution and zero children of the saved parent. Capture these facts before release.
- **Every exit.** On success, timeout, cancellation, early exit, observer error or assertion failure, attempt rollback once with `CancellationToken.None`, then await the actual worker including any `h.FailAsync` work, even if rollback threw. No canceled wait proxy for the join. Keep the first error and any distinct cleanup failures. Both tasks must settle before the harness disposes services and the database.
- **After release and successful join.** Fresh untracked read by the same request ID must now give NeedsResolution. Select all children by parent before checking that the single child's role is Merge. Require no LandRefused event for the parent. No repost or second worker.
- **Evidence.** Record monotonic elapsed times from worker launch through injected conflict, observed entry, confirmed block, rollback and worker finish. Report start-to-entry and conflict-to-entry separately, including observer scheduling. Record rollback start separately from its return since the worker can resume during rollback. Retain the last observation phase, elapsed time and actual worker outcome or error on failure, even if cleanup advances. Missing phases stay unknown. A green run needs the complete sequence and the two database snapshots, with no upper-bound assertion on pre-command speed.

### Guard inventory

| Guard | Safety boundary | Control |
|---|---|---|
| G-1 | D-3. Failed observation still releases the holder exactly once before join. | PC-1 |
| G-2 | D-3. Even a failed release cannot let disposal overtake the worker. | PC-2 |
| G-3 | D-3. Cleanup cannot hide the primary error or disappear on a failed observation. | PC-3 |
| G-4 | D-2. A worker ending before entry cannot turn into a generic entry timeout or apparent success. | PC-4 |
| G-5 | D-1/D-2. Fresh command entry alone cannot certify a PostgreSQL block. | PC-5 |
| G-6 | D-2. Background conflict handling keeps the original request pending without a helper beyond the interactive limit. | PC-6 |
| G-7 | D-3/S2. Only the joined conflict outcome on that request with one Merge child and no refusal counts as recovery. | PC-7 |

### Positive controls

One variant per row. These are unbound recipes, **binding required after Code**. All seven are `higher-tier-required` (`binding-missing`) until the [binder](../../mechanical-pc-contract.md) resolves each payload and oracle against confirmed O/L. Bind one unique edit in the named file, actual preimage, mutant and payload hashes, exact context, build identity, filter and evidence paths. PC-1 through PC-5 target only the changed test file. PC-6 and PC-7 are temporary mutations in the named service file only, never Code edits.

| ID | Compiling defect, case and reachability | Detecting filter | Decisive red |
|---|---|---|---|
| PC-1 | Skip the helper's release callback on observation failure. V-1's first observation faults synchronously. The witness still opens the worker gate. | `/*/*/AgentTaskLandBoundaryControlledTests/C2129_TimeoutReleasesHolderAndJoinsWorker` | First saved release count 1 → 0. |
| PC-2 | Skip awaiting the worker only if release faulted. V-1's first sequence passes. In the second, rollback has failed and the worker is still gated. | `/*/*/AgentTaskLandBoundaryControlledTests/C2129_TimeoutReleasesHolderAndJoinsWorker` | Second completed-before-worker flag false → true, release count still 1. |
| PC-3 | Put the rollback exception ahead of the observation error when combining failures. Leave both awaits and the single-error path intact. | `/*/*/AgentTaskLandBoundaryControlledTests/C2129_TimeoutReleasesHolderAndJoinsWorker` | Second sequence, first inner exception is the rollback sentinel instead of the original timeout. |
| PC-4 | Inside the worker's existing try, replace the run await with `await Task.FromException(new InvalidOperationException("C2129-before-entry"))`. Keep the real failure handler and unsignaled reset probe. | `/*/*/AgentTaskLandBoundaryControlledTests/ContendedMergeHelperKeepsTheSameLandRequestPending` | Early worker failure carries InvalidOperationException with C2129-before-entry before cancellation. No entry or observation timeout. |
| PC-5 | Replace only the real holder acquisition with `await holder.BeginTransactionAsync()`. Keep the transaction, conflict and real admission command. It enters and can finish, but this holder never blocks its PID. | `/*/*/AgentTaskLandBoundaryControlledTests/ContendedMergeHelperKeepsTheSameLandRequestPending` | Worker completed before confirmed block, entry signaled, confirmation absent. Fail at the missing blocker evidence before the 500 ms check. |
| PC-6 | In `server/Application/Services/AgentTaskService.cs`, pass `WorkspaceAdmissionWaitPolicy.Interactive` only to the admission call in CreateMergeTaskAsync. The request is accepted normally and the same holder stays locked beyond 100 ms. | `/*/*/AgentTaskLandBoundaryControlledTests/ContendedMergeHelperKeepsTheSameLandRequestPending` | After confirmed blocking, the worker faults with WorkspaceAdmissionBusyException (workspace_admission_busy) during the hold. Require the original failure even if FailAsync returns. |
| PC-7 | In `server/Application/Services/AgentTaskLandService.cs`, change only the conflict branch's final request state assignment to `LandRequestState.Running`. Admission and child creation still succeed. | `/*/*/AgentTaskLandBoundaryControlledTests/ContendedMergeHelperKeepsTheSameLandRequestPending` | First post-join request read, expected NeedsResolution, actual Running. |

Code runs V-1 and R-1. Ordinary Review checks the diff, evidence and recipes. Post-land SourceLanding Mutation runs **all seven** separately. For each exact filter use the [checkpoint driver](../../testing-and-build.md#mutation-stage-positive-control-execution-card-0451) with `tests/Antiphon.Tests`, minimum 1, fresh forced builds and separate external evidence per phase. Baseline 1/1 green, break and require only the declared red (exit 1, one executed, one failed), restore exact bytes even on failure, then 1/1 green again. Zero skips throughout. Record build identity, TRX and assertion or original error. Missing barriers (including a missed block on PC-6) mean reachability unproven. A setup failure, deadline, silent survivor or stale binary earns no credit.

### Out of scope

The already landed lease and direct-resume repairs, wider historical CPs, Windows qualification and previous controls keep their original dispositions. No production, probe, shared fixture, queue or delivery change. Repeated path, Git or hash checks for outside writes to owned trees would add unsupported complexity. The unchanged C448 cases provide load only.

### Existing tests affected

Only `AgentTaskLandBoundaryControlledTests` changes. CARD-1782 on its path also returned `LandingSourceBoundaryControlTests` (delegates to unchanged C448), `TestFixtureCleanupGuardTests` and `TestLaneCategoryGuardTests`. These remain with rc. No affected migration, public DTO/route, operation label, remote script function or statement budget classes.

### Checkpoint execution

Use the single [Checkpoints table and command](#checkpoints) above unchanged. Commit and push S1 before CP-1, then S2 before CP-2. Use one native build and one filter per SHA, with separate receipt labels. Min sets `--min-executed`. Compare each fresh `rows/<id>/run.trx` to the exact identities and counts, including arguments.

- CP-1 must exit 1 with V-1's specified failure and zero skips. CP-2 must exit 0 with 96 passes and zero skips. It reruns V-1 and includes R-1, all 90 distinct C448 boundary tuples (nine changes across nine boundaries plus the contained remote cases) and four verification changes (source-ref, source-path, target, repository). None of the six now-landed C2605 methods matches. No extra class, narrowed concurrency, retry or isolated substitute.
- Keep the full tested SHA, unedited CHECKPOINT lines, verified build provenance, slot waits, host/load, group membership, TRX, phase output and report under the run identity. For a recurrence capture the last phase and worker outcome for Debug. A timeout before entry without the worker result leaves the cause open.

### Cost

**Code floor 20 min** (CP-1 9 + CP-2 11). **Mutation floor 196 min** (7 sequential cycles × 28 min). **Combined 216 min** excluding admission, authoring, binding and reporting. Each PC uses its single filter above for 9 min baseline + 9 min mutant + 1 min restoration + 9 min restored. That is 21 builds and drivers, 9 with the memory witness and 12 with one live case. No shared mutant builds. Folding V-1 into CP-2 saves a third ordinary driver and receipt, about 1 minute. No cross-SHA build reuse credit.

Refreshed retained December 18–22 Debian 12 samples with the [plan's cohort](#performance-budget) and nearest ranks, in seconds excluding admission. No exact new-method or Windows p95 yet.

| Sample | Load | Median / p95 | p95 reference |
|---|---|---|---|
| 337 successful builds | 2.61–56.01 | 464.12 / 782.44 | Same build as above |
| 24 other single results in this class, four runs | 7.28–11.51 | tests 10.20 / 22.06, driver 48.65 / 53.57 | Tests as above, driver `20261222-091207-65eb` CP-9 at `b1b5bfb8bbf31e693194be8081eff7c6e5f9f448` |
| 72 mixed rows with 70–120 results | 3.55–40.14 | driver 145.57 / 260.86, paired 648.81 / 892.31 | Paired as above, driver `20261219-181035-06ef` CP-2 at `19ea9fe8ccc1599959dae4c7545f03d375b79a6a` |

The 9/11 minute estimates retain the plan's typical build plus driver costs. The 45 s observation, 2/9 min driver targets, 27 min shared build/row override and 30 min execution limit track about twice the respective proxies. The runner couples build and row limits, so 27 min overstates the driver alone. Default totals are 30 and 32 min separately (50 combined, never run together). CP-2 uses the stated `totalTimeoutOverrideReason` of "CARD-2129 twice paired p95". Admission p95 remains 60 s build and 150 s mixed driver. The 37 min hard wall gives 7 min extra for admission. Measure red, first green and next three matching routine rc observations per OS under CARD-2129. Send any selection, batch or run forecast or observed above 30 min to Debug with timing evidence. Do not combine the PC cycles into one run.

**[R10 and R11](../../test-performance-standards.md#testdesign)**

- **1–4.** Setup, body and teardown start 0/0/0 children per case on Linux and Windows, including launchers (0 s Windows start penalty). One driver and assembly per row. CP-1 needs only local tasks, under 1 s body. CP-2 shares PostgreSQL startup, model, migrations or cache and template once. The 95 live cases own one clone and temp root each. R-1 needs one seeded owner, source change, conflict path, request, holder and worker. Direct seed and controlled Git suffice. Use the phase allowances above, about 8 min build plus at most 1 min typical single driver or 170 s loaded driver.
- **5–8.** PostgreSQL owns the interactive deadline, beyond the reach of a fake .NET clock. Entry and worker signals bound observation. The existing cancelable 20 ms blocker poll proves identity and only the post-block 500 ms window tests duration. No CLI contract or new command-text assertion. Reuse each phase's result. Release lets the worker commit, justifying the second read after join. Fixed-size work per case and bounded polling scale linearly with cases, with no cross-case scan.
- **9–12.** Independent clones, task IDs, holders, gates and Git roots allow default parallelism. The shared clone limiter already bounds maintenance connections (default four). No child-process limiter, exclusive host or serial test group. At most one cold build in the ordinary worktree, with a separate incremental build at the changed SHA. All green methods share that build. The two filters are the smallest selections for the deterministic red and historical load. Server Integration only, unchanged project graph and no downstream selection.
- **Timing gaps.** Keep DB open/hold, blocker query, observer reads, rollback, join, clone/drop and filesystem time distinct where available. Use the shared observation token on cancelable observations, existing provider bounds for fixture work and uncanceled cleanup inside the finite row wall. Record unavailable spans as unknown and separate parallel totals from wall and remainder. No missing seam requires replanning.

Handoff — guards=7, mapped=7, missing=0, duplicate PC maps=0. Mutation runs all seven PCs after land.
