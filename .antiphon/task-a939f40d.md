# CARD-2758 delivery verdict and incident recovery

The queue commits each failed verdict before incident storage. An interrupted or refused report stays recoverable by the next stranded-queue sweep. The sweep records one incident per eligible batch without sending input.

## Source and scope

Code and landing owner `a939f40d-f4fe-428f-8847-28857b98cfc4` on `feat/card-task-a939f40d` in `/work/worktrees/ws-29-d9`. The base is `c9331c87f70f08250911f03c0c054aa7ceac71d1`, the supplied CARD-0682 and CARD-2756 state. All commits were pushed to the assigned ref. No change to their submit evidence, refund, retry, park, relaunch, generation or input admission rules. No migration, project, solution, analyzer or policy change. Restart impact is server only on activation. No landing or activation attempted.

The card and task brief give the three acceptance requirements. No separate landed CARD-2758 plan, numbered V-n/R-n list, manual scenario, PC-n or variant was supplied. The closed local manifests are reproduced below. Verification is Final. No ordinary IDs deferred. No bound pack, no mutant execution or red/restore/green cycle. SourceLanding Mutation remains pending for the caller even with zero controls. No human decision blocks Review.

Through the last tested change, the task diff is 12 files +783/-256. Production is 8 files +282/-225, net +57, including incident formatting moved to one partial. Tests are 3 files +278/-1. The generated index is +223/-30. This report is a subsequent documentation-only commit.

## Acceptance and delivery path audit

1. **Verdict first, passed.** The queue transaction saves status, attempt accounting, verdict and timestamp with one durable copy of the batch verdict in the existing indexed audit table. This is the last state needed to reconstruct that attempt if a late prompt or a later attempt changes the queue row. No supervisor, incident, page or alert is part of that commit. Shared database failure of this first commit remains a storage failure. No migration is needed. The event values are additive, and there is no inference about historical Sent rows that lack proof of submission.
2. **Sweep repair, passed.** In a separate scope and transaction the original reporter or a sweeper conditionally changes QueueDeliveryPendingReport to QueueDelivery. Only the winning transaction can save the incident, with alerts disabled. Rollback leaves it pending. Commit consumes it before alert delivery. A crash between commits leaves only the verdict. Concurrent reporters contend on one audit ID per batch. A failed alert after commit cannot produce another incident. The audit archive leaves pending content intact and can clear it after handling. The replay path sends no input, spends no attempts and performs no kill or relaunch. Normal queue work continues to use the existing transcript and composer checks.
3. **Adjacent reporting, inspected and tested.** CallerNotes already saves collection leases before returning the page and commits acknowledgement as Delivered before updating collected report receipts and publishing the queue change. LostDeliveryPages already queries committed misses in a new scope and independently raises by message ID with TryRaiseAsync. Its own sweep covers missed pages. Both are unchanged. Expectations already commits the attempt and operator debt before the hold note in ExpectationNudgeDeliveryService. The indirect screen-only warning from DeliverAsync could run before this outcome callback. It now follows the callback. The same warning follows the queued Delivered save for ordinary, overlay, forced and Enter-only sends, or follows the direct result where there is no queue row.

The same ordering covers general misses, refunded attempts, terminal parks for truncation and forbidden bodies, supervision cancellations and boot wedges. Transport revert and uncertainty handling and pointer deferral already persist their decisions first. An oversize observation is preflight and a withheld submit has no submitted verdict. Recovery targets newly committed queue delivery incidents. Rowless direct notifications, preflight diagnostics and subsequent alert transport have no new sweep guarantee. Existing suppression and owner rules still apply. The UI or channel page key remains per message even when two rows share one incident. The sweep uses saved classification facts instead of retaining a screen or complete prompt. Transient working-state and restart text is only available to the original handler.

## Red and green

- At `736d76c36d152718ee2004aeca1bd05c1da02054` all six selected cases failed. The injected incident timeout left the owned and unclaimed rows Sent. The interrupted save already contained the incident, late transcript recovery lost the missed incident, and both terminal outcomes failed to park. The race fixture counts two separately owed channel pages and a single batch incident.
- At `f21c0b438cebd4f5f15d71ebcbf1942fdbb52eda` the added boot case failed with Sent instead of Canceled. At `1688764795455c15a729befbe6746207cc921f95` the complete direct class passed 24/24, including those seven cases.
- At `1bf06aa647296d5af5a77a2c7cede2894e08e7f3` three reporting cases failed. Archival erased pending details and the queued screen warning was lost. The first expectation setup produced NoSubmitOutput and did not establish a warning-order failure. At `6b37bf1651721e7a7223ad748da91652d8e1fc97` a consumed submit with no transcript exposed the actual ordering failure, one incident visible at the outcome callback instead of zero.
- The reporting and archive fix at `b87ad99816ed07f3bdef446f8bddaee458b193e8` and generated index at `f5ed05f50f251e771eb2e071e888437f1909de6f` passed the 337 queue cases, including 27 direct cases and all 10 new argument-expanded cases. CP-4 had one failure in 147 cases. ExpectationDirectDeliveryTests.C650_No_baseline_screen_only_submit_holds_until_the_transcript_shows_it expected screen_only_submit while the fake showed a readable retained draft. The approved queue logic treats that as NoSubmitOutput. Git objects were inspected read-only. No execution at the base or claim of inherited red.
- At `755ee8be58fe4fa3fcad1e9d78b1e86597c278e2` the adjacent fixture hides the composer for the redraw only, then restores the screen and explicitly verifies the retained draft. All original assertions remain. CP-4 passed 147/147 including all 14 expectation cases (6m27s wall). Builds completed with warnings, including nullable diagnostics on unchanged lines in SessionMessageQueueService and SessionMessageQueueBootWedgeTests.
- Final Linux selection totals 1,154 passes with zero skips, counting the successful run of each row once. CP-1 through CP-9 respectively passed 337, 362, 78, 147, 26, 1, 173, 22 and 8. Only CP-4 changed source after its initial run. No claim that the other rows were executed at the fixture or report tip.

