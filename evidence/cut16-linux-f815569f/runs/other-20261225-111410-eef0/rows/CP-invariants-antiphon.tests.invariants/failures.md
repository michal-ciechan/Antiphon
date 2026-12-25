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

