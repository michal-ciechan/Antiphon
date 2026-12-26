# CARD-2743 supervisor admission verification

The repair follows Review a5279a3b. The supervisor alone decides whether to start the launch child.
At Windows admission, anything except verified absence from jobs must produce a durable refusal with zero launches and zero release slots. Outside writes to the private task root are unsupported. A later job assignment is outside the observation.

## Verification design

- V-1 checks the four probe states, refusal before launch and legacy Unix behavior. V-2 binds proof to run, PID and start, rejects stale or failed completion and checks the retry command. V-3 checks launch environment and diagnostics.
- R-1 covers affected callers, R-2 the skip, policy and process guards. R-3 covers repository invariants in Antiphon.Tests, including the graph and generated index. Run CP-8 separately with the CP-1 build to keep its receipt independent.
- V-4 requires Windows. Run CP-9 there after the native lock is free. Check the sentinel dies on close, the inside supervisor refuses and the outside supervisor reaches the invalid-record check. A Linux placement skip leaves V-4 open.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | all | `tests/Antiphon.Tests -> bin-job/` | job | `/*/*/(QualificationJobTests*)\|(QualificationSupervisorTests*)/*` | V-1, V-2, V-3 | all listed, 0 failed | 38 | 10 |
| CP-2 | all | CP-1 | callers | `/*/*/(C2070HostIndependentPathMatchTests*)\|(C2607ImpactReleaseTests*)\|(CardFilePrivacyGitTests*)\|(CardFilePrivacyPathTests*)\|(DesktopLegacyReleasePolicyUnitTests*)\|(HostCleanupReceiptTests*)\|(LandGraphLandRefreshTests*)\|(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)\|(QualificationStopTests*)\|(RcBridgeProbePlatformTests*)\|(RcQualificationStatusTests*)\|(RunCheckpointSourceScriptTests*)\|(RunnerRestartOsTests*)\|(RunnerWorktreeRetentionServiceUnitTests*)\|(SessionRunnerRuntimeTests*)\|(TestSelectionExecutionTests*)\|(VerifyPhoneHomeGrokScriptTests*)\|(VolumeRetirementContentTests*)\|(WindowsUnitPlatformAdmissionTests*)\|(ZombieCensusPlatformTests*)/*` | R-1 | all listed, 0 failed | 121 | 7 |
| CP-3 | all | CP-1 | policy | `/*/*/(ExpectedPlatformSkipRosterTests*)\|(TestClassificationPolicyTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(ProcessSpawnLimitTests*)/*` | R-2 | all listed, 0 failed | 138 | 4 |
| CP-4 | all | `tests/Antiphon.Tests.Invariants -> bin-closure/` | closure | `/*/*/(ExpectedPlatformSkipClosureTests*)\|(PerTaskFinalUnitLaneWitnessTests*)\|(TestFixtureCleanupGuardTests*)\|(LinuxOnlyExpectedSkipClosureTests*)/*` | R-2 | all listed, 0 failed | 4 | 3 |
| CP-5 | all | `tests/Antiphon.Tests.Scripts -> bin-scripts/` | scripts | `/*/*/(BootstrapCheckTests*)\|(CliLauncherTests*)\|(LiveLaneProjectIsolationTests*)\|(QualificationRestartTests*)/*` | R-1 | all listed, 0 failed | 102 | 4 |
| CP-6 | all | `tests/Antiphon.Agents.Pty.Tests -> bin-pty/` | pty | `/*/*/ProcessSpawnLimitTests/*` | R-2 | all listed, 0 failed | 1 | 3 |
| CP-7 | all | `tests/Antiphon.SessionRunner.Tests -> bin-runner/` | runner | `/*/*/ProcessSpawnLimitTests/*` | R-2 | all listed, 0 failed | 1 | 3 |
| CP-8 | all | CP-1 | invariants | `/*/*.Invariants/*/*` | R-2, R-3 | all listed, 0 failed | 362 | 6 |
| CP-9 | all | CP-1 | windows | `/*/*/(QualificationJobTests*)\|(ScriptHarnessWindowsOwnershipTests*)/*` | V-4 | all listed, 0 failed | 32 | 4 |