## Selection, platform and performance

Each selection used `scripts/antiphon checkpoints run --plan .antiphon/c2758/<name>.md --expected-source-sha <full committed HEAD>` with the tool's host slot. The only separate build drivers were `scripts/antiphon build-slot --label card2758-index -- scripts/antiphon regenerate-derived-impact-index` on the reporting fix (slot=granted waited=75s held=39s, changed) and the same generator with label card2758-index2 on the fixture change (slot=granted waited=0s held=48s, unchanged). The gate warns about the non-dotnet wrapper. No separate test runs or low-load delay. The initial nine-row run took 22m20s wall (32m01s sequential equivalent, 55.601s admission only) on Debian 12, 24 cores, load average 18.59/24.55/27.16 at capture. All individual runs stayed under 30 minutes. No timeout, assertion or policy relaxation. No repeat of green proof merely to increase confidence.

`scripts/antiphon impacted-classes --range c9331c87f70f08250911f03c0c054aa7ceac71d1..HEAD --json` matched codex-real-cli-boot (CP-4), persistence-model-checks (CP-5), layering-guard and test-lane-category (CP-2), test-fixture-cleanup (CP-6), input-delivery-uncertainty (CP-1/4/7/8/9) and e2e-unknown-input-hold (native Windows). The fixture-only edit added the lane guard already covered by CP-2. The parallel Antiphon.Tests invariant filter came from `impacted-classes --repository-invariants --json`. It includes 11 mechanical contract, 5 platform guidance and 13 layering cases. CP-3 covers policy and index behavior. The brief limits ordinary work to direct and affected classes, the parallel invariant row and matching globs. The tool also lists 92 derived classes at the fixture tip. No claim for all derived-only readers, the other Merge-only invariant projects, capped readers, whole assemblies or the nightly/rc Unit lane. Capped remainders are 131 for SessionMessageQueueService, 130 for Expectations, 128 for FailureIncidents and 92 for SessionMessageQueueStore.Queue, with overlap. There is no migrations row or downgrade selector triggered.

**Before landing on native Windows**, run both outstanding filters on the candidate. Linux results do not count for these.

- `tests/Antiphon.Tests` with `/*/*/(AgentSessionServiceIntegrationTests*)|(SessionMessageQueueGrokPtyIntegrationTests*)|(SessionMessageQueuePtyIntegrationTests*)|(SessionQueueReceiptPlumbingTests*)/*`
- `tests/Antiphon.E2E` with `/*/*/AgentTaskLandDeliveryE2ETests/(C488_ReviewDeliveryCrashMatrix_Batch4*)`

Keep the separate prerequisite obligations from CARD-0682/2756, including DelegateLaunchArgvIntegrityTests, GrokDelegateEndToEndTests and GrokSignInRuntimeTests. The runner-defaults and session-runners GETs returned 200. OS witness inventory passed on both tested Final tips with `.antiphon/c2758/os-final.json` and `.antiphon/c2758/os-repair.json`, using the inherited `.antiphon/task-d5a3f710.md` checkpoint document for the helper's required plan argument. The helper reports the generated JSON as unrecognized. No new OS choice, startup code or native branch to witness. Review owns execution and runtime identity checks.

### R11 Code

