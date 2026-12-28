antiphon-checkpoints 20261228-075836-d26c
--- checkpoint report ---
run: 20261228-075836-d26c   manifest: /work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/manifest.resolved.yaml
commit: 7501a3243271c5f54ef7e415ed87eef1f628a957  branch: feat/card-task-589b2fed  worktree: /work/worktrees/ws-31-d3  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 7501a3243271c5f54ef7e415ed87eef1f628a957 state=clean buildSource=verified sourceMode=strict
CHECKPOINT CP-merge-subset-antiphon.server.expectations.tests commit=7501a3243271c5f54ef7e415ed87eef1f628a957 build=ok filter=/*/*/(ExpectationDebtTests*)/* executed=6 passed=6 failed=0 skipped=0 trx=/work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/rows/CP-merge-subset-antiphon.server.expectations.tests/run.trx slot=granted waited=0s dirty=0 source=7501a3243271c5f54ef7e415ed87eef1f628a957 sourceState=clean buildSource=verified sourceMode=strict trxSha256=58a7c7c36765b6d99013c353d06e9627746b2152f5c353e38d6cbe1e1b3b3bd0
CHECKPOINT-TIMING CP-merge-subset-antiphon.server.expectations.tests waited=0s executed=57.717s wall=57.732s
PHASES CP-merge-subset-antiphon.server.expectations.tests slotWait=25s build=29.2430891s startup=28.4731166s testsWall=13.8898391s teardown=4.4473766s hostWall=46.8103323s
SLOW CLASS Antiphon.Tests.Application.ExpectationDebtTests 81s tests=6 (CP-merge-subset-antiphon.server.expectations.tests)
BUDGET wall=3961.599s execution=2241.172s admissionOnly=1720.426s
unlisted: none (the tool ran no other build or test command)
wall: 66m01s  sequential-equivalent: 0m57s  builds: 1  max-concurrent-builds: 1  rows: 1 green 0 red 0 skipped
outputs: none
evidence: /work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/projects/tests-Antiphon.Server.Expectations.Tests/report.md
verdict: GREEN exit=0
