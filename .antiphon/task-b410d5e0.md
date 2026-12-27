# CARD-2769 | Stranded delivery and boot recovery take priority over incident repair

All 1,918 selected Final Linux cases passed with no skips at `a20f9bb10f95cf05c37612f5d7817a8ddd25ad1c`. Native Windows execution and a clean Merge remain outstanding. No landing or activation was attempted.

## Source

- Original Code task and landing owner for CARD-2769 is `b410d5e0-ad26-4f2f-88e9-1f6e0871139e` on `feat/card-task-b410d5e0` in `/work/worktrees/ws-26-d9`.
- Base `53e7ad64a9050953877c4fd11cf5bb3e62f7a3f8` is the approved CARD-2758 tip, owner `a939f40d-f4fe-428f-8847-28857b98cfc4`. Review `4535536c` identified N1, N2, N3 and N6.
- `90131d7d54d29c0980b82508dc1977ec75306cdd` adds the permanent failure and coverage cases. Seven failures and two passes with production unchanged.
- `3bb10700c9253be0ad42f80f6a90a96cf0ed77c8` implements all three repairs.
- `a20f9bb10f95cf05c37612f5d7817a8ddd25ad1c` regenerates the impact index. Both Final groups tested that SHA. This Markdown record is a subsequent report-only commit.
- Through the tested source, four production files +62/-37, two test files +196/-15 and the generated index +15/-2. Server restart on activation. No runner, startup path, schema, migration, timeout or policy change.

The card and inbox brief supply the four requirements below. There is no separate landed plan, numbered V-n or R-n roster, additional manual acceptance, PC-n or variant for this task. The closed manifests follow. No ordinary IDs deferred. Zero PCs designed or executed. No red/restore/green mutation cycle, bound pack or mutation artifact. Caller commissions SourceLanding Mutation separately after Review. No human decision is needed for Review.

## Acceptance and evidence

| Requirement | Initial result | Final result in CP-1 |
|---|---|---|
| 1 / N1 | 1 failed. Cancellation during the incident save left the session running with its brief canceled. | 1 passed. At that interruption the old session is killed, the task has one relaunch, and its replacement has one brief. The following sweep recovers the MCP hint without another relaunch or old-session input. |
| 2 / N2 | 4 failed. At the paused save the stranded verdict was null. Five good records all ran at once. One unreadable record blocked three good records, and a full page blocked the fifth through two sweeps. | 4 passed. Delivery and its transcript-confirmed verdict precede the paused write. The earlier prompt is confirmed late and only the new body is submitted. Four records including errors fit one pass. The next sweep reaches the fifth in all three variants. |
| 3 / N3 | 2 failed. An audit record remained under its original ID both after the interrupted verdict and two competing sweepers and after an outage and archival. | 2 passed. The interrupted batch produces one incident and two owed channel pages with no input. The archival case verifies retained pending content after rollback, one recovered incident and eventual absence of the audit ID. |
| 4 / N6 | Both passed at baseline. These paths lacked permanent coverage. | Both passed again. The captured always-on generation is killed once despite an incident timeout. A real transcript persistence failure instead refunds the attempt, keeps the session alive, and replays a warning with the blind matcher detail and SQLSTATE 22001. |

The queue retains its existing transcript, attempt, composer, generation and operator-page rules. No new sending path. `TryHandleBootWedgeAsync` gets the existing provider hint before the cancellation commit. The pending report stores only the optional classification, never the screen. The existing skip set protects cancellation, stop and relaunch or the at-limit action. Its finally clears it before reporting. A stop during reporting can no longer interrupt relaunch. Cancellation persistence and the dispatcher are still separate operations. A process failure inside the stop or relaunch itself is outside this ordering fix.

`FlushStrandedQueuesAsync` delivers first and runs lost-delivery paging before incident recovery. The only caller of `ListPendingDeliveryReportsAsync` and its store implementation now use a database limit of four and a stable CreatedAt, Id order. Four is a local choice to bound serial timeout exposure while allowing progress within a sweep. The time spent on each record still depends on storage latency. The singleton cursor advances past a full page including unreadable records and wraps after a short page. Unreadable records stay pending and log their audit IDs. A restart may revisit a page. Delivery, paging and incident suppression are independent of that cursor.

The existing scoped transaction conditionally deletes exactly the pending event by primary key and event type. A zero-row delete returns before inserting an incident. Rollback restores the pending record. Only the winner commits the delete and eligible incident together. Existing suppression still consumes the event. No current writer emits the historical QueueDelivery value 20. Its enum name stays available for existing data. This does not purge historical rows or add a retry of alerts after a committed incident. N4 and N5 of the earlier Review remain outside this card.

## Selection, provenance and handoff

Ran `scripts/antiphon checkpoints run --plan .antiphon/c2769/<name>.md --expected-source-sha <committed HEAD>` on this mirror. Red used red.md. Final used final.md with `--rows CP-1,CP-2,CP-3,CP-4,CP-5,CP-6,CP-7,CP-8,CP-9` then `--rows CP-10,CP-11,CP-12,CP-13,CP-14`. An initial method OR filter was refused before scheduling because two operands lacked the trailing wildcard. The corrected filter below selected exactly nine cases. The tool built itself in 67 s on that initial invocation. All test rows and builds used checkpoint host slots. The only separate build driver was `scripts/antiphon build-slot --label card2769-index -- scripts/antiphon regenerate-derived-impact-index` at the production commit. It changed the index, slot=granted waited=16s held=49s. The gate warned that a non-dotnet wrapper does not receive its automatic CPU cap. No low-load delay or repetition of a green selection.

Verified source start and end, clean tracking, build provenance, fresh TRX test IDs joined to definitions, method and class identities and nonzero expanded counts. Both Final report.json files passed `scripts/antiphon checkpoints validate --evidence <absolute-report.json> --expected-source-sha a20f9bb10f95cf05c37612f5d7817a8ddd25ad1c --verify-pack` (9 and 5 rows respectively). The expected failing baseline has clean verified provenance and remains red. No timeout or assertion was relaxed. Audit archival now checks content retention while pending and deletion of the entire consumed record in place of checking only that its content was cleared.