1. Each new case and the repaired expectation case start zero child processes on Linux and Windows, including setup and cleanup. Fake terminal input and a shared test database are used. Windows timings were not measured.
2. Shared PostgreSQL setup stays in TestDbFixture. Per-case work is limited to harness, state and cleanup, including isolated schemas for archive and expectation work.
3. The tests seed the attempt and transcript evidence directly and invoke the real compiled service. The fake adapter only supplies input and observations.
4. One queued row suffices except for two coalesced channel rows that distinguish a batch incident from per-message pages. Truncation uses an 800-character suffix and a 250-character observed prefix.
5. No new sleeps or polls. EF save callbacks time the injected exception and post-commit interruption. Confirmation still uses the existing harness verification windows. Concurrent sweep completion uses Task.WhenAll.
6. Fresh observers check committed status, attempts, timestamps, actual incidents and pages. Adapter writes, submitted bodies, hold release and relaunch counts cover side effects. No command-line text checks or new real CLI cost.
7. State is observed on opposite sides of a write, crash or sweep. The durable classification avoids rebuilding the failed attempt from a mutable row. No per-write Git checks. Outside writes to owned paths are unsupported.
8. The pending event query is indexed by event type. Each batch has one conditional update and bounded per-batch decisions under normal load. Recovery loads the pending backlog and visits each record, so prolonged outages increase sweep work. Existing terminal park deduplication compares the batch keys to the owner's prior reasons.
9. The inherited MessageQueue resource serializes cases that can sweep the same database. The concurrency witness deliberately runs two service instances against the same batch. Independent rows used the checkpoint scheduler.
10. No new launcher or process limiter. The shared queue lock protects sweep state. The new work stays in process.
11. Seven builds for the nine-row selection. CP-3 and CP-4 reuse CP-2. The red-first slices and the single-row rerun use isolated builds at different committed inputs. All phase times below are measured on the assigned host. Estimates remain provisional.
12. Fresh TRX definitions were joined by test ID to every result. Class names, method filters, parameter counts, namespace, totals, clean start/end SHAs and verified build receipts were inspected. No empty, skipped or unexpected classes. Results and the original CHECKPOINT lines follow.

## Evidence

Paths below are local to the assigned worktree. Each run's report.json, host.txt, build logs and rows/CP-n/run.trx are under `.antiphon/checkpoints/<run-id>/`. Generated receipts stay ignored. Each block names its local plan and actual tested SHA. The first five are red-first or intermediate selections. Only the red CP-4 was repeated after the Final run.


### .antiphon/c2758/red.md

````markdown
# CARD-2758 regression witnesses
### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---|---|
| CP-1 | all | tests/Antiphon.Server.SessionQueue.Tests -> bin-c2758-red/ | queue | `/*/*/DeliveryFailurePageTests/C2758_*` | CARD-2758 | incident save, interruption, race, parks | 6 | 8 |
````

```text
red 20261226-223805-b0cd at 736d76c36d152718ee2004aeca1bd05c1da02054 wall=148.5s
bin-c2758-red ok slot=granted waited=0s build=112.4s
CHECKPOINT CP-1 commit=736d76c36d152718ee2004aeca1bd05c1da02054 build=ok filter=/*/*/DeliveryFailurePageTests/C2758_* executed=6 passed=0 failed=6 skipped=0 trx=/work/worktrees/ws-29-d9/.antiphon/checkpoints/20261226-223805-b0cd/rows/CP-1/run.trx slot=granted waited=0s dirty=0 source=736d76c36d152718ee2004aeca1bd05c1da02054 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-1 waited=0s executed=30.505s wall=30.514s
PHASES CP-1 slotWait=0s build=112.3781665s startup=11.8414688s testsWall=7.9665455s teardown=6.5484591s hostWall=26.356473s
CP-1 1 classes DeliveryFailurePageTests 6
{"C2758_Incident_outage_preserves_the_miss_and_next_sweep_repairs_it_once":2,"C2758_Crash_after_verdict_then_two_sweepers_record_one_incident_for_the_batch":1,"C2758_Late_prompt_after_incident_failure_prevents_retyping_and_keeps_the_failed_attempt":1,"C2758_Incident_failure_cannot_unpark_a_terminal_result":2}
```

### .antiphon/c2758/wedge.md

````markdown
# CARD-2758 regression witnesses
### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---|---|
| CP-1 | all | tests/Antiphon.Server.SessionQueue.Tests -> bin-c2758-wedge/ | queue | `/*/*/DeliveryFailurePageTests/C2758_Boot_wedge_*` | CARD-2758 | boot cancellation | 1 | 8 |
````

```text
wedge 20261226-224210-0a5a at f21c0b438cebd4f5f15d71ebcbf1942fdbb52eda wall=69.7s
bin-c2758-wedge ok slot=granted waited=0s build=32.9s
CHECKPOINT CP-1 commit=f21c0b438cebd4f5f15d71ebcbf1942fdbb52eda build=ok filter=/*/*/DeliveryFailurePageTests/C2758_Boot_wedge_* executed=1 passed=0 failed=1 skipped=0 trx=/work/worktrees/ws-29-d9/.antiphon/checkpoints/20261226-224210-0a5a/rows/CP-1/run.trx slot=granted waited=0s dirty=0 source=f21c0b438cebd4f5f15d71ebcbf1942fdbb52eda sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-1 waited=0s executed=29.979s wall=29.986s
PHASES CP-1 slotWait=0s build=32.9313993s startup=10.4446619s testsWall=7.796259s teardown=7.8135212s hostWall=26.0544422s
CP-1 1 classes DeliveryFailurePageTests 1
{"C2758_Boot_wedge_commits_cancellation_and_relaunches_despite_incident_outage":1}
```

