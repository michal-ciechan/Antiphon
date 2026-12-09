# RC 25 pre-cut gate

PIN-NOT-READY npm-lint, 5 invariant failures, PlanCheckpointClassSelectionGuardTests, C2082-reader-namespace

Tested pin `26bce61cfef769317567bb934eb43b723a2e9466` on native Linux. The comparison base is the deployed rc24 commit `2657344218a2402456c7b37f0eb5fea6742b76a1`. The range contains 154 commits covering reviewer workflow and evals, asks and delivery channels, credential setup, review persistence refactoring, host metrics and recovery, the watched-source fixture repair, and CARD-2368 checkpoint/Git project/land-graph changes.

| Gate | Result |
|---|---|
| A, client and solution | `npm-ci` exit 0, `npm-build` exit 0, `npm-lint` exit 1, `solution` exit 0. Solution 3040 warnings, 0 errors. |
| B, invariant prefix | 17 chunks. 637 planned, 637 executed, 632 passed, 5 failed, 0 skipped. |
| C, checkpoint rows | 13 rows. 11 green. 314 executed, 311 passed, 3 failed, 0 skipped. Read-only land graph exit 0. |

The fresh shared CRLF clone used `core.autocrlf=true` and Git’s tracked EOL overrides. `AGENTS.md` measured 24,129 bytes against the 24,576-byte limit. The solution build produced both invariant test assemblies and the renamed project’s `Antiphon.Server.Git.dll`. The RC planner used the Windows RC profile, fresh Linux discovery from the CRLF checkout, and the checked-in policy and cost table. Each chunk ran with the production filter and a fresh TRX and diagnostic. Its observed UID roster matched its planned roster.

## A. Client lint failure

`activityText` was introduced by `783f3ec1e4752d7a45b1ce6ba19e727ec6fc6296`.

```text
BUILD SLOT granted lease=0e530a65-e4df-4492-a936-83150f186012 waited=0s maxcpucount=6
BUILD SLOT warning: maxcpucount=6 is not applied to npm: a dotnet build inside it runs at the default node count unless it passes -maxcpucount:$ANTIPHON_BUILD_SLOT_MAXCPUCOUNT; lease each build separately, never one lease around a loop

> client@0.0.0 lint
> eslint . --max-warnings 0


/work/worktrees/ws-05/.antiphon/rc25-gate-6e5fd2f8/crlf/client/src/features/review/run/workflow/NodeSidePanel.tsx
  63:17  error  Fast refresh only works when a file only exports components. Use a new file to share constants or functions between components  react-refresh/only-export-components

✖ 1 problem (1 error, 0 warnings)

BUILD SLOT released lease=0e530a65-e4df-4492-a936-83150f186012 held=82s
```

## B. Invariants

| Suite | Chunk | Planned | Executed | Passed | Failed | Skipped | Exit |
|---|---|---:|---:|---:|---:|---:|---:|
| antiphon | invariant-invariant-all-group-1 | 266 | 266 | 262 | 4 | 0 | 2 |
| antiphon | invariant-invariant-all-group-2 | 44 | 44 | 43 | 1 | 0 | 2 |
| antiphon | invariant-invariant-all-group-3 | 4 | 4 | 4 | 0 | 0 | 0 |
| antiphon | invariant-invariant-all-profile-47 | 1 | 1 | 1 | 0 | 0 | 0 |
| antiphon | invariant-invariant-all-profile-48 | 5 | 5 | 5 | 0 | 0 | 0 |
| antiphon | invariant-invariant-all-profile-49 | 6 | 6 | 6 | 0 | 0 | 0 |
| antiphon | invariant-invariant-all-profile-50 | 13 | 13 | 13 | 0 | 0 | 0 |
| antiphon | invariant-invariant-all-profile-51 | 3 | 3 | 3 | 0 | 0 | 0 |
| antiphon | invariant-invariant-all-profile-52 | 1 | 1 | 1 | 0 | 0 | 0 |
| antiphon | invariant-invariant-all-profile-53 | 1 | 1 | 1 | 0 | 0 | 0 |
| antiphon | invariant-invariant-all-profile-54 | 1 | 1 | 1 | 0 | 0 | 0 |
| antiphon | invariant-invariant-all-profile-55 | 1 | 1 | 1 | 0 | 0 | 0 |
| antiphon | invariant-invariant-all-profile-56 | 1 | 1 | 1 | 0 | 0 | 0 |
| antiphon | invariant-invariant-all-profile-57 | 1 | 1 | 1 | 0 | 0 | 0 |
| invariants | invariant-invariant-all-group-1 | 234 | 234 | 234 | 0 | 0 | 0 |
| invariants | invariant-invariant-all-group-2 | 41 | 41 | 41 | 0 | 0 | 0 |
| invariants | invariant-invariant-all-group-3 | 14 | 14 | 14 | 0 | 0 | 0 |

