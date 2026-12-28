# CARD-2859 Test host exits

The task brief supplies the design. A nonzero MTP exit vetoes a successful
report. Preserve each reader's explicit zero-test policy and distinguish a
controller's abnormal exit from an assertion failure. Process ownership stays
with the existing drivers, including the parallel CARD-0774 repairs.

- V-1 covers first runs and reruns, including passing, empty and missing TRX.
- V-2 runs the staged TUnit helper with TRX enabled through ProcessDriver.
  Observe exit 7 from Environment.Exit(1), then prove the host PID goes away
  on a deadline and on cancellation. Check the Linux lease is removed.
  Windows runs the same Controller_reaches_the_test_host method and its three
  arguments separately on the caller's host.
- V-3 covers discovery, nightly chunks and reporting, Linux groups, post-land
  shards, the contract helper, test-server and watched runs.
- V-4 covers live evidence publication and the land verifier.
- R-1 and R-2 cover matching impacted-classes globs and the Final guards.
  Windows-only contracts and Windows repetitions are caller-owned.
- V-5 covers the restart and release ledger, exact execution and the live
  GitHub command. Extend the native C1039_DescendantExit case to require a
  heartbeat for a job whose controller has exited. The existing native harness
  holds the child for one 5 s sample. CP-13 through CP-15 are the second
  pre-repair group for readers found during the audit.
- V-6 follows the result through the live roster command and Herdr state
  publication. CP-16 is the focused red and repair group for these two
  additional callers. It takes HerdrUpstreamCheckTests from CP-3 and
  LiveLaneDiscoveryTests from CP-7 to run each class just once in the
  repair group with one shared build. CP-14 verifies the native witness after making
  its literals readable by the OS witness checker. Its Windows cases remain
  caller-owned.
- Manual audit covers credit, held pipes, progress and process ownership.
  No source mutations are assigned.

## Performance budget

Run CP-1 through CP-4 before the repairs. Run the closed rows with analyzers
on after repairs. Share builds by project. All added decision tests run in
process with small local inputs. The three controller cases each need a
controller and its host, with the existing checkpoint process limiter.
Advance a fake deadline only after the host publishes its PID. Allow 60
seconds per case pending native measurements. Outside writes to owned output
are unsupported.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S2 | tests/Antiphon.Tests.Checkpoints | exits-1 | `/*/*/(RowRunnerTests*)\|(RerunPolicyTests*)/*` | V-1 | pass after repairs | 2 | 3 |
| CP-2 | S2 | tests/Antiphon.Tests.Checkpoints.Contracts | exits-2 | `/*/*/CheckpointTempLifecycleTests/*` | V-2 | pass after repairs | 1 | 3 |
| CP-3 | S2 | tests/Antiphon.Tests.Scripts | exits-3 | `/*/*/(NightlyChunkRunnerTests*)\|(NightlyDiscoveryParserTests*)\|(NightlyReportTests*)\|(LinuxTestsRunTests*)\|(PostLandEarlyWarningTests*)\|(WatchedTestRunTests*)\|(ServerTestsCommandTests*)/*` | V-3 | pass after repairs | 8 | 3 |
| CP-4 | S2 | tests/Antiphon.Tests | exits-4 | `/*/*/(LiveLaneEvidenceTests*)\|(LandVerificationBuildSlotTests*)/*` | V-4 | pass after repairs | 2 | 3 |
| CP-5 | S2 | tests/Antiphon.Tests.Checkpoints | exits-5 | `/*/*/CheckpointReceiptSafetyTests/*` | R-1 | pass after repairs | 1 | 3 |
| CP-6 | S2 | tests/Antiphon.Tests.Checkpoints.Contracts | exits-6 | `/*/*/(C1981LeaseTempDriverTests*)\|(CheckpointBoundedReaderTests*)\|(CheckpointFixtureGitEnvironmentTests*)\|(CheckpointFixtureProcessTests*)\|(CheckpointLargeStampTests*)\|(CheckpointRecoveryFixtureTests*)\|(CheckpointRecoveryLinuxTests*)\|(CheckpointRepeatHostTests*)\|(CheckpointShadowCustodyTests*)\|(CheckpointSourceGitBoundsTests*)\|(CheckpointStatePublicationTests*)\|(CheckpointStepDeadlineProcessContractTests*)\|(CheckpointTerminalReceiptTests*)\|(DetachedLauncherTests*)\|(RerunFilterHostTests*)\|(SafeDeleteProcessBoundaryTests*)\|(TempRootSweepAnchoredDeleteTests*)/*` | R-1 | pass after repairs | 17 | 6 |
| CP-7 | S2 | tests/Antiphon.Tests.Scripts | exits-7 | `/*/*/(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)\|(NightlyProbeSupervisorTests*)/*` | R-2 | pass after repairs | 4 | 3 |
| CP-8 | S2 | tests/Antiphon.Tests | exits-8 | `/*/*/(HostCleanupCheckpointReceiptTests*)\|(ProcessSpawnLimitTests*)\|(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(TestLaneCategoryGuardTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)/*` | R-2 | pass after repairs | 11 | 3 |
| CP-9 | S2 | tests/Antiphon.Tests.Invariants | exits-9 | `/*/*/(CheckpointToolProjectContractTests*)\|(TestFixtureCleanupGuardTests*)/*` | R-2 | pass after repairs | 2 | 3 |
| CP-10 | S2 | tests/Antiphon.SessionRunner.Tests | exits-10 | `/*/*/(C1677TempFamilyRegistryTests*)\|(ProcessSpawnLimitTests*)/*` | R-2 | pass after repairs | 2 | 3 |
| CP-11 | S2 | tests/Antiphon.Agents.Pty.Tests | exits-11 | `/*/*/ProcessSpawnLimitTests/*` | R-2 | pass after repairs | 1 | 3 |
| CP-12 | S2 | tests/Antiphon.Tests.AssemblyCensus | exits-12 | `/*/*/CheckpointLaneCensusTests/*` | R-2 | pass after repairs | 1 | 3 |
| CP-13 | S2 | tests/Antiphon.Tests.Release | credit | `/*/*/(QualificationRestartTests*)\|(RcExpectedSkipHistoryTests*)\|(ReleaseGateAuthorityContractTests*)/*` | V-5 | pass after repair | 3 | 2 |
| CP-14 | S2 | tests/Antiphon.Tests.Scripts | exact | `/*/*/(TestSelectionExecutionTests*)\|(NightlyNativeOwnershipTests*)\|(NightlyExecutionDiagnosticTests*)/*` | V-5 | pass after repair | 3 | 2 |
| CP-15 | S2 | tests/Antiphon.Tests | live | `/*/*/ReviewEngineScriptsTests/*` | V-5 | pass after repair | 1 | 1 |
| CP-16 | S2 | tests/Antiphon.Tests.Scripts | commands | `/*/*/(LiveLaneDiscoveryTests*)\|(HerdrUpstreamCheckTests*)/*` | V-6 | pass after repairs | 2 | 1 |
