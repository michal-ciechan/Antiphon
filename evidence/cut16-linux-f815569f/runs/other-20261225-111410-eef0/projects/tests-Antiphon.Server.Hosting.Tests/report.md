antiphon-checkpoints 20261225-111410-eef0
--- checkpoint report ---
run: 20261225-111410-eef0   manifest: /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/manifest.resolved.yaml
commit: 5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0  branch: feat/card-task-f815569f  worktree: /work/worktrees/ws-29-d7  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 state=clean buildSource=verified sourceMode=strict
CHECKPOINT CP-merge-subset-antiphon.server.hosting.tests commit=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 build=ok filter=/*/*/(SessionQueueAbandonTests*)/* executed=22 passed=22 failed=0 skipped=0 trx=/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/rows/CP-merge-subset-antiphon.server.hosting.tests/run.trx slot=granted waited=23s dirty=0 source=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 sourceState=clean buildSource=verified sourceMode=strict trxSha256=00775b2a8c3b53463305c199467e88ca9dd78475d04208ab2513d8fc0862d308
CHECKPOINT-TIMING CP-merge-subset-antiphon.server.hosting.tests waited=23s executed=84.323s wall=107.399s
PHASES CP-merge-subset-antiphon.server.hosting.tests slotWait=53s build=52.1567652s startup=5.0612969s testsWall=69.2959717s teardown=5.1028682s hostWall=79.4601369s
SLOW CLASS Antiphon.Tests.Api.SessionQueueAbandonTests 69s tests=22 (CP-merge-subset-antiphon.server.hosting.tests)
BUDGET wall=2224.795s execution=2049.634s admissionOnly=175.161s
unlisted: none (the tool ran no other build or test command)
wall: 37m04s  sequential-equivalent: 1m47s  builds: 1  max-concurrent-builds: 1  rows: 1 green 0 red 0 skipped
outputs: none
evidence: /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/projects/tests-Antiphon.Server.Hosting.Tests/report.md
verdict: GREEN exit=0