`scripts/antiphon impacted-classes --range 53e7ad64a9050953877c4fd11cf5bb3e62f7a3f8..HEAD --json` selected codex-real-cli-boot (CP-12), e2e-unknown-input-hold (Windows), input-delivery-uncertainty (CP-1,3,4,5,12), layering-guard (CP-10), persistence-model-checks (CP-2) and test-fixture-cleanup (CP-9). No migrations row or downgrade selector applied. CP-2 passed 22 model and 2 transcript migration invariant cases. The parallel Antiphon.Tests row came from `scripts/antiphon impacted-classes --repository-invariants --json`. The six policy classes across CP-10 and CP-11 passed 58 cases. MechanicalPcContractTests 11, TaskPlatformGuidanceTests 5 and C1729LayeringGuardTests 13 bring the nine-class union to 87. CP-11 includes the separate DerivedImpactIndexTests 26. CP-13 includes all 449 dispatch recovery cases, 92 watchdog cases and 3 boot-wedge parity cases. All portable SessionMessageQueue classes and all named expectation and incident class families are covered. No claim for the full Unit lane, all Merge-only invariant projects, or all 62 derived readers. The capped remainders overlap and number 131 for the main service, 128 for FailureIncidents and 92 for the queue store.

GET /api/runner-defaults and GET /api/session-runners both returned 200. The OS inventory covers the changed queue service partials, application port, EF implementation, tests and generated index. No OS-selected code, optional platform input, launch factory or startup dependency changed. The production boot path uses the same provider selection and the existing bounded snapshot read. The test drives Codex through the real provider classification with a fake terminal. Native Windows work remains pending. The two selectors from the impact tool are

- `tests/Antiphon.Tests` with `/*/*/(AgentSessionServiceIntegrationTests*)|(SessionMessageQueueGrokPtyIntegrationTests*)|(SessionMessageQueuePtyIntegrationTests*)|(SessionQueueReceiptPlumbingTests*)/*`.
- `tests/Antiphon.E2E` with `/*/*/AgentTaskLandDeliveryE2ETests/(C488_ReviewDeliveryCrashMatrix_Batch4*)`.

Retain the separate prerequisite obligations for DelegateLaunchArgvIntegrityTests, GrokDelegateEndToEndTests and GrokSignInRuntimeTests. No Windows credit from Linux results.

At the tested source, `git fetch origin master` gave `e2d75dab8fc092f93ca38960da91423434b71393`. `git merge-tree --write-tree origin/master HEAD` returned 1 with tree `ca92f8253d32a3062a7aa0bfc41dc2e0fc6f575d`. The Merge owner must integrate the prerequisite chain and resolve four files. In the moved ExpectationDirectDeliveryTests.cs, keep master's exact input, retained draft and single owed page assertions and the branch's restored visible composer assertion. Both DelegationDispatchRecoveryBoundaryTests.Card2756.cs and DelegationDispatchRecoveryBoundaryTests.RunningRecovery.cs differ from master only in the BuildService owner. Use master's SessionReconciliationFixture with the existing arguments. Regenerate tests/derived-impact-index.json after integration. This task did not merge, rebase or change master.

## R11 Code

1. Each new or changed case uses in-process service calls, EF and fake terminal and runner adapters. No per-case child process starts including setup and cleanup on either OS. Windows wall time is unmeasured.
2. Shared TestDbFixture provides PostgreSQL setup. Each case creates harness state and cleans up its own rows. Archival and batch tests use isolated schemas so a corrupt claim cannot contaminate another sweep.
3. The tests seed queue rows and transcript state directly. The blind case reuses the C561 poison event to exercise real persistence failure. No shell replay.
4. One brief, one attempted row or one coalesced two-row batch is sufficient for the distinct claims. The ordering case needs an old and a new message. The batch matrix uses five rows, the smallest backlog exceeding four.
5. No new sleeps, timeouts or polls. The EF interceptor supplies the stop and the async pause. The slow test releases the pause in finally and joins the sweep. The blind case uses the inherited confirmation grace. New cases took 0.29 to 3.61 seconds on the Final run.
6. Assertions inspect committed status, attempts, generations killed, requeued briefs, incident facts, transcript outcomes, row absence and actual input. The independent existing Codex CLI canary in CP-12 uses its own isolated stub.
7. Fresh database reads span state changes or transaction boundaries. No repeated filesystem or Git validation was added. Outside writes to the owned worktree or evidence are unsupported.
8. The indexed EventType query orders pending reports and returns at most four. It can still scan or sort a backlog. The conditional delete uses the primary key. No per-report traversal of the queue. Existing terminal incident reason matching is unchanged.
9. The MessageQueue resource still serializes cases that sweep a shared store. The race deliberately uses two services on one batch. Independent rows used checkpoint scheduling.
10. No new process limiter or launcher. The isolation requirement for sweep tests is shared database state.
11. One baseline build, nine used builds for CP-1 to CP-9 and one for CP-10 to CP-14. The manifest lists ten builds in both Final reports, with unused entries excluded here. Wall times were 4m02s, 13m53s and 14m12s. No group or row reached 30 minutes. Timing estimates are provisional. Uninstrumented setup, I/O or fixture details are unknown.
12. Each selected class and all expanded target cases appear in the TRX census below. No unexpected classes or skipped results. The broad namespace is limited to the required parallel repository invariants.

## Final manifest

# CARD-2769 Final Linux

