# CARD-2681 — Intermittent cancellation of Fresh_herdr_arm_sets_ReusePaneOfSessionId_to_the_previous_session in combined runs

**Confirmed test-side timing failure.** Both recorded failures came from the 10-second idle wait after the **first** Start. The wait's timer won the race with completion of the queued launch. Neither run reached the second Start or the pane reuse assertion. There is no evidence of a product defect in pane selection. The particular cause of the slowdown remains unmeasured.

## Recorded failures

CARD-2248 Code task `24d78dda-e2db-4a47-89d1-0b55bbf8a297` used the same verified build at `a8b8f7652cb00ff94992730be84ff156325c8e05` for both runs and the controls. The server transcript for session `4183278c-9b1e-4a69-b01f-e836d1f666b5` supplies the missing stacks. Line numbers within each ToolResult count from one.

| Checkpoint | Passed | Slot wait | Whole method | Transcript evidence on 2026-12-23 UTC |
| --- | ---: | ---: | ---: | --- |
| `Final-Main-20261223-134327-06ae` | 586/589 | 33 s | 70.1567427 s | #88 lines 18–24 at 13:50:37, console stack. #90 confirms TRX failure. |
| `Final-Main-20261223-135736-2dc9` | 587/589 | 0 s | 60.0232869 s | #109 lines 1–6 and 25 at 14:03:44, TRX stack and outcome `Failed`. |
| `Final-Retry-20261223-135100-a397` | 3/3 | 0 s | 6.4094018 s | #104, focused rerun of the first three failures. |

Both stacks report `TaskCanceledException: A task was canceled.` at `AgentSessionLaunchQueue.cs:296` with the first test frame at `AgentControlServiceIntegrationTests.cs:700`. The later frames at 714 and 720 reflect async scope exit. Line 710, the second wait, appears in neither stack. In #109 the separate `TimeoutException` on line 12 belongs to `Standing_start_retries_readiness_failure_during_enrichment`, which has its own TUnit timeout (`tests/Antiphon.Tests/Application/AgentSessionLaunchFailureTests.cs:1945–1947`).

The three separate selections passed 115 + 33 + 441. Transcript #119 lines 83–84 report 589 unique IDs and differences of 0 in both directions against each combined run. The 625 count includes 36 tests in other projects. The other combined failures were a missed lookup assertion and a readiness cleanup timeout on attempt one, and the separate readiness timeout on attempt two. Both combined results remain red.

## Why this cancellation is attributable

Paths below refer to `origin/master` and the assigned base `eaa2fd9feecd1dcdd0bcecc27ec62e414ebf68a1`. The test, fixture, launch queue and control service match the incident commit byte for byte. No applicable fix found. The intervening CARD-2680 change in `server/Application/Services/AgentSessionService.cs:4270–4274` affects workspace admission. This fixture does not register `WorkspaceUseAdmission`, so line 4254 returns before that lookup (`tests/Antiphon.Tests/TestHelpers/AgentControlServiceFixture.cs:47–163`, `tests/Antiphon.Tests.Support/TestHelpers/DelegationTestServices.cs:47–68`).

1. `tests/Antiphon.Tests/Application/AgentControlServiceIntegrationTests.cs:28–30,678–700` has no method or class timeout. It creates two plain fake adapters, starts a new agent Fresh and calls `WaitForIdleAsync(TimeSpan.FromSeconds(10), CancellationToken.None)`. Only after that returns does it read the first ID, mark that session failed, start again and inspect the second adapter (701–714). `server/Application/Services/AgentControlService.cs:814–837` requires a previous ID distinct from the new ID to set pane reuse.
2. Start commits and enqueues (`AgentControlService.cs:853–856,877–891,942–945`). `server/Application/Services/AgentSessionLaunchQueue.cs:55–64,113–129,187–208` tracks a background task. The caller can resume while it is pending. The work includes a session read, adapter start, readiness, persistence and message handling (`AgentSessionService.cs:429–443,585–631,712–725,739–787`). The default fake has no start gate or readiness hold and records the supplied Herdr options (`tests/Antiphon.Tests.Support/Agents/FakeAgentProtocolAdapter.cs:129–134,238–261,617–620`).
3. `AgentSessionLaunchQueue.cs:269–284` selects `TimeProvider.System` and links the budget to the caller's noncancelable token. At 286–314 only unfinished tasks enter the wait. Line 296 awaits `Task.WhenAll(launches).WaitAsync(linked.Token)`. The catch at 298–307 propagates cancellation only when that linked token is canceled. An independently canceled or faulted launch alone would be treated as settled. **The only active cancellation source here is the test's 10-second budget.** It cancels the observer. The worker receives `CancellationToken.None` at 205–207.
4. The class uses `[NotInParallel("AgentControl")]`. Each invocation has a GUID temp root (test file 1903–1904), a new provider, its own singleton launch queue, fake runner and adapter FIFO (fixture 47–57,87–101,115–116,163–174,198–213). A different test's launch cannot enter this queue. The default database is shared (`tests/Antiphon.Tests/TestHelpers/TestDbFixture.cs:10–24,66–70`). The same selection includes other consumers such as `tests/Antiphon.Tests/Application/AttentionServiceTests.cs:45–58,2701` outside that serialization key. Cleanup also awaits database operations after the wait fails (test file 716–720,1906–1926).

