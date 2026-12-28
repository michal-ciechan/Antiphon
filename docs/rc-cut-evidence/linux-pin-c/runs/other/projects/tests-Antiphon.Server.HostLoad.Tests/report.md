antiphon-checkpoints 20261228-075836-d26c
--- checkpoint report ---
run: 20261228-075836-d26c   manifest: /work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/manifest.resolved.yaml
commit: 7501a3243271c5f54ef7e415ed87eef1f628a957  branch: feat/card-task-589b2fed  worktree: /work/worktrees/ws-31-d3  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 7501a3243271c5f54ef7e415ed87eef1f628a957 state=clean buildSource=verified sourceMode=strict
CHECKPOINT CP-merge-subset-antiphon.server.hostload.tests commit=7501a3243271c5f54ef7e415ed87eef1f628a957 build=ok filter=/*/*/(C1514TaskLoadWindowTests*)/* executed=9 passed=9 failed=0 skipped=0 trx=/work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/rows/CP-merge-subset-antiphon.server.hostload.tests/run.trx slot=granted waited=0s dirty=0 source=7501a3243271c5f54ef7e415ed87eef1f628a957 sourceState=clean buildSource=verified sourceMode=strict trxSha256=fbebd389613fc70afd0412ed7d032bc920d5f1586e896f8e255dab2a5113a4f5
CHECKPOINT-TIMING CP-merge-subset-antiphon.server.hostload.tests waited=0s executed=96.492s wall=96.497s
PHASES CP-merge-subset-antiphon.server.hostload.tests slotWait=45s build=30.8871948s startup=24.5419743s testsWall=61.5354245s teardown=4.400425s hostWall=90.4778236s
SLOW CLASS Antiphon.Tests.Application.C1514TaskLoadWindowTests 61s tests=9 (CP-merge-subset-antiphon.server.hostload.tests)
BUDGET wall=3961.599s execution=2241.172s admissionOnly=1720.426s
unlisted: none (the tool ran no other build or test command)
wall: 66m01s  sequential-equivalent: 1m36s  builds: 1  max-concurrent-builds: 1  rows: 1 green 0 red 0 skipped
outputs: none
evidence: /work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/projects/tests-Antiphon.Server.HostLoad.Tests/report.md
verdict: GREEN exit=0