The exact failing methods each ran once on the LF checkout of the same SHA. The five LF tests each failed with the same TRX assertion text as the CRLF counterpart. All five are general failures.

| Method | LF executed | LF failed | LF outcome | Identical assertion |
|---|---:|---:|---|---|
| EveryLiveGateHasDisposition | 1 | 1 | Failed | True |
| ExplicitGatesAreNeverFullRequired | 1 | 1 | Failed | True |
| Plan_checkpoint_rows_select_declared_test_classes_or_are_retired | 1 | 1 | Failed | True |
| C2082_Repository_readers_belong_to_the_invariant_namespace | 1 | 1 | Failed | True |
| CommittedCatalogIsWhatTheScannerWrites | 1 | 1 | Failed | True |

### antiphon/invariant-invariant-all-group-1

```text
failed EveryLiveGateHasDisposition (22s 471ms)
  TUnit.Engine.Exceptions.TestFailedException: [Test Failure] ShouldAssertException: failures
      should be empty but had
  1
      item and was
  ["C1545 V-3/valid unmappedGateCount == 0"]

  Additional Info:
      C1545 V-3/valid unmappedGateCount == 0
    at Antiphon.Tests.Invariants.LiveLaneInventoryInvariantTests.EveryLiveGateHasDisposition() in /work/worktrees/ws-05/.antiphon/rc25-gate-6e5fd2f8/crlf/tests/Antiphon.Tests/Invariants/LiveLaneInventoryInvariantTests.cs:27
    at System.RuntimeMethodHandle.InvokeMethod(Object target, Void** arguments, Signature sig, Boolean isConstructor)
    at System.Reflection.MethodBaseInvoker.InvokeWithNoArgs(Object obj, BindingFlags invokeAttr)
    --- End of stack trace from previous location ---
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
       --- TUnit internals omitted (run with --detailed-stacktrace for full trace) ---
failed ExplicitGatesAreNeverFullRequired (22s 600ms)
  TUnit.Engine.Exceptions.TestFailedException: [Test Failure] ShouldAssertException: required
      should be empty but had
  6
      items and was
  ["Antiphon.Tests|Antiphon.Tests.Infrastructure|C2368CheckpointSlotLayoutTests|C2368_CheckpointOutputReleasesAndReusesSlot|", "Antiphon.Tests|Antiphon.Tests.Infrastructure|C2368CheckpointSlotLayoutTests|C2368_FallbackProjectPathReleasesAndReusesSlot|", "Antiphon.Tests|Antiphon.Tests.Infrastructure|C2368CheckpointSlotLayoutTests|C2368_ReferenceFolderIsOnLinuxCommandLine|", "Antiphon.Tests|Antiphon.Tests.Infrastructure|C2368CheckpointSlotLayoutTests|C2368_GlobalReferenceFolderReachesSdk|", "Antiphon.Tests|Antiphon.Tests.Infrastructure|C2368CheckpointSlotLayoutTests|C2368_FallbackArtifactsPathIsSafe|", "Antiphon.Tests|Antiphon.Tests.Infrastructure|C2368CheckpointSlotLayoutTests|C2368_WarmProjectPathIsSafe|"]

  Additional Info:
      Antiphon.Tests|Antiphon.Tests.Infrastructure|C2368CheckpointSlotLayoutTests|C2368_CheckpointOutputReleasesAndReusesSlot|
  Antiphon.Tests|Antiphon.Tests.Infrastructure|C2368CheckpointSlotLayoutTests|C2368_FallbackProjectPathReleasesAndReusesSlot|
  Antiphon.Tests|Antiphon.Tests.Infrastructure|C2368CheckpointSlotLayoutTests|C2368_ReferenceFolderIsOnLinuxCommandLine|
  Antiphon.Tests|Antiphon.Tests.Infrastructure|C2368CheckpointSlotLayoutTests|C2368_GlobalReferenceFolderReachesSdk|
  Antiphon.Tests|Antiphon.Tests.Infrastructure|C2368CheckpointSlotLayoutTests|C2368_FallbackArtifactsPathIsSafe|
  Antiphon.Tests|Antiphon.Tests.Infrastructure|C2368CheckpointSlotLayoutTests|C2368_WarmProjectPathIsSafe|
    at Antiphon.Tests.Invariants.LiveLaneInventoryInvariantTests.ExplicitGatesAreNeverFullRequired() in /work/worktrees/ws-05/.antiphon/rc25-gate-6e5fd2f8/crlf/tests/Antiphon.Tests/Invariants/LiveLaneInventoryInvariantTests.cs:45
    at System.RuntimeMethodHandle.InvokeMethod(Object target, Void** arguments, Signature sig, Boolean isConstructor)
    at System.Reflection.MethodBaseInvoker.InvokeWithNoArgs(Object obj, BindingFlags invokeAttr)
    --- End of stack trace from previous location ---
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
       --- TUnit internals omitted (run with --detailed-stacktrace for full trace) ---
failed Plan_checkpoint_rows_select_declared_test_classes_or_are_retired (24s 160ms)
  TUnit.Engine.Exceptions.TestFailedException: [Test Failure] ShouldAssertException: audit.Unresolved
      should be empty but had
  1
      item and was
  ["docs/superpowers/plans/2026-11-30-gh-56-rescope-on-gh-62.md CP-6 ReviewRunOpenIdentityMigrationTests* (namespace *)"]

  Additional Info:
      plan checkpoint rows select classes that are not declared under tests/. Repair the row's filter, or list the row in tests/checkpoint-retired-selections.json (plan path -> CP id -> operand) when the row is historical:
  docs/superpowers/plans/2026-11-30-gh-56-rescope-on-gh-62.md CP-6 ReviewRunOpenIdentityMigrationTests* (namespace *)
    at Antiphon.Tests.Invariants.PlanCheckpointClassSelectionGuardTests.Plan_checkpoint_rows_select_declared_test_classes_or_are_retired() in /work/worktrees/ws-05/.antiphon/rc25-gate-6e5fd2f8/crlf/tests/Antiphon.Tests/Invariants/PlanCheckpointClassSelectionGuardTests.cs:231
    at System.RuntimeMethodHandle.InvokeMethod(Object target, Void** arguments, Signature sig, Boolean isConstructor)
    at System.Reflection.MethodBaseInvoker.InvokeWithNoArgs(Object obj, BindingFlags invokeAttr)
    --- End of stack trace from previous location ---
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
       --- TUnit internals omitted (run with --detailed-stacktrace for full trace) ---
  Standard output
    plans=940 rows=7247 checked=13930 retired=694 skipped=135 unresolved=1 unusedRetirements=0

failed C2082_Repository_readers_belong_to_the_invariant_namespace (28s 552ms)
  TUnit.Engine.Exceptions.TestFailedException: [Test Failure] ShouldAssertException: classAudit.Unresolved
      should be empty but had
  1
      item and was
  ["docs/superpowers/plans/2026-11-30-gh-56-rescope-on-gh-62.md CP-6 ReviewRunOpenIdentityMigrationTests* (namespace *)"]

  Additional Info:
      docs/superpowers/plans/2026-11-30-gh-56-rescope-on-gh-62.md CP-6 ReviewRunOpenIdentityMigrationTests* (namespace *)
    at Antiphon.Tests.Invariants.PlanCheckpointClassSelectionGuardTests.C2082_Repository_readers_belong_to_the_invariant_namespace() in /work/worktrees/ws-05/.antiphon/rc25-gate-6e5fd2f8/crlf/tests/Antiphon.Tests/Invariants/PlanCheckpointClassSelectionGuardTests.cs:106
    at System.RuntimeMethodHandle.InvokeMethod(Object target, Void** arguments, Signature sig, Boolean isConstructor)
    at System.Reflection.MethodBaseInvoker.InvokeWithNoArgs(Object obj, BindingFlags invokeAttr)
    --- End of stack trace from previous location ---
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
       --- TUnit internals omitted (run with --detailed-stacktrace for full trace) ---
HTML test report written to: /work/worktrees/ws-05/.antiphon/rc25-gate-6e5fd2f8/antiphon-invariant-invariant-all-group-1/Antiphon.Tests-linux-net9.0-report.html

  In process file artifacts produced:
    - /work/worktrees/ws-05/.antiphon/rc25-gate-6e5fd2f8/antiphon-invariant-invariant-all-group-1/Antiphon.Tests-linux-net9.0-report.html
    - /work/worktrees/ws-05/.antiphon/rc25-gate-6e5fd2f8/antiphon-invariant-invariant-all-group-1/result.trx
```

