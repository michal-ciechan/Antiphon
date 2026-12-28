# CARD-0873 Linux lease disposal and CARD-0739 channel clock

Run CP-1 and CP-2 on the witness commit for the clock baseline and the leak.
Run CP-1 through CP-10 after the fix. The task's Final profile includes the
policy guards and the impacted classes for the lease source, tests and
Windows exclusions. Each class occurs once per project. No mutation controls
were assigned.

- V-1. Dispose a real Linux lease after a session leader named Antiphon.PtyHost
  has started its child. Both must exit while an unrelated peer with the same
  TMPDIR survives. On the witness commit the child survives.
- R-1. A second lease's host and child must survive. Preserve the marker,
  symlink, stop and termination contracts. Only Linux creates this handle.
- V-2. Keep all 44 ChannelBridge cases and compare wall times with the queue
  clock advancing at five times normal speed. Leave CheckNote unchanged.
- R-2. Check the checkpoint process contracts, classification and platform
  policy, launchers, process lanes, and release selection against the diff.
- Manual. Check the command, TMPDIR, start and parent of the four named
  processes in the investigation before stopping them individually. Check
  for exit. No other stale process or directory is in scope.

## Performance budget

Estimates are provisional on the busy Linux host. The investigation measured
139 seconds for the bridge and 68 to 71 with the clock. Use fresh checkpoint
TRX and build timings for this before/after pair. Each new Linux case owns
its private lease and launches setsid which execs a shell, one sleeping child,
and in V-1 one peer. Readiness comes from the child PID on stdout. The
five-second case limit covers startup and teardown, pending more samples
on ordinary CARD-0873 runs. The checkpoint tool limiter bounds concurrency.
Reuse one build per project per source. Expect under 30 minutes per group
excluding slot queues. The task gives 3600 seconds for execution.
Outside replacement of owned lease files is unsupported.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | tests/Antiphon.Tests | bridge | `/*/*/ChannelBridgeTests/*` | V-2 | pass | 44 | 3 |
| CP-2 | S1 | tests/Antiphon.Tests.Checkpoints.Contracts | lease | `/*/*/C1981LeaseTempDriverTests/*` | V-1, R-1 | pass after fix | 7 | 1 |
| CP-3 | S2 | tests/Antiphon.Tests.Checkpoints.Contracts | impact-1 | `/*/*/(CheckpointBoundedReaderTests*)\|(CheckpointFixtureProcessTests*)\|(CheckpointRecoveryLinuxTests*)\|(CheckpointSourceGitBoundsTests*)\|(CheckpointTerminalReceiptTests*)\|(DetachedLauncherTests*)\|(SafeDeleteProcessBoundaryTests*)\|(TempRootSweepAnchoredDeleteTests*)/*` | R-2 | pass | 8 | 3 |
| CP-4 | S2 | tests/Antiphon.Tests | impact-2 | `/*/*/(AntiphonCliLauncherTests*)\|(C1733AllocatorFixtureTests*)\|(C2607ImpactReleaseTests*)\|(ChangeAwareReleaseTests*)\|(CheckpointToolCommandTests*)\|(ImpactedClassesSelectorTests*)\|(LiveLaneCensusTests*)\|(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)\|(NightlyScriptsTests*)\|(ProcessSpawnLimitTests*)\|(QualificationTimingCaptureTests*)\|(RcFailedFirstExecutionTests*)\|(RcRunEvidenceTests*)\|(RcStoppedRunSeedTests*)\|(ReleaseCutTests*)\|(ReleaseGateAuthorityContractTests*)\|(ReleaseGateFollowupTests*)\|(ReleaseGatePublicationAuthorityTests*)\|(ReleaseGateRunTests*)\|(ReleaseGateStatusTests*)\|(ReleaseImpactEnvelopeTests*)\|(ReleasePromoteTests*)\|(TestLaneCategoryGuardTests*)\|(TestSelectionTests*)\|(TimeoutAuditTests*)\|(WindowsUnitPlatformAdmissionInvariantTests*)\|(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)/*` | R-2 | pass | 35 | 6 |
| CP-5 | S2 | tests/Antiphon.Tests | impact-3 | `/*/*/ReleaseGatePlatformTests/(C1686_LinuxOnlyCensus*)\|(LinuxOnlyWindowsExclusionPolicy*)` | R-2 | pass | 2 | 1 |
| CP-6 | S2 | tests/Antiphon.Agents.Pty.Tests | impact-4 | `/*/*/(ProcessSpawnLimitTests*)\|(NativeLinuxPolicyWitnessTests*)/*` | R-2 | pass | 2 | 1 |
| CP-7 | S2 | tests/Antiphon.SessionRunner.Tests | impact-5 | `/*/*/(ProcessSpawnLimitTests*)\|(NativeLinuxPolicyWitnessTests*)/*` | R-2 | pass | 2 | 1 |
| CP-8 | S2 | tests/Antiphon.Tests.AssemblyCensus | impact-6 | `/*/*/(CheckpointLaneCensusTests*)/*` | R-2 | pass | 1 | 3 |
| CP-9 | S2 | tests/Antiphon.Tests.Invariants | impact-7 | `/*/*/(TestFixtureCleanupGuardTests*)\|(TestProjectSolutionMembershipTests*)/*` | R-2 | pass | 2 | 1 |
| CP-10 | S2 | tests/Antiphon.Tests.Scripts | impact-8 | `/*/*/(CliLauncherTests*)\|(LinuxTestsRunTests*)\|(NightlyRunParityTests*)\|(RcProjectSelectionTests*)\|(NativeLinuxPolicyWitnessTests*)/*` | R-2 | pass | 5 | 2 |
