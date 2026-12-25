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