### antiphon/invariant-invariant-all-group-2

```text
failed CommittedCatalogIsWhatTheScannerWrites (17s 461ms)
  TUnit.Engine.Exceptions.TestFailedException: [Test Failure] ShouldAssertException: first
      should be
  -1
      but was
  2930

  Additional Info:
      tests/live-lanes.json is stale from line 2931: committed '      "namespace": "Antiphon.Tests.Invariants",', scanner '      "namespace": "Antiphon.Tests.Infrastructure",'; run scripts/antiphon live-lane-scan-gates and commit the result
    at Antiphon.Tests.Invariants.LiveLaneGateScanInvariantTests.CommittedCatalogIsWhatTheScannerWrites() in /work/worktrees/ws-05/.antiphon/rc25-gate-6e5fd2f8/crlf/tests/Antiphon.Tests/Invariants/LiveLaneGateScanInvariantTests.cs:76
    at System.RuntimeMethodHandle.InvokeMethod(Object target, Void** arguments, Signature sig, Boolean isConstructor)
    at System.Reflection.MethodBaseInvoker.InvokeWithNoArgs(Object obj, BindingFlags invokeAttr)
    --- End of stack trace from previous location ---
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
       --- TUnit internals omitted (run with --detailed-stacktrace for full trace) ---
HTML test report written to: /work/worktrees/ws-05/.antiphon/rc25-gate-6e5fd2f8/antiphon-invariant-invariant-all-group-2/Antiphon.Tests-linux-net9.0-report.html

  In process file artifacts produced:
    - /work/worktrees/ws-05/.antiphon/rc25-gate-6e5fd2f8/antiphon-invariant-invariant-all-group-2/Antiphon.Tests-linux-net9.0-report.html
    - /work/worktrees/ws-05/.antiphon/rc25-gate-6e5fd2f8/antiphon-invariant-invariant-all-group-2/result.trx
```

