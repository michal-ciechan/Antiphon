antiphon-checkpoints 20261228-075836-d26c
--- checkpoint report ---
run: 20261228-075836-d26c   manifest: /work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/manifest.resolved.yaml
commit: 7501a3243271c5f54ef7e415ed87eef1f628a957  branch: feat/card-task-589b2fed  worktree: /work/worktrees/ws-31-d3  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 7501a3243271c5f54ef7e415ed87eef1f628a957 state=clean buildSource=verified sourceMode=strict
CHECKPOINT CP-merge-subset-antiphon.tests.scripts commit=7501a3243271c5f54ef7e415ed87eef1f628a957 build=ok filter=/*/*/(AppHostRestartTests*)|(LiveLaneParityTests*)|(LiveLaneProjectIsolationTests*)|(LiveLaneStatusTests*)/* executed=45 passed=45 failed=0 skipped=0 trx=/work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/rows/CP-merge-subset-antiphon.tests.scripts/run.trx slot=granted waited=33s dirty=0 source=7501a3243271c5f54ef7e415ed87eef1f628a957 sourceState=clean buildSource=verified sourceMode=strict trxSha256=c403f87c0ebcef5d6ee2f51d06cdce14d68a213c73d7fee7e0e7f5fc49b8aaa2
CHECKPOINT-TIMING CP-merge-subset-antiphon.tests.scripts waited=33s executed=24.047s wall=57.079s
PHASES CP-merge-subset-antiphon.tests.scripts slotWait=121s build=18.6512671s startup=6.5569393s testsWall=10.7390331s teardown=0.6450751s hostWall=17.9410475s
CHECKPOINT CP-invariants-antiphon.tests.scripts commit=7501a3243271c5f54ef7e415ed87eef1f628a957 build=reused filter=/*/*.Invariants/*/* executed=3 passed=3 failed=0 skipped=0 trx=/work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/rows/CP-invariants-antiphon.tests.scripts/run.trx slot=granted waited=44s dirty=0 source=7501a3243271c5f54ef7e415ed87eef1f628a957 sourceState=clean buildSource=verified sourceMode=strict trxSha256=9a009bc019ca31ac3a1961003132edbad5f2fd2a963ff326097e9a4424355ae1
CHECKPOINT-TIMING CP-invariants-antiphon.tests.scripts waited=44s executed=13.841s wall=57.919s
PHASES CP-invariants-antiphon.tests.scripts slotWait=44s build=0s startup=4.9745723s testsWall=0.5986645s teardown=0.6954562s hostWall=6.2686931s
BUDGET wall=3961.599s execution=2241.172s admissionOnly=1720.426s
unlisted: none (the tool ran no other build or test command)
wall: 66m01s  sequential-equivalent: 1m54s  builds: 1  max-concurrent-builds: 1  rows: 2 green 0 red 0 skipped
outputs: none
evidence: /work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/projects/tests-Antiphon.Tests.Scripts/report.md
verdict: GREEN exit=0