Run CP-1 through CP-9 for queue, incident, expectation and split impact projects. Run CP-10 through CP-14 on one shared Antiphon.Tests build for the parallel invariant row, remaining policy tests, delivery callers, dispatch recovery and expectations. The required Invariants namespace captures cross-cutting repository contracts whose class list follows the selector, about 4 minutes of execution from CARD-2758. No whole assembly or Unit lane.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---|---|
| CP-1 | all | tests/Antiphon.Server.SessionQueue.Tests -> bin-c2769-1/ | queue | `/*/*/(C2742RefundedTypingTests*)\|(C2742SwallowedEnterTests*)\|(DeliveryFailurePageTests*)\|(SessionMessageQueueBootWedgeTests*)\|(SessionMessageQueueCodexPointerTests*)\|(SessionMessageQueueDeliveredSpillRecoveryTests*)\|(SessionMessageQueueDeliveredSpillTests*)\|(SessionMessageQueueDeliveryVerificationTests*)\|(SessionMessageQueueInterruptedAttemptTests*)\|(SessionMessageQueuePhoneHomeDropTests*)\|(SessionMessageQueueServiceTests*)\|(SessionMessageQueueSpillTests*)\|(SessionMessageQueueSupervisionTests*)\|(SessionMessageQueueUnreadableDialogTests*)\|(SessionMessageQueueWedgedHeadTests*)/*` | CARD-2769 | all selected cases pass | 344 | 12 |
| CP-2 | all | tests/Antiphon.Server.Persistence.Tests -> bin-c2769-2/ | persistence | `/*/*/(AppDbContextModelTests*)\|(ChannelIngressIncidentStoreTests*)\|(Phase9AuditStoreTests*)\|(Phase9ExpectationAndPinStoreTests*)\|(Phase9ExpectationSnapshotStoreTests*)\|(Phase9ExpectationWatchdogStatusStoreTests*)\|(Phase9IncidentPageStoreTests*)\|(Phase9SessionMessageQueueStoreTests*)\|(Phase9TranscriptBindingIncidentStoreTests*)\|(ProviderSignInIncidentStoreTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)/*` | CARD-2769 | all selected cases pass | 11 | 4 |
| CP-3 | all | tests/Antiphon.Server.Attention.Tests -> bin-c2769-3/ | attention | `/*/*/(AttentionServiceTests*)/*` | CARD-2769 | all selected cases pass | 1 | 4 |
| CP-4 | all | tests/Antiphon.Server.Hosting.Tests -> bin-c2769-4/ | hosting | `/*/*/(SessionQueueAbandonTests*)/*` | CARD-2769 | all selected cases pass | 1 | 3 |
| CP-5 | all | tests/Antiphon.Server.PhoneHome.Tests -> bin-c2769-5/ | phonehome | `/*/*/(PhoneHomeOutageMentionTests*)\|(PhoneHomeTranscriptIncidentTests*)/*` | CARD-2769 | all selected cases pass | 2 | 4 |
| CP-6 | all | tests/Antiphon.Server.Channels.Tests -> bin-c2769-6/ | channels | `/*/*/(ChannelIngressIncidentServiceTests*)\|(ChannelIngressIncidentTests*)\|(ChannelInputWithheldIncidentTests*)/*` | CARD-2769 | all selected cases pass | 3 | 4 |
| CP-7 | all | tests/Antiphon.Server.Core.Tests -> bin-c2769-7/ | core | `/*/*/(ExpectationDirectiveTests*)/*` | CARD-2769 | all selected cases pass | 1 | 3 |
| CP-8 | all | tests/Antiphon.Server.Notifications.Tests -> bin-c2769-8/ | notifications | `/*/*/(GrokSignInIncidentTests*)\|(IncidentPageNotifierTests*)\|(IncidentPageNotifierUnitTests*)\|(TranscriptBindingIncidentServiceUnitTests*)\|(TranscriptBindingIncidentTests*)\|(TranscriptIncidentReplayGuardTests*)/*` | CARD-2769 | all selected cases pass | 6 | 4 |
| CP-9 | all | tests/Antiphon.Tests.Invariants -> bin-c2769-9/ | cleanup | `/*/*/(TestFixtureCleanupGuardTests*)/*` | CARD-2769 | all selected cases pass | 1 | 3 |
| CP-10 | all | tests/Antiphon.Tests -> bin-c2769-10/ | parallel | `/*/*.Invariants/*/*` | CARD-2769 | all selected cases pass | 1 | 7 |
| CP-11 | all | CP-10 | policy | `/*/*/(DerivedImpactIndexTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(TestClassificationPolicyTests*)/*` | CARD-2769 | all selected cases pass | 4 | 5 |
| CP-12 | all | CP-10 | delivery | `/*/*/(AgentSupervisionTests*)\|(AgentTaskMidTurnRefineTests*)\|(CodexBootPointerCanaryTests*)\|(CodexCliObservationGapTests*)\|(GrokRulesCompactionRecoveryTests*)\|(GrokRulesReadyOrderingTests*)\|(LandRefusalDeliveryWitnessTests*)\|(StandingSessionSwitchConcurrencyTests*)/*` | CARD-2769 | all selected cases pass | 8 | 7 |
| CP-13 | all | CP-10 | dispatch | `/*/*/(AgentTaskDeliveryWatchdogTests*)\|(BootWedgeRelaunchParityTests*)\|(DelegationDispatchRecoveryBoundaryTests*)/*` | CARD-2769 | all selected cases pass | 544 | 7 |
| CP-14 | all | CP-10 | expectation | `/*/*/(C2074IncidentCapIntentTests*)\|(ExpectationDebtTests*)\|(ExpectationDirectDeliveryTests*)\|(ExpectationEpisodeTests*)\|(ExpectationEscalationTests*)\|(ExpectationHoldReleaseEndpointTests*)\|(ExpectationLedgerPolicyTests*)\|(ExpectationLedgerTests*)\|(ExpectationNoteDebtTests*)\|(ExpectationNudgeDeliveryUnitTests*)\|(ExpectationObservationAdapterTests*)\|(ExpectationOperatorDeliveryUnitTests*)\|(ExpectationPipelineTests*)\|(ExpectationReceiptTests*)\|(ExpectationResponsePostgresTests*)\|(ExpectationResponseTests*)\|(ExpectationSchedulingTests*)\|(ExpectationSnapshotReaderUnitTests*)\|(ExpectationSnapshotTests*)\|(ExpectationStatusTests*)\|(ExpectationWatchdogJobTests*)\|(ExpectationWatchdogScenarioTests*)\|(ExpectationWatchdogSchedulingUnitTests*)\|(ExpectationWatchdogStatusUnitTests*)/*` | CARD-2769 | all selected cases pass | 24 | 6 |

## Red manifest

# CARD-2769 failing witnesses and N6 coverage
### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---|---|
| CP-1 | all | tests/Antiphon.Server.SessionQueue.Tests -> bin-c2769-red/ | queue | `/*/*/DeliveryFailurePageTests/(C2769_*)\|(C2758_Crash_after_verdict_then_two_sweepers_record_one_incident_for_the_batch*)\|(C2758_Reporting_pending_verdict_survives_audit_archival*)` | CARD-2769 | N1 N2 N3 red and N6 baseline | 9 | 6 |

