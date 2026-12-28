antiphon-checkpoints 20261228-075836-d26c
--- checkpoint report ---
run: 20261228-075836-d26c   manifest: /work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/manifest.resolved.yaml
commit: 7501a3243271c5f54ef7e415ed87eef1f628a957  branch: feat/card-task-589b2fed  worktree: /work/worktrees/ws-31-d3  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 7501a3243271c5f54ef7e415ed87eef1f628a957 state=clean buildSource=verified sourceMode=strict
CHECKPOINT CP-merge-subset-antiphon.resilience.tests commit=7501a3243271c5f54ef7e415ed87eef1f628a957 build=ok filter=/*/*/(DatabaseReadResilienceTests*)|(HttpReadResilienceTests*)|(HttpResilienceRegistrationTests*)|(ResilienceBudgetTests*)|(ResilienceCircuitTests*)|(ResilienceOptionsAndTelemetryTests*)|(ResiliencePredicateTests*)/* executed=60 passed=60 failed=0 skipped=0 trx=/work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/rows/CP-merge-subset-antiphon.resilience.tests/run.trx slot=granted waited=0s dirty=0 source=7501a3243271c5f54ef7e415ed87eef1f628a957 sourceState=clean buildSource=verified sourceMode=strict trxSha256=2f259af063e3ba7b111ff2ac3290682a2abcc55f787746467885e0da035943ba
CHECKPOINT-TIMING CP-merge-subset-antiphon.resilience.tests waited=0s executed=57.277s wall=57.290s
PHASES CP-merge-subset-antiphon.resilience.tests slotWait=76s build=25.5648306s startup=19.1265259s testsWall=23.403385s teardown=7.0696263s hostWall=49.5995374s
CHECKPOINT CP-invariants-antiphon.resilience.tests commit=7501a3243271c5f54ef7e415ed87eef1f628a957 build=reused filter=/*/*.Invariants/*/* executed=2 passed=2 failed=0 skipped=0 trx=/work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/rows/CP-invariants-antiphon.resilience.tests/run.trx slot=granted waited=50s dirty=0 source=7501a3243271c5f54ef7e415ed87eef1f628a957 sourceState=clean buildSource=verified sourceMode=strict trxSha256=3623edecb3ccb3ef5377c042cab80a8ec28b0901e37fcbbf6d2be5ff237ae6a2
CHECKPOINT-TIMING CP-invariants-antiphon.resilience.tests waited=50s executed=39.669s wall=89.733s
PHASES CP-invariants-antiphon.resilience.tests slotWait=50s build=0s startup=2.9377787s testsWall=26.0245104s teardown=1.0418845s hostWall=30.004174s
BUDGET wall=3961.599s execution=2241.172s admissionOnly=1720.426s
unlisted: none (the tool ran no other build or test command)
wall: 66m01s  sequential-equivalent: 2m27s  builds: 1  max-concurrent-builds: 1  rows: 2 green 0 red 0 skipped
outputs: none
evidence: /work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/projects/tests-Antiphon.Resilience.Tests/report.md
verdict: GREEN exit=0