### .antiphon/c2758/direct.md

````markdown
# CARD-2758 regression witnesses
### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---|---|
| CP-1 | all | tests/Antiphon.Server.SessionQueue.Tests -> bin-c2758-direct/ | queue | `/*/*/DeliveryFailurePageTests/*` | CARD-2758 | incident save, interruption, race, parks | 24 | 8 |
````

```text
direct 20261226-224558-d152 at 1688764795455c15a729befbe6746207cc921f95 wall=199.3s
bin-c2758-direct ok slot=granted waited=27s build=103.2s
CHECKPOINT CP-1 commit=1688764795455c15a729befbe6746207cc921f95 build=ok filter=/*/*/DeliveryFailurePageTests/* executed=24 passed=24 failed=0 skipped=0 trx=/work/worktrees/ws-29-d9/.antiphon/checkpoints/20261226-224558-d152/rows/CP-1/run.trx slot=granted waited=0s dirty=0 source=1688764795455c15a729befbe6746207cc921f95 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-1 waited=0s executed=61.993s wall=62.007s
PHASES CP-1 slotWait=27s build=103.1600588s startup=21.5634875s testsWall=28.7834032s teardown=4.3938982s hostWall=54.7407889s
CP-1 1 classes DeliveryFailurePageTests 24
{"C2758_Incident_outage_preserves_the_miss_and_next_sweep_repairs_it_once":2,"C2758_Crash_after_verdict_then_two_sweepers_record_one_incident_for_the_batch":1,"C2758_Late_prompt_after_incident_failure_prevents_retyping_and_keeps_the_failed_attempt":1,"C2758_Incident_failure_cannot_unpark_a_terminal_result":2,"C2758_Boot_wedge_commits_cancellation_and_relaunches_despite_incident_outage":1}
```

### .antiphon/c2758/reporting.md

````markdown
# CARD-2758 regression witnesses
### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---|---|
| CP-1 | all | tests/Antiphon.Server.SessionQueue.Tests -> bin-c2758-report/ | queue | `/*/*/DeliveryFailurePageTests/C2758_Reporting_*` | CARD-2758 | screen warning and archival | 3 | 8 |
````

```text
reporting 20261226-224958-27cd at 1bf06aa647296d5af5a77a2c7cede2894e08e7f3 wall=194.9s
bin-c2758-report ok slot=granted waited=82s build=56.2s
CHECKPOINT CP-1 commit=1bf06aa647296d5af5a77a2c7cede2894e08e7f3 build=ok filter=/*/*/DeliveryFailurePageTests/C2758_Reporting_* executed=3 passed=0 failed=3 skipped=0 trx=/work/worktrees/ws-29-d9/.antiphon/checkpoints/20261226-224958-27cd/rows/CP-1/run.trx slot=granted waited=0s dirty=0 source=1bf06aa647296d5af5a77a2c7cede2894e08e7f3 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-1 waited=0s executed=50.515s wall=50.523s
PHASES CP-1 slotWait=82s build=56.1568657s startup=16.0764864s testsWall=26.0767167s teardown=3.8586369s hostWall=46.01184s
CP-1 1 classes DeliveryFailurePageTests 3
{"C2758_Reporting_pending_verdict_survives_audit_archival":1,"C2758_Reporting_screen_warning_follows_the_expectation_outcome":1,"C2758_Reporting_screen_warning_is_retried_without_repeating_the_submit":1}
```

### .antiphon/c2758/expect.md

````markdown
# CARD-2758 regression witnesses
### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---|---|
| CP-1 | all | tests/Antiphon.Server.SessionQueue.Tests -> bin-c2758-expect/ | queue | `/*/*/DeliveryFailurePageTests/C2758_Reporting_screen_warning_follows_the_expectation_outcome` | CARD-2758 | expectation callback | 1 | 8 |
````

```text
expect 20261226-225345-ae73 at 6b37bf1651721e7a7223ad748da91652d8e1fc97 wall=240.8s
bin-c2758-expect ok slot=granted waited=164s build=23.3s
CHECKPOINT CP-1 commit=6b37bf1651721e7a7223ad748da91652d8e1fc97 build=ok filter=/*/*/DeliveryFailurePageTests/C2758_Reporting_screen_warning_follows_the_expectation_outcome executed=1 passed=0 failed=1 skipped=0 trx=/work/worktrees/ws-29-d9/.antiphon/checkpoints/20261226-225345-ae73/rows/CP-1/run.trx slot=granted waited=0s dirty=0 source=6b37bf1651721e7a7223ad748da91652d8e1fc97 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-1 waited=0s executed=46.160s wall=46.179s
PHASES CP-1 slotWait=164s build=23.3250792s startup=12.8183981s testsWall=13.5953088s teardown=12.3049093s hostWall=38.7186162s
CP-1 1 classes DeliveryFailurePageTests 1
{"C2758_Reporting_screen_warning_follows_the_expectation_outcome":1}
```

