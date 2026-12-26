# CARD-2756 • Code • Final

The brief in `.antiphon/inbox/8248b491-55dd-4af4-b249-42ce2aba7a2e.md` supplied the three acceptance points directly. There is no separate landed CARD-2756 plan, numbered V/R list, manual procedure or mutation pack. The tables below record the exact locally authored plan. Row numbers are local to each run.

- Owner for landing is Code 77cda313-388b-4670-9a01-782336dc5111, branch feat/card-task-77cda313 in /work/worktrees/ws-25-d10. Base 98fb52bc7f6478dff152d7427642a7ea99393355 is approved CARD-0682, which must land first.
- Restart impact is server. The CLI picks up its display change on rebuild. No runner protocol, EF model, database migration, timeout, config, product policy or fleet pin change. Both runner catalogue GETs succeeded. No landing or deployment was attempted.
- Verification uses isolated data, controlled time and captured runner calls. No production delegate was started, typed into or stopped. A service provider restart between the first and second deadlines exercises persisted state. The exact crash window between process termination and the existing relaunch transaction is governed by existing dead-session handling.
- The admission clock and reservations are process-local. A restart can shorten the next read delay. The queue records input attempts and the task records its relaunch count durably. The current boot-wedge retry budget is shared and is never reset here. The dispatcher reconstructs arguments from the same task and program using its existing builder. An operator changing the launch definition between attempts could therefore affect the resulting arguments. Unsupported out-of-band writes to owned paths are outside this proof.

## Outcome by acceptance point

1. Both reconciliation and dispatcher use DispatchBriefRecoveryAdmission. Reconciliation resolves ownership before admission. Worker entry releases a handoff before its first database lookup. Capped still bounds outstanding handoffs without a worker. A dropped read does not spend an input attempt. Repeated reads have 15/30/60/120-second minimum spacing at scan cadence. C2756_Read_timeouts_back_off_then_type_once (3 and 5 faults) checks each boundary and exactly one recorded attempt, retained brief, matching adapter input and UserPrompt. C2756_Unreadable_transcript_defers_typing proves that receipt uncertainty blocks input and later clears. Reuse of an unattempted row and the idle flush stay under one queue gate. An attempted row or an insert never triggers a second recovery flush.
2. C2756_Five_minutes_relaunches_once_across_restart_then_fails checks no stop at 299 s, one exact-generation stop and new launch at 300 s, program argument, runner/store/directory, task, agent, pending body and failure reason on the next deadline. The fresh pool dispatch has matching task DispatchedAt, session StartedAt and runner accepted generation. The dispatcher checks agent pointer, agent kind, live runner store, sole open task, task token and attempt. It needs Running without a launch owner or initialization debt, a clean queue history and a complete current transcript with no user or queued prompt or work. It takes the queue gate and launch ownership, then stops conditionally. Only a successful stop goes to RelaunchWedgedAsync or the second failure. C2756_Never_replace_unproven_dispatch covers 11 guards including unconfirmed input at 11 minutes, partial attempt data, undated prompts, slow startup, standing agent, missing ownership, unreadable transcript and refused stop. The five-minute rule excludes reused sessions that lack fresh dispatch identity.
3. C2756_Detail_reports_dispatch_age_until_prompt and C2756_Status_reports_missing_brief_and_uncertainty cover two variants each. Task detail exposes dispatch age while running idle and awaiting prompt evidence. CLI reports “brief not delivered since N minutes” and labels an attempt without confirmation. A stored prompt clears the age.

## Red and repair history

- 4b83cb96a7447d3027e0b6f1a7cf55167a37ba08 ran the red selection. CP-1 failed to compile for the missing TranscriptKinds import and provided no behavioral proof. CP-2 failed both display assertions.
- 9b7e34d4318cd816115c4dcf73df0619984771e2 repaired the test import. CP-1 had 8 failures of 17. Both retry schedules failed, unavailable transcript allowed typing, the first deadline missed the stop, the stop-refusal path never ran, unconfirmed typing incorrectly led to failure and both detail fields were missing.
- b6271aa3e2f1b47cec36bdbe33cf98a806d40f8e implemented recovery and status. The input assertion accounts for short-pointer delivery by checking the retained goal plus complete submitted and transcribed pointer. b614d2e639ebd4dbee983bab4ec9ce2e61775b2f refreshed the derived impact index. Direct CP-2 passed 17. CP-1 passed 510 of 521. Ten offline Git or transcript-file recovery cases were intercepted. The relaunch case also exposed missing remote spill custody in the test host.
- 43645e92ee13399c6e827870f0fcce2fec093314 preserved offline recovery, accounted for launch ownership and session kind, and provided the production remote spill courier in the test host. Direct CP-1 passed 521 of 521 including 426 DelegationDispatchRecoveryBoundaryTests, 92 AgentTaskDeliveryWatchdogTests, 3 BootWedgeRelaunchParityTests. All 14 C1149_C1150_Statement_budgets passed. The CLI and its tests are unchanged since the successful CP-2. No new timeout or retry was added to a test.

## Code performance (R11)