## C. Checkpoint rows and land graph

C02 passed all 160 review API cases, including `A_moved_source_is_accepted_or_rejected_and_the_decisions_are_kept`, the rc24 failure. C03 passed both watcher cases. The six CARD-2368 layout cases, the 10 evaluation cases, the full 22-case slot-reset roster, and the 35 checkpoint-tool cases passed. C11 and C12 reproduced the stale CP-6 filter for `ReviewRunOpenIdentityMigrationTests`. Commit `6854a907ecf69f0bca12a5529d887fae963a24a6` removed the class. The full `land-graph-audit --check` ran both evaluator passes on the CRLF checkout, printed `approved`, and wrote no approval records.

Checkpoint rows ran in the assigned LF worktree at the pinned SHA. Each project used a fresh isolated checkpoint build output, with verified same-build replay across rows for Antiphon.Tests. Each row had a fresh results directory.

| Row | Executed | Passed | Failed | Skipped | Exit | Reason |
|---|---:|---:|---:|---:|---:|---|
| C11-PlanCheckpointClassSelectionGuardTests | 6 | 4 | 2 | 0 | 1 |  |
| C12-C2082-reader-namespace | 1 | 0 | 1 | 0 | 1 |  |
| C01-C2368CheckpointSlotLayoutTests | 6 | 6 | 0 | 0 | 0 |  |
| C02-ReviewEndToEndApiTests | 160 | 160 | 0 | 0 | 0 |  |
| C03-ReviewSourceWatcherTests | 2 | 2 | 0 | 0 | 0 |  |
| C04-LandGraphEvaluationTests | 10 | 10 | 0 | 0 | 0 |  |
| C05-C0824WorkspaceSlotResetTests | 22 | 22 | 0 | 0 | 0 |  |
| C06-ServerGitAssemblyTests | 3 | 3 | 0 | 0 | 0 |  |
| C07-ImpactedClassesSelectorTests | 57 | 57 | 0 | 0 | 0 |  |
| C08-TestLaneCategoryGuardTests | 2 | 2 | 0 | 0 | 0 |  |
| C09-TestFixtureCleanupGuardTests | 1 | 1 | 0 | 0 | 0 |  |
| C10-ReleaseGatePlatformTests | 9 | 9 | 0 | 0 | 0 |  |
| C13-RowVerbTests | 35 | 35 | 0 | 0 | 0 |  |

### C11-PlanCheckpointClassSelectionGuardTests