### .antiphon/c2758/final.md

````markdown
# CARD-2758 delivery verdict and incident ordering

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---|---|
| CP-1 | all | tests/Antiphon.Server.SessionQueue.Tests -> bin-c2758-1/ | queue | `/*/*/(DeliveryFailurePageTests*)\|(SessionMessageQueueBootWedgeTests*)\|(SessionMessageQueueDeliveryVerificationTests*)\|(SessionMessageQueueSupervisionTests*)\|(SessionMessageQueuePhoneHomeDropTests*)\|(SessionMessageQueueInterruptedAttemptTests*)\|(SessionMessageQueueWedgedHeadTests*)\|(SessionMessageQueueServiceTests*)\|(SessionMessageQueueCodexPointerTests*)\|(SessionMessageQueueDeliveredSpillTests*)\|(SessionMessageQueueDeliveredSpillRecoveryTests*)\|(C2742RefundedTypingTests*)\|(C2742SwallowedEnterTests*)/*` | CARD-2758 | all selected cases pass | 39 | 12 |
| CP-2 | all | tests/Antiphon.Tests -> bin-c2758-2/ | parallel | `/*/*.Invariants/*/*` | CARD-2758 | all selected cases pass | 1 | 7 |
| CP-3 | all | CP-2 | policy | `/*/*/(TestClassificationPolicyTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(DerivedImpactIndexTests*)/*` | CARD-2758 | all selected cases pass | 4 | 3 |
| CP-4 | all | CP-2 | delivery | `/*/*/(AgentTaskMidTurnRefineTests*)\|(CodexCliObservationGapTests*)\|(GrokRulesCompactionRecoveryTests*)\|(GrokRulesReadyOrderingTests*)\|(LandRefusalDeliveryWitnessTests*)\|(StandingSessionSwitchConcurrencyTests*)\|(CodexBootPointerCanaryTests*)\|(ExpectationDirectDeliveryTests*)\|(C2719CallerNoteCollectTests*)\|(AgentSupervisionTests*)/*` | CARD-2758 | all selected cases pass | 10 | 7 |
| CP-5 | all | tests/Antiphon.Server.Persistence.Tests -> bin-c2758-5/ | persistence | `/*/*/(AppDbContextModelTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)\|(Phase9AuditStoreTests*)\|(Phase9SessionMessageQueueStoreTests*)/*` | CARD-2758 | all selected cases pass | 4 | 4 |
| CP-6 | all | tests/Antiphon.Tests.Invariants -> bin-c2758-6/ | cleanup | `/*/*/(TestFixtureCleanupGuardTests*)/*` | CARD-2758 | all selected cases pass | 1 | 2 |
| CP-7 | all | tests/Antiphon.Server.Attention.Tests -> bin-c2758-7/ | attention | `/*/*/(AttentionServiceTests*)/*` | CARD-2758 | all selected cases pass | 1 | 3 |
| CP-8 | all | tests/Antiphon.Server.Hosting.Tests -> bin-c2758-8/ | hosting | `/*/*/(SessionQueueAbandonTests*)/*` | CARD-2758 | all selected cases pass | 1 | 3 |
| CP-9 | all | tests/Antiphon.Server.PhoneHome.Tests -> bin-c2758-9/ | phonehome | `/*/*/(PhoneHomeOutageMentionTests*)/*` | CARD-2758 | all selected cases pass | 1 | 3 |

````