1. All 19 new cases run with zero per-case process starts including setup and teardown. No Windows child startup surcharge. Existing test hosts, shared database infrastructure and independent canaries are outside that count. No separate design budget was supplied.
2. Shared PostgreSQL infrastructure and the class warm-up amortize startup and model costs. Each recovery case owns an isolated schema, minimal seed and fresh service graph. The restart case opens a second provider on the same schema.
3. Direct EF seed and compiled services drive reconciliation, the real queue and the dispatcher. The tests inject a read interceptor and capture adapter, launch and stop calls. The CLI tests call the compiled command with a fake response.
4. One session/task and at most one relaunch suffice. Three and five faults cover cap and plateau. One representative row per ambiguous evidence variant keeps the decisions distinct.
5. No new sleeps. FakeTimeProvider advances the admission and watchdog deadlines. Existing launch-idle completion uses a signal and its existing wall guard.
6. Assertions cover deliveries, retained payload, status, durable failure, selected program argument and runner binding. User-facing text is checked in DelegateCommandTests.
7. The worker no longer reloads the initial session before its first lookup. Later snapshots protect the intervening attach and readiness wait. The final row decision is under the queue gate. No new hashes or Git calls.
8. Queue evidence for the watchdog and status reads at most two rows since any multiplicity refuses proof. Prompt lookup is an existence query. No repeated directory or repository traversal.
9. Per-session serialization covers the input and stop decisions. Fault injection and clock boundaries are necessarily sequential within one world. Schemas and doubles are independent.
10. The existing integration class retains DelegationRecoveryLoadLimit with width four and its 90 s timeout. No process limiter was added to the in-process CLI cases. The slowest new direct recovery case took 3.941 s rounded up on the successful Linux run.
11. Each checkpoint group builds once per project with native outputs. Final CP-2/3/4 reuse CP-1, and CP-14 reuses CP-5. The only direct rerun was failed CP-1 on changed source. The checkpoint tool maintains separate build provenance and serializes the Pty project.
12. Each TRX was checked against its filter, expanded arguments, class names and test outcomes. Counts and applicable exceptions follow. No full assembly, whole Unit lane, mutation cycles or load repetitions. The repository invariant namespace is the project selector's bounded cross-project guard contract. All other rows target named classes or methods.

## Final result

Linux direct coverage passed 538 cases and the 23-row Final run passed 1,670, with zero failed or skipped across those green selections. All intended classes, method filters and argument counts were checked in fresh TRX. Each test receipt matched its actual clean source and verified build. The Final run on 43645e92ee13399c6e827870f0fcce2fec093314 took 1,777.355 s wall including 118.572 s admission-only (Debian 12, 24 cores, initial load averages 10.25 / 16.94 / 20.36). One build lane, at most two rows. The production diff from the task base is 17 files, +230 / −93. The evidence-only commit follows the tested code tip.

## Scope and native obligations

The impact selector on the full task range selected 12 explicit kinds. The Linux rows cover codex-real-cli-boot, contracts, dispatcher-ref-only-composition, input-delivery-uncertainty, land-notification, layering-guard, nightly-live-lane, persistence-model-checks, statement-budgets, test-fixture-cleanup and test-lane-category. The remaining kind is e2e-unknown-input-hold on Windows. Repository invariants came from `scripts/antiphon impacted-classes --repository-invariants --json`. The generated index's wider derived-only and capped reader lists are outside the requested direct classes and explicit matching globs. No Unit lane, broad assembly or downgrade selection. Native platform activation and release qualification are separate.

The Antiphon.Tests six-class policy subset had 58 cases (45 classification policy, 1 classification guard, 5 slow registry merge, 2 slow tripwire, 3 native Linux, 2 lane category). MechanicalPcContractTests added 11, TaskPlatformGuidanceTests 5 and C1729LayeringGuardTests 13 for a nine-class total of 87. DerivedImpactIndexTests had another 26. These are subsets of the tallies.

The following tests are pending on native Windows before landing using the candidate SHA and the checkpoint tool.

- `tests/Antiphon.Tests` — `/*/*/(AgentSessionServiceIntegrationTests*)|(DelegateLaunchArgvIntegrityTests*)|(GrokDelegateEndToEndTests*)|(GrokSignInRuntimeTests*)|(SessionMessageQueueGrokPtyIntegrationTests*)|(SessionMessageQueuePtyIntegrationTests*)|(SessionQueueReceiptPlumbingTests*)/*`
- `tests/Antiphon.E2E` — `/*/*/AgentTaskLandDeliveryE2ETests/(C488_ReviewDeliveryCrashMatrix_Batch4*)`, including idle-lost-wakeup and before-typing.
- Keep any independent CARD-0682 native obligations with that prerequisite. The CLI display file under scripts/lib also triggers the native Windows startup-path probe and rehearsal at the exact rc candidate under docs/release-gates.md. No new OS branch. Unchanged Windows comparisons in AgentTaskDispatcher and AgentTaskService and mock executable choice in AbsentLaunch are inventoried on both revisions in ignored `.antiphon/c2756/os.json`.

No PC IDs, variants, red/restore/green cycles or bound mutation pack were supplied. No positive control claimed. SourceLanding Mutation remains with the caller after Review even for this zero-PC plan.

## Unlisted drivers and evidence

Every test and supporting compilation used the checkpoint tool in head mode with the full committed SHA. `scripts/antiphon build-slot` also gated the required `scripts/antiphon regenerate-derived-impact-index` (initial refresh and post-repair no change) and `npm --prefix client run build` (E2E prerequisite, granted with 0 s wait, held 4 s). No other independent test or build driver. Native builds emitted NU1903 package warnings for YamlDotNet. The contract tests logged a refused local Kafka connection and do not prove live broker connectivity. No build-slot timeout. The tool warned about the direct CP-1 estimate and the eight land classes in Final CP-8. The non-Merge land project was kept together for its shared setup, 129 cases.

The following report extracts preserve checkpoint lines as issued. Slot waits for builds can appear in PHASES even where a test inherited its lease with waited=0s. Full ignored receipts live in the indicated run directories in the assigned worktree. The red and direct selections share their respective CP numbers only within that group.


### 20261226-142645-b9e3

