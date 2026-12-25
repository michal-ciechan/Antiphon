antiphon-checkpoints 20261225-154808-8b19
--- checkpoint report ---
run: 20261225-154808-8b19   manifest: /work/worktrees/ws-25-d9/.antiphon/checkpoints/20261225-154808-8b19/manifest.resolved.yaml
commit: ac430b2136b95d525827fead9a718a3127a83e21  branch: feat/card-task-a654f1d4  worktree: /work/worktrees/ws-25-d9  host: Debian GNU/Linux 12 (bookworm) cores=24
source: ac430b2136b95d525827fead9a718a3127a83e21 state=clean buildSource=verified sourceMode=strict
CHECKPOINT CP-invariants-tests commit=ac430b2136b95d525827fead9a718a3127a83e21 build=ok filter=/*/*.Invariants/*/* executed=365 passed=365 failed=0 skipped=0 trx=/work/worktrees/ws-25-d9/.antiphon/checkpoints/20261225-154808-8b19/rows/CP-invariants-tests/run.trx slot=granted waited=0s dirty=0 source=ac430b2136b95d525827fead9a718a3127a83e21 sourceState=clean buildSource=verified sourceMode=strict trxSha256=f239733874f0a6e131cb523c947757757997f918de3cf1032164cbb811a93fe0
CHECKPOINT-TIMING CP-invariants-tests waited=0s executed=190.547s wall=190.617s
PHASES CP-invariants-tests slotWait=60s build=35.3785551s startup=7.7078521s testsWall=177.3634752s teardown=0.6738461s hostWall=185.7451733s
SLOW CLASS Antiphon.Tests.Invariants.PlanCheckpointClassSelectionGuardTests 129s tests=6 (CP-invariants-tests)
SLOW CLASS Antiphon.Tests.Invariants.LiveLaneInventoryInvariantTests 119s tests=4 (CP-invariants-tests)
SLOW CLASS Antiphon.Tests.Invariants.C1729LayeringGuardTests 98s tests=13 (CP-invariants-tests)
SLOW CLASS Antiphon.Tests.Invariants.HistoricalCheckpointCaseSelectionTests 95s tests=1 (CP-invariants-tests)
CHECKPOINT CP-merge-subset-tests-land-2 commit=ac430b2136b95d525827fead9a718a3127a83e21 build=reused filter=/*/*/(AgentTaskLandAdmissionControlledTests*)|(LandGraphEvaluationTests*)|(LandRefusalDeliveryWitnessTests*)|(LandingGitBatchingTests*)/* executed=232 passed=232 failed=0 skipped=0 trx=/work/worktrees/ws-25-d9/.antiphon/checkpoints/20261225-154808-8b19/rows/CP-merge-subset-tests-land-2/run.trx slot=granted waited=92s dirty=0 source=ac430b2136b95d525827fead9a718a3127a83e21 sourceState=clean buildSource=verified sourceMode=strict trxSha256=b55023676deb3354abe2ed158b24377a35fd1ff7a585f27cf4aaed3f1b0118b7
CHECKPOINT-TIMING CP-merge-subset-tests-land-2 waited=92s executed=359.337s wall=451.411s
PHASES CP-merge-subset-tests-land-2 slotWait=92s build=0s startup=19.6877421s testsWall=328.4943959s teardown=6.5161229s hostWall=354.6982604s
SLOW CLASS Antiphon.Tests.Application.LandGraphEvaluationTests 305s tests=178 (CP-merge-subset-tests-land-2)
SLOW CLASS Antiphon.Tests.Application.AgentTaskLandAdmissionControlledTests 194s tests=24 (CP-merge-subset-tests-land-2)
SLOW CLASS Antiphon.Tests.Application.LandRefusalDeliveryWitnessTests 78s tests=24 (CP-merge-subset-tests-land-2)
BUDGET wall=552.533s execution=492.399s admissionOnly=60.134s
unlisted: none (the tool ran no other build or test command)
wall: 9m12s  sequential-equivalent: 10m42s  builds: 24  max-concurrent-builds: 1  rows: 2 green 0 red 0 skipped
outputs: none
evidence: /work/worktrees/ws-25-d9/.antiphon/checkpoints/20261225-154808-8b19/report.md
verdict: GREEN exit=0
