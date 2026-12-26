# CARD-2756 after Review d5a49dec, remaining D-4

A reused idle Codex or Grok session without a brief row now receives one brief. The no-rules Grok case and the Codex case each ran two handoffs. The queue held one matching brief with one attempt, the adapter submitted one matching body and the transcript contained the earlier request and a complete matching UserPrompt. A later prompt or unfinished earlier turn prevented readiness and input. The stop path still refused a nonempty, generation-matched snapshot with no readiness, even with an awaiting-input listing and an idle, prompt-free TurnEnd.

## Source and decision

- Repair d5a3f710-f45a-474d-b303-87cb064ed55c on feat/card-task-d5a3f710 in /work/worktrees/ws-29-d9. Original Code and landing owner 77cda313-388b-4670-9a01-782336dc5111, original base 98fb52bc7f6478dff152d7427642a7ea99393355. This repair starts at reviewed 368432fe061ddc74231f702e1d014717a8795b26. The report commit is documentation only.
- The brief gives the acceptance cases. There is no separate landed plan, numbered V-n/R-n list, manual procedure or PC roster. Prior scope and evidence are in .antiphon/task-77cda313.md, .antiphon/task-91e1f630.md and .antiphon/task-43d9947d.md. The two local plans below implement the post-round-3 selection. No fourth Review. The caller decides on this diff and owns SourceLanding Mutation. Zero PC IDs or variants supplied, no bound pack or red/restore/green cycles. Mutation remains pending.
- c54fd6303f9e8e947a03d95619f7cb6d9156cfa6 added the regressions. ca80b30fe33c1cde0f0f82d0f9866ddc54f9ec03 set the session generation before opening the harness, which creates an additional agent. The first pre-fix checkpoint ran at the second commit.
- b93e8a712b29c42acd948499aa38053f474b3ce2 is the complete production change, seven insertions and three deletions. Only RecoverRunningDispatchBriefAsync enables history without readiness. The existing empty unbound exception and the checks for matching session, generation, entry ownership, last sequence, successful persistence, working state, prompt since dispatch and pristine delivery evidence remain. Explicitly unknown reader status with entries remains ineligible. No new runner calls. No EF, project, policy, timeout or analyzer edits. Restart impact is server.
- Author self-review found no further blocker for data loss, integrity, availability or secrets. Neither stop caller opts in. The optional inventory reorder exceeds the two-to-three-line limit because the listing supplies the awaiting-input decision to the transcript read and the in-flight early return. The previously reported first-input race after inventory remains. No production runner was started, typed into or stopped. Outside writes to owned paths are unsupported.
- 15bbfa96313cffa47b0abc94dd7b22541647609a fixes the Codex test composer and the two recovery doubles that reported accepted generation in inventory but omitted it in transcript snapshots. The interrupted-launch in-process runtime also receives that generation after attachment registration is configured. No assertion or deadline changed.

## Test history

| Run and row | Outcome |
|---|---|
| Pre-fix CP-1 | 1 passed and 4 failed. Both idle providers reached zero readiness checks. The busy and post-dispatch cases sent nothing but persisted zero entries, proving the intended safeguards had not been reached. The stop refusal passed. |
| Initial CP-1 | 543/544. Codex reached readiness with one queued attempt, but the fake rendered Claude's composer and submitted no body. Grok and all refusal cases passed. |
| Initial CP-3 | 120/121. Running_delegate_missing_brief_is_recovered_without_a_restart never attached. The fake omitted the accepted generation from the pull. |
| Initial CP-7 | 7/8. C1349_BriefHandoffRecovers(before-brief-insert) saw no queue row. This second fake also omitted the generation. Both tests were repaired directly. No base replay or inherited attribution. |
| CP-2, CP-4, CP-5 and CP-6 at b93e8a712b29c42acd948499aa38053f474b3ce2 | 362, 78, 1 and 17 passed. Invariants covered 59 classes including TestLaneCategoryGuardTests 2, TestClassificationGuardTests 1, NativeLinuxPolicyWitnessTests 3, C1729LayeringGuardTests 13, TaskPlatformGuidanceTests 5 and MechanicalPcContractTests 11. CP-4 covered TestClassificationPolicyTests 45, SlowTestRegistryMergeTests 5, SlowTestTripwireTests 2 and DerivedImpactIndexTests 26. Fixture cleanup and DelegateCommandTests ran separately. |
| Rerun CP-1 at 15bbfa96313cffa47b0abc94dd7b22541647609a | 544/544. DelegationDispatchRecoveryBoundaryTests 449, including 40 C2756 cases and 14 statement budgets, BootWedgeRelaunchParityTests 3 and AgentTaskDeliveryWatchdogTests 92. |
| Rerun CP-3 at 15bbfa96313cffa47b0abc94dd7b22541647609a | 121/121. DelegationBriefRecoveryTests 5, AgentSessionInterruptedLaunchResumeTests 20, AgentSessionRuntimeTests 63, AgentSessionRuntimeBoundedReadTests 18, CodexCliObservationGapTests 10 and GrokRulesReadyOrderingTests 5. C1029_Per_kind_receipts passed on both executions. Its earlier historical failure remains unexplained. |
| Rerun CP-7 at 15bbfa96313cffa47b0abc94dd7b22541647609a | 8/8 dispatch handoff variants passed. |