~~~text
run: 20261226-142645-b9e3   manifest: /work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-142645-b9e3/manifest.resolved.yaml
commit: 4b83cb96a7447d3027e0b6f1a7cf55167a37ba08  branch: feat/card-task-77cda313  worktree: /work/worktrees/ws-25-d10  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 4b83cb96a7447d3027e0b6f1a7cf55167a37ba08 state=clean buildSource=unknown sourceMode=head
CHECKPOINT CP-1 commit=4b83cb96a7447d3027e0b6f1a7cf55167a37ba08 build=failed filter=/*/*/DelegationDispatchRecoveryBoundaryTests/C2756_* executed=n/a passed=n/a failed=n/a skipped=n/a trx=n/a slot=skipped waited=0s dirty=0 source=4b83cb96a7447d3027e0b6f1a7cf55167a37ba08 sourceState=clean buildSource=unknown sourceMode=head
CHECKPOINT-TIMING CP-1 waited=0s executed=0.000s wall=0.000s
CHECKPOINT CP-2 commit=4b83cb96a7447d3027e0b6f1a7cf55167a37ba08 build=ok filter=/*/*/DelegateCommandTests/C2756_* executed=2 passed=0 failed=2 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-142645-b9e3/rows/CP-2/run.trx slot=granted waited=0s dirty=0 source=4b83cb96a7447d3027e0b6f1a7cf55167a37ba08 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-2 waited=0s executed=8.555s wall=8.570s
PHASES CP-2 slotWait=12s build=21.0454393s startup=3.0034036s testsWall=0.1394022s teardown=0.6286565s hostWall=3.7714625s
BUDGET wall=331.104s execution=313.082s admissionOnly=18.022s
verdict: RED exit=2
~~~

- CP-2 • 2 executed across 1 classes. DelegateCommandTests 2. Failed C2756_Status_reports_missing_brief_and_uncertainty(False), C2756_Status_reports_missing_brief_and_uncertainty(True).

### 20261226-143255-929d

~~~text
run: 20261226-143255-929d   manifest: /work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-143255-929d/manifest.resolved.yaml
commit: 9b7e34d4318cd816115c4dcf73df0619984771e2  branch: feat/card-task-77cda313  worktree: /work/worktrees/ws-25-d10  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 9b7e34d4318cd816115c4dcf73df0619984771e2 state=clean buildSource=verified sourceMode=head
CHECKPOINT CP-1 commit=9b7e34d4318cd816115c4dcf73df0619984771e2 build=ok filter=/*/*/DelegationDispatchRecoveryBoundaryTests/C2756_* executed=17 passed=9 failed=8 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-143255-929d/rows/CP-1/run.trx slot=granted waited=0s dirty=0 source=9b7e34d4318cd816115c4dcf73df0619984771e2 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-1 waited=0s executed=65.744s wall=65.758s
PHASES CP-1 slotWait=0s build=164.2524161s startup=45.7056696s testsWall=9.7719504s teardown=5.3148736s hostWall=60.7924929s
BUDGET wall=235.906s execution=235.906s admissionOnly=0.000s
verdict: RED exit=1
~~~

- CP-1 • 17 executed across 1 classes. DelegationDispatchRecoveryBoundaryTests 17. Failed C2756_Detail_reports_dispatch_age_until_prompt(False), C2756_Detail_reports_dispatch_age_until_prompt(True), C2756_Never_replace_unproven_dispatch(typed), C2756_Never_replace_unproven_dispatch(stop-refused), C2756_Five_minutes_relaunches_once_across_restart_then_fails, C2756_Read_timeouts_back_off_then_type_once(3), C2756_Read_timeouts_back_off_then_type_once(5), C2756_Unreadable_transcript_defers_typing.

### 20261226-144503-600d