## Bounded reproduction on server2

One Debug build at the assigned base succeeded with 2,595 warnings and zero errors. Three separately leased fresh hosts ran only the requested method. **3 passed, 0 failed, 0 skipped.** No combined replay was run under this brief. Each slot was granted immediately. TUnit 1.44.0, .NET 9.0.23, Debian 12 x64.

| Run | TRX duration | First launch span | Second launch span | TUnit HTML span indices, zero based |
| --- | ---: | ---: | ---: | --- |
| solo-1 | 11.2723775 s | 1.1879 s | unrecorded | 174 |
| solo-2 | 7.6936273 s | 0.5622 s | 0.1254 s | 143, 223 |
| solo-3 | 10.1584708 s | 1.7883 s | 0.2526 s | 81, 160 |

Local ignored evidence under `.antiphon/checkpoints/c2681/solo-{1,2,3}/` includes `run.trx:8` and `Antiphon.Tests-linux-net9.0-report.html`. The embedded gzip JSON's `spans` entries named `session.launch-interactive` measure the worker from `AgentSessionLaunchQueue.cs:191`, excluding time waiting to start on the thread pool. They do not measure the exact idle wait. Run 1 reached TUnit's 100 external span limit (`run.trx:42`). Runs 2 and 3 raised only that recording limit to 1,000.

```sh
scripts/antiphon build-slot --label c2681-build -- dotnet build tests/Antiphon.Tests -p:UseAppHost=false --nologo --verbosity quiet
for i in 1 2 3
do
  dir="$PWD/.antiphon/checkpoints/c2681/solo-$i"
  if [ "$i" -gt 1 ]; then export TUNIT_OTEL_MAX_EXTERNAL_SPANS=1000; fi
  ANTIPHON_TEST_PHASE_ROOT="$dir/phases" ANTIPHON_TEST_PHASE_RUN_ID=c2681 \
  ANTIPHON_TEST_PHASE_GROUP_ID=solo ANTIPHON_TEST_PHASE_ATTEMPT="$i" ANTIPHON_TEST_PHASE_SUITE=antiphon \
  scripts/antiphon build-slot --label "c2681-solo-$i" -- dotnet run --no-build --project tests/Antiphon.Tests -p:UseAppHost=false -- \
    --treenode-filter '/*/*/AgentControlServiceIntegrationTests/Fresh_herdr_arm_sets_ReusePaneOfSessionId_to_the_previous_session' \
    --report-trx --report-trx-filename run.trx --results-directory "$dir"
done
```

## Inference and limits

Combined load is the leading explanation. The identical roster passed when separated, other timed tests also failed, and two isolated passes exceeded ten seconds **overall**. Neither slot admission nor whole-method duration measures the interval at line 700. The stored traces establish expiry but cannot distinguish delayed scheduling, database contention, or slow work inside the launch. No conflicting row, competing writer, or eventual fate of the timed-out launches was observed. Attributing the delay would require aligned enqueue, worker, database wait and completion times from a failing combined run. These three isolated samples cannot establish a combined-load p95 (`docs/test-performance-standards.md:61–68`).

## Original checkpoint provenance

