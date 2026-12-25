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

