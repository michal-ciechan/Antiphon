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

