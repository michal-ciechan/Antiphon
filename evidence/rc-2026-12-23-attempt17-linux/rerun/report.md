antiphon-checkpoints 20261225-152929-a60a
--- checkpoint report ---
run: 20261225-152929-a60a   manifest: /work/worktrees/ws-25-d9/.antiphon/checkpoints/20261225-152929-a60a/manifest.resolved.yaml
commit: ac430b2136b95d525827fead9a718a3127a83e21  branch: feat/card-task-a654f1d4  worktree: /work/worktrees/ws-25-d9  host: Debian GNU/Linux 12 (bookworm) cores=24
source: ac430b2136b95d525827fead9a718a3127a83e21 state=clean buildSource=verified sourceMode=strict
CHECKPOINT CP-merge-subset-tests commit=ac430b2136b95d525827fead9a718a3127a83e21 build=ok filter=/*/*/(AgentTaskMidTurnRefineTests*)|(AttentionServiceTests*)|(BootStallDetectionTests*)|(C1514TaskLoadWindowTests*)|(Card1277PtyHostFixtureTests*)|(CodexBootPointerCanaryTests*)|(CodexCliObservationGapTests*)|(DelegationDispatchRecoveryBoundaryTests*)|(DelegationTestServicesTests*)|(DispatchBaseNotificationTests*)|(ExpectationDebtTests*)|(GrokRulesCompactionRecoveryTests*)|(GrokRulesReadyOrderingTests*)|(HostCleanupCheckpointReceiptTests*)|(ImpactedClassesSelectorTests*)|(LiveLaneRunnerTests*)|(NightlyCoreGoldenTests*)|(OperatorShutdownEndpointTests*)|(PhoneHomeRestartResumeTests*)|(PhoneHomeRollingRunnerTests*)|(PreDispatchFailureDeliveryTests*)|(ProcessSpawnLimitTests*)|(ReceiptScanDestinationIntegrationTests*)|(RefOnlyProductionCompositionTests*)|(RepoToplevelFidelityTests*)|(ReviewEvidenceRecoveryUnitTests*)|(RunnerDefaultMigrationTests*)|(ServerGitProcessTests*)|(StaleWorkingTranscriptWatchdogTests*)|(StandingSessionSwitchConcurrencyTests*)|(TaskProgressGitFidelityTests*)|(TestDbFixtureLifecycleTests*)|(TestTimingOperationLabelTests*)|(UnmarkedWaitingContractTests*)/* executed=1229 passed=1229 failed=0 skipped=0 trx=/work/worktrees/ws-25-d9/.antiphon/checkpoints/20261225-152929-a60a/rows/CP-merge-subset-tests/run.trx slot=granted waited=0s dirty=0 source=ac430b2136b95d525827fead9a718a3127a83e21 sourceState=clean buildSource=verified sourceMode=strict trxSha256=92e2670bb71deda6f24cd5eb063f3193c1cdca63ffcbf393fde9748bbc91e3f8
CHECKPOINT-TIMING CP-merge-subset-tests waited=0s executed=630.731s wall=630.749s
PHASES CP-merge-subset-tests slotWait=0s build=64.6884009s startup=109.0702795s testsWall=499.6316788s teardown=15.8325117s hostWall=624.53447s
SLOW CLASS Antiphon.Tests.Application.DelegationDispatchRecoveryBoundaryTests 367s tests=392 (CP-merge-subset-tests)
SLOW CLASS Antiphon.Tests.Application.AttentionServiceTests 279s tests=173 (CP-merge-subset-tests)
SLOW CLASS Antiphon.Tests.Application.C1514TaskLoadWindowTests 123s tests=8 (CP-merge-subset-tests)
SLOW CLASS Antiphon.Tests.Application.Codex.CodexCliObservationGapTests 120s tests=10 (CP-merge-subset-tests)
SLOW CLASS Antiphon.Tests.Application.StaleWorkingTranscriptWatchdogTests 104s tests=54 (CP-merge-subset-tests)
SLOW CLASS Antiphon.Tests.Scripts.ImpactedClassesSelectorTests 94s tests=77 (CP-merge-subset-tests)
SLOW CLASS Antiphon.Tests.Application.PhoneHomeRollingRunnerTests 78s tests=34 (CP-merge-subset-tests)
SLOW CLASS Antiphon.Tests.Application.DispatchBaseNotificationTests 73s tests=54 (CP-merge-subset-tests)
SLOW CLASS Antiphon.Tests.Application.BootStallDetectionTests 73s tests=59 (CP-merge-subset-tests)
SLOW CLASS Antiphon.Tests.Application.AgentTaskMidTurnRefineTests 63s tests=39 (CP-merge-subset-tests)
BUDGET wall=716.646s execution=716.646s admissionOnly=0.000s
unlisted: none (the tool ran no other build or test command)
wall: 11m56s  sequential-equivalent: 10m30s  builds: 24  max-concurrent-builds: 1  rows: 1 green 0 red 0 skipped
outputs: none
evidence: /work/worktrees/ws-25-d9/.antiphon/checkpoints/20261225-152929-a60a/report.md
verdict: GREEN exit=0
