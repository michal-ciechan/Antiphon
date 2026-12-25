antiphon-checkpoints 20261225-121534-0315
--- checkpoint report ---
run: 20261225-121534-0315   manifest: /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-121534-0315/manifest.resolved.yaml
commit: 5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0  branch: feat/card-task-f815569f  worktree: /work/worktrees/ws-29-d7  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 state=clean buildSource=verified sourceMode=strict
CHECKPOINT CP-merge-subset-tests commit=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 build=ok filter=/*/*/(AgentTaskMidTurnRefineTests*)|(AttentionServiceTests*)|(BootStallDetectionTests*)|(C1514TaskLoadWindowTests*)|(Card1277PtyHostFixtureTests*)|(CodexBootPointerCanaryTests*)|(CodexCliObservationGapTests*)|(DelegationDispatchRecoveryBoundaryTests*)|(DelegationTestServicesTests*)|(DispatchBaseNotificationTests*)|(ExpectationDebtTests*)|(GrokRulesCompactionRecoveryTests*)|(GrokRulesReadyOrderingTests*)|(HostCleanupCheckpointReceiptTests*)|(ImpactedClassesSelectorTests*)|(LiveLaneRunnerTests*)|(NightlyCoreGoldenTests*)|(OperatorShutdownEndpointTests*)|(PhoneHomeRestartResumeTests*)|(PhoneHomeRollingRunnerTests*)|(PreDispatchFailureDeliveryTests*)|(ProcessSpawnLimitTests*)|(ReceiptScanDestinationIntegrationTests*)|(RefOnlyProductionCompositionTests*)|(RepoToplevelFidelityTests*)|(ReviewEvidenceRecoveryUnitTests*)|(RunnerDefaultMigrationTests*)|(ServerGitProcessTests*)|(StaleWorkingTranscriptWatchdogTests*)|(StandingSessionSwitchConcurrencyTests*)|(TaskProgressGitFidelityTests*)|(TestDbFixtureLifecycleTests*)|(TestTimingOperationLabelTests*)|(UnmarkedWaitingContractTests*)/* executed=1229 passed=1229 failed=0 skipped=0 trx=/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-121534-0315/rows/CP-merge-subset-tests/run.trx slot=granted waited=0s dirty=0 source=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 sourceState=clean buildSource=verified sourceMode=strict trxSha256=e9dfd742b5c7d5c5ed0d599431b930e70b7dd98ad303d861f73170182028df65
CHECKPOINT-TIMING CP-merge-subset-tests waited=0s executed=465.726s wall=465.743s
PHASES CP-merge-subset-tests slotWait=0s build=50.7624304s startup=30.4149254s testsWall=417.9800127s teardown=12.145208s hostWall=460.5401456s
SLOW CLASS Antiphon.Tests.Application.DelegationDispatchRecoveryBoundaryTests 301s tests=392 (CP-merge-subset-tests)
SLOW CLASS Antiphon.Tests.Application.AttentionServiceTests 285s tests=173 (CP-merge-subset-tests)
SLOW CLASS Antiphon.Tests.Application.C1514TaskLoadWindowTests 119s tests=8 (CP-merge-subset-tests)
SLOW CLASS Antiphon.Tests.Application.Codex.CodexCliObservationGapTests 109s tests=10 (CP-merge-subset-tests)
SLOW CLASS Antiphon.Tests.Application.StaleWorkingTranscriptWatchdogTests 101s tests=54 (CP-merge-subset-tests)
SLOW CLASS Antiphon.Tests.Application.BootStallDetectionTests 70s tests=59 (CP-merge-subset-tests)
SLOW CLASS Antiphon.Tests.Scripts.ImpactedClassesSelectorTests 67s tests=77 (CP-merge-subset-tests)
SLOW CLASS Antiphon.Tests.Application.DispatchBaseNotificationTests 61s tests=54 (CP-merge-subset-tests)
SLOW CLASS Antiphon.Tests.Application.PhoneHomeRollingRunnerTests 61s tests=34 (CP-merge-subset-tests)
BUDGET wall=522.344s execution=522.344s admissionOnly=0.000s
unlisted: none (the tool ran no other build or test command)
wall: 8m42s  sequential-equivalent: 7m45s  builds: 24  max-concurrent-builds: 1  rows: 1 green 0 red 0 skipped
outputs: none
evidence: /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-121534-0315/report.md
verdict: GREEN exit=0
