antiphon-checkpoints 20261228-075836-d26c
--- checkpoint report ---
run: 20261228-075836-d26c   manifest: /work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/manifest.resolved.yaml
commit: 7501a3243271c5f54ef7e415ed87eef1f628a957  branch: feat/card-task-589b2fed  worktree: /work/worktrees/ws-31-d3  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 7501a3243271c5f54ef7e415ed87eef1f628a957 state=clean buildSource=verified sourceMode=strict
CHECKPOINT CP-merge-subset-messaging commit=7501a3243271c5f54ef7e415ed87eef1f628a957 build=ok filter=/*/*/(InboxConversationMigrationTests*)/* executed=2 passed=2 failed=0 skipped=0 trx=/work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/rows/CP-merge-subset-messaging/run.trx slot=granted waited=0s dirty=0 source=7501a3243271c5f54ef7e415ed87eef1f628a957 sourceState=clean buildSource=verified sourceMode=strict trxSha256=a0f9f3433e2a21eaf69b0bc53d1696a4f435cd77f9057d9af2f311484801d751
CHECKPOINT-TIMING CP-merge-subset-messaging waited=0s executed=28.616s wall=28.625s
PHASES CP-merge-subset-messaging slotWait=104s build=21.2736661s startup=3.6119182s testsWall=16.5688891s teardown=0.4916305s hostWall=20.6724378s
CHECKPOINT CP-invariants-messaging commit=7501a3243271c5f54ef7e415ed87eef1f628a957 build=reused filter=/*/*.Invariants/*/* executed=3 passed=3 failed=0 skipped=0 trx=/work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/rows/CP-invariants-messaging/run.trx slot=granted waited=239s dirty=0 source=7501a3243271c5f54ef7e415ed87eef1f628a957 sourceState=clean buildSource=verified sourceMode=strict trxSha256=7ce8a4cea304ba954ce8e846ae8ba65fad57168ff6192a7c781a9139f3645cbe
CHECKPOINT-TIMING CP-invariants-messaging waited=239s executed=12.348s wall=251.869s
PHASES CP-invariants-messaging slotWait=239s build=0s startup=4.4437433s testsWall=0.0956526s teardown=0.7262476s hostWall=5.2656436s
BUDGET wall=3961.599s execution=2241.172s admissionOnly=1720.426s
unlisted: none (the tool ran no other build or test command)
wall: 66m01s  sequential-equivalent: 4m40s  builds: 1  max-concurrent-builds: 1  rows: 2 green 0 red 0 skipped
outputs: none
evidence: /work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/projects/tests-Antiphon.Messaging.Tests/report.md
verdict: GREEN exit=0