## 20261227-020116-4e0f

`.antiphon/checkpoints/20261227-020116-4e0f/report.json`

```text
os=Debian GNU/Linux 12 (bookworm)
cores=24
loadAvg=32.16 29.48 29.70 15/3695 21906
dotnet=10.0.405
run: 20261227-020116-4e0f   manifest: /work/worktrees/ws-26-d9/.antiphon/checkpoints/20261227-020116-4e0f/manifest.resolved.yaml
commit: 90131d7d54d29c0980b82508dc1977ec75306cdd  branch: feat/card-task-b410d5e0  worktree: /work/worktrees/ws-26-d9  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 90131d7d54d29c0980b82508dc1977ec75306cdd state=clean buildSource=verified sourceMode=head
CHECKPOINT CP-1 commit=90131d7d54d29c0980b82508dc1977ec75306cdd build=ok filter=/*/*/DeliveryFailurePageTests/(C2769_*)|(C2758_Crash_after_verdict_then_two_sweepers_record_one_incident_for_the_batch*)|(C2758_Reporting_pending_verdict_survives_audit_archival*) executed=9 passed=2 failed=7 skipped=0 trx=/work/worktrees/ws-26-d9/.antiphon/checkpoints/20261227-020116-4e0f/rows/CP-1/run.trx slot=granted waited=0s dirty=0 source=90131d7d54d29c0980b82508dc1977ec75306cdd sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-1 waited=0s executed=44.985s wall=45.005s
PHASES CP-1 slotWait=56s build=132.7313164s startup=11.6636017s testsWall=21.9778569s teardown=4.0584215s hostWall=37.6998801s
FAILED Antiphon.Tests.Application.DeliveryFailurePageTests.C2758_Crash_after_verdict_then_two_sweepers_record_one_incident_for_the_batch (CP-1) ShouldAssertException: await db.AuditRecords.AnyAsync(a => a.Id == claim.Id)     should be False     but was True -> rows/CP-1/failures.md
FAILED Antiphon.Tests.Application.DeliveryFailurePageTests.C2758_Reporting_pending_verdict_survives_audit_archival (CP-1) ShouldAssertException: await db.AuditRecords.AnyAsync(a => a.Id == pending.Id)     should be False     but was True -> rows/CP-1/failures.md
FAILED Antiphon.Tests.Application.DeliveryFailurePageTests.C2769_Stop_during_boot_incident_finds_the_brief_already_relaunched (CP-1) ShouldAssertException: h.Adapter.Killed     should be True     but was False -> rows/CP-1/failures.md
FAILED Antiphon.Tests.Application.DeliveryFailurePageTests.C2769_Slow_incident_repair_starts_after_stranded_delivery (CP-1) ShouldAssertException: (await RowAsync(h, stranded)).DeliveryVerdict     should be DeliveryVerdict.Delivered     but was null -> rows/CP-1/failures.md
FAILED Antiphon.Tests.Application.DeliveryFailurePageTests.C2769_Four_reports_per_sweep_including_unreadable_records (CP-1) ShouldAssertException: await IncidentCountAsync(h, AgentIncidentKind.DeliveryVerificationFailed)     should be 4     but was 5 -> rows/CP-1/failures.md
FAILED Antiphon.Tests.Application.DeliveryFailurePageTests.C2769_Four_reports_per_sweep_including_unreadable_records (CP-1) ShouldAssertException: await IncidentCountAsync(h, AgentIncidentKind.DeliveryVerificationFailed)     should be 3     but was 0 -> rows/CP-1/failures.md
FAILED Antiphon.Tests.Application.DeliveryFailurePageTests.C2769_Four_reports_per_sweep_including_unreadable_records (CP-1) ShouldAssertException: await IncidentCountAsync(h, AgentIncidentKind.DeliveryVerificationFailed)     should be 1     but was 0 -> rows/CP-1/failures.md
BUDGET wall=242.134s execution=186.051s admissionOnly=56.084s
unlisted: none (the tool ran no other build or test command)
wall: 4m02s  sequential-equivalent: 0m45s  builds: 1  max-concurrent-builds: 1  rows: 0 green 1 red 0 skipped
verdict: RED exit=1

Run 20261227-020116-4e0f at 90131d7d54d29c0980b82508dc1977ec75306cdd clean and verified
build bin-c2769-red slot=granted waited=56s
Failed DeliveryFailurePageTests.C2758_Crash_after_verdict_then_two_sweepers_record_one_incident_for_the_batch 00:00:09.0991795
Failed DeliveryFailurePageTests.C2758_Reporting_pending_verdict_survives_audit_archival 00:00:00.7210295
Failed DeliveryFailurePageTests.C2769_Stop_during_boot_incident_finds_the_brief_already_relaunched 00:00:02.7294254
Failed DeliveryFailurePageTests.C2769_Slow_incident_repair_starts_after_stranded_delivery 00:00:02.1306473
Failed DeliveryFailurePageTests.C2769_Four_reports_per_sweep_including_unreadable_records(0) 00:00:01.0752101
Failed DeliveryFailurePageTests.C2769_Four_reports_per_sweep_including_unreadable_records(1) 00:00:00.8542539
Failed DeliveryFailurePageTests.C2769_Four_reports_per_sweep_including_unreadable_records(4) 00:00:00.5314002
Passed DeliveryFailurePageTests.C2769_Always_on_recovers_the_failed_generation_during_an_incident_outage 00:00:00.4367817
Passed DeliveryFailurePageTests.C2769_Recovered_blind_matcher_report_keeps_the_refund_and_failure_detail 00:00:04.3225512
CP-1 executed=9 passed=2 failed=7 slot=granted waited=0s. DeliveryFailurePageTests 9
```

## 20261227-021003-807b

`.antiphon/checkpoints/20261227-021003-807b/report.json`