```text
failed Plan_checkpoint_rows_select_declared_test_classes_or_are_retired (12s 822ms)
  TUnit.Engine.Exceptions.TestFailedException: [Test Failure] ShouldAssertException: audit.Unresolved
      should be empty but had
  1
      item and was
  ["docs/superpowers/plans/2026-11-30-gh-56-rescope-on-gh-62.md CP-6 ReviewRunOpenIdentityMigrationTests* (namespace *)"]

  Additional Info:
      plan checkpoint rows select classes that are not declared under tests/. Repair the row's filter, or list the row in tests/checkpoint-retired-selections.json (plan path -> CP id -> operand) when the row is historical:
  docs/superpowers/plans/2026-11-30-gh-56-rescope-on-gh-62.md CP-6 ReviewRunOpenIdentityMigrationTests* (namespace *)
    at Antiphon.Tests.Invariants.PlanCheckpointClassSelectionGuardTests.Plan_checkpoint_rows_select_declared_test_classes_or_are_retired() in /work/worktrees/ws-05/tests/Antiphon.Tests/Invariants/PlanCheckpointClassSelectionGuardTests.cs:231
    at System.RuntimeMethodHandle.InvokeMethod(Object target, Void** arguments, Signature sig, Boolean isConstructor)
    at System.Reflection.MethodBaseInvoker.InvokeWithNoArgs(Object obj, BindingFlags invokeAttr)
    --- End of stack trace from previous location ---
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
       --- TUnit internals omitted (run with --detailed-stacktrace for full trace) ---
  Standard output
    ANTIPHON_TEST_PHASE_ID Antiphon.Tests.Invariants.PlanCheckpointClassSelectionGuardTests.1.1.Plan_checkpoint_rows_select_declared_test_classes_or_are_retired.1.1.0
    plans=940 rows=7247 checked=13930 retired=694 skipped=135 unresolved=1 unusedRetirements=0

failed C2082_Repository_readers_belong_to_the_invariant_namespace (35s 263ms)
  TUnit.Engine.Exceptions.TestFailedException: [Test Failure] ShouldAssertException: classAudit.Unresolved
      should be empty but had
  1
      item and was
  ["docs/superpowers/plans/2026-11-30-gh-56-rescope-on-gh-62.md CP-6 ReviewRunOpenIdentityMigrationTests* (namespace *)"]

  Additional Info:
      docs/superpowers/plans/2026-11-30-gh-56-rescope-on-gh-62.md CP-6 ReviewRunOpenIdentityMigrationTests* (namespace *)
    at Antiphon.Tests.Invariants.PlanCheckpointClassSelectionGuardTests.C2082_Repository_readers_belong_to_the_invariant_namespace() in /work/worktrees/ws-05/tests/Antiphon.Tests/Invariants/PlanCheckpointClassSelectionGuardTests.cs:106
    at System.RuntimeMethodHandle.InvokeMethod(Object target, Void** arguments, Signature sig, Boolean isConstructor)
    at System.Reflection.MethodBaseInvoker.InvokeWithNoArgs(Object obj, BindingFlags invokeAttr)
    --- End of stack trace from previous location ---
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
       --- TUnit internals omitted (run with --detailed-stacktrace for full trace) ---
  Standard output
    ANTIPHON_TEST_PHASE_ID Antiphon.Tests.Invariants.PlanCheckpointClassSelectionGuardTests.1.1.C2082_Repository_readers_belong_to_the_invariant_namespace.1.1.0

HTML test report written to: /work/worktrees/ws-05/.antiphon/rc25-gate-6e5fd2f8/checkpoints/C11-PlanCheckpointClassSelectionGuardTests-20261209-000024-81b8/Antiphon.Tests-linux-net9.0-report.html

  In process file artifacts produced:
    - /work/worktrees/ws-05/.antiphon/rc25-gate-6e5fd2f8/checkpoints/C11-PlanCheckpointClassSelectionGuardTests-20261209-000024-81b8/Antiphon.Tests-linux-net9.0-report.html
    - /work/worktrees/ws-05/.antiphon/rc25-gate-6e5fd2f8/checkpoints/C11-PlanCheckpointClassSelectionGuardTests-20261209-000024-81b8/run.trx
```

```text
FAILED Antiphon.Tests.Invariants.PlanCheckpointClassSelectionGuardTests.Plan_checkpoint_rows_select_declared_test_classes_or_are_retired
FAILED Antiphon.Tests.Invariants.PlanCheckpointClassSelectionGuardTests.C2082_Repository_readers_belong_to_the_invariant_namespace
CHECKPOINT C11-PlanCheckpointClassSelectionGuardTests EXIT CODE: 1
```

### C12-C2082-reader-namespace

