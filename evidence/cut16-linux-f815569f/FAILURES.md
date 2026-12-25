# Attempt 16 Linux failures (task f815569f)

Pin 5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0. No secrets present; no redactions made.

## Antiphon.Tests.Invariants.LiveLaneFingerprintInvariantTests.Stable_checkout_inputs

Row CP-invariants-tests, run 20261225-101458-da4d, whole-row rerun 20261225-115659-eb27

Judgement: LOAD: glob-timeout while expanding ..\..\server\Application\Interfaces\**\*.cs during the C1545 stable-input census at load ~40; passed alone in the rerun (17.4 s). Fails under load.

Group report row entry (/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-101458-da4d/report.json, sha256 40108b885894b2050c5920b39f2160288feb2d5a4cf15feebc581c17b421d9e9):

```json
{
 "id": "CP-invariants-tests",
 "group": "main",
 "filter": "/*/*.Invariants/*/*",
 "build": "bin-cut16-antiphon-tests",
 "state": "red",
 "exitCode": 1,
 "slot": "granted",
 "slotReason": null,
 "waitedSeconds": 14,
 "executedSeconds": 264.4878732,
 "wallSeconds": 278.7251567,
 "terminalReason": null,
 "executed": 365,
 "passed": 364,
 "failed": 1,
 "skipped": 0,
 "reruns": 0,
 "trx": "/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-101458-da4d/rows/CP-invariants-tests/run.trx",
 "seconds": 278.7249369,
 "line": "CHECKPOINT CP-invariants-tests commit=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 build=reused filter=/*/*.Invariants/*/* executed=365 passed=364 failed=1 skipped=0 trx=/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-101458-da4d/rows/CP-invariants-tests/run.trx slot=granted waited=14s dirty=0 source=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 sourceState=clean buildSource=verified sourceMode=strict trxSha256=13e2614b4e0e9b5ce6e532c43b44bb852d4c71a17a7dc127dda274a5d2466229",
 "failures": [
  {
   "name": "Antiphon.Tests.Invariants.LiveLaneFingerprintInvariantTests.Stable_checkout_inputs",
   "message": "ShouldAssertException: _failed\n    should be empty but had\n1\n    item and was\n[\"C1545 StableCanonicalInputs/real-declaration reasons=graph:src/Antiphon.Server.Core/Antiphon.Server.Core.csproj:glob-timeout:..\\..\\server\\Application\\Interfaces\\**\\*.cs,namespace-outside-inputs:tests/Antiphon.Tests/Invariants/GitRepositoryProbeBoundaryTests.cs,namespace-outside-inputs:tests/Antiphon.Tests/Scripts/DerivedImpactIndexTests.cs,namespace-outside-inputs:tools/Antiphon.NativeLinuxMigrationAudit/NativeLinuxWindowsReasonAudit.cs optInOutside=True closure= tooling=\"]\n\nAdditional Info:\n    C1545 StableCanonicalInputs/real-declaration reasons=graph:src/Antiphon.Server.Core/Antiphon.Server.Core.csproj:glob-timeout:..\\..\\server\\Application\\Interfaces\\**\\*.cs,namespace-outside-inputs:tests/Antiphon.Tests/Invariants/GitRepositoryProbeBoundaryTests.cs,namespace-outside-inputs:tests/Antiphon.Tests/Scripts/DerivedImpactIndexTests.cs,namespace-outside-inputs:tools/Antiphon.NativeLinuxMigrationAudit/NativeLinuxWindowsReasonAudit.cs optInOutside=True closure= tooling=",
   "stackTrace": "   at Antiphon.Tests.Scripts.C1545Cases.Complete(String[] expected) in /work/worktrees/ws-29-d7/tests/Antiphon.Tests/Scripts/LiveLaneFixtures.cs:line 27\n   at Antiphon.Tests.Scripts.LiveLaneFingerprintTests.Run(String method, Action`1 body, String[] expected) in /work/worktrees/ws-29-d7/tests/Antiphon.Tests/Scripts/LiveLaneFingerprintTests.cs:line 520\n   at Antiphon.Tests.Scripts.LiveLaneFingerprintTests.CheckTrackedInputs() in /work/worktrees/ws-29-d7/tests/Antiphon.Tests/Scripts/LiveLaneFingerprintTests.cs:line 70\n   at Antiphon.Tests.Invariants.LiveLaneFingerprintInvariantTests.Stable_checkout_inputs() in /work/worktrees/ws-29-d7/tests/Antiphon.Tests/Invariants/LiveLaneFingerprintInvariantTests.cs:line 13\n   at System.RuntimeMethodHandle.InvokeMethod(Object target, Void** arguments, Signature sig, Boolean isConstructor)\n   at System.Reflection.MethodBaseInvoker.InvokeWithNoArgs(Object obj, BindingFlags invokeAttr)\n--- End of stack trace from previous location ---\n   at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()\n   at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()\n   at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)\n   at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)\n   at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()\n   at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)\n   at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)\n   at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()\n   at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)\n   at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)\n   --- TUnit internals omitted (run with --detailed-stacktrace for full trace) ---",
   "stdOut": "ANTIPHON_TEST_PHASE_ID Antiphon.Tests.Invariants.LiveLaneFingerprintInvariantTests.1.1.Stable_checkout_inputs.1.1.0\n",
   "baseline": null,
   "durationSeconds": 27.8516054
  }
 ],
 "rerunLines": [],
 "slowClasses": [
  {
   "className": "Antiphon.Tests.Invariants.LiveLaneInventoryInvariantTests",
   "seconds": 179.47910760000002,
   "tests": 4
  },
  {
   "className": "Antiphon.Tests.Invariants.C1729LayeringGuardTests",
   "seconds": 168.1304743,
   "tests": 13
  },
  {
   "className": "Antiphon.Tests.Invariants.PlanCheckpointClassSelectionGuardTests",
   "seconds": 143.8604712,
   "tests": 6
  },
  {
   "className": "Antiphon.Tests.Invariants.LiveLaneGateScanInvariantTests",
   "seconds": 113.0644153,
   "tests": 2
  },
  {
   "className": "Antiphon.Tests.Invariants.IncrementalSelectionSoundnessInvariantTests",
   "seconds": 107.751906,
   "tests": 2
  },
  {
   "className": "Antiphon.Tests.Invariants.HistoricalCheckpointCaseSelectionTests",
   "seconds": 104.6126179,
   "tests": 1
  },
  {
   "className": "Antiphon.Tests.Invariants.EfLambdaClockGuardTests",
   "seconds": 95.7764535,
   "tests": 10
  },
  {
   "className": "Antiphon.Tests.Invariants.ExpectedPlatformSkipRosterInvariantTests",
   "seconds": 89.1854649,
   "tests": 10
  },
  {
   "className": "Antiphon.TestSupport.Invariants.NativeLinuxPolicyWitnessTests",
   "seconds": 80.6242079,
   "tests": 3
  },
  {
   "className": "Antiphon.Tests.Invariants.ChannelOutboundContractTests",
   "seconds": 75.4048102,
   "tests": 2
  },
  {
   "className": "Antiphon.Tests.Invariants.GitRepositoryProbeBoundaryTests",
   "seconds": 70.0549315,
   "tests": 6
  },
  {
   "className": "Antiphon.Tests.Invariants.ExpectedDurationSyncTests",
   "seconds": 29.3204287,
   "tests":
```

- /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-101458-da4d/rows/CP-invariants-tests/console.log sha256 34bed0dd53309c929cfe3f0277b1deb89973748343432362507e570b8656b7a8 bytes 4681
- /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-101458-da4d/rows/CP-invariants-tests/run.trx sha256 13e2614b4e0e9b5ce6e532c43b44bb852d4c71a17a7dc127dda274a5d2466229 bytes 711852
- /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-101458-da4d/rows/CP-invariants-tests/failures.md sha256 91b8e0a1a9a6f61fe1520b3b2394e5d2f69e56abf1523b33bfea43b4ba551284 bytes 4146

Console (verbatim, failure block):

```
failed Stable_checkout_inputs (27s 851ms)
  TUnit.Engine.Exceptions.TestFailedException: [Test Failure] ShouldAssertException: _failed
      should be empty but had
  1
      item and was
  ["C1545 StableCanonicalInputs/real-declaration reasons=graph:src/Antiphon.Server.Core/Antiphon.Server.Core.csproj:glob-timeout:..\..\server\Application\Interfaces\**\*.cs,namespace-outside-inputs:tests/Antiphon.Tests/Invariants/GitRepositoryProbeBoundaryTests.cs,namespace-outside-inputs:tests/Antiphon.Tests/Scripts/DerivedImpactIndexTests.cs,namespace-outside-inputs:tools/Antiphon.NativeLinuxMigrationAudit/NativeLinuxWindowsReasonAudit.cs optInOutside=True closure= tooling="]
  
  Additional Info:
      C1545 StableCanonicalInputs/real-declaration reasons=graph:src/Antiphon.Server.Core/Antiphon.Server.Core.csproj:glob-timeout:..\..\server\Application\Interfaces\**\*.cs,namespace-outside-inputs:tests/Antiphon.Tests/Invariants/GitRepositoryProbeBoundaryTests.cs,namespace-outside-inputs:tests/Antiphon.Tests/Scripts/DerivedImpactIndexTests.cs,namespace-outside-inputs:tools/Antiphon.NativeLinuxMigrationAudit/NativeLinuxWindowsReasonAudit.cs optInOutside=True closure= tooling=
    at Antiphon.Tests.Scripts.C1545Cases.Complete(String[] expected) in /work/worktrees/ws-29-d7/tests/Antiphon.Tests/Scripts/LiveLaneFixtures.cs:27
    at Antiphon.Tests.Scripts.LiveLaneFingerprintTests.Run(String method, Action`1 body, String[] expected) in /work/worktrees/ws-29-d7/tests/Antiphon.Tests/Scripts/LiveLaneFingerprintTests.cs:520
    at Antiphon.Tests.Scripts.LiveLaneFingerprintTests.CheckTrackedInputs() in /work/worktrees/ws-29-d7/tests/Antiphon.Tests/Scripts/LiveLaneFingerprintTests.cs:70
    at Antiphon.Tests.Invariants.LiveLaneFingerprintInvariantTests.Stable_checkout_inputs() in /work/worktrees/ws-29-d7/tests/Antiphon.Tests/Invariants/LiveLaneFingerprintInvariantTests.cs:13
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
    ANTIPHON_TEST_PHASE_ID Antiphon.Tests.Invariants.LiveLaneFingerprintInvariantTests.1.1.Stable_checkout_inputs.1.1.0
    
HTML test report written to: /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-101458-da4d/rows/CP-invariants-tests/Antiphon.Tests-linux-net9.0-report.html

  In process file artifacts produced:
    - /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-101458-da4d/rows/CP-invariants-tests/Antiphon.Tests-linux-net9.0-report.html
    - /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-101458-da4d/rows/CP-invariants-tests/run.trx

Test run summary: Failed! - /work/worktrees/ws-29-d7/tests/Antiphon.Tests/bin/Debug/net9.0/Antiphon.Tests.dll (net9.0|x64)
  total: 365
  failed: 1
  succeeded: 364
  skipped: 0
  duration: 4m 10s 892ms

```

TRX failed records:

```xml
<UnitTestResult executionId="01e75626-c4a6-4055-aa3b-610f6a84ac6f" testId="d4b0e840-6a53-cb3d-4a7e-9aa1ffb386c8" testName="Stable_checkout_inputs" computerName="331702c4d544" duration="00:00:27.8516054" startTime="2026-12-25T10:18:15.6274306+00:00" endTime="2026-12-25T10:18:43.4790360+00:00" testType="13CDC9D9-DDB5-4fa4-A97D-D965CCFC6D4B" outcome="Failed" testListId="8C84FA94-04C1-424b-9868-57A2D4851A1D" relativeResultsDirectory="01e75626-c4a6-4055-aa3b-610f6a84ac6f">
      <Output>
        <StdOut>ANTIPHON_TEST_PHASE_ID Antiphon.Tests.Invariants.LiveLaneFingerprintInvariantTests.1.1.Stable_checkout_inputs.1.1.0
</StdOut>
        <ErrorInfo>
          <Message>ShouldAssertException: _failed
    should be empty but had
1
    item and was
["C1545 StableCanonicalInputs/real-declaration reasons=graph:src/Antiphon.Server.Core/Antiphon.Server.Core.csproj:glob-timeout:..\..\server\Application\Interfaces\**\*.cs,namespace-outside-inputs:tests/Antiphon.Tests/Invariants/GitRepositoryProbeBoundaryTests.cs,namespace-outside-inputs:tests/Antiphon.Tests/Scripts/DerivedImpactIndexTests.cs,namespace-outside-inputs:tools/Antiphon.NativeLinuxMigrationAudit/NativeLinuxWindowsReasonAudit.cs optInOutside=True closure= tooling="]

Additional Info:
    C1545 StableCanonicalInputs/real-declaration reasons=graph:src/Antiphon.Server.Core/Antiphon.Server.Core.csproj:glob-timeout:..\..\server\Application\Interfaces\**\*.cs,namespace-outside-inputs:tests/Antiphon.Tests/Invariants/GitRepositoryProbeBoundaryTests.cs,namespace-outside-inputs:tests/Antiphon.Tests/Scripts/DerivedImpactIndexTests.cs,namespace-outside-inputs:tools/Antiphon.NativeLinuxMigrationAudit/NativeLinuxWindowsReasonAudit.cs optInOutside=True closure= tooling=</Message>
          <StackTrace>   at Antiphon.Tests.Scripts.C1545Cases.Complete(String[] expected) in /work/worktrees/ws-29-d7/tests/Antiphon.Tests/Scripts/LiveLaneFixtures.cs:line 27
   at Antiphon.Tests.Scripts.LiveLaneFingerprintTests.Run(String method, Action`1 body, String[] expected) in /work/worktrees/ws-29-d7/tests/Antiphon.Tests/Scripts/LiveLaneFingerprintTests.cs:line 520
   at Antiphon.Tests.Scripts.LiveLaneFingerprintTests.CheckTrackedInputs() in /work/worktrees/ws-29-d7/tests/Antiphon.Tests/Scripts/LiveLaneFingerprintTests.cs:line 70
   at Antiphon.Tests.Invariants.LiveLaneFingerprintInvariantTests.Stable_checkout_inputs() in /work/worktrees/ws-29-d7/tests/Antiphon.Tests/Invariants/LiveLaneFingerprintInvariantTests.cs:line 13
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
   --- TUnit internals omitted (run with --detailed-stacktrace for full trace) ---</StackTrace>
        </ErrorInfo>
      </Output>
    </UnitTestResult>
<Counters total="365" executed="365" passed="364" failed="1" error="0" timeout="0" aborted="0" inconclusive="0" passedButRunAborted="0" notRunnable="0" notExecuted="0" disconnected="0" warning="0" completed="0" inProgress="0" pending="0" />
```

failures.md:

```
## Antiphon.Tests.Invariants.LiveLaneFingerprintInvariantTests.Stable_checkout_inputs
outcome: Failed
durationSeconds: 27.8516054
baseline: n/a
message:
ShouldAssertException: _failed
    should be empty but had
1
    item and was
["C1545 StableCanonicalInputs/real-declaration reasons=graph:src/Antiphon.Server.Core/Antiphon.Server.Core.csproj:glob-timeout:..\..\server\Application\Interfaces\**\*.cs,namespace-outside-inputs:tests/Antiphon.Tests/Invariants/GitRepositoryProbeBoundaryTests.cs,namespace-outside-inputs:tests/Antiphon.Tests/Scripts/DerivedImpactIndexTests.cs,namespace-outside-inputs:tools/Antiphon.NativeLinuxMigrationAudit/NativeLinuxWindowsReasonAudit.cs optInOutside=True closure= tooling="]

Additional Info:
    C1545 StableCanonicalInputs/real-declaration reasons=graph:src/Antiphon.Server.Core/Antiphon.Server.Core.csproj:glob-timeout:..\..\server\Application\Interfaces\**\*.cs,namespace-outside-inputs:tests/Antiphon.Tests/Invariants/GitRepositoryProbeBoundaryTests.cs,namespace-outside-inputs:tests/Antiphon.Tests/Scripts/DerivedImpactIndexTests.cs,namespace-outside-inputs:tools/Antiphon.NativeLinuxMigrationAudit/NativeLinuxWindowsReasonAudit.cs optInOutside=True closure= tooling=
stack:
   at Antiphon.Tests.Scripts.C1545Cases.Complete(String[] expected) in /work/worktrees/ws-29-d7/tests/Antiphon.Tests/Scripts/LiveLaneFixtures.cs:line 27
   at Antiphon.Tests.Scripts.LiveLaneFingerprintTests.Run(String method, Action`1 body, String[] expected) in /work/worktrees/ws-29-d7/tests/Antiphon.Tests/Scripts/LiveLaneFingerprintTests.cs:line 520
   at Antiphon.Tests.Scripts.LiveLaneFingerprintTests.CheckTrackedInputs() in /work/worktrees/ws-29-d7/tests/Antiphon.Tests/Scripts/LiveLaneFingerprintTests.cs:line 70
   at Antiphon.Tests.Invariants.LiveLaneFingerprintInvariantTests.Stable_checkout_inputs() in /work/worktrees/ws-29-d7/tests/Antiphon.Tests/Invariants/LiveLaneFingerprintInvariantTests.cs:line 13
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
stdout:
ANTIPHON_TEST_PHASE_ID Antiphon.Tests.Invariants.LiveLaneFingerprintInvariantTests.1.1.Stable_checkout_inputs.1.1.0

rerun:
# POSIX sh
dotnet run --project tools/Antiphon.Checkpoints -- row --name CP-invariants-tests --project tests/Antiphon.Tests --output-path bin-cut16-antiphon-tests/ --filter '/*/*/LiveLaneFingerprintInvariantTests/Stable_checkout_inputs' --no-build --expected-source-sha 5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0
# PowerShell 7.3+
& { $PSNativeCommandArgumentPassing = 'Standard'; dotnet run --project tools/Antiphon.Checkpoints -- row --name CP-invariants-tests --project tests/Antiphon.Tests --output-path bin-cut16-antiphon-tests/ --filter '/*/*/LiveLaneFingerprintInvariantTests/Stable_checkout_inputs' --no-build --expected-source-sha 5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 }
dotnet run --project tests/Antiphon.Tests --no-build -- --treenode-filter "/*/*/LiveLaneFingerprintInvariantTests/Stable_checkout_inputs"


```

## Antiphon.Tests.Application.PhoneHomeRollingRunnerTests.A_drain_during_an_in_flight_mirror_prepares_the_redirect_and_removes_the_old_mirror

Row CP-merge-subset-tests, run 20261225-101458-da4d, whole-row rerun 20261225-121534-0315

Judgement: LOAD (probable): PeerB launch not yet observed (0 vs 1) 3.3 s into the test while the row shared the host with land-2 at load 35-45; passed alone (2.4 s). Fails under load.

Group report row entry (/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-101458-da4d/report.json, sha256 40108b885894b2050c5920b39f2160288feb2d5a4cf15feebc581c17b421d9e9):

```json
{
 "id": "CP-merge-subset-tests",
 "group": "main",
 "filter": "/*/*/(AgentTaskMidTurnRefineTests*)|(AttentionServiceTests*)|(BootStallDetectionTests*)|(C1514TaskLoadWindowTests*)|(Card1277PtyHostFixtureTests*)|(CodexBootPointerCanaryTests*)|(CodexCliObservationGapTests*)|(DelegationDispatchRecoveryBoundaryTests*)|(DelegationTestServicesTests*)|(DispatchBaseNotificationTests*)|(ExpectationDebtTests*)|(GrokRulesCompactionRecoveryTests*)|(GrokRulesReadyOrderingTests*)|(HostCleanupCheckpointReceiptTests*)|(ImpactedClassesSelectorTests*)|(LiveLaneRunnerTests*)|(NightlyCoreGoldenTests*)|(OperatorShutdownEndpointTests*)|(PhoneHomeRestartResumeTests*)|(PhoneHomeRollingRunnerTests*)|(PreDispatchFailureDeliveryTests*)|(ProcessSpawnLimitTests*)|(ReceiptScanDestinationIntegrationTests*)|(RefOnlyProductionCompositionTests*)|(RepoToplevelFidelityTests*)|(ReviewEvidenceRecoveryUnitTests*)|(RunnerDefaultMigrationTests*)|(ServerGitProcessTests*)|(StaleWorkingTranscriptWatchdogTests*)|(StandingSessionSwitchConcurrencyTests*)|(TaskProgressGitFidelityTests*)|(TestDbFixtureLifecycleTests*)|(TestTimingOperationLabelTests*)|(UnmarkedWaitingContractTests*)/*",
 "build": "bin-cut16-antiphon-tests",
 "state": "red",
 "exitCode": 1,
 "slot": "granted",
 "slotReason": null,
 "waitedSeconds": 0,
 "executedSeconds": 780.8655359,
 "wallSeconds": 780.9006398,
 "terminalReason": null,
 "executed": 1229,
 "passed": 1228,
 "failed": 1,
 "skipped": 0,
 "reruns": 0,
 "trx": "/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-101458-da4d/rows/CP-merge-subset-tests/run.trx",
 "seconds": 780.9004808,
 "line": "CHECKPOINT CP-merge-subset-tests commit=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 build=ok filter=/*/*/(AgentTaskMidTurnRefineTests*)|(AttentionServiceTests*)|(BootStallDetectionTests*)|(C1514TaskLoadWindowTests*)|(Card1277PtyHostFixtureTests*)|(CodexBootPointerCanaryTests*)|(CodexCliObservationGapTests*)|(DelegationDispatchRecoveryBoundaryTests*)|(DelegationTestServicesTests*)|(DispatchBaseNotificationTests*)|(ExpectationDebtTests*)|(GrokRulesCompactionRecoveryTests*)|(GrokRulesReadyOrderingTests*)|(HostCleanupCheckpointReceiptTests*)|(ImpactedClassesSelectorTests*)|(LiveLaneRunnerTests*)|(NightlyCoreGoldenTests*)|(OperatorShutdownEndpointTests*)|(PhoneHomeRestartResumeTests*)|(PhoneHomeRollingRunnerTests*)|(PreDispatchFailureDeliveryTests*)|(ProcessSpawnLimitTests*)|(ReceiptScanDestinationIntegrationTests*)|(RefOnlyProductionCompositionTests*)|(RepoToplevelFidelityTests*)|(ReviewEvidenceRecoveryUnitTests*)|(RunnerDefaultMigrationTests*)|(ServerGitProcessTests*)|(StaleWorkingTranscriptWatchdogTests*)|(StandingSessionSwitchConcurrencyTests*)|(TaskProgressGitFidelityTests*)|(TestDbFixtureLifecycleTests*)|(TestTimingOperationLabelTests*)|(UnmarkedWaitingContractTests*)/* executed=1229 passed=1228 failed=1 skipped=0 trx=/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-101458-da4d/rows/CP-merge-subset-tests/run.trx slot=granted waited=0s dirty=0 source=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 sourceState=clean buildSource=verified sourceMode=strict trxSha256=7a3141e0703350c09733076471dae6fe66ba0539a054bff2b7536a701079d2c4",
 "failures": [
  {
   "name": "Antiphon.Tests.Application.PhoneHomeRollingRunnerTests.A_drain_during_an_in_flight_mirror_prepares_the_redirect_and_removes_the_old_mirror",
   "message": "ShouldAssertException: world.PeerB.Launches.Count\n    should be\n1\n    but was\n0",
   "stackTrace": "   at Antiphon.Tests.Application.PhoneHomeRollingRunnerTests.A_drain_during_an_in_flight_mirror_prepares_the_redirect_and_removes_the_old_mirror() in /work/worktrees/ws-29-d7/tests/Antiphon.Tests/Application/PhoneHomeRollingRunnerDrainTests.cs:line 217\n   at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()\n   at Antiphon.Tests.Application.PhoneHomeRollingRunnerTests.A_drain_during_an_in_flight_mirror_prepares_the_redirect_and_removes_the_old_mirror() in /work/worktrees/ws-29-d7/tests/Antiphon.Tests/Application/PhoneHomeRollingRunnerDrainTests.cs:line 223\n   at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()\n   at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)\n   at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()\n   at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)\n   at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()\n   at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)\n   at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()\n   at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)\n   at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()\n   at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)\n   --- TUnit internals omitted (run with --detailed-stacktrace for full trace) ---",
   "stdOut": "ANTIPHON_TEST_PHASE_ID Antiphon.Tests.Application.PhoneHomeRollingRunnerTests.1.1.A_drain_during_an_in_flight_mirror_prepares_the_redirect_and_removes_the_old_mirror.1.1.0\n",
   "baseline": null,
   "durationSeconds": 3.2656666
  }
 ],
 "rerunLines": [],
 "slowClasses": [
  {
   "className": "Antiphon.Tests.Application.AttentionServiceTests",
   "seconds": 612.0956001,
   "tests": 173
  },
  {
   "className": "Antiphon.Tests.Application.DelegationDispatchRecoveryBoundaryTests",
   "seconds": 403.4163607999999,
   "tests": 392
  },
  {
   "className": "Antiphon.Tests.Application.BootStallDetectionTests",
   "seconds": 178.91389410000005,
   "tests": 59
  },
  {
   "className": "Antiphon.Tests.Application.Codex.CodexCliObservationGapTests",
   "seconds": 167.3389993,
   "tests": 10
  },
  {
   "className": "Antiphon.Tests.Application.C1514TaskLoadWin
```

- /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-101458-da4d/rows/CP-merge-subset-tests/console.log sha256 9a7ddc03822dd126a37f0059899cdca791d297c06d4cf5c2c014f6693bb5066c bytes 5178
- /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-101458-da4d/rows/CP-merge-subset-tests/run.trx sha256 7a3141e0703350c09733076471dae6fe66ba0539a054bff2b7536a701079d2c4 bytes 2407810
- /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-101458-da4d/rows/CP-merge-subset-tests/failures.md sha256 d03bcd7b880410bcdf2fafe80e238b6845fee9f72880ca6b15615ce7bf5c52b8 bytes 3135

Console (verbatim, failure block):

```
failed A_drain_during_an_in_flight_mirror_prepares_the_redirect_and_removes_the_old_mirror (3s 265ms)
  TUnit.Engine.Exceptions.TestFailedException: [Test Failure] ShouldAssertException: world.PeerB.Launches.Count
      should be
  1
      but was
  0
    at Antiphon.Tests.Application.PhoneHomeRollingRunnerTests.A_drain_during_an_in_flight_mirror_prepares_the_redirect_and_removes_the_old_mirror() in /work/worktrees/ws-29-d7/tests/Antiphon.Tests/Application/PhoneHomeRollingRunnerDrainTests.cs:217
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at Antiphon.Tests.Application.PhoneHomeRollingRunnerTests.A_drain_during_an_in_flight_mirror_prepares_the_redirect_and_removes_the_old_mirror() in /work/worktrees/ws-29-d7/tests/Antiphon.Tests/Application/PhoneHomeRollingRunnerDrainTests.cs:223
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
       --- TUnit internals omitted (run with --detailed-stacktrace for full trace) ---
  Standard output
    ANTIPHON_TEST_PHASE_ID Antiphon.Tests.Application.PhoneHomeRollingRunnerTests.1.1.A_drain_during_an_in_flight_mirror_prepares_the_redirect_and_removes_the_old_mirror.1.1.0
    
%3|1798194205.462|FAIL|rdkafka#producer-1| [thrd:localhost:19092/bootstrap]: localhost:19092/bootstrap: Connect to ipv4#127.0.0.1:19092 failed: Connection refused (after 0ms in state CONNECT)
%3|1798194205.462|ERROR|rdkafka#producer-1| [thrd:localhost:19092/bootstrap]: 1/1 brokers are down
%3|1798194205.465|ERROR|rdkafka#producer-1| [thrd:app]: rdkafka#producer-1: localhost:19092/bootstrap: Connect to ipv4#127.0.0.1:19092 failed: Connection refused (after 0ms in state CONNECT)
%3|1798194206.462|FAIL|rdkafka#producer-1| [thrd:localhost:19092/bootstrap]: localhost:19092/bootstrap: Connect to ipv4#127.0.0.1:19092 failed: Connection refused (after 0ms in state CONNECT, 1 identical error(s) suppressed)
%3|1798194206.462|ERROR|rdkafka#producer-1| [thrd:app]: rdkafka#producer-1: localhost:19092/bootstrap: Connect to ipv4#127.0.0.1:19092 failed: Connection refused (after 0ms in state CONNECT, 1 identical error(s) suppressed)
HTML test report written to: /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-101458-da4d/rows/CP-merge-subset-tests/Antiphon.Tests-linux-net9.0-report.html

  In process file artifacts produced:
    - For test 'C1149_C1150_Statement_budgets(running-recovery-existing-brief, 70)': /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-101458-da4d/rows/CP-merge-subset-tests/c1529-running-recovery-existing-brief-20261225T101937578Z-1752.sql.txt
    - For test 'C1149_C1150_Statement_budgets(running-recovery-missing-brief, 65)': /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-101458-da4d/rows/CP-merge-subset-tests/c1529-running-recovery-missing-brief-20261225T101937896Z-1752.sql.txt
    - For test 'C1149_C1150_Statement_budgets(watchdog-first-recovery, 65)': /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-101458-da4d/rows/CP-merge-subset-tests/c1529-watchdog-first-recovery-20261225T101938624Z-1752.sql.txt
    - /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-101458-da4d/rows/CP-merge-subset-tests/Antiphon.Tests-linux-net9.0-report.html
    - /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-101458-da4d/rows/CP-merge-subset-tests/run.trx

Test run summary: Failed! - /work/worktrees/ws-29-d7/tests/Antiphon.Tests/bin/Debug/net9.0/Antiphon.Tests.dll (net9.0|x64)
  total: 1229
  failed: 1
  succeeded: 1228
  skipped: 0
  duration: 12m 46s 752ms

```

TRX failed records:

```xml
<UnitTestResult executionId="8aa0480c-8348-42df-b9ff-170e43483c0a" testId="5ed85193-e840-33db-199f-e27ccf87a12c" testName="A_drain_during_an_in_flight_mirror_prepares_the_redirect_and_removes_the_old_mirror" computerName="331702c4d544" duration="00:00:03.2656666" startTime="2026-12-25T10:21:56.9112323+00:00" endTime="2026-12-25T10:22:00.1768989+00:00" testType="13CDC9D9-DDB5-4fa4-A97D-D965CCFC6D4B" outcome="Failed" testListId="8C84FA94-04C1-424b-9868-57A2D4851A1D" relativeResultsDirectory="8aa0480c-8348-42df-b9ff-170e43483c0a">
      <Output>
        <StdOut>ANTIPHON_TEST_PHASE_ID Antiphon.Tests.Application.PhoneHomeRollingRunnerTests.1.1.A_drain_during_an_in_flight_mirror_prepares_the_redirect_and_removes_the_old_mirror.1.1.0
</StdOut>
        <ErrorInfo>
          <Message>ShouldAssertException: world.PeerB.Launches.Count
    should be
1
    but was
0</Message>
          <StackTrace>   at Antiphon.Tests.Application.PhoneHomeRollingRunnerTests.A_drain_during_an_in_flight_mirror_prepares_the_redirect_and_removes_the_old_mirror() in /work/worktrees/ws-29-d7/tests/Antiphon.Tests/Application/PhoneHomeRollingRunnerDrainTests.cs:line 217
   at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
   at Antiphon.Tests.Application.PhoneHomeRollingRunnerTests.A_drain_during_an_in_flight_mirror_prepares_the_redirect_and_removes_the_old_mirror() in /work/worktrees/ws-29-d7/tests/Antiphon.Tests/Application/PhoneHomeRollingRunnerDrainTests.cs:line 223
   at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
   at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
   at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
   at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
   at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
   at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
   at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
   at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
   at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
   at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
   --- TUnit internals omitted (run with --detailed-stacktrace for full trace) ---</StackTrace>
        </ErrorInfo>
      </Output>
    </UnitTestResult>
<Counters total="1229" executed="1229" passed="1228" failed="1" error="0" timeout="0" aborted="0" inconclusive="0" passedButRunAborted="0" notRunnable="0" notExecuted="0" disconnected="0" warning="0" completed="0" inProgress="0" pending="0" />
```

failures.md:

```
## Antiphon.Tests.Application.PhoneHomeRollingRunnerTests.A_drain_during_an_in_flight_mirror_prepares_the_redirect_and_removes_the_old_mirror
outcome: Failed
durationSeconds: 3.2656666
baseline: n/a
message:
ShouldAssertException: world.PeerB.Launches.Count
    should be
1
    but was
0
stack:
   at Antiphon.Tests.Application.PhoneHomeRollingRunnerTests.A_drain_during_an_in_flight_mirror_prepares_the_redirect_and_removes_the_old_mirror() in /work/worktrees/ws-29-d7/tests/Antiphon.Tests/Application/PhoneHomeRollingRunnerDrainTests.cs:line 217
   at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
   at Antiphon.Tests.Application.PhoneHomeRollingRunnerTests.A_drain_during_an_in_flight_mirror_prepares_the_redirect_and_removes_the_old_mirror() in /work/worktrees/ws-29-d7/tests/Antiphon.Tests/Application/PhoneHomeRollingRunnerDrainTests.cs:line 223
   at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
   at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
   at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
   at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
   at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
   at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
   at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
   at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
   at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
   at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
   --- TUnit internals omitted (run with --detailed-stacktrace for full trace) ---
stdout:
ANTIPHON_TEST_PHASE_ID Antiphon.Tests.Application.PhoneHomeRollingRunnerTests.1.1.A_drain_during_an_in_flight_mirror_prepares_the_redirect_and_removes_the_old_mirror.1.1.0

rerun:
# POSIX sh
dotnet run --project tools/Antiphon.Checkpoints -- row --name CP-merge-subset-tests --project tests/Antiphon.Tests --output-path bin-cut16-antiphon-tests/ --filter '/*/*/PhoneHomeRollingRunnerTests/A_drain_during_an_in_flight_mirror_prepares_the_redirect_and_removes_the_old_mirror' --no-build --expected-source-sha 5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0
# PowerShell 7.3+
& { $PSNativeCommandArgumentPassing = 'Standard'; dotnet run --project tools/Antiphon.Checkpoints -- row --name CP-merge-subset-tests --project tests/Antiphon.Tests --output-path bin-cut16-antiphon-tests/ --filter '/*/*/PhoneHomeRollingRunnerTests/A_drain_during_an_in_flight_mirror_prepares_the_redirect_and_removes_the_old_mirror' --no-build --expected-source-sha 5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 }
dotnet run --project tests/Antiphon.Tests --no-build -- --treenode-filter "/*/*/PhoneHomeRollingRunnerTests/A_drain_during_an_in_flight_mirror_prepares_the_redirect_and_removes_the_old_mirror"


```

## Antiphon.Tests.Application.LandNonCodeSkipTests (row timeout 15m, in flight C1380_NonAllowlistedInputsBuild)

Row CP-cut-LandNonCodeSkipTests, run 20261225-101458-da4d, whole-row rerun 20261225-120920-7e83

Judgement: LOAD: 88/130 passed in 903.6 s then the 15-minute derived row deadline fired with C1380_NonAllowlistedInputsBuild in flight; no TRX. Alone the whole class passed 130/130 in 293.7 s at load 38-49. Fails under load (row-deadline-exceeded); timeout not raised.

Group report row entry (/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-101458-da4d/report.json, sha256 40108b885894b2050c5920b39f2160288feb2d5a4cf15feebc581c17b421d9e9):

```json
{
 "id": "CP-cut-LandNonCodeSkipTests",
 "group": "main",
 "filter": "/*/*/LandNonCodeSkipTests/*",
 "build": "bin-cut16-antiphon-tests",
 "state": "timeout",
 "exitCode": 5,
 "slot": "granted",
 "slotReason": null,
 "waitedSeconds": 0,
 "executedSeconds": 903.5671297,
 "wallSeconds": 903.5707005,
 "terminalReason": "row-deadline-exceeded",
 "executed": null,
 "passed": null,
 "failed": null,
 "skipped": null,
 "reruns": 0,
 "trx": null,
 "seconds": 903.5706979,
 "line": "CHECKPOINT CP-cut-LandNonCodeSkipTests commit=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 build=reused filter=/*/*/LandNonCodeSkipTests/* executed=n/a passed=n/a failed=n/a skipped=n/a trx=n/a timeout=15m slot=granted waited=0s dirty=0 source=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 sourceState=clean buildSource=verified sourceMode=strict",
 "failures": [],
 "rerunLines": [],
 "slowClasses": [],
 "attempt": 1,
 "repeat": null,
 "timings": null
}
```

- /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-101458-da4d/rows/CP-cut-LandNonCodeSkipTests/console.log sha256 27718a4044d359be41bfae0ce11d8bae675cac9316746540b1baed7d39b65b4a bytes 731
- /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-101458-da4d/rows/CP-cut-LandNonCodeSkipTests/run.trx: NEVER EMITTED
- /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-101458-da4d/rows/CP-cut-LandNonCodeSkipTests/failures.md: NEVER EMITTED

Console (verbatim, failure block):

```

████████╗██╗   ██╗███╗   ██╗██╗████████╗
╚══██╔══╝██║   ██║████╗  ██║██║╚══██╔══╝
   ██║   ██║   ██║██╔██╗ ██║██║   ██║
   ██║   ██║   ██║██║╚██╗██║██║   ██║
   ██║   ╚██████╔╝██║ ╚████║██║   ██║
   ╚═╝    ╚═════╝ ╚═╝  ╚═══╝╚═╝   ╚═╝

   TUnit v1.44.0.0 | 64-bit | Debian GNU/Linux 12 (bookworm) | linux-x64 | .NET 9.0.23 | Microsoft Testing Platform v2.2.2

   Engine Mode: SourceGenerated


```

## Antiphon.Tests.Scripts.Nightly.NightlyTestsParityTests.CSharp_runs_match_the_recorded_entry_on_the_C487_scenarios skipped on Linux

Row CP-cut-NightlyTestsParityTests, run 20261225-101458-da4d, whole-row rerun 20261225-115455-e293

Judgement: PLAN DEFECT (mine): 7 passed, 0 failed, 1 skipped by design on Linux (SkipTestException "the recorded expectations are the Windows entry's (paths, the npm launch through ComSpec)"); plan minimum 8 counted the Windows-only case. Deterministic: rerun identical. Not in WindowsUnitSkipRoster nor expected-platform-skips.json.

Group report row entry (/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-101458-da4d/report.json, sha256 40108b885894b2050c5920b39f2160288feb2d5a4cf15feebc581c17b421d9e9):

```json
{
 "id": "CP-cut-NightlyTestsParityTests",
 "group": "main",
 "filter": "/*/*/NightlyTestsParityTests/*",
 "build": "bin-cut16-antiphon-tests",
 "state": "roster-miss",
 "exitCode": 3,
 "slot": "granted",
 "slotReason": null,
 "waitedSeconds": 0,
 "executedSeconds": 19.6491608,
 "wallSeconds": 19.6607623,
 "terminalReason": null,
 "executed": 7,
 "passed": 7,
 "failed": 0,
 "skipped": 1,
 "reruns": 0,
 "trx": "/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-101458-da4d/rows/CP-cut-NightlyTestsParityTests/run.trx",
 "seconds": 19.6607602,
 "line": "CHECKPOINT CP-cut-NightlyTestsParityTests commit=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 build=reused filter=/*/*/NightlyTestsParityTests/* executed=7 passed=7 failed=0 skipped=1 trx=/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-101458-da4d/rows/CP-cut-NightlyTestsParityTests/run.trx slot=granted waited=0s dirty=0 source=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 sourceState=clean buildSource=verified sourceMode=strict trxSha256=136ebafdc1b09cda778b8f6b891b1803228e4045f76c69925edb81eb8374ee04",
 "failures": [],
 "rerunLines": [],
 "slowClasses": [
  {
   "className": "Antiphon.Tests.Scripts.Nightly.NightlyTestsParityTests",
   "seconds": 4.5202364,
   "tests": 7
  }
 ],
 "attempt": 1,
 "repeat": null,
 "timings": {
  "slotWaitSeconds": 0,
  "buildSlotWaitSeconds": 0,
  "rowSlotWaitSeconds": 0,
  "buildSeconds": 0,
  "producingBuild": "bin-cut16-antiphon-tests",
  "startupSeconds": 9.9101632,
  "testsWallSeconds": 4.8074219,
  "teardownSeconds": 0.2581601,
  "testHostWallSeconds": 14.975745,
  "method": "utc-trx-and-monotonic-host",
  "unavailableReason": null
 }
}
```

- /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-101458-da4d/rows/CP-cut-NightlyTestsParityTests/console.log sha256 23ad81cc0317a7ba97f49c212a50f90d0c60a9050992580f583b378c02ce8a2d bytes 1749
- /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-101458-da4d/rows/CP-cut-NightlyTestsParityTests/run.trx sha256 136ebafdc1b09cda778b8f6b891b1803228e4045f76c69925edb81eb8374ee04 bytes 17436
- /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-101458-da4d/rows/CP-cut-NightlyTestsParityTests/failures.md: NEVER EMITTED

Console (verbatim, failure block):

```

████████╗██╗   ██╗███╗   ██╗██╗████████╗
╚══██╔══╝██║   ██║████╗  ██║██║╚══██╔══╝
   ██║   ██║   ██║██╔██╗ ██║██║   ██║
   ██║   ██║   ██║██║╚██╗██║██║   ██║
   ██║   ╚██████╔╝██║ ╚████║██║   ██║
   ╚═╝    ╚═════╝ ╚═╝  ╚═══╝╚═╝   ╚═╝

   TUnit v1.44.0.0 | 64-bit | Debian GNU/Linux 12 (bookworm) | linux-x64 | .NET 9.0.23 | Microsoft Testing Platform v2.2.2

   Engine Mode: SourceGenerated

skipped CSharp_runs_match_the_recorded_entry_on_the_C487_scenarios (239ms)
  the recorded expectations are the Windows entry's (paths, the npm launch through ComSpec)
  Standard output
    ANTIPHON_TEST_PHASE_ID Antiphon.Tests.Scripts.Nightly.NightlyTestsParityTests.1.1.CSharp_runs_match_the_recorded_entry_on_the_C487_scenarios.1.1.0
    
HTML test report written to: /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-101458-da4d/rows/CP-cut-NightlyTestsParityTests/Antiphon.Tests-linux-net9.0-report.html

  In process file artifacts produced:
    - /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-101458-da4d/rows/CP-cut-NightlyTestsParityTests/Antiphon.Tests-linux-net9.0-report.html
    - /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-101458-da4d/rows/CP-cut-NightlyTestsParityTests/run.trx

Test run summary: Passed! - /work/worktrees/ws-29-d7/tests/Antiphon.Tests/bin/Debug/net9.0/Antiphon.Tests.dll (net9.0|x64)
  total: 8
  failed: 0
  succeeded: 7
  skipped: 1
  duration: 10s 485ms

```

TRX failed records:

```xml

<Counters total="8" executed="7" passed="7" failed="0" error="0" timeout="0" aborted="0" inconclusive="0" passedButRunAborted="0" notRunnable="0" notExecuted="1" disconnected="0" warning="0" completed="0" inProgress="0" pending="0" />
```

## Antiphon.Tests.Checkpoints.EvidenceFolderGitContractTests.git_snapshot_read_in_process_agrees_with_git

Row CP-merge-subset-antiphon.tests.checkpoints.contracts, run 20261225-111410-eef0, whole-row rerun 20261225-120547-68fb

Judgement: LOAD: "git fixture step exceeded 30000 ms (exit and output drains)" at load ~44; passed in rerun (0.73 s). Fails under load.

Group report row entry (/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/report.json, sha256 a9f19cf58712209d1b3f5f693267f81c9b483e898405c521bc163874104c8f4a):

```json
{
 "id": "CP-merge-subset-antiphon.tests.checkpoints.contracts",
 "group": "other",
 "filter": "/*/*/(AnchoredPathDeleteWitnessTests*)|(C1981LeaseTempDriverTests*)|(CheckpointAdmissionGitContractTests*)|(CheckpointBoundedReaderTests*)|(CheckpointCleanSourceBuildContractTests*)|(CheckpointColdBuildTests*)|(CheckpointCrossShaParityTests*)|(CheckpointFixtureGitEnvironmentTests*)|(CheckpointFixtureProcessTests*)|(CheckpointGitExecutableTests*)|(CheckpointGitFidelityTests*)|(CheckpointHeadSourceInProcessTests*)|(CheckpointHeldHandleTests*)|(CheckpointLargeStampTests*)|(CheckpointOwnedOutputTests*)|(CheckpointRecoveryFixtureTests*)|(CheckpointRecoveryLinuxTests*)|(CheckpointRepeatBuildIsolationTests*)|(CheckpointRepeatHostTests*)|(CheckpointScriptedBuildFidelityTests*)|(CheckpointShadowCustodyTests*)|(CheckpointSourceGitBoundsTests*)|(CheckpointSourceStateTests*)|(CheckpointStatePublicationTests*)|(CheckpointStepDeadlineProcessContractTests*)|(CheckpointTempLifecycleTests*)|(CheckpointTerminalReceiptTests*)|(CheckpointTrackedBaselineBuildContractTests*)|(CheckpointWindowsReadModeTests*)|(DetachedLauncherTests*)|(EvidenceFolderGitContractTests*)|(OutputCleanupContractTests*)|(RerunFilterHostTests*)|(SafeDeleteProcessBoundaryTests*)|(SafeDeleteTrackedPathDifferentialTests*)|(TempRootSweepAnchoredDeleteTests*)|(UnsafeDeleteRecoveryTests*)/*",
 "build": "bin-cut16-antiphon-tests-checkpoints-contracts",
 "state": "red",
 "exitCode": 1,
 "slot": "granted",
 "slotReason": null,
 "waitedSeconds": 61,
 "executedSeconds": 210.8800343,
 "wallSeconds": 271.9494736,
 "terminalReason": null,
 "executed": 213,
 "passed": 212,
 "failed": 1,
 "skipped": 4,
 "reruns": 0,
 "trx": "/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/rows/CP-merge-subset-antiphon.tests.checkpoints.contracts/run.trx",
 "seconds": 271.94947,
 "line": "CHECKPOINT CP-merge-subset-antiphon.tests.checkpoints.contracts commit=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 build=ok filter=/*/*/(AnchoredPathDeleteWitnessTests*)|(C1981LeaseTempDriverTests*)|(CheckpointAdmissionGitContractTests*)|(CheckpointBoundedReaderTests*)|(CheckpointCleanSourceBuildContractTests*)|(CheckpointColdBuildTests*)|(CheckpointCrossShaParityTests*)|(CheckpointFixtureGitEnvironmentTests*)|(CheckpointFixtureProcessTests*)|(CheckpointGitExecutableTests*)|(CheckpointGitFidelityTests*)|(CheckpointHeadSourceInProcessTests*)|(CheckpointHeldHandleTests*)|(CheckpointLargeStampTests*)|(CheckpointOwnedOutputTests*)|(CheckpointRecoveryFixtureTests*)|(CheckpointRecoveryLinuxTests*)|(CheckpointRepeatBuildIsolationTests*)|(CheckpointRepeatHostTests*)|(CheckpointScriptedBuildFidelityTests*)|(CheckpointShadowCustodyTests*)|(CheckpointSourceGitBoundsTests*)|(CheckpointSourceStateTests*)|(CheckpointStatePublicationTests*)|(CheckpointStepDeadlineProcessContractTests*)|(CheckpointTempLifecycleTests*)|(CheckpointTerminalReceiptTests*)|(CheckpointTrackedBaselineBuildContractTests*)|(CheckpointWindowsReadModeTests*)|(DetachedLauncherTests*)|(EvidenceFolderGitContractTests*)|(OutputCleanupContractTests*)|(RerunFilterHostTests*)|(SafeDeleteProcessBoundaryTests*)|(SafeDeleteTrackedPathDifferentialTests*)|(TempRootSweepAnchoredDeleteTests*)|(UnsafeDeleteRecoveryTests*)/* executed=213 passed=212 failed=1 skipped=4 trx=/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/rows/CP-merge-subset-antiphon.tests.checkpoints.contracts/run.trx slot=granted waited=61s dirty=0 source=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 sourceState=clean buildSource=verified sourceMode=strict trxSha256=85c5cd647c710d89954a5e95edcb408979598bae26628ef475b7e20ffc856d0b",
 "failures": [
  {
   "name": "Antiphon.Tests.Checkpoints.EvidenceFolderGitContractTests.git_snapshot_read_in_process_agrees_with_git",
   "message": "TimeoutException: git fixture step exceeded 30000 ms (exit and output drains)",
   "stackTrace": "   at Antiphon.Tests.Checkpoints.CheckpointFixtureProcess.Run(ProcessStartInfo start, Int32 timeoutMs, CancellationToken cancellationToken) in /work/worktrees/ws-29-d7/tests/Antiphon.Tests/Checkpoints/CheckpointFixtureProcess.cs:line 35\n   at Antiphon.Tests.Checkpoints.CheckpointFixtureProcess.Run(ProcessStartInfo start, Int32 timeoutMs) in /work/worktrees/ws-29-d7/tests/Antiphon.Tests/Checkpoints/CheckpointFixtureProcess.cs:line 23\n   at Antiphon.Tests.Checkpoints.CheckpointFixtureProcess.Git(String root, IReadOnlyDictionary`2 environment, String[] args) in /work/worktrees/ws-29-d7/tests/Antiphon.Tests/Checkpoints/CheckpointFixtureProcess.cs:line 88\n   at Antiphon.Tests.Checkpoints.CheckpointFixtureProcess.Git(String root, String[] args) in /work/worktrees/ws-29-d7/tests/Antiphon.Tests/Checkpoints/CheckpointFixtureProcess.cs:line 83\n   at Antiphon.Tests.Checkpoints.EvidenceFolderGitContractTests.git_snapshot_read_in_process_agrees_with_git() in /work/worktrees/ws-29-d7/tests/Antiphon.Tests.Checkpoints.Contracts/Checkpoints/EvidenceFolderGitContractTests.cs:line 48\n   at System.RuntimeMethodHandle.InvokeMethod(Object target, Void** arguments, Signature sig, Boolean isConstructor)\n   at System.Reflection.MethodBaseInvoker.InvokeWithNoArgs(Object obj, BindingFlags invokeAttr)\n   --- TUnit internals omitted (run with --detailed-stacktrace for full trace) ---",
   "stdOut": "",
   "baseline": null,
   "durationSeconds": 31.0745852
  }
 ],
 "rerunLines": [],
 "slowClasses": [
  {
   "className": "Antiphon.Tests.Checkpoints.OutputCleanupContractTests",
   "seconds": 137.0594337,
   "tests": 2
  },
  {
   "className": "Antiphon.Tests.Checkpoints.CheckpointTerminalReceiptTests",
   "seconds": 127.4695173,
   "tests": 11
  },
  {
   "className": "Antiphon.Tests.Checkpoints.CheckpointCrossShaParityTests",
   "seconds": 52.6175491,
   "tests": 1
  },
  {
   "className": "Antiphon.Tests.Checkpoints.CheckpointTrackedBaselineBuildContractTests",
   "seconds": 45.568678,
   "tests": 2
  },
  {
   "className": "Antiphon.Tests.Checkpoints.EvidenceFolderGitContractTests",
   "seconds": 31.3
```

- /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/rows/CP-merge-subset-antiphon.tests.checkpoints.contracts/console.log sha256 9ed7ffb91e323dab936fe2dfcf4b5cb3140e136957c359316cae8cb49b397531 bytes 3661
- /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/rows/CP-merge-subset-antiphon.tests.checkpoints.contracts/run.trx sha256 85c5cd647c710d89954a5e95edcb408979598bae26628ef475b7e20ffc856d0b bytes 396635
- /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/rows/CP-merge-subset-antiphon.tests.checkpoints.contracts/failures.md sha256 388e57391a8195e02ba94594322d154eaebb7a3d8754435c38229990a6ed3ee4 bytes 2705

Console (verbatim, failure block):

```
failed git_snapshot_read_in_process_agrees_with_git (31s 074ms)
  TUnit.Engine.Exceptions.TestFailedException: [Test Failure] TimeoutException: git fixture step exceeded 30000 ms (exit and output drains)
    at Antiphon.Tests.Checkpoints.CheckpointFixtureProcess.Run(ProcessStartInfo start, Int32 timeoutMs, CancellationToken cancellationToken) in /work/worktrees/ws-29-d7/tests/Antiphon.Tests/Checkpoints/CheckpointFixtureProcess.cs:35
    at Antiphon.Tests.Checkpoints.CheckpointFixtureProcess.Run(ProcessStartInfo start, Int32 timeoutMs) in /work/worktrees/ws-29-d7/tests/Antiphon.Tests/Checkpoints/CheckpointFixtureProcess.cs:23
    at Antiphon.Tests.Checkpoints.CheckpointFixtureProcess.Git(String root, IReadOnlyDictionary`2 environment, String[] args) in /work/worktrees/ws-29-d7/tests/Antiphon.Tests/Checkpoints/CheckpointFixtureProcess.cs:88
    at Antiphon.Tests.Checkpoints.CheckpointFixtureProcess.Git(String root, String[] args) in /work/worktrees/ws-29-d7/tests/Antiphon.Tests/Checkpoints/CheckpointFixtureProcess.cs:83
    at Antiphon.Tests.Checkpoints.EvidenceFolderGitContractTests.git_snapshot_read_in_process_agrees_with_git() in /work/worktrees/ws-29-d7/tests/Antiphon.Tests.Checkpoints.Contracts/Checkpoints/EvidenceFolderGitContractTests.cs:48
    at System.RuntimeMethodHandle.InvokeMethod(Object target, Void** arguments, Signature sig, Boolean isConstructor)
    at System.Reflection.MethodBaseInvoker.InvokeWithNoArgs(Object obj, BindingFlags invokeAttr)
       --- TUnit internals omitted (run with --detailed-stacktrace for full trace) ---
skipped windows_seal_adopts_an_overwrite_before_exit_and_keeps_a_later_write (6ms)
  CARD-1310 Windows output custody
checkpoint executor failed: refused: unrecorded-existing
canceled: caller-requested
canceled: caller-requested
HTML test report written to: /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/rows/CP-merge-subset-antiphon.tests.checkpoints.contracts/Antiphon.Tests.Checkpoints.Contracts-linux-net9.0-report.html

  In process file artifacts produced:
    - /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/rows/CP-merge-subset-antiphon.tests.checkpoints.contracts/Antiphon.Tests.Checkpoints.Contracts-linux-net9.0-report.html
    - /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/rows/CP-merge-subset-antiphon.tests.checkpoints.contracts/run.trx

Test run summary: Failed! - /work/worktrees/ws-29-d7/tests/Antiphon.Tests.Checkpoints.Contracts/bin/Debug/net9.0/Antiphon.Tests.Checkpoints.Contracts.dll (net9.0|x64)
  total: 217
  failed: 1
  succeeded: 212
  skipped: 4
  duration: 3m 20s 318ms

```

TRX failed records:

```xml
<UnitTestResult executionId="f86e2013-b573-48da-abc8-dafdf697b56c" testId="04f270ee-0ce9-3498-c4bf-c9ddc860a162" testName="git_snapshot_read_in_process_agrees_with_git" computerName="331702c4d544" duration="00:00:31.0745852" startTime="2026-12-25T11:23:09.4536462+00:00" endTime="2026-12-25T11:23:40.5282314+00:00" testType="13CDC9D9-DDB5-4fa4-A97D-D965CCFC6D4B" outcome="Failed" testListId="8C84FA94-04C1-424b-9868-57A2D4851A1D" relativeResultsDirectory="f86e2013-b573-48da-abc8-dafdf697b56c">
      <Output>
        <ErrorInfo>
          <Message>TimeoutException: git fixture step exceeded 30000 ms (exit and output drains)</Message>
          <StackTrace>   at Antiphon.Tests.Checkpoints.CheckpointFixtureProcess.Run(ProcessStartInfo start, Int32 timeoutMs, CancellationToken cancellationToken) in /work/worktrees/ws-29-d7/tests/Antiphon.Tests/Checkpoints/CheckpointFixtureProcess.cs:line 35
   at Antiphon.Tests.Checkpoints.CheckpointFixtureProcess.Run(ProcessStartInfo start, Int32 timeoutMs) in /work/worktrees/ws-29-d7/tests/Antiphon.Tests/Checkpoints/CheckpointFixtureProcess.cs:line 23
   at Antiphon.Tests.Checkpoints.CheckpointFixtureProcess.Git(String root, IReadOnlyDictionary`2 environment, String[] args) in /work/worktrees/ws-29-d7/tests/Antiphon.Tests/Checkpoints/CheckpointFixtureProcess.cs:line 88
   at Antiphon.Tests.Checkpoints.CheckpointFixtureProcess.Git(String root, String[] args) in /work/worktrees/ws-29-d7/tests/Antiphon.Tests/Checkpoints/CheckpointFixtureProcess.cs:line 83
   at Antiphon.Tests.Checkpoints.EvidenceFolderGitContractTests.git_snapshot_read_in_process_agrees_with_git() in /work/worktrees/ws-29-d7/tests/Antiphon.Tests.Checkpoints.Contracts/Checkpoints/EvidenceFolderGitContractTests.cs:line 48
   at System.RuntimeMethodHandle.InvokeMethod(Object target, Void** arguments, Signature sig, Boolean isConstructor)
   at System.Reflection.MethodBaseInvoker.InvokeWithNoArgs(Object obj, BindingFlags invokeAttr)
   --- TUnit internals omitted (run with --detailed-stacktrace for full trace) ---</StackTrace>
        </ErrorInfo>
      </Output>
    </UnitTestResult>
<Counters total="217" executed="213" passed="212" failed="1" error="0" timeout="0" aborted="0" inconclusive="0" passedButRunAborted="0" notRunnable="0" notExecuted="4" disconnected="0" warning="0" completed="0" inProgress="0" pending="0" />
```

failures.md:

```
## Antiphon.Tests.Checkpoints.EvidenceFolderGitContractTests.git_snapshot_read_in_process_agrees_with_git
outcome: Failed
durationSeconds: 31.0745852
baseline: n/a
message:
TimeoutException: git fixture step exceeded 30000 ms (exit and output drains)
stack:
   at Antiphon.Tests.Checkpoints.CheckpointFixtureProcess.Run(ProcessStartInfo start, Int32 timeoutMs, CancellationToken cancellationToken) in /work/worktrees/ws-29-d7/tests/Antiphon.Tests/Checkpoints/CheckpointFixtureProcess.cs:line 35
   at Antiphon.Tests.Checkpoints.CheckpointFixtureProcess.Run(ProcessStartInfo start, Int32 timeoutMs) in /work/worktrees/ws-29-d7/tests/Antiphon.Tests/Checkpoints/CheckpointFixtureProcess.cs:line 23
   at Antiphon.Tests.Checkpoints.CheckpointFixtureProcess.Git(String root, IReadOnlyDictionary`2 environment, String[] args) in /work/worktrees/ws-29-d7/tests/Antiphon.Tests/Checkpoints/CheckpointFixtureProcess.cs:line 88
   at Antiphon.Tests.Checkpoints.CheckpointFixtureProcess.Git(String root, String[] args) in /work/worktrees/ws-29-d7/tests/Antiphon.Tests/Checkpoints/CheckpointFixtureProcess.cs:line 83
   at Antiphon.Tests.Checkpoints.EvidenceFolderGitContractTests.git_snapshot_read_in_process_agrees_with_git() in /work/worktrees/ws-29-d7/tests/Antiphon.Tests.Checkpoints.Contracts/Checkpoints/EvidenceFolderGitContractTests.cs:line 48
   at System.RuntimeMethodHandle.InvokeMethod(Object target, Void** arguments, Signature sig, Boolean isConstructor)
   at System.Reflection.MethodBaseInvoker.InvokeWithNoArgs(Object obj, BindingFlags invokeAttr)
   --- TUnit internals omitted (run with --detailed-stacktrace for full trace) ---
stdout:

rerun:
# POSIX sh
dotnet run --project tools/Antiphon.Checkpoints -- row --name CP-merge-subset-antiphon.tests.checkpoints.contracts --project tests/Antiphon.Tests.Checkpoints.Contracts --output-path bin-cut16-antiphon-tests-checkpoints-contracts/ --filter '/*/*/EvidenceFolderGitContractTests/git_snapshot_read_in_process_agrees_with_git' --no-build --expected-source-sha 5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0
# PowerShell 7.3+
& { $PSNativeCommandArgumentPassing = 'Standard'; dotnet run --project tools/Antiphon.Checkpoints -- row --name CP-merge-subset-antiphon.tests.checkpoints.contracts --project tests/Antiphon.Tests.Checkpoints.Contracts --output-path bin-cut16-antiphon-tests-checkpoints-contracts/ --filter '/*/*/EvidenceFolderGitContractTests/git_snapshot_read_in_process_agrees_with_git' --no-build --expected-source-sha 5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 }
dotnet run --project tests/Antiphon.Tests.Checkpoints.Contracts --no-build -- --treenode-filter "/*/*/EvidenceFolderGitContractTests/git_snapshot_read_in_process_agrees_with_git"


```

## Antiphon.Tests.Checkpoints.CheckpointOwnedOutputTests.changed_inventory_is_refused(reused)

Row CP-merge-subset-antiphon.tests.checkpoints.contracts, run 20261225-120547-68fb

Judgement: REAL RACE (rerun only): IOException No such process reading /proc/15704/stat in LinuxCheckpointNativePlatform.StartToken (src/Antiphon.HostCleanup.Native.Linux/LinuxCheckpointNativePlatform.cs:21) via CheckpointTestScope.Register for a git child that had already exited; ESRCH is not treated as process-gone. Passed in the first run. Row red twice (different tests) => RED.

Group report row entry (/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-120547-68fb/report.json, sha256 553b168d3e09964c91d487f49c1d99af7ef694d1208f7dcbb2132ddbf2e58819):

```json
{
 "id": "CP-merge-subset-antiphon.tests.checkpoints.contracts",
 "group": "other",
 "filter": "/*/*/(AnchoredPathDeleteWitnessTests*)|(C1981LeaseTempDriverTests*)|(CheckpointAdmissionGitContractTests*)|(CheckpointBoundedReaderTests*)|(CheckpointCleanSourceBuildContractTests*)|(CheckpointColdBuildTests*)|(CheckpointCrossShaParityTests*)|(CheckpointFixtureGitEnvironmentTests*)|(CheckpointFixtureProcessTests*)|(CheckpointGitExecutableTests*)|(CheckpointGitFidelityTests*)|(CheckpointHeadSourceInProcessTests*)|(CheckpointHeldHandleTests*)|(CheckpointLargeStampTests*)|(CheckpointOwnedOutputTests*)|(CheckpointRecoveryFixtureTests*)|(CheckpointRecoveryLinuxTests*)|(CheckpointRepeatBuildIsolationTests*)|(CheckpointRepeatHostTests*)|(CheckpointScriptedBuildFidelityTests*)|(CheckpointShadowCustodyTests*)|(CheckpointSourceGitBoundsTests*)|(CheckpointSourceStateTests*)|(CheckpointStatePublicationTests*)|(CheckpointStepDeadlineProcessContractTests*)|(CheckpointTempLifecycleTests*)|(CheckpointTerminalReceiptTests*)|(CheckpointTrackedBaselineBuildContractTests*)|(CheckpointWindowsReadModeTests*)|(DetachedLauncherTests*)|(EvidenceFolderGitContractTests*)|(OutputCleanupContractTests*)|(RerunFilterHostTests*)|(SafeDeleteProcessBoundaryTests*)|(SafeDeleteTrackedPathDifferentialTests*)|(TempRootSweepAnchoredDeleteTests*)|(UnsafeDeleteRecoveryTests*)/*",
 "build": "bin-cut16-antiphon-tests-checkpoints-contracts",
 "state": "red",
 "exitCode": 1,
 "slot": "granted",
 "slotReason": null,
 "waitedSeconds": 0,
 "executedSeconds": 147.5049521,
 "wallSeconds": 147.5252412,
 "terminalReason": null,
 "executed": 213,
 "passed": 212,
 "failed": 1,
 "skipped": 4,
 "reruns": 0,
 "trx": "/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-120547-68fb/rows/CP-merge-subset-antiphon.tests.checkpoints.contracts/run.trx",
 "seconds": 147.5250339,
 "line": "CHECKPOINT CP-merge-subset-antiphon.tests.checkpoints.contracts commit=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 build=ok filter=/*/*/(AnchoredPathDeleteWitnessTests*)|(C1981LeaseTempDriverTests*)|(CheckpointAdmissionGitContractTests*)|(CheckpointBoundedReaderTests*)|(CheckpointCleanSourceBuildContractTests*)|(CheckpointColdBuildTests*)|(CheckpointCrossShaParityTests*)|(CheckpointFixtureGitEnvironmentTests*)|(CheckpointFixtureProcessTests*)|(CheckpointGitExecutableTests*)|(CheckpointGitFidelityTests*)|(CheckpointHeadSourceInProcessTests*)|(CheckpointHeldHandleTests*)|(CheckpointLargeStampTests*)|(CheckpointOwnedOutputTests*)|(CheckpointRecoveryFixtureTests*)|(CheckpointRecoveryLinuxTests*)|(CheckpointRepeatBuildIsolationTests*)|(CheckpointRepeatHostTests*)|(CheckpointScriptedBuildFidelityTests*)|(CheckpointShadowCustodyTests*)|(CheckpointSourceGitBoundsTests*)|(CheckpointSourceStateTests*)|(CheckpointStatePublicationTests*)|(CheckpointStepDeadlineProcessContractTests*)|(CheckpointTempLifecycleTests*)|(CheckpointTerminalReceiptTests*)|(CheckpointTrackedBaselineBuildContractTests*)|(CheckpointWindowsReadModeTests*)|(DetachedLauncherTests*)|(EvidenceFolderGitContractTests*)|(OutputCleanupContractTests*)|(RerunFilterHostTests*)|(SafeDeleteProcessBoundaryTests*)|(SafeDeleteTrackedPathDifferentialTests*)|(TempRootSweepAnchoredDeleteTests*)|(UnsafeDeleteRecoveryTests*)/* executed=213 passed=212 failed=1 skipped=4 trx=/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-120547-68fb/rows/CP-merge-subset-antiphon.tests.checkpoints.contracts/run.trx slot=granted waited=0s dirty=0 source=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 sourceState=clean buildSource=verified sourceMode=strict trxSha256=10b2a9a63e3dbefdcc1fe1b089df2534c1f03c2ed2473c5798ca1641194bb1c6",
 "failures": [
  {
   "name": "Antiphon.Tests.Checkpoints.CheckpointOwnedOutputTests.changed_inventory_is_refused",
   "message": "IOException: No such process : '/proc/15704/stat'",
   "stackTrace": "   at System.IO.Strategies.BufferedFileStreamStrategy.ReadSpan(Span`1 destination, ArraySegment`1 arraySegment)\n   at System.IO.StreamReader.ReadBuffer()\n   at System.IO.File.ReadAllText(String path, Encoding encoding)\n   at Antiphon.HostCleanup.Checkpoints.LinuxCheckpointNativePlatform.StartToken(Int32 pid, Process process) in /work/worktrees/ws-29-d7/src/Antiphon.HostCleanup.Native.Linux/LinuxCheckpointNativePlatform.cs:line 21\n   at Antiphon.HostCleanup.Checkpoints.CheckpointNativeIo.Process(Int32 pid) in /work/worktrees/ws-29-d7/src/Antiphon.HostCleanup/Checkpoints/CheckpointNativeIo.cs:line 28\n   at Antiphon.Checkpoints.ProcessIdentityProbe.Capture(Int32 pid) in /work/worktrees/ws-29-d7/src/Antiphon.HostCleanup/Checkpoints/ProcessIdentity.cs:line 22\n   at Antiphon.Tests.Checkpoints.CheckpointTestScope.Register(Process process) in /work/worktrees/ws-29-d7/tests/Antiphon.Tests/Checkpoints/CheckpointTestScope.cs:line 104\n   at Antiphon.Tests.Checkpoints.CheckpointTestBase.RegisterCheckpointChild(Process child) in /work/worktrees/ws-29-d7/tests/Antiphon.Tests/Checkpoints/CheckpointTestScope.cs:line 488\n   at Antiphon.Tests.Checkpoints.CheckpointOwnedOutputTests.InitRepo() in /work/worktrees/ws-29-d7/tests/Antiphon.Tests.Checkpoints.Contracts/Checkpoints/CheckpointOwnedOutputTests.cs:line 66\n   at Antiphon.Tests.Checkpoints.CheckpointOwnedOutputTests.changed_inventory_is_refused(String variant) in /work/worktrees/ws-29-d7/tests/Antiphon.Tests.Checkpoints.Contracts/Checkpoints/CheckpointOwnedOutputTests.cs:line 86\n   at System.RuntimeMethodHandle.InvokeMethod(Object target, Void** arguments, Signature sig, Boolean isConstructor)\n   at System.Reflection.MethodBaseInvoker.InvokeDirectByRefWithFewArgs(Object obj, Span`1 copyOfArgs, BindingFlags invokeAttr)\n   --- TUnit internals omitted (run with --detailed-stacktrace for full trace) ---",
   "stdOut": "",
   "baseline": null,
   "durationSeconds": 0.0625839
  }
 ],
 "rerunLines": [],
 "slowClasses": [
  {
   "className": "Antiphon.Tests.Checkpoints.CheckpointCrossShaParityTests",
   "seconds": 56.0346314,
   "tests": 1
  },
  {
   "className": "Antiphon.Tests.Checkpoi
```

- /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-120547-68fb/rows/CP-merge-subset-antiphon.tests.checkpoints.contracts/console.log sha256 490daaa791c57ea883f668673ce7b03fb44b95f50d84bd074d35f7622e67e65a bytes 4104
- /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-120547-68fb/rows/CP-merge-subset-antiphon.tests.checkpoints.contracts/run.trx sha256 10b2a9a63e3dbefdcc1fe1b089df2534c1f03c2ed2473c5798ca1641194bb1c6 bytes 397106
- /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-120547-68fb/rows/CP-merge-subset-antiphon.tests.checkpoints.contracts/failures.md sha256 44c6b11793ccc486c9bc6c1d7f281534f420bde91aef93c51c860d13bb4048f6 bytes 3084

Console (verbatim, failure block):

```
failed changed_inventory_is_refused(reused) (62ms)
  TUnit.Engine.Exceptions.TestFailedException: [Test Failure] IOException: No such process : '/proc/15704/stat'
    at System.IO.Strategies.BufferedFileStreamStrategy.ReadSpan(Span`1 destination, ArraySegment`1 arraySegment)
    at System.IO.StreamReader.ReadBuffer()
    at System.IO.File.ReadAllText(String path, Encoding encoding)
    at Antiphon.HostCleanup.Checkpoints.LinuxCheckpointNativePlatform.StartToken(Int32 pid, Process process) in /work/worktrees/ws-29-d7/src/Antiphon.HostCleanup.Native.Linux/LinuxCheckpointNativePlatform.cs:21
    at Antiphon.HostCleanup.Checkpoints.CheckpointNativeIo.Process(Int32 pid) in /work/worktrees/ws-29-d7/src/Antiphon.HostCleanup/Checkpoints/CheckpointNativeIo.cs:28
    at Antiphon.Checkpoints.ProcessIdentityProbe.Capture(Int32 pid) in /work/worktrees/ws-29-d7/src/Antiphon.HostCleanup/Checkpoints/ProcessIdentity.cs:22
    at Antiphon.Tests.Checkpoints.CheckpointTestScope.Register(Process process) in /work/worktrees/ws-29-d7/tests/Antiphon.Tests/Checkpoints/CheckpointTestScope.cs:104
    at Antiphon.Tests.Checkpoints.CheckpointTestBase.RegisterCheckpointChild(Process child) in /work/worktrees/ws-29-d7/tests/Antiphon.Tests/Checkpoints/CheckpointTestScope.cs:488
    at Antiphon.Tests.Checkpoints.CheckpointOwnedOutputTests.InitRepo() in /work/worktrees/ws-29-d7/tests/Antiphon.Tests.Checkpoints.Contracts/Checkpoints/CheckpointOwnedOutputTests.cs:66
    at Antiphon.Tests.Checkpoints.CheckpointOwnedOutputTests.changed_inventory_is_refused(String variant) in /work/worktrees/ws-29-d7/tests/Antiphon.Tests.Checkpoints.Contracts/Checkpoints/CheckpointOwnedOutputTests.cs:86
    at System.RuntimeMethodHandle.InvokeMethod(Object target, Void** arguments, Signature sig, Boolean isConstructor)
    at System.Reflection.MethodBaseInvoker.InvokeDirectByRefWithFewArgs(Object obj, Span`1 copyOfArgs, BindingFlags invokeAttr)
       --- TUnit internals omitted (run with --detailed-stacktrace for full trace) ---
skipped windows_sharing_violation_retries_then_adopts (16ms)
  CARD-1318 Windows custody hardening
skipped windows_copied_old_change_time_is_adopted (3ms)
  CARD-1318 Windows copy change time
skipped windows_set_clock_and_foreign_dacl_are_not_adopted (2ms)
  CARD-1318 Windows custody hardening
skipped windows_seal_adopts_an_overwrite_before_exit_and_keeps_a_later_write (15ms)
  CARD-1310 Windows output custody
checkpoint executor failed: refused: unrecorded-existing
canceled: caller-requested
canceled: caller-requested
HTML test report written to: /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-120547-68fb/rows/CP-merge-subset-antiphon.tests.checkpoints.contracts/Antiphon.Tests.Checkpoints.Contracts-linux-net9.0-report.html

  In process file artifacts produced:
    - /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-120547-68fb/rows/CP-merge-subset-antiphon.tests.checkpoints.contracts/Antiphon.Tests.Checkpoints.Contracts-linux-net9.0-report.html
    - /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-120547-68fb/rows/CP-merge-subset-antiphon.tests.checkpoints.contracts/run.trx

Test run summary: Failed! - /work/worktrees/ws-29-d7/tests/Antiphon.Tests.Checkpoints.Contracts/bin/Debug/net9.0/Antiphon.Tests.Checkpoints.Contracts.dll (net9.0|x64)
  total: 217
  failed: 1
  succeeded: 212
  skipped: 4
  duration: 2m 16s 315ms

```

TRX failed records:

```xml
<UnitTestResult executionId="924360a7-3a6c-4778-9465-d97334d246a9" testId="cf9c1287-c128-403e-b02c-a0bca238660e" testName="changed_inventory_is_refused(reused)" computerName="331702c4d544" duration="00:00:00.0625839" startTime="2026-12-25T12:06:59.3163185+00:00" endTime="2026-12-25T12:06:59.3789024+00:00" testType="13CDC9D9-DDB5-4fa4-A97D-D965CCFC6D4B" outcome="Failed" testListId="8C84FA94-04C1-424b-9868-57A2D4851A1D" relativeResultsDirectory="924360a7-3a6c-4778-9465-d97334d246a9">
      <Output>
        <ErrorInfo>
          <Message>IOException: No such process : '/proc/15704/stat'</Message>
          <StackTrace>   at System.IO.Strategies.BufferedFileStreamStrategy.ReadSpan(Span`1 destination, ArraySegment`1 arraySegment)
   at System.IO.StreamReader.ReadBuffer()
   at System.IO.File.ReadAllText(String path, Encoding encoding)
   at Antiphon.HostCleanup.Checkpoints.LinuxCheckpointNativePlatform.StartToken(Int32 pid, Process process) in /work/worktrees/ws-29-d7/src/Antiphon.HostCleanup.Native.Linux/LinuxCheckpointNativePlatform.cs:line 21
   at Antiphon.HostCleanup.Checkpoints.CheckpointNativeIo.Process(Int32 pid) in /work/worktrees/ws-29-d7/src/Antiphon.HostCleanup/Checkpoints/CheckpointNativeIo.cs:line 28
   at Antiphon.Checkpoints.ProcessIdentityProbe.Capture(Int32 pid) in /work/worktrees/ws-29-d7/src/Antiphon.HostCleanup/Checkpoints/ProcessIdentity.cs:line 22
   at Antiphon.Tests.Checkpoints.CheckpointTestScope.Register(Process process) in /work/worktrees/ws-29-d7/tests/Antiphon.Tests/Checkpoints/CheckpointTestScope.cs:line 104
   at Antiphon.Tests.Checkpoints.CheckpointTestBase.RegisterCheckpointChild(Process child) in /work/worktrees/ws-29-d7/tests/Antiphon.Tests/Checkpoints/CheckpointTestScope.cs:line 488
   at Antiphon.Tests.Checkpoints.CheckpointOwnedOutputTests.InitRepo() in /work/worktrees/ws-29-d7/tests/Antiphon.Tests.Checkpoints.Contracts/Checkpoints/CheckpointOwnedOutputTests.cs:line 66
   at Antiphon.Tests.Checkpoints.CheckpointOwnedOutputTests.changed_inventory_is_refused(String variant) in /work/worktrees/ws-29-d7/tests/Antiphon.Tests.Checkpoints.Contracts/Checkpoints/CheckpointOwnedOutputTests.cs:line 86
   at System.RuntimeMethodHandle.InvokeMethod(Object target, Void** arguments, Signature sig, Boolean isConstructor)
   at System.Reflection.MethodBaseInvoker.InvokeDirectByRefWithFewArgs(Object obj, Span`1 copyOfArgs, BindingFlags invokeAttr)
   --- TUnit internals omitted (run with --detailed-stacktrace for full trace) ---</StackTrace>
        </ErrorInfo>
      </Output>
    </UnitTestResult>
<Counters total="217" executed="213" passed="212" failed="1" error="0" timeout="0" aborted="0" inconclusive="0" passedButRunAborted="0" notRunnable="0" notExecuted="4" disconnected="0" warning="0" completed="0" inProgress="0" pending="0" />
```

failures.md:

```
## Antiphon.Tests.Checkpoints.CheckpointOwnedOutputTests.changed_inventory_is_refused
outcome: Failed
durationSeconds: 0.0625839
baseline: n/a
message:
IOException: No such process : '/proc/15704/stat'
stack:
   at System.IO.Strategies.BufferedFileStreamStrategy.ReadSpan(Span`1 destination, ArraySegment`1 arraySegment)
   at System.IO.StreamReader.ReadBuffer()
   at System.IO.File.ReadAllText(String path, Encoding encoding)
   at Antiphon.HostCleanup.Checkpoints.LinuxCheckpointNativePlatform.StartToken(Int32 pid, Process process) in /work/worktrees/ws-29-d7/src/Antiphon.HostCleanup.Native.Linux/LinuxCheckpointNativePlatform.cs:line 21
   at Antiphon.HostCleanup.Checkpoints.CheckpointNativeIo.Process(Int32 pid) in /work/worktrees/ws-29-d7/src/Antiphon.HostCleanup/Checkpoints/CheckpointNativeIo.cs:line 28
   at Antiphon.Checkpoints.ProcessIdentityProbe.Capture(Int32 pid) in /work/worktrees/ws-29-d7/src/Antiphon.HostCleanup/Checkpoints/ProcessIdentity.cs:line 22
   at Antiphon.Tests.Checkpoints.CheckpointTestScope.Register(Process process) in /work/worktrees/ws-29-d7/tests/Antiphon.Tests/Checkpoints/CheckpointTestScope.cs:line 104
   at Antiphon.Tests.Checkpoints.CheckpointTestBase.RegisterCheckpointChild(Process child) in /work/worktrees/ws-29-d7/tests/Antiphon.Tests/Checkpoints/CheckpointTestScope.cs:line 488
   at Antiphon.Tests.Checkpoints.CheckpointOwnedOutputTests.InitRepo() in /work/worktrees/ws-29-d7/tests/Antiphon.Tests.Checkpoints.Contracts/Checkpoints/CheckpointOwnedOutputTests.cs:line 66
   at Antiphon.Tests.Checkpoints.CheckpointOwnedOutputTests.changed_inventory_is_refused(String variant) in /work/worktrees/ws-29-d7/tests/Antiphon.Tests.Checkpoints.Contracts/Checkpoints/CheckpointOwnedOutputTests.cs:line 86
   at System.RuntimeMethodHandle.InvokeMethod(Object target, Void** arguments, Signature sig, Boolean isConstructor)
   at System.Reflection.MethodBaseInvoker.InvokeDirectByRefWithFewArgs(Object obj, Span`1 copyOfArgs, BindingFlags invokeAttr)
   --- TUnit internals omitted (run with --detailed-stacktrace for full trace) ---
stdout:

rerun:
# POSIX sh
dotnet run --project tools/Antiphon.Checkpoints -- row --name CP-merge-subset-antiphon.tests.checkpoints.contracts --project tests/Antiphon.Tests.Checkpoints.Contracts --output-path bin-cut16-antiphon-tests-checkpoints-contracts/ --filter '/*/*/CheckpointOwnedOutputTests/changed_inventory_is_refused' --no-build --expected-source-sha 5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0
# PowerShell 7.3+
& { $PSNativeCommandArgumentPassing = 'Standard'; dotnet run --project tools/Antiphon.Checkpoints -- row --name CP-merge-subset-antiphon.tests.checkpoints.contracts --project tests/Antiphon.Tests.Checkpoints.Contracts --output-path bin-cut16-antiphon-tests-checkpoints-contracts/ --filter '/*/*/CheckpointOwnedOutputTests/changed_inventory_is_refused' --no-build --expected-source-sha 5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 }
dotnet run --project tests/Antiphon.Tests.Checkpoints.Contracts --no-build -- --treenode-filter "/*/*/CheckpointOwnedOutputTests/changed_inventory_is_refused"


```

## Antiphon.Tests.Invariants.ShellFixtureLineEndingContractTests.Shell_scripts_are_forced_lf_by_gitattributes

Row CP-invariants-antiphon.tests.invariants, run 20261225-111410-eef0, whole-row rerun 20261225-120256-4173

Judgement: LOAD: TaskCanceledException in Process.WaitForExitAsync for a scratch-repo git call (55.4 s) at load ~44; passed alone (0.43 s). Fails under load.

Group report row entry (/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/report.json, sha256 a9f19cf58712209d1b3f5f693267f81c9b483e898405c521bc163874104c8f4a):

```json
{
 "id": "CP-invariants-antiphon.tests.invariants",
 "group": "other",
 "filter": "/*/*.Invariants/*/*",
 "build": "bin-cut16-antiphon-tests-invariants",
 "state": "red",
 "exitCode": 1,
 "slot": "granted",
 "slotReason": null,
 "waitedSeconds": 88,
 "executedSeconds": 140.3186485,
 "wallSeconds": 228.5192651,
 "terminalReason": null,
 "executed": 296,
 "passed": 295,
 "failed": 1,
 "skipped": 0,
 "reruns": 0,
 "trx": "/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/rows/CP-invariants-antiphon.tests.invariants/run.trx",
 "seconds": 228.5192588,
 "line": "CHECKPOINT CP-invariants-antiphon.tests.invariants commit=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 build=ok filter=/*/*.Invariants/*/* executed=296 passed=295 failed=1 skipped=0 trx=/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/rows/CP-invariants-antiphon.tests.invariants/run.trx slot=granted waited=88s dirty=0 source=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 sourceState=clean buildSource=verified sourceMode=strict trxSha256=94d079c39731d146da3ec78cd85c6e27c9090029df43d730868b64cdc6ac2883",
 "failures": [
  {
   "name": "Antiphon.Tests.Invariants.ShellFixtureLineEndingContractTests.Shell_scripts_are_forced_lf_by_gitattributes",
   "message": "TaskCanceledException: A task was canceled.",
   "stackTrace": "   at System.Diagnostics.Process.WaitForExitAsync(CancellationToken cancellationToken)\n   at Antiphon.Tests.Invariants.ShellFixtureLineEndingContractTests.Git(String root, String[] arguments) in /work/worktrees/ws-29-d7/tests/Antiphon.Tests.Invariants/ShellFixtureLineEndingContractTests.cs:line 170\n   at Antiphon.Tests.Invariants.ShellFixtureLineEndingContractTests.Git(String root, String[] arguments) in /work/worktrees/ws-29-d7/tests/Antiphon.Tests.Invariants/ShellFixtureLineEndingContractTests.cs:line 178\n   at Antiphon.Tests.Invariants.ShellFixtureLineEndingContractTests.ScratchRepository.Initialize() in /work/worktrees/ws-29-d7/tests/Antiphon.Tests.Invariants/ShellFixtureLineEndingContractTests.cs:line 189\n   at Antiphon.Tests.Invariants.ShellFixtureLineEndingContractTests.Shell_scripts_are_forced_lf_by_gitattributes() in /work/worktrees/ws-29-d7/tests/Antiphon.Tests.Invariants/ShellFixtureLineEndingContractTests.cs:line 31\n   --- TUnit internals omitted (run with --detailed-stacktrace for full trace) ---",
   "stdOut": "",
   "baseline": null,
   "durationSeconds": 55.3523978
  }
 ],
 "rerunLines": [],
 "slowClasses": [
  {
   "className": "Antiphon.Tests.Invariants.PlanCoverageBindingInvariantTests",
   "seconds": 108.9111561,
   "tests": 3
  },
  {
   "className": "Antiphon.Tests.Invariants.ShellFixtureLineEndingContractTests",
   "seconds": 56.907501599999996,
   "tests": 2
  },
  {
   "className": "Antiphon.Tests.Invariants.PostgresConnectionPolicyGuardTests",
   "seconds": 40.1798276,
   "tests": 6
  },
  {
   "className": "Antiphon.Tests.Invariants.BuildSlotClientClockGuardTests",
   "seconds": 38.573341400000004,
   "tests": 12
  },
  {
   "className": "Antiphon.Tests.Invariants.AdditiveMigrationRuleWitnessTests",
   "seconds": 24.533283700000002,
   "tests": 8
  },
  {
   "className": "Antiphon.Tests.Invariants.HostedPumpCancellationGuardTests",
   "seconds": 21.185552899999998,
   "tests": 10
  },
  {
   "className": "Antiphon.Tests.Invariants.HerdrBoundaryGuardTests",
   "seconds": 16.429425400000003,
   "tests": 4
  },
  {
   "className": "Antiphon.Tests.Invariants.CodexBoundaryGuardTests",
   "seconds": 15.8679401,
   "tests": 5
  },
  {
   "className": "Antiphon.Tests.Invariants.ProcessSpawnTimeoutPolicyTests",
   "seconds": 13.5647237,
   "tests": 2
  },
  {
   "className": "Antiphon.Tests.Invariants.AgentContextContractTests",
   "seconds": 13.0527982,
   "tests": 10
  },
  {
   "className": "Antiphon.Tests.Invariants.CodexRunnerBoundaryGuardTests",
   "seconds": 10.3081618,
   "tests": 5
  },
  {
   "className": "Antiphon.Tests.Invariants.LinkedTestHelperClosureTests",
   "seconds": 10.0001569,
   "tests": 3
  },
  {
   "className": "Antiphon.Tests.Invariants.TestFixtureCleanupGuardTests",
   "seconds": 9.6440999,
   "tests": 1
  },
  {
   "className": "Antiphon.Tests.Invariants.BlockedTaskParkProjectionTests",
   "seconds": 7.382627299999999,
   "tests": 2
  },
  {
   "className": "Antiphon.Tests.Invariants.AppHostBrokerSourceGuardTests",
   "seconds": 6.8917517,
   "tests": 2
  },
  {
   "className": "Antiphon.Tests.Invariants.DelegationHarnessCensusTests",
   "seconds": 4.936331099999999,
   "tests": 7
  },
  {
   "className": "Antiphon.Tests.Invariants.CheckpointToolProjectContractTests",
   "seconds": 4.3670192000000005,
   "tests": 11
  },
  {
   "className": "Antiphon.Tests.Invariants.E2EArtifactPathGuardTests",
   "seconds": 3.5811069,
   "tests": 6
  },
  {
   "className": "Antiphon.Tests.Invariants.HerdrRunnerBoundaryGuardTests",
   "seconds": 3.1256372,
   "tests": 5
  },
  {
   "className": "Antiphon.Tests.Invariants.LinuxOnlyExpectedSkipClosureTests",
   "seconds": 2.1510205,
   "tests": 1
  },
  {
   "className": "Antiphon.Tests.Invariants.EvidencePolicyWorkflowTests",
   "seconds": 2.0035184,
   "tests": 4
  },
  {
   "className": "Antiphon.Tests.Invariants.DockerStackDocumentationTests",
   "seconds": 1.6120880999999998,
   "tests": 22
  },
  {
   "className": "Antiphon.Tests.Invariants.PackageVersionPinContractTests",
   "seconds": 1.4638080000000002,
   "tests": 2
  },
  {
   "className": "Antiphon.Tests.Invariants.DockerDeliveryObservationInvariantTests",
   "seconds": 1.1671665,
   "tests": 1
  },
  {
   "className": "Antiphon.Tests.Invariants.ReviewTestQualityChecklistWitnessTests",
   "seconds": 0.8712362,
   "tests": 4
  },
  {
   "className": "Antiphon.Tests.Invariants.TestProjectSolutionMembershipTests",
   "seconds": 0.8194759,
   "tests": 3
  },
  {
   "className": "Antiphon.Tests.Invariants.OrchestratorInstructionsGuidanceTests",
   "seconds": 0.7754938,
   "tests": 6
  },
  {
   "className": "Antiphon.Tests.Invariants.RcProjectCategoryCatalog
```

- /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/rows/CP-invariants-antiphon.tests.invariants/console.log sha256 85ae0719b85dc18839c13c4b487c6f193f7924b8b9ae52268fa65741d5364f3b bytes 2670
- /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/rows/CP-invariants-antiphon.tests.invariants/run.trx sha256 94d079c39731d146da3ec78cd85c6e27c9090029df43d730868b64cdc6ac2883 bytes 511168
- /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/rows/CP-invariants-antiphon.tests.invariants/failures.md sha256 c743e987271be846c1b4f9912cfae3f240350684c138a023bbc21efb2382edee bytes 2256

Console (verbatim, failure block):

```
failed Shell_scripts_are_forced_lf_by_gitattributes (55s 352ms)
  TUnit.Engine.Exceptions.TestFailedException: [Test Failure] TaskCanceledException: A task was canceled.
    at System.Diagnostics.Process.WaitForExitAsync(CancellationToken cancellationToken)
    at Antiphon.Tests.Invariants.ShellFixtureLineEndingContractTests.Git(String root, String[] arguments) in /work/worktrees/ws-29-d7/tests/Antiphon.Tests.Invariants/ShellFixtureLineEndingContractTests.cs:170
    at Antiphon.Tests.Invariants.ShellFixtureLineEndingContractTests.Git(String root, String[] arguments) in /work/worktrees/ws-29-d7/tests/Antiphon.Tests.Invariants/ShellFixtureLineEndingContractTests.cs:178
    at Antiphon.Tests.Invariants.ShellFixtureLineEndingContractTests.ScratchRepository.Initialize() in /work/worktrees/ws-29-d7/tests/Antiphon.Tests.Invariants/ShellFixtureLineEndingContractTests.cs:189
    at Antiphon.Tests.Invariants.ShellFixtureLineEndingContractTests.Shell_scripts_are_forced_lf_by_gitattributes() in /work/worktrees/ws-29-d7/tests/Antiphon.Tests.Invariants/ShellFixtureLineEndingContractTests.cs:31
       --- TUnit internals omitted (run with --detailed-stacktrace for full trace) ---
HTML test report written to: /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/rows/CP-invariants-antiphon.tests.invariants/Antiphon.Tests.Invariants-linux-net9.0-report.html

  In process file artifacts produced:
    - /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/rows/CP-invariants-antiphon.tests.invariants/Antiphon.Tests.Invariants-linux-net9.0-report.html
    - /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/rows/CP-invariants-antiphon.tests.invariants/run.trx

Test run summary: Failed! - /work/worktrees/ws-29-d7/tests/Antiphon.Tests.Invariants/bin/Debug/net9.0/Antiphon.Tests.Invariants.dll (net9.0|x64)
  total: 296
  failed: 1
  succeeded: 295
  skipped: 0
  duration: 2m 10s 928ms

```

TRX failed records:

```xml
<UnitTestResult executionId="ed437c1e-8e17-4f32-b08e-b571d75882c0" testId="2e347905-c73b-94a7-03c4-e7667142b412" testName="Shell_scripts_are_forced_lf_by_gitattributes" computerName="331702c4d544" duration="00:00:55.3523978" startTime="2026-12-25T11:23:21.8114817+00:00" endTime="2026-12-25T11:24:17.1638795+00:00" testType="13CDC9D9-DDB5-4fa4-A97D-D965CCFC6D4B" outcome="Failed" testListId="8C84FA94-04C1-424b-9868-57A2D4851A1D" relativeResultsDirectory="ed437c1e-8e17-4f32-b08e-b571d75882c0">
      <Output>
        <ErrorInfo>
          <Message>TaskCanceledException: A task was canceled.</Message>
          <StackTrace>   at System.Diagnostics.Process.WaitForExitAsync(CancellationToken cancellationToken)
   at Antiphon.Tests.Invariants.ShellFixtureLineEndingContractTests.Git(String root, String[] arguments) in /work/worktrees/ws-29-d7/tests/Antiphon.Tests.Invariants/ShellFixtureLineEndingContractTests.cs:line 170
   at Antiphon.Tests.Invariants.ShellFixtureLineEndingContractTests.Git(String root, String[] arguments) in /work/worktrees/ws-29-d7/tests/Antiphon.Tests.Invariants/ShellFixtureLineEndingContractTests.cs:line 178
   at Antiphon.Tests.Invariants.ShellFixtureLineEndingContractTests.ScratchRepository.Initialize() in /work/worktrees/ws-29-d7/tests/Antiphon.Tests.Invariants/ShellFixtureLineEndingContractTests.cs:line 189
   at Antiphon.Tests.Invariants.ShellFixtureLineEndingContractTests.Shell_scripts_are_forced_lf_by_gitattributes() in /work/worktrees/ws-29-d7/tests/Antiphon.Tests.Invariants/ShellFixtureLineEndingContractTests.cs:line 31
   --- TUnit internals omitted (run with --detailed-stacktrace for full trace) ---</StackTrace>
        </ErrorInfo>
      </Output>
    </UnitTestResult>
<Counters total="296" executed="296" passed="295" failed="1" error="0" timeout="0" aborted="0" inconclusive="0" passedButRunAborted="0" notRunnable="0" notExecuted="0" disconnected="0" warning="0" completed="0" inProgress="0" pending="0" />
```

failures.md:

```
## Antiphon.Tests.Invariants.ShellFixtureLineEndingContractTests.Shell_scripts_are_forced_lf_by_gitattributes
outcome: Failed
durationSeconds: 55.3523978
baseline: n/a
message:
TaskCanceledException: A task was canceled.
stack:
   at System.Diagnostics.Process.WaitForExitAsync(CancellationToken cancellationToken)
   at Antiphon.Tests.Invariants.ShellFixtureLineEndingContractTests.Git(String root, String[] arguments) in /work/worktrees/ws-29-d7/tests/Antiphon.Tests.Invariants/ShellFixtureLineEndingContractTests.cs:line 170
   at Antiphon.Tests.Invariants.ShellFixtureLineEndingContractTests.Git(String root, String[] arguments) in /work/worktrees/ws-29-d7/tests/Antiphon.Tests.Invariants/ShellFixtureLineEndingContractTests.cs:line 178
   at Antiphon.Tests.Invariants.ShellFixtureLineEndingContractTests.ScratchRepository.Initialize() in /work/worktrees/ws-29-d7/tests/Antiphon.Tests.Invariants/ShellFixtureLineEndingContractTests.cs:line 189
   at Antiphon.Tests.Invariants.ShellFixtureLineEndingContractTests.Shell_scripts_are_forced_lf_by_gitattributes() in /work/worktrees/ws-29-d7/tests/Antiphon.Tests.Invariants/ShellFixtureLineEndingContractTests.cs:line 31
   --- TUnit internals omitted (run with --detailed-stacktrace for full trace) ---
stdout:

rerun:
# POSIX sh
dotnet run --project tools/Antiphon.Checkpoints -- row --name CP-invariants-antiphon.tests.invariants --project tests/Antiphon.Tests.Invariants --output-path bin-cut16-antiphon-tests-invariants/ --filter '/*/*/ShellFixtureLineEndingContractTests/Shell_scripts_are_forced_lf_by_gitattributes' --no-build --expected-source-sha 5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0
# PowerShell 7.3+
& { $PSNativeCommandArgumentPassing = 'Standard'; dotnet run --project tools/Antiphon.Checkpoints -- row --name CP-invariants-antiphon.tests.invariants --project tests/Antiphon.Tests.Invariants --output-path bin-cut16-antiphon-tests-invariants/ --filter '/*/*/ShellFixtureLineEndingContractTests/Shell_scripts_are_forced_lf_by_gitattributes' --no-build --expected-source-sha 5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 }
dotnet run --project tests/Antiphon.Tests.Invariants --no-build -- --treenode-filter "/*/*/ShellFixtureLineEndingContractTests/Shell_scripts_are_forced_lf_by_gitattributes"


```