```text
final 20261226-230156-9851 at f5ed05f50f251e771eb2e071e888437f1909de6f wall=1340.4s
bin-c2758-1 ok slot=granted waited=23s build=78.7s
bin-c2758-2 ok slot=granted waited=164s build=160.9s
bin-c2758-5 ok slot=granted waited=278s build=16.8s
bin-c2758-6 ok slot=granted waited=187s build=17.5s
bin-c2758-7 ok slot=granted waited=134s build=19.9s
bin-c2758-8 ok slot=granted waited=88s build=15.9s
bin-c2758-9 ok slot=granted waited=58s build=22.5s
CHECKPOINT CP-1 commit=f5ed05f50f251e771eb2e071e888437f1909de6f build=ok filter=/*/*/(DeliveryFailurePageTests*)|(SessionMessageQueueBootWedgeTests*)|(SessionMessageQueueDeliveryVerificationTests*)|(SessionMessageQueueSupervisionTests*)|(SessionMessageQueuePhoneHomeDropTests*)|(SessionMessageQueueInterruptedAttemptTests*)|(SessionMessageQueueWedgedHeadTests*)|(SessionMessageQueueServiceTests*)|(SessionMessageQueueCodexPointerTests*)|(SessionMessageQueueDeliveredSpillTests*)|(SessionMessageQueueDeliveredSpillRecoveryTests*)|(C2742RefundedTypingTests*)|(C2742SwallowedEnterTests*)/* executed=337 passed=337 failed=0 skipped=0 trx=/work/worktrees/ws-29-d9/.antiphon/checkpoints/20261226-230156-9851/rows/CP-1/run.trx slot=granted waited=0s dirty=0 source=f5ed05f50f251e771eb2e071e888437f1909de6f sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-1 waited=0s executed=401.296s wall=401.311s
PHASES CP-1 slotWait=23s build=78.6778932s startup=14.4393903s testsWall=375.6536517s teardown=5.2894014s hostWall=395.3824435s
CP-1 13 classes SessionMessageQueueDeliveredSpillTests 9, C2742RefundedTypingTests 4, SessionMessageQueueDeliveredSpillRecoveryTests 5, C2742SwallowedEnterTests 4, DeliveryFailurePageTests 27, SessionMessageQueueBootWedgeTests 11, SessionMessageQueueCodexPointerTests 29, SessionMessageQueueDeliveryVerificationTests 127, SessionMessageQueueInterruptedAttemptTests 25, SessionMessageQueuePhoneHomeDropTests 5, SessionMessageQueueServiceTests 26, SessionMessageQueueSupervisionTests 3, SessionMessageQueueWedgedHeadTests 62
{"C2758_Incident_failure_cannot_unpark_a_terminal_result":2,"C2758_Incident_outage_preserves_the_miss_and_next_sweep_repairs_it_once":2,"C2758_Crash_after_verdict_then_two_sweepers_record_one_incident_for_the_batch":1,"C2758_Reporting_pending_verdict_survives_audit_archival":1,"C2758_Late_prompt_after_incident_failure_prevents_retyping_and_keeps_the_failed_attempt":1,"C2758_Boot_wedge_commits_cancellation_and_relaunches_despite_incident_outage":1,"C2758_Reporting_screen_warning_follows_the_expectation_outcome":1,"C2758_Reporting_screen_warning_is_retried_without_repeating_the_submit":1}
CHECKPOINT CP-2 commit=f5ed05f50f251e771eb2e071e888437f1909de6f build=ok filter=/*/*.Invariants/*/* executed=362 passed=362 failed=0 skipped=0 trx=/work/worktrees/ws-29-d9/.antiphon/checkpoints/20261226-230156-9851/rows/CP-2/run.trx slot=granted waited=0s dirty=0 source=f5ed05f50f251e771eb2e071e888437f1909de6f sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-2 waited=0s executed=246.358s wall=246.362s
PHASES CP-2 slotWait=164s build=160.9238168s startup=11.1430913s testsWall=227.2387104s teardown=1.9031101s hostWall=240.2849115s
CP-2 59 classes BuildOutputNestingTests 18, BootStallDocumentationTests 5, AwayDigestSendInvariantTests 1, PhoneHomeCompletedCardTransportInvariantTests 1, C0824TransportLimiterTests 10, CheckpointManifestDocumentationTests 10, AreaMapContractTests 6, CodexRootExecContractInvariantTests 2, D2AdvisoryDocumentationTests 7, ChannelOutboundContractTests 2, C1514LandingSplitBudgetTests 5, DerivedImpactIndexInvariantTests 3, NativeLinuxPolicyWitnessTests 3, EfLambdaClockGuardTests 12, ExpectedDurationSyncTests 7, C1729LayeringGuardTests 13, ExpectedPlatformSkipRosterInvariantTests 10, GitRepositoryProbeBoundaryTests 6, LandDeliveryWaitRoutingTests 4, InstructionFileStampInvariantTests 1, JqRunnerImageContractInvariantTests 1, MechanicalPcContractTests 11, NativeWindowsFixtureGateTests 5, LiveLaneExecutableInvariantTests 4, OrchestratorBundleOwnershipTests 11, PostLandMutationContractTests 30, GrokRunnerImageContractTests 26, PostLandRetrospectiveContractTests 4, PostgresSnapshotInvariantTests 2, ProviderEndpointDocumentationTests 3, RegisterPostgresSnapshotInvariantTests 1, RunnerBranchContractDocumentationTests 11, RunnerDefaultGuidanceTests 4, ScopedVerificationInstructionTests 17, RollingProductionMountInvariantTests 2, RcRosterRepairTests 3, ScriptModelSpawnLaneTests 36, RcCoverageAdmissionTests 1, TestClassificationGuardTests 1, LiveLaneInventoryInvariantTests 3, LiveLaneGateScanInvariantTests 2, NativeLinuxPolicyWitnessMutationTests 12, PlanCheckpointClassSelectionGuardTests 4, Server2PostgresComposeInvariantTests 11, SequentialOverrideWordingTests 4, StandingBootDocumentationTests 3, SiblingInspectionDeadlineWitnessTests 1, TaskPlatformGuidanceTests 5, SessionRunnerAbsenceEvidenceDocumentationTests 1, TestLaneCategoryGuardTests 2, WindowsUnitPlatformAdmissionInvariantTests 5, LiveLaneFingerprintInvariantTests 1, IncrementalSelectionSoundnessInvariantTests 2, LandNonCodeSkipInvariantTests 1, RetiredTempContainerHostInvariantTests 1, TestDbFixtureLazyInitializationInvariantTests 1, VolumeRetirementPublicationInvariantTests 1, ExpectationWatchdogJobInvariantTests 1, LiveLaneIsolationInvariantTests 2
CHECKPOINT CP-3 commit=f5ed05f50f251e771eb2e071e888437f1909de6f build=reused filter=/*/*/(TestClassificationPolicyTests*)|(SlowTestRegistryMergeTests*)|(SlowTestTripwireTests*)|(DerivedImpactIndexTests*)/* executed=78 passed=78 failed=0 skipped=0 trx=/work/worktrees/ws-29-d9/.antiphon/checkpoints/20261226-230156-9851/rows/CP-3/run.trx slot=granted waited=222s dirty=0 source=f5ed05f50f251e771eb2e071e888437f1909de6f sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-3 waited=222s executed=185.922s wall=408.025s
PHASES CP-3 slotWait=222s build=0s startup=10.2706162s testsWall=171.5892828s teardown=0.4575468s hostWall=182.3174458s
CP-3 4 classes SlowTestTripwireTests 2, SlowTestRegistryMergeTests 5, DerivedImpactIndexTests 26, TestClassificationPolicyTests 45
CHECKPOINT CP-5 commit=f5ed05f50f251e771eb2e071e888437f1909de6f build=ok filter=/*/*/(AppDbContextModelTests*)|(SessionTranscriptSummaryMigrationInvariantTests*)|(Phase9AuditStoreTests*)|(Phase9SessionMessageQueueStoreTests*)/* executed=26 passed=26 failed=0 skipped=0 trx=/work/worktrees/ws-29-d9/.antiphon/checkpoints/20261226-230156-9851/rows/CP-5/run.trx slot=granted waited=128s dirty=0 source=f5ed05f50f251e771eb2e071e888437f1909de6f sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-5 waited=128s executed=30.251s wall=158.355s
PHASES CP-5 slotWait=406s build=16.7809496s startup=8.3395418s testsWall=8.7209649s teardown=6.1234846s hostWall=23.1839911s
CP-5 4 classes Phase9AuditStoreTests 1, Phase9SessionMessageQueueStoreTests 1, AppDbContextModelTests 22, SessionTranscriptSummaryMigrationInvariantTests 2
CHECKPOINT CP-4 commit=f5ed05f50f251e771eb2e071e888437f1909de6f build=reused filter=/*/*/(AgentTaskMidTurnRefineTests*)|(CodexCliObservationGapTests*)|(GrokRulesCompactionRecoveryTests*)|(GrokRulesReadyOrderingTests*)|(LandRefusalDeliveryWitnessTests*)|(StandingSessionSwitchConcurrencyTests*)|(CodexBootPointerCanaryTests*)|(ExpectationDirectDeliveryTests*)|(C2719CallerNoteCollectTests*)|(AgentSupervisionTests*)/* executed=147 passed=146 failed=1 skipped=0 trx=/work/worktrees/ws-29-d9/.antiphon/checkpoints/20261226-230156-9851/rows/CP-4/run.trx slot=granted waited=177s dirty=0 source=f5ed05f50f251e771eb2e071e888437f1909de6f sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-4 waited=177s executed=217.616s wall=394.680s
PHASES CP-4 slotWait=177s build=0s startup=27.6308004s testsWall=176.6409034s teardown=6.8426224s hostWall=211.1143258s
CP-4 10 classes C2719CallerNoteCollectTests 2, LandRefusalDeliveryWitnessTests 24, AgentTaskMidTurnRefineTests 39, CodexBootPointerCanaryTests 1, CodexCliObservationGapTests 10, ExpectationDirectDeliveryTests 14, GrokRulesReadyOrderingTests 5, AgentSupervisionTests 10, GrokRulesCompactionRecoveryTests 11, StandingSessionSwitchConcurrencyTests 31
CHECKPOINT CP-6 commit=f5ed05f50f251e771eb2e071e888437f1909de6f build=ok filter=/*/*/(TestFixtureCleanupGuardTests*)/* executed=1 passed=1 failed=0 skipped=0 trx=/work/worktrees/ws-29-d9/.antiphon/checkpoints/20261226-230156-9851/rows/CP-6/run.trx slot=granted waited=71s dirty=0 source=f5ed05f50f251e771eb2e071e888437f1909de6f sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-6 waited=71s executed=21.689s wall=92.774s
PHASES CP-6 slotWait=258s build=17.4604843s startup=2.3601174s testsWall=13.3093659s teardown=0.4704295s hostWall=16.1399123s
CP-6 1 classes TestFixtureCleanupGuardTests 1
CHECKPOINT CP-7 commit=f5ed05f50f251e771eb2e071e888437f1909de6f build=ok filter=/*/*/(AttentionServiceTests*)/* executed=173 passed=173 failed=0 skipped=0 trx=/work/worktrees/ws-29-d9/.antiphon/checkpoints/20261226-230156-9851/rows/CP-7/run.trx slot=granted waited=0s dirty=0 source=f5ed05f50f251e771eb2e071e888437f1909de6f sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-7 waited=0s executed=89.483s wall=89.489s
PHASES CP-7 slotWait=134s build=19.934376s startup=23.7329959s testsWall=48.054145s teardown=12.2935347s hostWall=84.080675s
CP-7 1 classes AttentionServiceTests 173
CHECKPOINT CP-8 commit=f5ed05f50f251e771eb2e071e888437f1909de6f build=ok filter=/*/*/(SessionQueueAbandonTests*)/* executed=22 passed=22 failed=0 skipped=0 trx=/work/worktrees/ws-29-d9/.antiphon/checkpoints/20261226-230156-9851/rows/CP-8/run.trx slot=granted waited=0s dirty=0 source=f5ed05f50f251e771eb2e071e888437f1909de6f sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-8 waited=0s executed=68.987s wall=68.995s
PHASES CP-8 slotWait=88s build=15.936527s startup=5.7436294s testsWall=55.877723s teardown=3.6465182s hostWall=65.2678703s
CP-8 1 classes SessionQueueAbandonTests 22
CHECKPOINT CP-9 commit=f5ed05f50f251e771eb2e071e888437f1909de6f build=ok filter=/*/*/(PhoneHomeOutageMentionTests*)/* executed=8 passed=8 failed=0 skipped=0 trx=/work/worktrees/ws-29-d9/.antiphon/checkpoints/20261226-230156-9851/rows/CP-9/run.trx slot=granted waited=0s dirty=0 source=f5ed05f50f251e771eb2e071e888437f1909de6f sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-9 waited=0s executed=61.082s wall=61.086s
PHASES CP-9 slotWait=58s build=22.5136837s startup=21.8269895s testsWall=31.0833447s teardown=2.4827134s hostWall=55.3930474s
CP-9 1 classes PhoneHomeOutageMentionTests 8
```