```text
failed C2082_Repository_readers_belong_to_the_invariant_namespace (30s 891ms)
  TUnit.Engine.Exceptions.TestFailedException: [Test Failure] ShouldAssertException: classAudit.Unresolved
      should be empty but had
  1
      item and was
  ["docs/superpowers/plans/2026-11-30-gh-56-rescope-on-gh-62.md CP-6 ReviewRunOpenIdentityMigrationTests* (namespace *)"]

  Additional Info:
      docs/superpowers/plans/2026-11-30-gh-56-rescope-on-gh-62.md CP-6 ReviewRunOpenIdentityMigrationTests* (namespace *)
    at Antiphon.Tests.Invariants.PlanCheckpointClassSelectionGuardTests.C2082_Repository_readers_belong_to_the_invariant_namespace() in /work/worktrees/ws-05/tests/Antiphon.Tests/Invariants/PlanCheckpointClassSelectionGuardTests.cs:106
    at System.RuntimeMethodHandle.InvokeMethod(Object target, Void** arguments, Signature sig, Boolean isConstructor)
    at System.Reflection.MethodBaseInvoker.InvokeWithNoArgs(Object obj, BindingFlags invokeAttr)
    --- End of stack trace from previous location ---
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
       --- TUnit internals omitted (run with --detailed-stacktrace for full trace) ---
  Standard output
    [CARD-0204] SessionRunner__BaseUrl=http://127.0.0.1:1, Delegation__CheckInterpreterEnabled=false, Delegation__DiagnoseEnabled=false and Delegation__OutputDistillerEnabled=false for every Program boot in this assembly (inherited SessionRunner__BaseUrl='<unset>') - test hosts never launch on the production session-runner.
    [CARD-0298] Hangfire__ServerEnabled=false for every Program boot in this assembly - test hosts never start a Hangfire worker (no WMI census, no production-runner list).
    [CARD-1222] ZombieCensus__Enabled=false for every Program boot in this assembly - ZombieCensus:Enabled true off Windows fails startup validation.
    [CARD-0045] cleared inherited ANTIPHON_PTY_BACKEND='inbox' — pty tests declare their backend; the suite means the same thing whoever launched it.
    ANTIPHON_TEST_PHASE_ID Antiphon.Tests.Invariants.PlanCheckpointClassSelectionGuardTests.1.1.C2082_Repository_readers_belong_to_the_invariant_namespace.1.1.0

HTML test report written to: /work/worktrees/ws-05/.antiphon/rc25-gate-6e5fd2f8/checkpoints/C12-C2082-reader-namespace-20261209-000159-1049/Antiphon.Tests-linux-net9.0-report.html

  In process file artifacts produced:
    - /work/worktrees/ws-05/.antiphon/rc25-gate-6e5fd2f8/checkpoints/C12-C2082-reader-namespace-20261209-000159-1049/Antiphon.Tests-linux-net9.0-report.html
    - /work/worktrees/ws-05/.antiphon/rc25-gate-6e5fd2f8/checkpoints/C12-C2082-reader-namespace-20261209-000159-1049/run.trx
```

```text
FAILED Antiphon.Tests.Invariants.PlanCheckpointClassSelectionGuardTests.C2082_Repository_readers_belong_to_the_invariant_namespace
CHECKPOINT C12-C2082-reader-namespace EXIT CODE: 1
```

### Land graph output

```text
BUILD SLOT granted lease=0e44b95d-a75d-4d9e-b552-bdfd664b4e93 waited=0s maxcpucount=6
BUILD SLOT warning: maxcpucount=6 is not applied to antiphon: a dotnet build inside it runs at the default node count unless it passes -maxcpucount:$ANTIPHON_BUILD_SLOT_MAXCPUCOUNT; lease each build separately, never one lease around a loop
digest=892D706E4088B73F35EC2FF6466E3C60E25BE7EAD81F9FFFBEED0E5C98090CDC count=123
member-configuration: src/Antiphon.Agents.Pty.Codex/Antiphon.Agents.Pty.Codex.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.Agents.Pty/Antiphon.Agents.Pty.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.GitInProcess/Antiphon.GitInProcess.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.Messaging.Client/Antiphon.Messaging.Client.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.Messaging.Gateway/Antiphon.Messaging.Gateway.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.Messaging.Slack/Antiphon.Messaging.Slack.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.Messaging.Telegram/Antiphon.Messaging.Telegram.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.Messaging/Antiphon.Messaging.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.Observability/Antiphon.Observability.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.Postgres/Antiphon.Postgres.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.PtyHost.Client/Antiphon.PtyHost.Client.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.PtyHost/Antiphon.PtyHost.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.Resilience/Antiphon.Resilience.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.Review.Artifacts.Postgres/Antiphon.Review.Artifacts.Postgres.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.Review.Artifacts.S3/Antiphon.Review.Artifacts.S3.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.Review.Events.MessagePack/Antiphon.Review.Events.MessagePack.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.Review.Extensions.Mcp/Antiphon.Review.Extensions.Mcp.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.Review.Extensions.Scripts/Antiphon.Review.Extensions.Scripts.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.Review.Splitters.TreeSitter/Antiphon.Review.Splitters.TreeSitter.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.Server.Codex/Antiphon.Server.Codex.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.Server.Core/Antiphon.Server.Core.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.Server.GitOperations/Antiphon.Server.GitOperations.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.Server.Herdr/Antiphon.Server.Herdr.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.Server.Integrations/Antiphon.Server.Integrations.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.Server.Persistence/Antiphon.Server.Persistence.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.Server.Runners/Antiphon.Server.Runners.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.SessionRunner.Abstractions/Antiphon.SessionRunner.Abstractions.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.SessionRunner.Codex/Antiphon.SessionRunner.Codex.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.SessionRunner.Contracts/Antiphon.SessionRunner.Contracts.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.SessionRunner.Herdr/Antiphon.SessionRunner.Herdr.csproj configuration=Debug platform=AnyCPU
not-built: docs/investigations/evidence/card-0462/Reproduce.csproj
not-built: scripts/fixtures/nightly/c1375-probe/Probe.csproj
not-built: scripts/fixtures/nightly/c487-probe/Probe.csproj
not-built: tools/Antiphon.NativeLinuxMigrationAudit/Antiphon.NativeLinuxMigrationAudit.csproj
canary=/work/worktrees/ws-05/.antiphon/rc25-gate-6e5fd2f8/antiphon-landgraph-canary-81eeb831cde54cd2a8ba8ef71a7ae05d
phase=pass2
approved
BUILD SLOT released lease=0e44b95d-a75d-4d9e-b552-bdfd664b4e93 held=36s
```

