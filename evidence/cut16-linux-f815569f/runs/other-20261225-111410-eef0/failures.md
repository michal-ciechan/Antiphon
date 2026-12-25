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