Final Linux selection totals 1,131 passes with zero skips, counting the successful execution of each row once. The pre-fix cases ran in the direct class after repair. Only the three failing rows were repeated after fixture edits. Each checkpoint used scripts/antiphon checkpoints run with committed HEAD as expected source SHA and the checkpoint's own host gate. The direct row kept the previous estimate and advisory. The only separate build drivers were scripts/antiphon build-slot around scripts/antiphon regenerate-derived-impact-index on the production and fixture commits. Both reported unchanged, slot=granted waited=67s and slot=granted waited=0s. The wrapper warned that its CPU cap is not forwarded automatically through a non-dotnet command. No slot timeout or low-load wait.

The three explicit matching kinds from the repair base were layering-guard, test-fixture-cleanup and test-lane-category, covered by CP-2 and CP-5. The parallel invariant filter came from impacted-classes --repository-invariants. The prior full-card 23 rows, derived-only and capped readers, full assemblies and nightly Unit lane were outside this last repair. There is no migration or downgrade row in the repair. Both runner catalogue GETs returned 200. OS witness syntax and inventory passed at the tested tip with .antiphon/d5a3f710/os-final.json against the inherited report. There are no OS-selected or startup changes.

## Windows owed

- Repair in tests/Antiphon.Tests covers AgentSessionServiceIntegrationTests, DelegateLaunchArgvIntegrityTests, SessionMessageQueueGrokPtyIntegrationTests and SessionMessageQueuePtyIntegrationTests.
- Full card adds GrokDelegateEndToEndTests, GrokSignInRuntimeTests and SessionQueueReceiptPlumbingTests in the same project, plus tests/Antiphon.E2E filter `/*/*/AgentTaskLandDeliveryE2ETests/(C488_ReviewDeliveryCrashMatrix_Batch4*)`. Run on native Windows at the candidate SHA. No Windows evidence claimed.

## R11 Code

1. New cases and the changed interrupted-launch fixture use in-process doubles, with zero added CLI starts on Linux or Windows. The existing C1349 scratch Git setup has two Git calls per seed plus three initialization calls shared with a template, or five without it. At three Windows processes per Git call that estimates six starts per warm seed, fifteen without a template. The changed transcript response reads the in-memory session. Total starts for the existing worktree workflow were not instrumented. No separate design budget was supplied.
2. The recovery class warms once. PostgreSQL infrastructure is shared. The cases isolate their schemas or existing session IDs and services.
3. Direct EF seeds, runner DTOs and compiled resume and queue code supply the state. No replay of a provider conversation is needed.
4. One prompt and an optional turn end isolate the two safety gates. Two handoffs expose duplicate delivery. The stop case uses one idle end entry and no prompt.
5. The stop case advances directly to five minutes using FakeTimeProvider and awaits launch idle. No new sleep, polling loop or retry. The five new cases took 0.597 to 1.787 seconds each, rounded outwards, on the passing direct run.
6. Assertions check the submitted payload, transcript, attempt, queue, working state and actual process actions. The fake uses the existing Codex composer rendering.
7. The second handoff reads changed state. The change adds no duplicate production read, hash or Git query.
8. The extra readiness decision is constant time. The transcript validation and persistence use the existing passes.
9. Independent case state permits concurrency. Only handoffs on the same session require ordering.
10. The recovery class retains DelegationRecoveryLoadLimit width four. The process-spawning sibling scheduling class keeps its existing limiter.
11. Distinct commits require their own builds. CP-2/3/4/7 shared CP-1 output on the first Final run. CP-3/7 shared it on the repair rerun. The longest checkpoint run was under 20 minutes including admission.
12. Fresh TRX entries were joined to definitions by test ID. Counts, exact classes, namespace, method filters, the five parameter cases and all nonzero outcomes agreed with the original verified head receipts.

