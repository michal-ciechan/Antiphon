antiphon-checkpoints 20261225-111410-eef0
--- checkpoint report ---
run: 20261225-111410-eef0   manifest: /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/manifest.resolved.yaml
commit: 5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0  branch: feat/card-task-f815569f  worktree: /work/worktrees/ws-29-d7  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 state=clean buildSource=verified sourceMode=strict
CHECKPOINT CP-merge-subset-messaging commit=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 build=ok filter=/*/*/(InboxConversationMigrationTests*)/* executed=2 passed=2 failed=0 skipped=0 trx=/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/rows/CP-merge-subset-messaging/run.trx slot=granted waited=30s dirty=0 source=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 sourceState=clean buildSource=verified sourceMode=strict trxSha256=ed15071194a19567cc0e77c5de2da6409ebbed7992e78f393148d100bd992d2b
CHECKPOINT-TIMING CP-merge-subset-messaging waited=30s executed=30.192s wall=60.424s
PHASES CP-merge-subset-messaging slotWait=51s build=16.0036034s startup=4.0031026s testsWall=18.3750584s teardown=0.7002798s hostWall=23.0784407s
CHECKPOINT CP-invariants-messaging commit=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 build=reused filter=/*/*.Invariants/*/* executed=3 passed=3 failed=0 skipped=0 trx=/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/rows/CP-invariants-messaging/run.trx slot=granted waited=0s dirty=0 source=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 sourceState=clean buildSource=verified sourceMode=strict trxSha256=52e26450dca3272ed4c513402f95209db411b888c5552c9e943234ed4f0a5818
CHECKPOINT-TIMING CP-invariants-messaging waited=0s executed=10.323s wall=10.354s
PHASES CP-invariants-messaging slotWait=0s build=0s startup=4.373224s testsWall=0.1899519s teardown=0.6918355s hostWall=5.2550487s
CHECKPOINT CP-cut-SlackResilienceTests commit=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 build=reused filter=/*/*/SlackResilienceTests/* executed=14 passed=14 failed=0 skipped=0 trx=/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/rows/CP-cut-SlackResilienceTests/run.trx slot=granted waited=12s dirty=0 source=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 sourceState=clean buildSource=verified sourceMode=strict trxSha256=7733a53e5ba35b1eb3cd30c42aa5861e4f34eae7911fded80cffb0425823765e
CHECKPOINT-TIMING CP-cut-SlackResilienceTests waited=12s executed=11.620s wall=23.632s
PHASES CP-cut-SlackResilienceTests slotWait=12s build=0s startup=2.5228302s testsWall=3.3266846s teardown=0.5988327s hostWall=6.4483474s
CHECKPOINT CP-cut-TelegramResilienceTests commit=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 build=reused filter=/*/*/TelegramResilienceTests/* executed=8 passed=8 failed=0 skipped=0 trx=/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/rows/CP-cut-TelegramResilienceTests/run.trx slot=granted waited=3s dirty=0 source=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 sourceState=clean buildSource=verified sourceMode=strict trxSha256=6ae0a3f003d4ce0b57446dff815c93c91bca9bde9869f1cb325cae3dbd4395de
CHECKPOINT-TIMING CP-cut-TelegramResilienceTests waited=3s executed=13.518s wall=16.539s
PHASES CP-cut-TelegramResilienceTests slotWait=3s build=0s startup=4.8275407s testsWall=3.5076926s teardown=0.8079052s hostWall=9.1431384s
BUDGET wall=2224.795s execution=2049.634s admissionOnly=175.161s
unlisted: none (the tool ran no other build or test command)
wall: 37m04s  sequential-equivalent: 1m50s  builds: 1  max-concurrent-builds: 1  rows: 4 green 0 red 0 skipped
outputs: none
evidence: /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/projects/tests-Antiphon.Messaging.Tests/report.md
verdict: GREEN exit=0