```text
os=Debian GNU/Linux 12 (bookworm)
cores=24
loadAvg=31.39 26.88 28.09 13/3864 18231
dotnet=10.0.405
run: 20261227-021003-807b   manifest: /work/worktrees/ws-26-d9/.antiphon/checkpoints/20261227-021003-807b/manifest.resolved.yaml
commit: a20f9bb10f95cf05c37612f5d7817a8ddd25ad1c  branch: feat/card-task-b410d5e0  worktree: /work/worktrees/ws-26-d9  host: Debian GNU/Linux 12 (bookworm) cores=24
source: a20f9bb10f95cf05c37612f5d7817a8ddd25ad1c state=clean buildSource=verified sourceMode=head
CHECKPOINT CP-2 commit=a20f9bb10f95cf05c37612f5d7817a8ddd25ad1c build=ok filter=/*/*/(AppDbContextModelTests*)|(ChannelIngressIncidentStoreTests*)|(Phase9AuditStoreTests*)|(Phase9ExpectationAndPinStoreTests*)|(Phase9ExpectationSnapshotStoreTests*)|(Phase9ExpectationWatchdogStatusStoreTests*)|(Phase9IncidentPageStoreTests*)|(Phase9SessionMessageQueueStoreTests*)|(Phase9TranscriptBindingIncidentStoreTests*)|(ProviderSignInIncidentStoreTests*)|(SessionTranscriptSummaryMigrationInvariantTests*)/* executed=36 passed=36 failed=0 skipped=0 trx=/work/worktrees/ws-26-d9/.antiphon/checkpoints/20261227-021003-807b/rows/CP-2/run.trx slot=granted waited=0s dirty=0 source=a20f9bb10f95cf05c37612f5d7817a8ddd25ad1c sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-2 waited=0s executed=46.422s wall=46.426s
PHASES CP-2 slotWait=13s build=19.8522812s startup=14.6127377s testsWall=17.4418979s teardown=9.295783s hostWall=41.3504186s
CHECKPOINT CP-3 commit=a20f9bb10f95cf05c37612f5d7817a8ddd25ad1c build=ok filter=/*/*/(AttentionServiceTests*)/* executed=173 passed=173 failed=0 skipped=0 trx=/work/worktrees/ws-26-d9/.antiphon/checkpoints/20261227-021003-807b/rows/CP-3/run.trx slot=granted waited=0s dirty=0 source=a20f9bb10f95cf05c37612f5d7817a8ddd25ad1c sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-3 waited=0s executed=73.788s wall=73.792s
PHASES CP-3 slotWait=86s build=28.277648s startup=10.6718055s testsWall=49.6578811s teardown=7.7971959s hostWall=68.1268818s
CHECKPOINT CP-4 commit=a20f9bb10f95cf05c37612f5d7817a8ddd25ad1c build=ok filter=/*/*/(SessionQueueAbandonTests*)/* executed=22 passed=22 failed=0 skipped=0 trx=/work/worktrees/ws-26-d9/.antiphon/checkpoints/20261227-021003-807b/rows/CP-4/run.trx slot=granted waited=0s dirty=0 source=a20f9bb10f95cf05c37612f5d7817a8ddd25ad1c sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-4 waited=0s executed=65.515s wall=65.517s
PHASES CP-4 slotWait=121s build=23.5126319s startup=3.0298235s testsWall=55.578408s teardown=3.2799053s hostWall=61.888136s
CHECKPOINT CP-1 commit=a20f9bb10f95cf05c37612f5d7817a8ddd25ad1c build=ok filter=/*/*/(C2742RefundedTypingTests*)|(C2742SwallowedEnterTests*)|(DeliveryFailurePageTests*)|(SessionMessageQueueBootWedgeTests*)|(SessionMessageQueueCodexPointerTests*)|(SessionMessageQueueDeliveredSpillRecoveryTests*)|(SessionMessageQueueDeliveredSpillTests*)|(SessionMessageQueueDeliveryVerificationTests*)|(SessionMessageQueueInterruptedAttemptTests*)|(SessionMessageQueuePhoneHomeDropTests*)|(SessionMessageQueueServiceTests*)|(SessionMessageQueueSpillTests*)|(SessionMessageQueueSupervisionTests*)|(SessionMessageQueueUnreadableDialogTests*)|(SessionMessageQueueWedgedHeadTests*)/* executed=358 passed=358 failed=0 skipped=0 trx=/work/worktrees/ws-26-d9/.antiphon/checkpoints/20261227-021003-807b/rows/CP-1/run.trx slot=granted waited=0s dirty=0 source=a20f9bb10f95cf05c37612f5d7817a8ddd25ad1c sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-1 waited=0s executed=437.410s wall=437.447s
PHASES CP-1 slotWait=0s build=88.2067512s startup=16.0750558s testsWall=410.688038s teardown=4.7391407s hostWall=431.5022341s
CHECKPOINT CP-5 commit=a20f9bb10f95cf05c37612f5d7817a8ddd25ad1c build=ok filter=/*/*/(PhoneHomeOutageMentionTests*)|(PhoneHomeTranscriptIncidentTests*)/* executed=13 passed=13 failed=0 skipped=0 trx=/work/worktrees/ws-26-d9/.antiphon/checkpoints/20261227-021003-807b/rows/CP-5/run.trx slot=granted waited=0s dirty=0 source=a20f9bb10f95cf05c37612f5d7817a8ddd25ad1c sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-5 waited=0s executed=60.716s wall=60.720s
PHASES CP-5 slotWait=122s build=33.1975256s startup=17.9213128s testsWall=30.8146065s teardown=6.4050588s hostWall=55.1409777s
CHECKPOINT CP-6 commit=a20f9bb10f95cf05c37612f5d7817a8ddd25ad1c build=ok filter=/*/*/(ChannelIngressIncidentServiceTests*)|(ChannelIngressIncidentTests*)|(ChannelInputWithheldIncidentTests*)/* executed=35 passed=35 failed=0 skipped=0 trx=/work/worktrees/ws-26-d9/.antiphon/checkpoints/20261227-021003-807b/rows/CP-6/run.trx slot=granted waited=0s dirty=0 source=a20f9bb10f95cf05c37612f5d7817a8ddd25ad1c sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-6 waited=0s executed=55.491s wall=55.506s
PHASES CP-6 slotWait=8s build=41.6506181s startup=11.65128s testsWall=25.1881848s teardown=15.3178189s hostWall=52.1572835s
CHECKPOINT CP-7 commit=a20f9bb10f95cf05c37612f5d7817a8ddd25ad1c build=ok filter=/*/*/(ExpectationDirectiveTests*)/* executed=5 passed=5 failed=0 skipped=0 trx=/work/worktrees/ws-26-d9/.antiphon/checkpoints/20261227-021003-807b/rows/CP-7/run.trx slot=granted waited=0s dirty=0 source=a20f9bb10f95cf05c37612f5d7817a8ddd25ad1c sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-7 waited=0s executed=9.962s wall=9.971s
PHASES CP-7 slotWait=56s build=27.6532361s startup=3.9163686s testsWall=0.0491704s teardown=0.4043315s hostWall=4.3698703s
CHECKPOINT CP-8 commit=a20f9bb10f95cf05c37612f5d7817a8ddd25ad1c build=ok filter=/*/*/(GrokSignInIncidentTests*)|(IncidentPageNotifierTests*)|(IncidentPageNotifierUnitTests*)|(TranscriptBindingIncidentServiceUnitTests*)|(TranscriptBindingIncidentTests*)|(TranscriptIncidentReplayGuardTests*)/* executed=34 passed=34 failed=0 skipped=0 trx=/work/worktrees/ws-26-d9/.antiphon/checkpoints/20261227-021003-807b/rows/CP-8/run.trx slot=granted waited=0s dirty=0 source=a20f9bb10f95cf05c37612f5d7817a8ddd25ad1c sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-8 waited=0s executed=54.435s wall=54.440s
PHASES CP-8 slotWait=10s build=31.8158212s startup=21.7825666s testsWall=15.7676416s teardown=9.7804914s hostWall=47.3306992s
CHECKPOINT CP-9 commit=a20f9bb10f95cf05c37612f5d7817a8ddd25ad1c build=ok filter=/*/*/(TestFixtureCleanupGuardTests*)/* executed=1 passed=1 failed=0 skipped=0 trx=/work/worktrees/ws-26-d9/.antiphon/checkpoints/20261227-021003-807b/rows/CP-9/run.trx slot=granted waited=0s dirty=0 source=a20f9bb10f95cf05c37612f5d7817a8ddd25ad1c sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-9 waited=0s executed=19.356s wall=19.358s
PHASES CP-9 slotWait=55s build=24.2364253s startup=2.3408368s testsWall=13.2969522s teardown=0.312072s hostWall=15.9498606s
BUDGET wall=833.207s execution=832.122s admissionOnly=1.085s
unlisted: none (the tool ran no other build or test command)
wall: 13m53s  sequential-equivalent: 13m43s  builds: 10  max-concurrent-builds: 1  rows: 9 green 0 red 0 skipped
verdict: GREEN exit=0

Run 20261227-021003-807b at a20f9bb10f95cf05c37612f5d7817a8ddd25ad1c clean and verified
build bin-c2769-1 slot=granted waited=0s
build bin-c2769-2 slot=granted waited=13s
build bin-c2769-3 slot=granted waited=86s
build bin-c2769-4 slot=granted waited=121s
build bin-c2769-5 slot=granted waited=122s
build bin-c2769-6 slot=granted waited=8s
build bin-c2769-7 slot=granted waited=56s
build bin-c2769-8 slot=granted waited=10s
build bin-c2769-9 slot=granted waited=55s
Passed DeliveryFailurePageTests.C2758_Crash_after_verdict_then_two_sweepers_record_one_incident_for_the_batch 00:00:00.6571316
Passed DeliveryFailurePageTests.C2758_Reporting_pending_verdict_survives_audit_archival 00:00:00.5694467
Passed DeliveryFailurePageTests.C2769_Stop_during_boot_incident_finds_the_brief_already_relaunched 00:00:00.3624395
Passed DeliveryFailurePageTests.C2769_Always_on_recovers_the_failed_generation_during_an_incident_outage 00:00:00.2890362
Passed DeliveryFailurePageTests.C2769_Slow_incident_repair_starts_after_stranded_delivery 00:00:01.1581625
Passed DeliveryFailurePageTests.C2769_Four_reports_per_sweep_including_unreadable_records(1) 00:00:00.6130484
Passed DeliveryFailurePageTests.C2769_Four_reports_per_sweep_including_unreadable_records(4) 00:00:00.4587429
Passed DeliveryFailurePageTests.C2769_Recovered_blind_matcher_report_keeps_the_refund_and_failure_detail 00:00:03.6069121
Passed DeliveryFailurePageTests.C2769_Four_reports_per_sweep_including_unreadable_records(0) 00:00:00.5783145
CP-1 executed=358 passed=358 failed=0 slot=granted waited=0s. C2742RefundedTypingTests 4, C2742SwallowedEnterTests 4, DeliveryFailurePageTests 34, SessionMessageQueueBootWedgeTests 11, SessionMessageQueueCodexPointerTests 29, SessionMessageQueueDeliveredSpillRecoveryTests 5, SessionMessageQueueDeliveredSpillTests 9, SessionMessageQueueDeliveryVerificationTests 127, SessionMessageQueueInterruptedAttemptTests 25, SessionMessageQueuePhoneHomeDropTests 5, SessionMessageQueueServiceTests 26, SessionMessageQueueSpillTests 7, SessionMessageQueueSupervisionTests 3, SessionMessageQueueUnreadableDialogTests 7, SessionMessageQueueWedgedHeadTests 62
CP-2 executed=36 passed=36 failed=0 slot=granted waited=0s. AppDbContextModelTests 22, ChannelIngressIncidentStoreTests 1, Phase9AuditStoreTests 1, Phase9ExpectationAndPinStoreTests 2, Phase9ExpectationSnapshotStoreTests 2, Phase9ExpectationWatchdogStatusStoreTests 1, Phase9IncidentPageStoreTests 1, Phase9SessionMessageQueueStoreTests 1, Phase9TranscriptBindingIncidentStoreTests 2, ProviderSignInIncidentStoreTests 1, SessionTranscriptSummaryMigrationInvariantTests 2
CP-3 executed=173 passed=173 failed=0 slot=granted waited=0s. AttentionServiceTests 173
CP-4 executed=22 passed=22 failed=0 slot=granted waited=0s. SessionQueueAbandonTests 22
CP-5 executed=13 passed=13 failed=0 slot=granted waited=0s. PhoneHomeOutageMentionTests 8, PhoneHomeTranscriptIncidentTests 5
CP-6 executed=35 passed=35 failed=0 slot=granted waited=0s. ChannelIngressIncidentServiceTests 2, ChannelIngressIncidentTests 2, ChannelInputWithheldIncidentTests 31
CP-7 executed=5 passed=5 failed=0 slot=granted waited=0s. ExpectationDirectiveTests 5
CP-8 executed=34 passed=34 failed=0 slot=granted waited=0s. GrokSignInIncidentTests 1, IncidentPageNotifierTests 9, IncidentPageNotifierUnitTests 4, TranscriptBindingIncidentServiceUnitTests 9, TranscriptBindingIncidentTests 6, TranscriptIncidentReplayGuardTests 5
CP-9 executed=1 passed=1 failed=0 slot=granted waited=0s. TestFixtureCleanupGuardTests 1
```