## Checkpoint receipts


~~~text
run: 20261226-214559-e6a5   manifest: /work/worktrees/ws-29-d9/.antiphon/checkpoints/20261226-214559-e6a5/manifest.resolved.yaml
commit: ca80b30fe33c1cde0f0f82d0f9866ddc54f9ec03  branch: feat/card-task-d5a3f710  worktree: /work/worktrees/ws-29-d9  host: Debian GNU/Linux 12 (bookworm) cores=24
source: ca80b30fe33c1cde0f0f82d0f9866ddc54f9ec03 state=clean buildSource=verified sourceMode=head
CHECKPOINT CP-1 commit=ca80b30fe33c1cde0f0f82d0f9866ddc54f9ec03 build=ok filter=/*/*/DelegationDispatchRecoveryBoundaryTests/C2756_No_readiness_* executed=5 passed=1 failed=4 skipped=0 trx=/work/worktrees/ws-29-d9/.antiphon/checkpoints/20261226-214559-e6a5/rows/CP-1/run.trx slot=granted waited=0s dirty=0 source=ca80b30fe33c1cde0f0f82d0f9866ddc54f9ec03 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-1 waited=0s executed=50.440s wall=50.465s
PHASES CP-1 slotWait=93s build=261.5889122s startup=30.6474303s testsWall=5.3318447s teardown=8.9659471s hostWall=44.9452214s
BUDGET wall=409.488s execution=316.328s admissionOnly=93.160s
verdict: RED exit=1
~~~