### .antiphon/c2758/repair.md

````markdown
# CARD-2758 delivery verdict and incident ordering

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---|---|
| CP-4 | all | tests/Antiphon.Tests -> bin-c2758-repair/ | delivery | `/*/*/(AgentTaskMidTurnRefineTests*)\|(CodexCliObservationGapTests*)\|(GrokRulesCompactionRecoveryTests*)\|(GrokRulesReadyOrderingTests*)\|(LandRefusalDeliveryWitnessTests*)\|(StandingSessionSwitchConcurrencyTests*)\|(CodexBootPointerCanaryTests*)\|(ExpectationDirectDeliveryTests*)\|(C2719CallerNoteCollectTests*)\|(AgentSupervisionTests*)/*` | CARD-2758 | all selected cases pass | 10 | 7 |
````

```text
repair 20261226-232742-458b at 755ee8be58fe4fa3fcad1e9d78b1e86597c278e2 wall=387.6s
bin-c2758-repair ok slot=granted waited=0s build=160.5s
CHECKPOINT CP-4 commit=755ee8be58fe4fa3fcad1e9d78b1e86597c278e2 build=ok filter=/*/*/(AgentTaskMidTurnRefineTests*)|(CodexCliObservationGapTests*)|(GrokRulesCompactionRecoveryTests*)|(GrokRulesReadyOrderingTests*)|(LandRefusalDeliveryWitnessTests*)|(StandingSessionSwitchConcurrencyTests*)|(CodexBootPointerCanaryTests*)|(ExpectationDirectDeliveryTests*)|(C2719CallerNoteCollectTests*)|(AgentSupervisionTests*)/* executed=147 passed=147 failed=0 skipped=0 trx=/work/worktrees/ws-29-d9/.antiphon/checkpoints/20261226-232742-458b/rows/CP-4/run.trx slot=granted waited=0s dirty=0 source=755ee8be58fe4fa3fcad1e9d78b1e86597c278e2 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-4 waited=0s executed=222.343s wall=222.351s
PHASES CP-4 slotWait=0s build=160.456714s startup=33.3698832s testsWall=176.4939055s teardown=9.2064553s hostWall=219.070243s
CP-4 10 classes C2719CallerNoteCollectTests 2, LandRefusalDeliveryWitnessTests 24, AgentTaskMidTurnRefineTests 39, CodexBootPointerCanaryTests 1, CodexCliObservationGapTests 10, ExpectationDirectDeliveryTests 14, GrokRulesReadyOrderingTests 5, AgentSupervisionTests 10, GrokRulesCompactionRecoveryTests 11, StandingSessionSwitchConcurrencyTests 31
```