~~~text
run: 20261226-144503-600d   manifest: /work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-144503-600d/manifest.resolved.yaml
commit: b614d2e639ebd4dbee983bab4ec9ce2e61775b2f  branch: feat/card-task-77cda313  worktree: /work/worktrees/ws-25-d10  host: Debian GNU/Linux 12 (bookworm) cores=24
source: b614d2e639ebd4dbee983bab4ec9ce2e61775b2f state=clean buildSource=verified sourceMode=head
CHECKPOINT CP-2 commit=b614d2e639ebd4dbee983bab4ec9ce2e61775b2f build=ok filter=/*/*/DelegateCommandTests/* executed=17 passed=17 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-144503-600d/rows/CP-2/run.trx slot=granted waited=0s dirty=0 source=b614d2e639ebd4dbee983bab4ec9ce2e61775b2f sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-2 waited=0s executed=9.200s wall=9.204s
PHASES CP-2 slotWait=102s build=20.1821626s startup=3.5544198s testsWall=0.0869282s teardown=0.3042525s hostWall=3.9456003s
CHECKPOINT CP-1 commit=b614d2e639ebd4dbee983bab4ec9ce2e61775b2f build=ok filter=/*/*/(DelegationDispatchRecoveryBoundaryTests*)|(BootWedgeRelaunchParityTests*)|(AgentTaskDeliveryWatchdogTests*)/* executed=521 passed=510 failed=11 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-144503-600d/rows/CP-1/run.trx slot=granted waited=0s dirty=0 source=b614d2e639ebd4dbee983bab4ec9ce2e61775b2f sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-1 waited=0s executed=176.124s wall=176.142s
PHASES CP-1 slotWait=57s build=216.6913454s startup=18.143203s testsWall=142.6685955s teardown=10.1738639s hostWall=170.9856623s
BUDGET wall=455.858s execution=398.817s admissionOnly=57.041s
verdict: RED exit=1
~~~

- CP-1 • 521 executed across 3 classes. AgentTaskDeliveryWatchdogTests 92, BootWedgeRelaunchParityTests 3, DelegationDispatchRecoveryBoundaryTests 426. Failed C2756_Five_minutes_relaunches_once_across_restart_then_fails, a_jsonl_named_for_another_known_session_is_not_recovery_evidence, zero_transcript_plus_worktree_commit_recovers_succeeded_and_does_not_kill, zero_transcript_plus_unrelated_shared_commit_still_fails_and_kills, zero_transcript_plus_shared_commit_citing_the_card_recovers, zero_transcript_plus_later_jsonl_needle_recovers_without_ingesting, a_queued_command_attachment_is_jsonl_recovery_evidence, jsonl_brief_without_a_done_report_fails_unbound_and_does_not_kill, a_codex_task_never_recovers_from_a_matching_claude_jsonl_regression_753cdb4e, a_card_id_in_an_assistant_record_is_not_jsonl_recovery_evidence, a_c3_refused_jsonl_is_not_evidence_even_when_the_needle_matches.
- CP-2 • 17 executed across 1 classes. DelegateCommandTests 17.

### 20261226-145649-7123

~~~text
run: 20261226-145649-7123   manifest: /work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-145649-7123/manifest.resolved.yaml
commit: 43645e92ee13399c6e827870f0fcce2fec093314  branch: feat/card-task-77cda313  worktree: /work/worktrees/ws-25-d10  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 43645e92ee13399c6e827870f0fcce2fec093314 state=clean buildSource=verified sourceMode=head
CHECKPOINT CP-1 commit=43645e92ee13399c6e827870f0fcce2fec093314 build=ok filter=/*/*/(DelegationDispatchRecoveryBoundaryTests*)|(BootWedgeRelaunchParityTests*)|(AgentTaskDeliveryWatchdogTests*)/* executed=521 passed=521 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-145649-7123/rows/CP-1/run.trx slot=granted waited=0s dirty=0 source=43645e92ee13399c6e827870f0fcce2fec093314 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-1 waited=0s executed=152.310s wall=152.319s
PHASES CP-1 slotWait=31s build=165.9332433s startup=20.5072185s testsWall=122.580526s teardown=4.7646117s hostWall=147.8523551s
BUDGET wall=355.804s execution=324.761s admissionOnly=31.044s
verdict: GREEN exit=0
~~~

- CP-1 • 521 executed across 3 classes. AgentTaskDeliveryWatchdogTests 92, BootWedgeRelaunchParityTests 3, DelegationDispatchRecoveryBoundaryTests 426.

### 20261226-150321-1e33

~~~text
run: 20261226-150321-1e33   manifest: /work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-150321-1e33/manifest.resolved.yaml
commit: 43645e92ee13399c6e827870f0fcce2fec093314  branch: feat/card-task-77cda313  worktree: /work/worktrees/ws-25-d10  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 43645e92ee13399c6e827870f0fcce2fec093314 state=clean buildSource=verified sourceMode=head
CHECKPOINT CP-1 commit=43645e92ee13399c6e827870f0fcce2fec093314 build=ok filter=/*/*.Invariants/*/* executed=362 passed=362 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-150321-1e33/rows/CP-1/run.trx slot=granted waited=0s dirty=0 source=43645e92ee13399c6e827870f0fcce2fec093314 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-1 waited=0s executed=261.115s wall=261.126s
PHASES CP-1 slotWait=0s build=31.7244735s startup=11.4840021s testsWall=245.2916101s teardown=0.5731285s hostWall=257.3487405s
CHECKPOINT CP-2 commit=43645e92ee13399c6e827870f0fcce2fec093314 build=reused filter=/*/*/(TestClassificationPolicyTests*)|(SlowTestRegistryMergeTests*)|(SlowTestTripwireTests*)|(DerivedImpactIndexTests*)/* executed=78 passed=78 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-150321-1e33/rows/CP-2/run.trx slot=granted waited=144s dirty=0 source=43645e92ee13399c6e827870f0fcce2fec093314 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-2 waited=144s executed=172.765s wall=317.005s
PHASES CP-2 slotWait=144s build=0s startup=18.0736938s testsWall=147.9333817s teardown=0.3606004s hostWall=166.3676755s
CHECKPOINT CP-3 commit=43645e92ee13399c6e827870f0fcce2fec093314 build=reused filter=/*/*/(CodexBootPointerCanaryTests*)|(PhoneHomeRollingRunnerTests*)|(RefOnlyProductionCompositionTests*)|(DelegationTestServicesTests*)|(LiveLaneRunnerTests*)|(NightlyCoreGoldenTests*)/* executed=84 passed=84 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-150321-1e33/rows/CP-3/run.trx slot=granted waited=61s dirty=0 source=43645e92ee13399c6e827870f0fcce2fec093314 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-3 waited=61s executed=107.972s wall=169.006s
PHASES CP-3 slotWait=61s build=0s startup=29.4852096s testsWall=57.4159688s teardown=17.024544s hostWall=103.9257222s
CHECKPOINT CP-4 commit=43645e92ee13399c6e827870f0fcce2fec093314 build=reused filter=/*/*/(AgentTaskLandNotificationRecoveryTests*)|(ExpectationDebtTests*)|(PreDispatchFailureDeliveryTests*)|(ReceiptScanDestinationIntegrationTests*)|(AgentTaskMidTurnRefineTests*)|(CodexCliObservationGapTests*)|(GrokRulesCompactionRecoveryTests*)|(GrokRulesReadyOrderingTests*)|(LandRefusalDeliveryWitnessTests*)|(StandingSessionSwitchConcurrencyTests*)/* executed=212 passed=212 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-150321-1e33/rows/CP-4/run.trx slot=granted waited=50s dirty=0 source=43645e92ee13399c6e827870f0fcce2fec093314 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-4 waited=50s executed=262.280s wall=312.325s
PHASES CP-4 slotWait=50s build=0s startup=28.6497493s testsWall=218.5191767s teardown=9.96279s hostWall=257.131716s
CHECKPOINT CP-5 commit=43645e92ee13399c6e827870f0fcce2fec093314 build=ok filter=/*/*/(ContractSnapshotTests*)/* executed=8 passed=8 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-150321-1e33/rows/CP-5/run.trx slot=granted waited=130s dirty=0 source=43645e92ee13399c6e827870f0fcce2fec093314 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-5 waited=130s executed=107.359s wall=237.459s
PHASES CP-5 slotWait=216s build=54.9458474s startup=5.0581086s testsWall=96.5067205s teardown=1.6236114s hostWall=103.1884403s
CHECKPOINT CP-6 commit=43645e92ee13399c6e827870f0fcce2fec093314 build=ok filter=/*/*/(AttentionServiceTests*)/* executed=173 passed=173 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-150321-1e33/rows/CP-6/run.trx slot=granted waited=2s dirty=0 source=43645e92ee13399c6e827870f0fcce2fec093314 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-6 waited=2s executed=89.672s wall=92.002s
PHASES CP-6 slotWait=157s build=17.9084753s startup=23.0385363s testsWall=53.8328568s teardown=6.8017959s hostWall=83.6731887s
CHECKPOINT CP-7 commit=43645e92ee13399c6e827870f0fcce2fec093314 build=ok filter=/*/*/(SessionQueueAbandonTests*)/* executed=22 passed=22 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-150321-1e33/rows/CP-7/run.trx slot=granted waited=36s dirty=0 source=43645e92ee13399c6e827870f0fcce2fec093314 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-7 waited=36s executed=88.360s wall=124.406s
PHASES CP-7 slotWait=116s build=27.2990893s startup=5.9395064s testsWall=72.0644601s teardown=4.4333677s hostWall=82.4373339s
CHECKPOINT CP-9 commit=43645e92ee13399c6e827870f0fcce2fec093314 build=ok filter=/*/*/(AppDbContextModelTests*)|(SessionTranscriptSummaryMigrationInvariantTests*)/* executed=24 passed=24 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-150321-1e33/rows/CP-9/run.trx slot=granted waited=36s dirty=0 source=43645e92ee13399c6e827870f0fcce2fec093314 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-9 waited=36s executed=28.194s wall=64.232s
PHASES CP-9 slotWait=84s build=20.8384721s startup=2.6376042s testsWall=19.2086679s teardown=0.9507944s hostWall=22.7970663s
CHECKPOINT CP-8 commit=43645e92ee13399c6e827870f0fcce2fec093314 build=ok filter=/*/*/(AgentTaskLandHeldNotificationTests*)|(AgentTaskLandNotificationParkFollowUpTests*)|(AgentTaskLandNotificationPersistenceTests*)|(AgentTaskLandNotificationReconcileLoadTests*)|(AgentTaskLandNotificationRescanTests*)|(AgentTaskLandReceiptTests*)|(AgentTaskLandReceiptWatermarkSafetyTests*)|(AgentTaskLandReceiptWatermarkTests*)/* executed=129 passed=129 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-150321-1e33/rows/CP-8/run.trx slot=granted waited=92s dirty=0 source=43645e92ee13399c6e827870f0fcce2fec093314 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-8 waited=92s executed=190.572s wall=282.659s
PHASES CP-8 slotWait=192s build=29.9753213s startup=14.1589934s testsWall=159.153215s teardown=11.9325887s hostWall=185.2447971s
CHECKPOINT CP-10 commit=43645e92ee13399c6e827870f0fcce2fec093314 build=ok filter=/*/*/(PhoneHomeOutageMentionTests*)/* executed=8 passed=8 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-150321-1e33/rows/CP-10/run.trx slot=granted waited=145s dirty=0 source=43645e92ee13399c6e827870f0fcce2fec093314 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-10 waited=145s executed=58.240s wall=203.378s
PHASES CP-10 slotWait=182s build=27.0665146s startup=19.8447023s testsWall=30.4256104s teardown=4.0149832s hostWall=54.2852957s
CHECKPOINT CP-11 commit=43645e92ee13399c6e827870f0fcce2fec093314 build=ok filter=/*/*/(LandNotificationDestinationUnitTests*)|(LandReceiptScanCacheTests*)/* executed=119 passed=119 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-150321-1e33/rows/CP-11/run.trx slot=granted waited=59s dirty=0 source=43645e92ee13399c6e827870f0fcce2fec093314 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-11 waited=59s executed=7.872s wall=66.899s
PHASES CP-11 slotWait=155s build=19.5408076s startup=2.4058309s testsWall=0.7183444s teardown=0.7825298s hostWall=3.9067053s
CHECKPOINT CP-12 commit=43645e92ee13399c6e827870f0fcce2fec093314 build=ok filter=/*/*/(SessionMessageQueuePhoneHomeDropTests*)/* executed=5 passed=5 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-150321-1e33/rows/CP-12/run.trx slot=granted waited=43s dirty=0 source=43645e92ee13399c6e827870f0fcce2fec093314 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-12 waited=43s executed=52.364s wall=95.442s
PHASES CP-12 slotWait=86s build=41.4708415s startup=21.0668463s testsWall=18.3882335s teardown=6.9974959s hostWall=46.4525759s
CHECKPOINT CP-13 commit=43645e92ee13399c6e827870f0fcce2fec093314 build=ok filter=/*/*.Invariants/*/* executed=16 passed=16 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-150321-1e33/rows/CP-13/run.trx slot=granted waited=0s dirty=0 source=43645e92ee13399c6e827870f0fcce2fec093314 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-13 waited=0s executed=28.645s wall=28.653s
PHASES CP-13 slotWait=137s build=25.2943136s startup=4.0660821s testsWall=17.8478756s teardown=0.7875691s hostWall=22.7015265s
CHECKPOINT CP-14 commit=43645e92ee13399c6e827870f0fcce2fec093314 build=reused filter=/*/*.Invariants/*/* executed=2 passed=2 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-150321-1e33/rows/CP-14/run.trx slot=granted waited=55s dirty=0 source=43645e92ee13399c6e827870f0fcce2fec093314 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-14 waited=55s executed=9.930s wall=65.015s
PHASES CP-14 slotWait=55s build=0s startup=4.2938742s testsWall=0.2929893s teardown=0.6458754s hostWall=5.2327388s
CHECKPOINT CP-15 commit=43645e92ee13399c6e827870f0fcce2fec093314 build=ok filter=/*/*.Invariants/*/* executed=3 passed=3 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-150321-1e33/rows/CP-15/run.trx slot=granted waited=65s dirty=0 source=43645e92ee13399c6e827870f0fcce2fec093314 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-15 waited=65s executed=37.632s wall=102.756s
PHASES CP-15 slotWait=113s build=25.1478304s startup=4.6107626s testsWall=28.3469433s teardown=0.3232825s hostWall=33.2809883s
CHECKPOINT CP-16 commit=43645e92ee13399c6e827870f0fcce2fec093314 build=ok filter=/*/*.Invariants/*/* executed=1 passed=1 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-150321-1e33/rows/CP-16/run.trx slot=granted waited=39s dirty=0 source=43645e92ee13399c6e827870f0fcce2fec093314 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-16 waited=39s executed=6.021s wall=45.043s
PHASES CP-16 slotWait=58s build=39.6543398s startup=2.0338961s testsWall=0.0233153s teardown=0.3310812s hostWall=2.3882925s
CHECKPOINT CP-17 commit=43645e92ee13399c6e827870f0fcce2fec093314 build=ok filter=/*/*.Invariants/*/* executed=3 passed=3 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-150321-1e33/rows/CP-17/run.trx slot=granted waited=64s dirty=0 source=43645e92ee13399c6e827870f0fcce2fec093314 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-17 waited=64s executed=7.331s wall=71.377s
PHASES CP-17 slotWait=94s build=22.5647375s startup=2.6848046s testsWall=0.0561188s teardown=0.4866178s hostWall=3.2275412s
CHECKPOINT CP-18 commit=43645e92ee13399c6e827870f0fcce2fec093314 build=ok filter=/*/*.Invariants/*/* executed=4 passed=4 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-150321-1e33/rows/CP-18/run.trx slot=granted waited=7s dirty=0 source=43645e92ee13399c6e827870f0fcce2fec093314 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-18 waited=7s executed=8.503s wall=15.509s
PHASES CP-18 slotWait=52s build=23.5521815s startup=2.6549189s testsWall=0.1974274s teardown=0.3045011s hostWall=3.1568474s
CHECKPOINT CP-20 commit=43645e92ee13399c6e827870f0fcce2fec093314 build=ok filter=/*/*.Invariants/*/* executed=3 passed=3 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-150321-1e33/rows/CP-20/run.trx slot=granted waited=0s dirty=0 source=43645e92ee13399c6e827870f0fcce2fec093314 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-20 waited=0s executed=8.106s wall=8.109s
PHASES CP-20 slotWait=0s build=12.6815808s startup=1.7677223s testsWall=3.2041093s teardown=0.2918653s hostWall=5.2636967s
CHECKPOINT CP-19 commit=43645e92ee13399c6e827870f0fcce2fec093314 build=ok filter=/*/*.Invariants/*/* executed=2 passed=2 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-150321-1e33/rows/CP-19/run.trx slot=granted waited=7s dirty=0 source=43645e92ee13399c6e827870f0fcce2fec093314 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-19 waited=7s executed=20.063s wall=27.080s
PHASES CP-19 slotWait=51s build=17.3326513s startup=2.8175978s testsWall=13.1524912s teardown=0.2956304s hostWall=16.2657189s
CHECKPOINT CP-21 commit=43645e92ee13399c6e827870f0fcce2fec093314 build=ok filter=/*/*.Invariants/*/* executed=92 passed=92 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-150321-1e33/rows/CP-21/run.trx slot=granted waited=0s dirty=0 source=43645e92ee13399c6e827870f0fcce2fec093314 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-21 waited=0s executed=16.866s wall=16.871s
PHASES CP-21 slotWait=14s build=27.4581285s startup=5.5838572s testsWall=2.1633213s teardown=0.8734829s hostWall=8.6206615s
CHECKPOINT CP-22 commit=43645e92ee13399c6e827870f0fcce2fec093314 build=ok filter=/*/*.Invariants/*/* executed=16 passed=16 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-150321-1e33/rows/CP-22/run.trx slot=granted waited=0s dirty=0 source=43645e92ee13399c6e827870f0fcce2fec093314 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-22 waited=0s executed=40.274s wall=40.279s
PHASES CP-22 slotWait=0s build=49.4340366s startup=2.6613541s testsWall=33.3679639s teardown=0.5430259s hostWall=36.5723437s
CHECKPOINT CP-23 commit=43645e92ee13399c6e827870f0fcce2fec093314 build=ok filter=/*/*.Invariants/*/* executed=304 passed=304 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-150321-1e33/rows/CP-23/run.trx slot=granted waited=0s dirty=0 source=43645e92ee13399c6e827870f0fcce2fec093314 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-23 waited=0s executed=137.695s wall=137.699s
PHASES CP-23 slotWait=41s build=19.4646576s startup=6.1329282s testsWall=123.6421309s teardown=0.9256493s hostWall=130.7007085s
BUDGET wall=1777.355s execution=1658.784s admissionOnly=118.572s
verdict: GREEN exit=0
~~~

- CP-1 • 362 executed across 59 classes. The complete invariant namespace matched.
- CP-2 • 78 executed across 4 classes. DerivedImpactIndexTests 26, SlowTestRegistryMergeTests 5, SlowTestTripwireTests 2, TestClassificationPolicyTests 45.
- CP-3 • 84 executed across 6 classes. CodexBootPointerCanaryTests 1, DelegationTestServicesTests 11, LiveLaneRunnerTests 7, NightlyCoreGoldenTests 30, PhoneHomeRollingRunnerTests 34, RefOnlyProductionCompositionTests 1.
- CP-4 • 212 executed across 10 classes. AgentTaskLandNotificationRecoveryTests 49, AgentTaskMidTurnRefineTests 39, CodexCliObservationGapTests 10, ExpectationDebtTests 6, GrokRulesCompactionRecoveryTests 11, GrokRulesReadyOrderingTests 5, LandRefusalDeliveryWitnessTests 24, PreDispatchFailureDeliveryTests 14, ReceiptScanDestinationIntegrationTests 23, StandingSessionSwitchConcurrencyTests 31.
- CP-5 • 8 executed across 1 classes. ContractSnapshotTests 8.
- CP-6 • 173 executed across 1 classes. AttentionServiceTests 173.
- CP-7 • 22 executed across 1 classes. SessionQueueAbandonTests 22.
- CP-8 • 129 executed across 8 classes. AgentTaskLandHeldNotificationTests 11, AgentTaskLandNotificationParkFollowUpTests 6, AgentTaskLandNotificationPersistenceTests 11, AgentTaskLandNotificationReconcileLoadTests 4, AgentTaskLandNotificationRescanTests 1, AgentTaskLandReceiptTests 42, AgentTaskLandReceiptWatermarkSafetyTests 18, AgentTaskLandReceiptWatermarkTests 36.
- CP-9 • 24 executed across 2 classes. AppDbContextModelTests 22, SessionTranscriptSummaryMigrationInvariantTests 2.
- CP-10 • 8 executed across 1 classes. PhoneHomeOutageMentionTests 8.
- CP-11 • 119 executed across 2 classes. LandNotificationDestinationUnitTests 4, LandReceiptScanCacheTests 115.
- CP-12 • 5 executed across 1 classes. SessionMessageQueuePhoneHomeDropTests 5.
- CP-13 • 16 executed across 7 classes. ConPtyEnvironmentIsolationGuardTests 6, LiveClaudeEvidenceWiringInvariantTests 3, LiveClaudeExecutableWiringInvariantTests 1, LiveClaudeInventoryTests 1, NativeLinuxPolicyWitnessTests 3, ProcessSpawnLimitInvariantTests 1, TestClassificationGuardTests 1.
- CP-14 • 2 executed across 2 classes. AntiphonAppFixtureHostPathInvariantTests 1, TestClassificationGuardTests 1.
- CP-15 • 3 executed across 1 classes. GitInProcessAssemblyTests 3.
- CP-16 • 1 executed across 1 classes. FakeBrowserSolutionInvariantTests 1.
- CP-17 • 3 executed across 2 classes. PublishWorkflowSanityTests 2, TestClassificationGuardTests 1.
- CP-18 • 4 executed across 2 classes. NativeLinuxPolicyWitnessTests 3, TestClassificationGuardTests 1.
- CP-19 • 2 executed across 1 classes. ResilienceAssemblyTests 2.
- CP-20 • 3 executed across 1 classes. ServerGitAssemblyTests 3.
- CP-21 • 92 executed across 5 classes. C0824WorkspaceSlotTimeoutBudgetTests 82, NativeLinuxPolicyWitnessTests 3, PtyHostDeploymentGuardTests 3, TestClassificationGuardTests 1, WindowsShellGuardAuditTests 3.
- CP-22 • 16 executed across 6 classes. CensusAssembliesTests 3, CheckpointAssemblyGuardTests 5, CheckpointLaneCensusTests 3, HistoricalCheckpointCaseSelectionTests 1, LiveClaudeCoreRosterTests 1, RepositoryInvariantRosterTests 3.
- CP-23 • 304 executed across 78 classes. The complete invariant namespace matched.

## Verification design

### Red selection


| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---|---|
| CP-1 | all | tests/Antiphon.Tests -> bin-c2756-1/ | brief | `/*/*/DelegationDispatchRecoveryBoundaryTests/C2756_*` | CARD-2756 | >= 17 executed, 0 failed | 17 | 10 |
| CP-2 | all | tests/Antiphon.Tests.Scripts -> bin-c2756-2/ | status | `/*/*/DelegateCommandTests/C2756_*` | CARD-2756 | >= 2 executed, 0 failed | 2 | 5 |
### Direct selection


| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---|---|
| CP-1 | all | tests/Antiphon.Tests -> bin-c2756-1/ | recovery | `/*/*/(DelegationDispatchRecoveryBoundaryTests*)\|(BootWedgeRelaunchParityTests*)\|(AgentTaskDeliveryWatchdogTests*)/*` | CARD-2756 | >= 17 executed, 0 failed | 17 | 18 |
| CP-2 | all | tests/Antiphon.Tests.Scripts -> bin-c2756-2/ | status | `/*/*/DelegateCommandTests/*` | CARD-2756 | >= 2 executed, 0 failed | 2 | 3 |
### Checkpoints


| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---|---|
| CP-1 | all | tests/Antiphon.Tests -> bin-c2756-1/ | guards | `/*/*.Invariants/*/*` | CARD-2756 | >= 1 executed, 0 failed | 1 | 6 |
| CP-2 | all | CP-1 | policy | `/*/*/(TestClassificationPolicyTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(DerivedImpactIndexTests*)/*` | CARD-2756 | >= 4 executed, 0 failed | 4 | 3 |
| CP-3 | all | CP-1 | dispatcher | `/*/*/(CodexBootPointerCanaryTests*)\|(PhoneHomeRollingRunnerTests*)\|(RefOnlyProductionCompositionTests*)\|(DelegationTestServicesTests*)\|(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)/*` | CARD-2756 | >= 6 executed, 0 failed | 6 | 6 |
| CP-4 | all | CP-1 | delivery | `/*/*/(AgentTaskLandNotificationRecoveryTests*)\|(ExpectationDebtTests*)\|(PreDispatchFailureDeliveryTests*)\|(ReceiptScanDestinationIntegrationTests*)\|(AgentTaskMidTurnRefineTests*)\|(CodexCliObservationGapTests*)\|(GrokRulesCompactionRecoveryTests*)\|(GrokRulesReadyOrderingTests*)\|(LandRefusalDeliveryWitnessTests*)\|(StandingSessionSwitchConcurrencyTests*)/*` | CARD-2756 | >= 10 executed, 0 failed | 10 | 8 |
| CP-5 | all | tests/Antiphon.E2E -> bin-c2756-5/ | contracts | `/*/*/(ContractSnapshotTests*)/*` | CARD-2756 | >= 1 executed, 0 failed | 1 | 4 |
| CP-6 | all | tests/Antiphon.Server.Attention.Tests -> bin-c2756-6/ | attention-impact | `/*/*/(AttentionServiceTests*)/*` | CARD-2756 | >= 1 executed, 0 failed | 1 | 4 |
| CP-7 | all | tests/Antiphon.Server.Hosting.Tests -> bin-c2756-7/ | hosting-impact | `/*/*/(SessionQueueAbandonTests*)/*` | CARD-2756 | >= 1 executed, 0 failed | 1 | 4 |
| CP-8 | all | tests/Antiphon.Server.LandDelivery.Tests -> bin-c2756-8/ | landdelivery-impact | `/*/*/(AgentTaskLandHeldNotificationTests*)\|(AgentTaskLandNotificationParkFollowUpTests*)\|(AgentTaskLandNotificationPersistenceTests*)\|(AgentTaskLandNotificationReconcileLoadTests*)\|(AgentTaskLandNotificationRescanTests*)\|(AgentTaskLandReceiptTests*)\|(AgentTaskLandReceiptWatermarkSafetyTests*)\|(AgentTaskLandReceiptWatermarkTests*)/*` | CARD-2756 | >= 8 executed, 0 failed | 8 | 7 |
| CP-9 | all | tests/Antiphon.Server.Persistence.Tests -> bin-c2756-9/ | persistence-impact | `/*/*/(AppDbContextModelTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)/*` | CARD-2756 | >= 2 executed, 0 failed | 2 | 4 |
| CP-10 | all | tests/Antiphon.Server.PhoneHome.Tests -> bin-c2756-10/ | phonehome-impact | `/*/*/(PhoneHomeOutageMentionTests*)/*` | CARD-2756 | >= 1 executed, 0 failed | 1 | 4 |
| CP-11 | all | tests/Antiphon.Server.ReceiptScan.Tests -> bin-c2756-11/ | receiptscan-impact | `/*/*/(LandNotificationDestinationUnitTests*)\|(LandReceiptScanCacheTests*)/*` | CARD-2756 | >= 2 executed, 0 failed | 2 | 4 |
| CP-12 | all | tests/Antiphon.Server.SessionQueue.Tests -> bin-c2756-12/ | sessionqueue-impact | `/*/*/(SessionMessageQueuePhoneHomeDropTests*)/*` | CARD-2756 | >= 1 executed, 0 failed | 1 | 4 |
| CP-13 | all | tests/Antiphon.Agents.Pty.Tests -> bin-c2756-13/ | invariants-13 | `/*/*.Invariants/*/*` | CARD-2756 | >= 1 executed, 0 failed | 1 | 3 |
| CP-14 | all | CP-5 | invariants-14 | `/*/*.Invariants/*/*` | CARD-2756 | >= 1 executed, 0 failed | 1 | 3 |
| CP-15 | all | tests/Antiphon.GitInProcess.Tests -> bin-c2756-15/ | invariants-15 | `/*/*.Invariants/*/*` | CARD-2756 | >= 1 executed, 0 failed | 1 | 3 |
| CP-16 | all | tests/Antiphon.MarkdownPdf.Tests -> bin-c2756-16/ | invariants-16 | `/*/*.Invariants/*/*` | CARD-2756 | >= 1 executed, 0 failed | 1 | 3 |
| CP-17 | all | tests/Antiphon.Messaging.Tests -> bin-c2756-17/ | invariants-17 | `/*/*.Invariants/*/*` | CARD-2756 | >= 1 executed, 0 failed | 1 | 3 |
| CP-18 | all | tests/Antiphon.PtyHost.Tests -> bin-c2756-18/ | invariants-18 | `/*/*.Invariants/*/*` | CARD-2756 | >= 1 executed, 0 failed | 1 | 3 |
| CP-19 | all | tests/Antiphon.Resilience.Tests -> bin-c2756-19/ | invariants-19 | `/*/*.Invariants/*/*` | CARD-2756 | >= 1 executed, 0 failed | 1 | 3 |
| CP-20 | all | tests/Antiphon.Server.Git.Tests -> bin-c2756-20/ | invariants-20 | `/*/*.Invariants/*/*` | CARD-2756 | >= 1 executed, 0 failed | 1 | 3 |
| CP-21 | all | tests/Antiphon.SessionRunner.Tests -> bin-c2756-21/ | invariants-21 | `/*/*.Invariants/*/*` | CARD-2756 | >= 1 executed, 0 failed | 1 | 3 |
| CP-22 | all | tests/Antiphon.Tests.AssemblyCensus -> bin-c2756-22/ | invariants-22 | `/*/*.Invariants/*/*` | CARD-2756 | >= 1 executed, 0 failed | 1 | 8 |
| CP-23 | all | tests/Antiphon.Tests.Invariants -> bin-c2756-23/ | invariants-23 | `/*/*.Invariants/*/*` | CARD-2756 | >= 1 executed, 0 failed | 1 | 3 |