~~~text
run: 20261226-215557-4585   manifest: /work/worktrees/ws-29-d9/.antiphon/checkpoints/20261226-215557-4585/manifest.resolved.yaml
commit: b93e8a712b29c42acd948499aa38053f474b3ce2  branch: feat/card-task-d5a3f710  worktree: /work/worktrees/ws-29-d9  host: Debian GNU/Linux 12 (bookworm) cores=24
source: b93e8a712b29c42acd948499aa38053f474b3ce2 state=clean buildSource=verified sourceMode=head
CHECKPOINT CP-1 commit=b93e8a712b29c42acd948499aa38053f474b3ce2 build=ok filter=/*/*/(DelegationDispatchRecoveryBoundaryTests*)|(BootWedgeRelaunchParityTests*)|(AgentTaskDeliveryWatchdogTests*)/* executed=544 passed=543 failed=1 skipped=0 trx=/work/worktrees/ws-29-d9/.antiphon/checkpoints/20261226-215557-4585/rows/CP-1/run.trx slot=granted waited=0s dirty=0 source=b93e8a712b29c42acd948499aa38053f474b3ce2 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-1 waited=0s executed=177.558s wall=177.575s
PHASES CP-1 slotWait=65s build=232.0484108s startup=19.6403412s testsWall=144.3425829s teardown=9.4347428s hostWall=173.4176671s
CHECKPOINT CP-3 commit=b93e8a712b29c42acd948499aa38053f474b3ce2 build=reused filter=/*/*/(DelegationBriefRecoveryTests*)|(AgentSessionInterruptedLaunchResumeTests*)|(AgentSessionRuntimeTests*)|(AgentSessionRuntimeBoundedReadTests*)|(CodexCliObservationGapTests*)|(GrokRulesReadyOrderingTests*)/* executed=121 passed=120 failed=1 skipped=0 trx=/work/worktrees/ws-29-d9/.antiphon/checkpoints/20261226-215557-4585/rows/CP-3/run.trx slot=granted waited=260s dirty=0 source=b93e8a712b29c42acd948499aa38053f474b3ce2 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-3 waited=260s executed=166.745s wall=426.949s
PHASES CP-3 slotWait=260s build=0s startup=31.4613302s testsWall=125.3582499s teardown=5.4477991s hostWall=162.2673792s
CHECKPOINT CP-2 commit=b93e8a712b29c42acd948499aa38053f474b3ce2 build=reused filter=/*/*.Invariants/*/* executed=362 passed=362 failed=0 skipped=0 trx=/work/worktrees/ws-29-d9/.antiphon/checkpoints/20261226-215557-4585/rows/CP-2/run.trx slot=granted waited=380s dirty=0 source=b93e8a712b29c42acd948499aa38053f474b3ce2 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-2 waited=380s executed=250.994s wall=631.154s
PHASES CP-2 slotWait=380s build=0s startup=22.7648163s testsWall=220.3529669s teardown=1.1392357s hostWall=244.2570187s
CHECKPOINT CP-5 commit=b93e8a712b29c42acd948499aa38053f474b3ce2 build=ok filter=/*/*/TestFixtureCleanupGuardTests/* executed=1 passed=1 failed=0 skipped=0 trx=/work/worktrees/ws-29-d9/.antiphon/checkpoints/20261226-215557-4585/rows/CP-5/run.trx slot=granted waited=57s dirty=0 source=b93e8a712b29c42acd948499aa38053f474b3ce2 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-5 waited=57s executed=17.506s wall=74.519s
PHASES CP-5 slotWait=415s build=20.4014614s startup=2.6564599s testsWall=10.7777661s teardown=0.3148203s hostWall=13.7490463s
CHECKPOINT CP-6 commit=b93e8a712b29c42acd948499aa38053f474b3ce2 build=ok filter=/*/*/DelegateCommandTests/* executed=17 passed=17 failed=0 skipped=0 trx=/work/worktrees/ws-29-d9/.antiphon/checkpoints/20261226-215557-4585/rows/CP-6/run.trx slot=granted waited=45s dirty=0 source=b93e8a712b29c42acd948499aa38053f474b3ce2 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-6 waited=45s executed=7.404s wall=52.463s
PHASES CP-6 slotWait=311s build=19.3260919s startup=2.5042987s testsWall=0.0821979s teardown=0.5027399s hostWall=3.0892366s
CHECKPOINT CP-4 commit=b93e8a712b29c42acd948499aa38053f474b3ce2 build=reused filter=/*/*/(TestClassificationPolicyTests*)|(SlowTestRegistryMergeTests*)|(SlowTestTripwireTests*)|(DerivedImpactIndexTests*)/* executed=78 passed=78 failed=0 skipped=0 trx=/work/worktrees/ws-29-d9/.antiphon/checkpoints/20261226-215557-4585/rows/CP-4/run.trx slot=granted waited=82s dirty=0 source=b93e8a712b29c42acd948499aa38053f474b3ce2 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-4 waited=82s executed=158.816s wall=240.871s
PHASES CP-4 slotWait=82s build=0s startup=10.5059654s testsWall=144.0276783s teardown=0.3649422s hostWall=154.8985859s
CHECKPOINT CP-7 commit=b93e8a712b29c42acd948499aa38053f474b3ce2 build=reused filter=/*/*/DispatcherSiblingInspectionSchedulingTests/C1349_BriefHandoffRecovers executed=8 passed=7 failed=1 skipped=0 trx=/work/worktrees/ws-29-d9/.antiphon/checkpoints/20261226-215557-4585/rows/CP-7/run.trx slot=granted waited=39s dirty=0 source=b93e8a712b29c42acd948499aa38053f474b3ce2 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-7 waited=39s executed=54.791s wall=93.825s
PHASES CP-7 slotWait=39s build=0s startup=16.2063086s testsWall=31.8519228s teardown=2.7216622s hostWall=50.7798936s
BUDGET wall=1157.225s execution=876.470s admissionOnly=280.755s
verdict: RED exit=1
~~~

