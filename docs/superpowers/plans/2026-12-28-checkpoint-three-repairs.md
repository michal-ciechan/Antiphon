# Checkpoint repairs for CARD-0770, CARD-0769 and CARD-0764

The [investigation](../../investigations/2026-12-28-old-test-cards.md) records the original behavior. Base is `923361441244356c5d919a0163e572e4dd03409c`.

- V-1. An explicit wait for a missing run returns exit 2 and the resolved path immediately.
- R-1. A starter creates the run directory before it publishes receipts. A directory that exists before state publication remains eligible for exit 75. Outside replacement of an owned directory is unsupported.
- V-2. The Windows command row must convey the original shell command, including quotes, through the process launch boundary. The portable witness observes the start information. On Windows, `RuntimePlatform` selects `cmd.exe` and `ProcessDriver` uses its normal Windows job process factory. The inner PowerShell command must print the quoted string and exit 23, which the row must report as a failure.
- R-2. The POSIX branch still passes a single script argument to `/bin/sh -lc`.
- V-3. A single passing baseline sample yields `UNPROVEN` in the failure classification, text file and reports.
- R-3. Reproduced and absent cases retain `INHERITED` and `NEW`. Sample the relevant class only once.
- R-4. Run the matching Linux impact rows and the policy, platform guidance, mechanical contract and layering guards. Native Windows impact selections remain pending on Windows.

The caller owns native Windows execution of CP-3. The 60-second method guard bounds one cmd.exe and one pwsh process. The portable cases start no children and create only isolated directory, log or TRX fixtures. The execution allowance is 3600 seconds. The assembly-census guard is the only selection with an unbounded build closure. Its invariant is that process-spawning checkpoint tests have the required assembly-local limiters. It can build the split-project graph and needs its own timing. No delivery, landing, lease or persistence lane is selected here.

PC-1 removes the missing-directory refusal in V-1. PC-2 restores the old list-based Windows transport in V-2. PC-3 restores `INTRODUCED` for the passing sample in V-3. These controls await SourceLanding Mutation.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | TimeoutMinutes |
|---|---|---|---|---|---|---|---:|---:|---:|
| CP-1 | Red | tests/Antiphon.Tests.Checkpoints | red | `/*/*/WaitCommandTests/wait_distinguishes_missing_run_from_unpublished_state` | V-1, R-1 | One failure before the fix | 2 | 1 | 60 |
| CP-2 | Final | tests/Antiphon.Tests.Checkpoints | portable | `/*/*/(BaselineComparerTests*)\|(CheckpointReceiptSafetyTests*)\|(RowRunnerTests*)\|(WaitCommandTests*)/*` | V-1–3, R-1–3, R-4 | Pass | 4 | 2 | 60 |
| CP-3 | Windows | tests/Antiphon.Tests.Checkpoints.Contracts | Windows | `/*/*/TimeoutProcessContractTests/windows_quoted_command_row_reports_the_inner_failure` | V-2 | Pass on native Windows | 1 | 1 | 60 |
| CP-4 | Red | tests/Antiphon.Tests.Checkpoints | red | `/*/*/RowRunnerTests/command_row_preserves_quotes_at_the_shell_boundary` | V-2, R-2 | One failure before the fix | 2 | 1 | 60 |
| CP-5 | Red | tests/Antiphon.Tests.Checkpoints | red | `/*/*/BaselineComparerTests/classifies_inherited_introduced_new` | V-3, R-3 | One failure before the fix | 1 | 1 | 60 |
| CP-6 | Final | tests/Antiphon.Agents.Pty.Tests | guards | `/*/*/ProcessSpawnLimitTests/*` | R-4 | Pass on Linux | 1 | 2 | 60 |
| CP-7 | Final | tests/Antiphon.SessionRunner.Tests | guards | `/*/*/ProcessSpawnLimitTests/*` | R-4 | Pass on Linux | 1 | 2 | 60 |
| CP-8 | Final | tests/Antiphon.Tests | guards | `/*/*/(C1729LayeringGuardTests*)\|(HostCleanupCheckpointReceiptTests*)\|(MechanicalPcContractTests*)\|(ProcessSpawnLimitTests*)\|(TaskPlatformGuidanceTests*)\|(TestClassificationGuardTests*)\|(TestClassificationPolicyTests*)\|(TestLaneCategoryGuardTests*)\|(WindowsUnitPlatformAdmissionInvariantTests*)/*` | R-4 | Pass on Linux | 9 | 2 | 60 |
| CP-9 | Final | tests/Antiphon.Tests.AssemblyCensus | guards | `/*/*/CheckpointLaneCensusTests/*` | R-4 | Pass on Linux | 1 | 4 | 60 |
| CP-10 | Final | tests/Antiphon.Tests.Checkpoints.Contracts | guards | `/*/*/(C1981LeaseTempDriverTests*)\|(CheckpointBoundedReaderTests*)\|(CheckpointCleanSourceBuildContractTests*)\|(CheckpointColdBuildTests*)\|(CheckpointCrossShaParityTests*)\|(CheckpointFixtureGitEnvironmentTests*)\|(CheckpointFixtureProcessTests*)\|(CheckpointLargeStampTests*)\|(CheckpointRecoveryFixtureTests*)\|(CheckpointRecoveryLinuxTests*)\|(CheckpointRepeatBuildIsolationTests*)\|(CheckpointRepeatHostTests*)\|(CheckpointScriptedBuildFidelityTests*)\|(CheckpointShadowCustodyTests*)\|(CheckpointSourceGitBoundsTests*)\|(CheckpointStatePublicationTests*)\|(CheckpointStepDeadlineProcessContractTests*)\|(CheckpointTempLifecycleTests*)\|(CheckpointTerminalReceiptTests*)\|(CheckpointTrackedBaselineBuildContractTests*)\|(DetachedLauncherTests*)\|(RerunFilterHostTests*)\|(SafeDeleteProcessBoundaryTests*)\|(TempRootSweepAnchoredDeleteTests*)\|(TimeoutProcessContractTests*)/*` | R-4 | Pass on Linux | 25 | 10 | 60 |
| CP-11 | Final | tests/Antiphon.Tests.Invariants | guards | `/*/*/(AgentContextContractTests*)\|(PlatformSkipGuardTests*)\|(TestFixtureCleanupGuardTests*)/*` | R-4 | Pass on Linux | 3 | 2 | 60 |
| CP-12 | Final | tests/Antiphon.Tests.Scripts | guards | `/*/*/CheckpointToolCommandTests/*` | R-4 | Pass on Linux | 1 | 2 | 60 |