### Checkpoint receipts

```text
CHECKPOINT C01-C2368CheckpointSlotLayoutTests commit=26bce61cfef769317567bb934eb43b723a2e9466 build=ok filter=/*/Antiphon.Tests.Infrastructure/C2368CheckpointSlotLayoutTests/* executed=6 passed=6 failed=0 skipped=0 trx=/work/worktrees/ws-05/.antiphon/rc25-gate-6e5fd2f8/checkpoints/C01-C2368CheckpointSlotLayoutTests-20261208-233542-3b38/run.trx slot=granted waited=0s dirty=0 source=26bce61cfef769317567bb934eb43b723a2e9466 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT C02-ReviewEndToEndApiTests commit=26bce61cfef769317567bb934eb43b723a2e9466 build=reused filter=/*/Antiphon.Tests.Review/ReviewEndToEndApiTests/* executed=160 passed=160 failed=0 skipped=0 trx=/work/worktrees/ws-05/.antiphon/rc25-gate-6e5fd2f8/checkpoints/C02-ReviewEndToEndApiTests-20261208-234634-9a9a/run.trx slot=granted waited=0s dirty=0 source=26bce61cfef769317567bb934eb43b723a2e9466 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT C03-ReviewSourceWatcherTests commit=26bce61cfef769317567bb934eb43b723a2e9466 build=reused filter=/*/Antiphon.Tests.Review/ReviewSourceWatcherTests/* executed=2 passed=2 failed=0 skipped=0 trx=/work/worktrees/ws-05/.antiphon/rc25-gate-6e5fd2f8/checkpoints/C03-ReviewSourceWatcherTests-20261208-235033-fabe/run.trx slot=granted waited=0s dirty=0 source=26bce61cfef769317567bb934eb43b723a2e9466 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT C04-LandGraphEvaluationTests commit=26bce61cfef769317567bb934eb43b723a2e9466 build=reused filter=/*/Antiphon.Tests.Application/LandGraphEvaluationTests/C2368_* executed=10 passed=10 failed=0 skipped=0 trx=/work/worktrees/ws-05/.antiphon/rc25-gate-6e5fd2f8/checkpoints/C04-LandGraphEvaluationTests-20261208-235143-10e9/run.trx slot=granted waited=0s dirty=0 source=26bce61cfef769317567bb934eb43b723a2e9466 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT C05-C0824WorkspaceSlotResetTests commit=26bce61cfef769317567bb934eb43b723a2e9466 build=ok filter=/*/Antiphon.SessionRunner.Tests/C0824WorkspaceSlotResetTests/* executed=22 passed=22 failed=0 skipped=0 trx=/work/worktrees/ws-05/.antiphon/rc25-gate-6e5fd2f8/checkpoints/C05-C0824WorkspaceSlotResetTests-20261208-235229-389a/run.trx slot=granted waited=0s dirty=0 source=26bce61cfef769317567bb934eb43b723a2e9466 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT C06-ServerGitAssemblyTests commit=26bce61cfef769317567bb934eb43b723a2e9466 build=ok filter=/*/Antiphon.Tests.Infrastructure.Invariants/ServerGitAssemblyTests/* executed=3 passed=3 failed=0 skipped=0 trx=/work/worktrees/ws-05/.antiphon/rc25-gate-6e5fd2f8/checkpoints/C06-ServerGitAssemblyTests-20261208-235355-c801/run.trx slot=granted waited=0s dirty=0 source=26bce61cfef769317567bb934eb43b723a2e9466 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT C07-ImpactedClassesSelectorTests commit=26bce61cfef769317567bb934eb43b723a2e9466 build=reused filter=/*/Antiphon.Tests.Scripts/ImpactedClassesSelectorTests/* executed=57 passed=57 failed=0 skipped=0 trx=/work/worktrees/ws-05/.antiphon/rc25-gate-6e5fd2f8/checkpoints/C07-ImpactedClassesSelectorTests-20261208-235457-0835/run.trx slot=granted waited=0s dirty=0 source=26bce61cfef769317567bb934eb43b723a2e9466 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT C08-TestLaneCategoryGuardTests commit=26bce61cfef769317567bb934eb43b723a2e9466 build=reused filter=/*/Antiphon.Tests.Invariants/TestLaneCategoryGuardTests/* executed=2 passed=2 failed=0 skipped=0 trx=/work/worktrees/ws-05/.antiphon/rc25-gate-6e5fd2f8/checkpoints/C08-TestLaneCategoryGuardTests-20261208-235655-1530/run.trx slot=granted waited=0s dirty=0 source=26bce61cfef769317567bb934eb43b723a2e9466 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT C09-TestFixtureCleanupGuardTests commit=26bce61cfef769317567bb934eb43b723a2e9466 build=ok filter=/*/Antiphon.Tests.Invariants/TestFixtureCleanupGuardTests/* executed=1 passed=1 failed=0 skipped=0 trx=/work/worktrees/ws-05/.antiphon/rc25-gate-6e5fd2f8/checkpoints/C09-TestFixtureCleanupGuardTests-20261208-235813-0e02/run.trx slot=granted waited=0s dirty=0 source=26bce61cfef769317567bb934eb43b723a2e9466 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT C10-ReleaseGatePlatformTests commit=26bce61cfef769317567bb934eb43b723a2e9466 build=reused filter=/*/Antiphon.Tests.Scripts/ReleaseGatePlatformTests/* executed=9 passed=9 failed=0 skipped=0 trx=/work/worktrees/ws-05/.antiphon/rc25-gate-6e5fd2f8/checkpoints/C10-ReleaseGatePlatformTests-20261208-235909-c630/run.trx slot=granted waited=0s dirty=0 source=26bce61cfef769317567bb934eb43b723a2e9466 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT C11-PlanCheckpointClassSelectionGuardTests commit=26bce61cfef769317567bb934eb43b723a2e9466 build=reused filter=/*/Antiphon.Tests.Invariants/PlanCheckpointClassSelectionGuardTests/* executed=6 passed=4 failed=2 skipped=0 trx=/work/worktrees/ws-05/.antiphon/rc25-gate-6e5fd2f8/checkpoints/C11-PlanCheckpointClassSelectionGuardTests-20261209-000024-81b8/run.trx slot=granted waited=0s dirty=0 source=26bce61cfef769317567bb934eb43b723a2e9466 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT C12-C2082-reader-namespace commit=26bce61cfef769317567bb934eb43b723a2e9466 build=reused filter=/*/Antiphon.Tests.Invariants/PlanCheckpointClassSelectionGuardTests/C2082_Repository_readers_belong_to_the_invariant_namespace executed=1 passed=0 failed=1 skipped=0 trx=/work/worktrees/ws-05/.antiphon/rc25-gate-6e5fd2f8/checkpoints/C12-C2082-reader-namespace-20261209-000159-1049/run.trx slot=granted waited=0s dirty=0 source=26bce61cfef769317567bb934eb43b723a2e9466 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT C13-RowVerbTests commit=26bce61cfef769317567bb934eb43b723a2e9466 build=ok filter=/*/Antiphon.Tests.Checkpoints/RowVerbTests/* executed=35 passed=35 failed=0 skipped=0 trx=/work/worktrees/ws-05/.antiphon/rc25-gate-6e5fd2f8/checkpoints/C13-RowVerbTests-20261209-000338-b607/run.trx slot=granted waited=0s dirty=0 source=26bce61cfef769317567bb934eb43b723a2e9466 sourceState=clean buildSource=verified sourceMode=head
```

### Evidence

Local logs, discovery, filters, TRX, diagnostics, and LF controls are under `/work/worktrees/ws-05/.antiphon/rc25-gate-6e5fd2f8`. The 154-commit `git log --oneline` is in `rc24-to-pin.log` in that directory.
