antiphon-checkpoints 20261228-075836-d26c
--- checkpoint report ---
run: 20261228-075836-d26c   manifest: /work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/manifest.resolved.yaml
commit: 7501a3243271c5f54ef7e415ed87eef1f628a957  branch: feat/card-task-589b2fed  worktree: /work/worktrees/ws-31-d3  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 7501a3243271c5f54ef7e415ed87eef1f628a957 state=clean buildSource=verified sourceMode=strict
CHECKPOINT CP-merge-subset-antiphon.server.hosting.tests commit=7501a3243271c5f54ef7e415ed87eef1f628a957 build=ok filter=/*/*/(SessionQueueAbandonTests*)/* executed=22 passed=22 failed=0 skipped=0 trx=/work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/rows/CP-merge-subset-antiphon.server.hosting.tests/run.trx slot=granted waited=0s dirty=0 source=7501a3243271c5f54ef7e415ed87eef1f628a957 sourceState=clean buildSource=verified sourceMode=strict trxSha256=db0054c09ab2013519d9b5e374b80f95f3a16b9b24825a374c81114485b0e186
CHECKPOINT-TIMING CP-merge-subset-antiphon.server.hosting.tests waited=0s executed=84.622s wall=84.629s
PHASES CP-merge-subset-antiphon.server.hosting.tests slotWait=287s build=24.1001988s startup=3.1027352s testsWall=66.1881833s teardown=8.3018492s hostWall=77.5927678s
SLOW CLASS Antiphon.Tests.Api.SessionQueueAbandonTests 66s tests=22 (CP-merge-subset-antiphon.server.hosting.tests)
BUDGET wall=3961.599s execution=2241.172s admissionOnly=1720.426s
unlisted: none (the tool ran no other build or test command)
wall: 66m01s  sequential-equivalent: 1m24s  builds: 1  max-concurrent-builds: 1  rows: 1 green 0 red 0 skipped
outputs: none
evidence: /work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/projects/tests-Antiphon.Server.Hosting.Tests/report.md
verdict: GREEN exit=0