## 20261227-022454-3874

`.antiphon/checkpoints/20261227-022454-3874/report.json`

```text
os=Debian GNU/Linux 12 (bookworm)
cores=24
loadAvg=20.60 24.86 26.49 31/3630 23351
dotnet=10.0.405
run: 20261227-022454-3874   manifest: /work/worktrees/ws-26-d9/.antiphon/checkpoints/20261227-022454-3874/manifest.resolved.yaml
commit: a20f9bb10f95cf05c37612f5d7817a8ddd25ad1c  branch: feat/card-task-b410d5e0  worktree: /work/worktrees/ws-26-d9  host: Debian GNU/Linux 12 (bookworm) cores=24
source: a20f9bb10f95cf05c37612f5d7817a8ddd25ad1c state=clean buildSource=verified sourceMode=head
CHECKPOINT CP-10 commit=a20f9bb10f95cf05c37612f5d7817a8ddd25ad1c build=ok filter=/*/*.Invariants/*/* executed=362 passed=362 failed=0 skipped=0 trx=/work/worktrees/ws-26-d9/.antiphon/checkpoints/20261227-022454-3874/rows/CP-10/run.trx slot=granted waited=0s dirty=0 source=a20f9bb10f95cf05c37612f5d7817a8ddd25ad1c sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-10 waited=0s executed=271.430s wall=271.442s
PHASES CP-10 slotWait=0s build=223.2890564s startup=16.906767s testsWall=249.8682951s teardown=0.7455554s hostWall=267.5206174s
CHECKPOINT CP-11 commit=a20f9bb10f95cf05c37612f5d7817a8ddd25ad1c build=reused filter=/*/*/(DerivedImpactIndexTests*)|(SlowTestRegistryMergeTests*)|(SlowTestTripwireTests*)|(TestClassificationPolicyTests*)/* executed=78 passed=78 failed=0 skipped=0 trx=/work/worktrees/ws-26-d9/.antiphon/checkpoints/20261227-022454-3874/rows/CP-11/run.trx slot=granted waited=90s dirty=0 source=a20f9bb10f95cf05c37612f5d7817a8ddd25ad1c sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-11 waited=90s executed=215.683s wall=305.884s
PHASES CP-11 slotWait=90s build=0s startup=13.6101669s testsWall=194.1241713s teardown=0.3671496s hostWall=208.1014876s
CHECKPOINT CP-12 commit=a20f9bb10f95cf05c37612f5d7817a8ddd25ad1c build=reused filter=/*/*/(AgentSupervisionTests*)|(AgentTaskMidTurnRefineTests*)|(CodexBootPointerCanaryTests*)|(CodexCliObservationGapTests*)|(GrokRulesCompactionRecoveryTests*)|(GrokRulesReadyOrderingTests*)|(LandRefusalDeliveryWitnessTests*)|(StandingSessionSwitchConcurrencyTests*)/* executed=131 passed=131 failed=0 skipped=0 trx=/work/worktrees/ws-26-d9/.antiphon/checkpoints/20261227-022454-3874/rows/CP-12/run.trx slot=granted waited=0s dirty=0 source=a20f9bb10f95cf05c37612f5d7817a8ddd25ad1c sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-12 waited=0s executed=193.392s wall=193.396s
PHASES CP-12 slotWait=0s build=0s startup=22.0388577s testsWall=152.7100294s teardown=12.3243745s hostWall=187.0732614s
CHECKPOINT CP-13 commit=a20f9bb10f95cf05c37612f5d7817a8ddd25ad1c build=reused filter=/*/*/(AgentTaskDeliveryWatchdogTests*)|(BootWedgeRelaunchParityTests*)|(DelegationDispatchRecoveryBoundaryTests*)/* executed=544 passed=544 failed=0 skipped=0 trx=/work/worktrees/ws-26-d9/.antiphon/checkpoints/20261227-022454-3874/rows/CP-13/run.trx slot=granted waited=0s dirty=0 source=a20f9bb10f95cf05c37612f5d7817a8ddd25ad1c sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-13 waited=0s executed=233.366s wall=233.371s
PHASES CP-13 slotWait=0s build=0s startup=32.9646287s testsWall=174.8747632s teardown=19.9867693s hostWall=227.8261613s
CHECKPOINT CP-14 commit=a20f9bb10f95cf05c37612f5d7817a8ddd25ad1c build=reused filter=/*/*/(C2074IncidentCapIntentTests*)|(ExpectationDebtTests*)|(ExpectationDirectDeliveryTests*)|(ExpectationEpisodeTests*)|(ExpectationEscalationTests*)|(ExpectationHoldReleaseEndpointTests*)|(ExpectationLedgerPolicyTests*)|(ExpectationLedgerTests*)|(ExpectationNoteDebtTests*)|(ExpectationNudgeDeliveryUnitTests*)|(ExpectationObservationAdapterTests*)|(ExpectationOperatorDeliveryUnitTests*)|(ExpectationPipelineTests*)|(ExpectationReceiptTests*)|(ExpectationResponsePostgresTests*)|(ExpectationResponseTests*)|(ExpectationSchedulingTests*)|(ExpectationSnapshotReaderUnitTests*)|(ExpectationSnapshotTests*)|(ExpectationStatusTests*)|(ExpectationWatchdogJobTests*)|(ExpectationWatchdogScenarioTests*)|(ExpectationWatchdogSchedulingUnitTests*)|(ExpectationWatchdogStatusUnitTests*)/* executed=126 passed=126 failed=0 skipped=0 trx=/work/worktrees/ws-26-d9/.antiphon/checkpoints/20261227-022454-3874/rows/CP-14/run.trx slot=granted waited=0s dirty=0 source=a20f9bb10f95cf05c37612f5d7817a8ddd25ad1c sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-14 waited=0s executed=158.100s wall=158.107s
PHASES CP-14 slotWait=0s build=0s startup=24.5698511s testsWall=117.8395296s teardown=9.4443091s hostWall=151.8536892s
BUDGET wall=852.863s execution=852.861s admissionOnly=0.001s
unlisted: none (the tool ran no other build or test command)
wall: 14m12s  sequential-equivalent: 19m22s  builds: 10  max-concurrent-builds: 1  rows: 5 green 0 red 0 skipped
verdict: GREEN exit=0

Run 20261227-022454-3874 at a20f9bb10f95cf05c37612f5d7817a8ddd25ad1c clean and verified
build bin-c2769-10 slot=granted waited=0s
CP-10 executed=362 passed=362 failed=0 slot=granted waited=0s. AreaMapContractTests 6, AwayDigestSendInvariantTests 1, BootStallDocumentationTests 5, BuildOutputNestingTests 18, C0824TransportLimiterTests 10, C1514LandingSplitBudgetTests 5, C1729LayeringGuardTests 13, ChannelOutboundContractTests 2, CheckpointManifestDocumentationTests 10, CodexRootExecContractInvariantTests 2, D2AdvisoryDocumentationTests 7, DerivedImpactIndexInvariantTests 3, EfLambdaClockGuardTests 12, ExpectationWatchdogJobInvariantTests 1, ExpectedDurationSyncTests 7, ExpectedPlatformSkipRosterInvariantTests 10, GitRepositoryProbeBoundaryTests 6, GrokRunnerImageContractTests 26, IncrementalSelectionSoundnessInvariantTests 2, InstructionFileStampInvariantTests 1, JqRunnerImageContractInvariantTests 1, LandDeliveryWaitRoutingTests 4, LandNonCodeSkipInvariantTests 1, LiveLaneExecutableInvariantTests 4, LiveLaneFingerprintInvariantTests 1, LiveLaneGateScanInvariantTests 2, LiveLaneInventoryInvariantTests 3, LiveLaneIsolationInvariantTests 2, MechanicalPcContractTests 11, NativeLinuxPolicyWitnessMutationTests 12, NativeLinuxPolicyWitnessTests 3, NativeWindowsFixtureGateTests 5, OrchestratorBundleOwnershipTests 11, PhoneHomeCompletedCardTransportInvariantTests 1, PlanCheckpointClassSelectionGuardTests 4, PostgresSnapshotInvariantTests 2, PostLandMutationContractTests 30, PostLandRetrospectiveContractTests 4, ProviderEndpointDocumentationTests 3, RcCoverageAdmissionTests 1, RcRosterRepairTests 3, RegisterPostgresSnapshotInvariantTests 1, RetiredTempContainerHostInvariantTests 1, RollingProductionMountInvariantTests 2, RunnerBranchContractDocumentationTests 11, RunnerDefaultGuidanceTests 4, ScopedVerificationInstructionTests 17, ScriptModelSpawnLaneTests 36, SequentialOverrideWordingTests 4, Server2PostgresComposeInvariantTests 11, SessionRunnerAbsenceEvidenceDocumentationTests 1, SiblingInspectionDeadlineWitnessTests 1, StandingBootDocumentationTests 3, TaskPlatformGuidanceTests 5, TestClassificationGuardTests 1, TestDbFixtureLazyInitializationInvariantTests 1, TestLaneCategoryGuardTests 2, VolumeRetirementPublicationInvariantTests 1, WindowsUnitPlatformAdmissionInvariantTests 5
CP-11 executed=78 passed=78 failed=0 slot=granted waited=90s. DerivedImpactIndexTests 26, SlowTestRegistryMergeTests 5, SlowTestTripwireTests 2, TestClassificationPolicyTests 45
CP-12 executed=131 passed=131 failed=0 slot=granted waited=0s. AgentSupervisionTests 10, AgentTaskMidTurnRefineTests 39, CodexBootPointerCanaryTests 1, CodexCliObservationGapTests 10, GrokRulesCompactionRecoveryTests 11, GrokRulesReadyOrderingTests 5, LandRefusalDeliveryWitnessTests 24, StandingSessionSwitchConcurrencyTests 31
CP-13 executed=544 passed=544 failed=0 slot=granted waited=0s. AgentTaskDeliveryWatchdogTests 92, BootWedgeRelaunchParityTests 3, DelegationDispatchRecoveryBoundaryTests 449
CP-14 executed=126 passed=126 failed=0 slot=granted waited=0s. C2074IncidentCapIntentTests 6, ExpectationDebtTests 6, ExpectationDirectDeliveryTests 14, ExpectationEpisodeTests 5, ExpectationEscalationTests 4, ExpectationHoldReleaseEndpointTests 4, ExpectationLedgerPolicyTests 1, ExpectationLedgerTests 3, ExpectationNoteDebtTests 7, ExpectationNudgeDeliveryUnitTests 1, ExpectationObservationAdapterTests 12, ExpectationOperatorDeliveryUnitTests 5, ExpectationPipelineTests 9, ExpectationReceiptTests 6, ExpectationResponsePostgresTests 5, ExpectationResponseTests 6, ExpectationSchedulingTests 2, ExpectationSnapshotReaderUnitTests 3, ExpectationSnapshotTests 7, ExpectationStatusTests 3, ExpectationWatchdogJobTests 9, ExpectationWatchdogScenarioTests 4, ExpectationWatchdogSchedulingUnitTests 2, ExpectationWatchdogStatusUnitTests 2
```