Retained under `/work/retained/24d78ddae2db4a4789d10b55bbf8a297/520/.antiphon/checkpoints/`. Each `report.md:4–8` identifies the source and result. The red `report.json:99–106` rows preserve durations with blank stack fields. The raw TRX paths below are historical. The retained sibling `../task-24d78dda.md:26,150,172,184–190,218–223,273,301–305` records the split and failures.

```text
CHECKPOINT Final-Main commit=a8b8f7652cb00ff94992730be84ff156325c8e05 build=reused filter=/*/*/(AgentSessionLaunchFailureTests*)|(AgentControlServiceIntegrationTests*)|(StandingSessionSelectionTests*)|(PolicyRefreshServiceTests*)|(AgentTaskMidTurnRefineTests*)|(AttentionServiceTests*)|(CodexCliObservationGapTests*)|(GrokRulesCompactionRecoveryTests*)|(GrokRulesReadyOrderingTests*)|(LandRefusalDeliveryWitnessTests*)|(StandingSessionSwitchConcurrencyTests*)|(C1729LayeringGuardTests*)|(TestLaneCategoryGuardTests*)|(TestClassificationPolicyTests*)|(TestClassificationGuardTests*)|(SlowTestRegistryMergeTests*)|(SlowTestTripwireTests*)|(NativeLinuxPolicyWitnessTests*)|(MechanicalPcContractTests*)|(TaskPlatformGuidanceTests*)/* executed=589 passed=586 failed=3 skipped=0 trx=/work/worktrees/ws-06-d14/.antiphon/checkpoints/Final-Main-20261223-134327-06ae/run.trx slot=granted waited=33s dirty=0 source=a8b8f7652cb00ff94992730be84ff156325c8e05 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT Final-Main commit=a8b8f7652cb00ff94992730be84ff156325c8e05 build=reused filter=/*/*/(AgentSessionLaunchFailureTests*)|(AgentControlServiceIntegrationTests*)|(StandingSessionSelectionTests*)|(PolicyRefreshServiceTests*)|(AgentTaskMidTurnRefineTests*)|(AttentionServiceTests*)|(CodexCliObservationGapTests*)|(GrokRulesCompactionRecoveryTests*)|(GrokRulesReadyOrderingTests*)|(LandRefusalDeliveryWitnessTests*)|(StandingSessionSwitchConcurrencyTests*)|(C1729LayeringGuardTests*)|(TestLaneCategoryGuardTests*)|(TestClassificationPolicyTests*)|(TestClassificationGuardTests*)|(SlowTestRegistryMergeTests*)|(SlowTestTripwireTests*)|(NativeLinuxPolicyWitnessTests*)|(MechanicalPcContractTests*)|(TaskPlatformGuidanceTests*)/* executed=589 passed=587 failed=2 skipped=0 trx=/work/worktrees/ws-06-d14/.antiphon/checkpoints/Final-Main-20261223-135736-2dc9/run.trx slot=granted waited=0s dirty=0 source=a8b8f7652cb00ff94992730be84ff156325c8e05 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT Final-Retry commit=a8b8f7652cb00ff94992730be84ff156325c8e05 build=reused filter=/*/*/(AgentControlServiceIntegrationTests*)|(AgentSessionLaunchFailureTests*)/(Fresh_herdr_arm_sets_ReusePaneOfSessionId_to_the_previous_session*)|(Unavailable_readiness_enrichment_preserves_failure*)|(Uncooperative_readiness_lookup_does_not_delay_failed_resume_cleanup*) executed=3 passed=3 failed=0 skipped=0 trx=/work/worktrees/ws-06-d14/.antiphon/checkpoints/Final-Retry-20261223-135100-a397/run.trx slot=granted waited=0s dirty=0 source=a8b8f7652cb00ff94992730be84ff156325c8e05 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT Final-Control commit=a8b8f7652cb00ff94992730be84ff156325c8e05 build=reused filter=/*/*/AgentControlServiceIntegrationTests/* executed=33 passed=33 failed=0 skipped=0 trx=/work/worktrees/ws-06-d14/.antiphon/checkpoints/Final-Control-20261223-140548-20ef/run.trx slot=granted waited=0s dirty=0 source=a8b8f7652cb00ff94992730be84ff156325c8e05 sourceState=clean buildSource=verified sourceMode=head
```
