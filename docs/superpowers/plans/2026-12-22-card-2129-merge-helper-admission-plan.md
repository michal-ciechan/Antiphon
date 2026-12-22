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
