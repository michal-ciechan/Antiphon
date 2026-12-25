antiphon-checkpoints 20261225-115659-eb27
--- checkpoint report ---
run: 20261225-115659-eb27   manifest: /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-115659-eb27/manifest.resolved.yaml
commit: 5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0  branch: feat/card-task-f815569f  worktree: /work/worktrees/ws-29-d7  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 state=clean buildSource=verified sourceMode=strict
CHECKPOINT CP-invariants-tests commit=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 build=ok filter=/*/*.Invariants/*/* executed=365 passed=365 failed=0 skipped=0 trx=/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-115659-eb27/rows/CP-invariants-tests/run.trx slot=granted waited=0s dirty=0 source=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 sourceState=clean buildSource=verified sourceMode=strict trxSha256=9880f570e6b9030bfbf59c6f4bd9c34e4e1b7b4438c62c6cc489af2de189aefd
CHECKPOINT-TIMING CP-invariants-tests waited=0s executed=279.982s wall=279.994s
PHASES CP-invariants-tests slotWait=0s build=43.0055145s startup=19.4469517s testsWall=252.7983959s teardown=0.9324521s hostWall=273.1777989s
SLOW CLASS Antiphon.Tests.Invariants.C1729LayeringGuardTests 197s tests=13 (CP-invariants-tests)
SLOW CLASS Antiphon.Tests.Invariants.PlanCheckpointClassSelectionGuardTests 172s tests=6 (CP-invariants-tests)
SLOW CLASS Antiphon.Tests.Invariants.LiveLaneInventoryInvariantTests 167s tests=4 (CP-invariants-tests)
SLOW CLASS Antiphon.Tests.Invariants.HistoricalCheckpointCaseSelectionTests 110s tests=1 (CP-invariants-tests)
SLOW CLASS Antiphon.Tests.Invariants.IncrementalSelectionSoundnessInvariantTests 96s tests=2 (CP-invariants-tests)
SLOW CLASS Antiphon.TestSupport.Invariants.NativeLinuxPolicyWitnessTests 87s tests=3 (CP-invariants-tests)
SLOW CLASS Antiphon.Tests.Invariants.LiveLaneGateScanInvariantTests 85s tests=2 (CP-invariants-tests)
SLOW CLASS Antiphon.Tests.Invariants.GitRepositoryProbeBoundaryTests 83s tests=6 (CP-invariants-tests)
SLOW CLASS Antiphon.Tests.Invariants.ExpectedPlatformSkipRosterInvariantTests 71s tests=10 (CP-invariants-tests)
SLOW CLASS Antiphon.Tests.Invariants.EfLambdaClockGuardTests 67s tests=10 (CP-invariants-tests)
SLOW CLASS Antiphon.Tests.Invariants.ChannelOutboundContractTests 60s tests=2 (CP-invariants-tests)
BUDGET wall=329.637s execution=329.637s admissionOnly=0.000s
unlisted: none (the tool ran no other build or test command)
wall: 5m29s  sequential-equivalent: 4m39s  builds: 24  max-concurrent-builds: 1  rows: 1 green 0 red 0 skipped
outputs: none
evidence: /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-115659-eb27/report.md
verdict: GREEN exit=0