~~~text
run: 20261226-221652-4815   manifest: /work/worktrees/ws-29-d9/.antiphon/checkpoints/20261226-221652-4815/manifest.resolved.yaml
commit: 15bbfa96313cffa47b0abc94dd7b22541647609a  branch: feat/card-task-d5a3f710  worktree: /work/worktrees/ws-29-d9  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 15bbfa96313cffa47b0abc94dd7b22541647609a state=clean buildSource=verified sourceMode=head
CHECKPOINT CP-1 commit=15bbfa96313cffa47b0abc94dd7b22541647609a build=ok filter=/*/*/(DelegationDispatchRecoveryBoundaryTests*)|(BootWedgeRelaunchParityTests*)|(AgentTaskDeliveryWatchdogTests*)/* executed=544 passed=544 failed=0 skipped=0 trx=/work/worktrees/ws-29-d9/.antiphon/checkpoints/20261226-221652-4815/rows/CP-1/run.trx slot=granted waited=0s dirty=0 source=15bbfa96313cffa47b0abc94dd7b22541647609a sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-1 waited=0s executed=195.805s wall=196.434s
PHASES CP-1 slotWait=0s build=282.9388827s startup=34.0224594s testsWall=147.9959453s teardown=8.4986664s hostWall=190.5170708s
CHECKPOINT CP-3 commit=15bbfa96313cffa47b0abc94dd7b22541647609a build=reused filter=/*/*/(DelegationBriefRecoveryTests*)|(AgentSessionInterruptedLaunchResumeTests*)|(AgentSessionRuntimeTests*)|(AgentSessionRuntimeBoundedReadTests*)|(CodexCliObservationGapTests*)|(GrokRulesReadyOrderingTests*)/* executed=121 passed=121 failed=0 skipped=0 trx=/work/worktrees/ws-29-d9/.antiphon/checkpoints/20261226-221652-4815/rows/CP-3/run.trx slot=granted waited=104s dirty=0 source=15bbfa96313cffa47b0abc94dd7b22541647609a sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-3 waited=104s executed=157.546s wall=261.827s
PHASES CP-3 slotWait=104s build=0s startup=26.0457209s testsWall=116.4247614s teardown=9.2787042s hostWall=151.7491866s
CHECKPOINT CP-7 commit=15bbfa96313cffa47b0abc94dd7b22541647609a build=reused filter=/*/*/DispatcherSiblingInspectionSchedulingTests/C1349_BriefHandoffRecovers executed=8 passed=8 failed=0 skipped=0 trx=/work/worktrees/ws-29-d9/.antiphon/checkpoints/20261226-221652-4815/rows/CP-7/run.trx slot=granted waited=47s dirty=0 source=15bbfa96313cffa47b0abc94dd7b22541647609a sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-7 waited=47s executed=88.097s wall=135.168s
PHASES CP-7 slotWait=47s build=0s startup=25.8854011s testsWall=49.2475681s teardown=7.9194482s hostWall=83.0524175s
BUDGET wall=623.017s execution=623.017s admissionOnly=0.000s
verdict: GREEN exit=0
~~~

## Pre-fix selection

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---|---|
| CP-1 | all | tests/Antiphon.Tests -> bin-c2756-red/ | reuse | `/*/*/DelegationDispatchRecoveryBoundaryTests/C2756_No_readiness_*` | D-4 | >= 5 executed, 0 failed | 5 | 10 |

## Final selection

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---|---|
| CP-1 | all | tests/Antiphon.Tests -> bin-c2756-reuse/ | recovery | `/*/*/(DelegationDispatchRecoveryBoundaryTests*)\|(BootWedgeRelaunchParityTests*)\|(AgentTaskDeliveryWatchdogTests*)/*` | D-4 and recovery controls | >= 544 executed, 0 failed | 544 | 18 |
| CP-2 | all | CP-1 | invariants | `/*/*.Invariants/*/*` | Parallel repository invariant row including layering and lane guards | >= 1 executed, 0 failed | 1 | 6 |
| CP-3 | all | CP-1 | dispatch | `/*/*/(DelegationBriefRecoveryTests*)\|(AgentSessionInterruptedLaunchResumeTests*)\|(AgentSessionRuntimeTests*)\|(AgentSessionRuntimeBoundedReadTests*)\|(CodexCliObservationGapTests*)\|(GrokRulesReadyOrderingTests*)/*` | Dispatch recovery and provider readiness | >= 6 executed, 0 failed | 6 | 8 |
| CP-4 | all | CP-1 | policy | `/*/*/(TestClassificationPolicyTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(DerivedImpactIndexTests*)/*` | Policy and impact index | >= 4 executed, 0 failed | 4 | 3 |
| CP-5 | all | tests/Antiphon.Tests.Invariants -> bin-c2756-cleanup/ | cleanup | `/*/*/TestFixtureCleanupGuardTests/*` | Fixture cleanup | >= 1 executed, 0 failed | 1 | 3 |
| CP-6 | all | tests/Antiphon.Tests.Scripts -> bin-c2756-status/ | status | `/*/*/DelegateCommandTests/*` | Dispatch status | >= 17 executed, 0 failed | 17 | 3 |
| CP-7 | all | CP-1 | interrupted | `/*/*/DispatcherSiblingInspectionSchedulingTests/C1349_BriefHandoffRecovers` | Dispatch interrupted after claim | >= 8 executed, 0 failed | 8 | 3 |
