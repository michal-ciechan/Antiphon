antiphon-checkpoints 20261228-075836-d26c
--- checkpoint report ---
run: 20261228-075836-d26c   manifest: /work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/manifest.resolved.yaml
commit: 7501a3243271c5f54ef7e415ed87eef1f628a957  branch: feat/card-task-589b2fed  worktree: /work/worktrees/ws-31-d3  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 7501a3243271c5f54ef7e415ed87eef1f628a957 state=clean buildSource=verified sourceMode=strict
CHECKPOINT CP-merge-subset-antiphon.server.git.tests commit=7501a3243271c5f54ef7e415ed87eef1f628a957 build=ok filter=/*/*/(GitIndexLockTests*)/* executed=11 passed=11 failed=0 skipped=0 trx=/work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/rows/CP-merge-subset-antiphon.server.git.tests/run.trx slot=granted waited=0s dirty=0 source=7501a3243271c5f54ef7e415ed87eef1f628a957 sourceState=clean buildSource=verified sourceMode=strict trxSha256=befa64e2fc7bb242276bc4e574fb9ea3ad5e2f3ecc0a2df58990dc7f90c89257
CHECKPOINT-TIMING CP-merge-subset-antiphon.server.git.tests waited=0s executed=18.725s wall=18.735s
PHASES CP-merge-subset-antiphon.server.git.tests slotWait=23s build=22.146803s startup=5.8735814s testsWall=0.098513s teardown=0.6249763s hostWall=6.5970707s
CHECKPOINT CP-invariants-antiphon.server.git.tests commit=7501a3243271c5f54ef7e415ed87eef1f628a957 build=reused filter=/*/*.Invariants/*/* executed=3 passed=3 failed=0 skipped=0 trx=/work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/rows/CP-invariants-antiphon.server.git.tests/run.trx slot=granted waited=65s dirty=0 source=7501a3243271c5f54ef7e415ed87eef1f628a957 sourceState=clean buildSource=verified sourceMode=strict trxSha256=86e51b07a7fed3693fb31762f3d313fdb466b0a80f49095b16844447ff647ed2
CHECKPOINT-TIMING CP-invariants-antiphon.server.git.tests waited=65s executed=24.346s wall=89.484s
PHASES CP-invariants-antiphon.server.git.tests slotWait=65s build=0s startup=4.2083175s testsWall=7.9728715s teardown=0.5773146s hostWall=12.7585037s
BUDGET wall=3961.599s execution=2241.172s admissionOnly=1720.426s
unlisted: none (the tool ran no other build or test command)
wall: 66m01s  sequential-equivalent: 1m48s  builds: 1  max-concurrent-builds: 1  rows: 2 green 0 red 0 skipped
outputs: none
evidence: /work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/projects/tests-Antiphon.Server.Git.Tests/report.md
verdict: GREEN exit=0
