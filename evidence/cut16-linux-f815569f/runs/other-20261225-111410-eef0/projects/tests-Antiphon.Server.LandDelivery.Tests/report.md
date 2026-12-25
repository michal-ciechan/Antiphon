antiphon-checkpoints 20261225-111410-eef0
--- checkpoint report ---
run: 20261225-111410-eef0   manifest: /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/manifest.resolved.yaml
commit: 5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0  branch: feat/card-task-f815569f  worktree: /work/worktrees/ws-29-d7  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 state=clean buildSource=verified sourceMode=strict
CHECKPOINT CP-merge-subset-antiphon.server.landdelivery.tests-land-1 commit=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 build=ok filter=/*/*/(AgentTaskLandHeldNotificationTests*)|(AgentTaskLandNotificationParkFollowUpTests*)|(AgentTaskLandNotificationPersistenceTests*)|(AgentTaskLandNotificationReconcileLoadTests*)/* executed=32 passed=32 failed=0 skipped=0 trx=/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/rows/CP-merge-subset-antiphon.server.landdelivery.tests-land-1/run.trx slot=granted waited=0s dirty=0 source=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 sourceState=clean buildSource=verified sourceMode=strict trxSha256=3270c3304a9a50ad10cbf68946dec270a05b26198002a093b7c677b193f59f16
CHECKPOINT-TIMING CP-merge-subset-antiphon.server.landdelivery.tests-land-1 waited=0s executed=340.249s wall=340.267s
PHASES CP-merge-subset-antiphon.server.landdelivery.tests-land-1 slotWait=10s build=48.3401498s startup=21.798398s testsWall=307.3329537s teardown=4.7855572s hostWall=333.9169095s
SLOW CLASS Antiphon.Tests.Application.AgentTaskLandHeldNotificationTests 804s tests=11 (CP-merge-subset-antiphon.server.landdelivery.tests-land-1)
SLOW CLASS Antiphon.Tests.Application.AgentTaskLandNotificationPersistenceTests 287s tests=11 (CP-merge-subset-antiphon.server.landdelivery.tests-land-1)
CHECKPOINT CP-merge-subset-antiphon.server.landdelivery.tests-land-2 commit=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 build=reused filter=/*/*/(AgentTaskLandNotificationRescanTests*)|(AgentTaskLandReceiptWatermarkSafetyTests*)|(AgentTaskLandReceiptWatermarkTests*)/* executed=55 passed=55 failed=0 skipped=0 trx=/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/rows/CP-merge-subset-antiphon.server.landdelivery.tests-land-2/run.trx slot=granted waited=388s dirty=0 source=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 sourceState=clean buildSource=verified sourceMode=strict trxSha256=52f393c1bb09f548fb4876b476ac7fb158e5b765d1b1c31526c75fe283172886
CHECKPOINT-TIMING CP-merge-subset-antiphon.server.landdelivery.tests-land-2 waited=388s executed=101.014s wall=489.289s
PHASES CP-merge-subset-antiphon.server.landdelivery.tests-land-2 slotWait=388s build=0s startup=20.2127985s testsWall=64.9425847s teardown=10.7522652s hostWall=95.9076482s
SLOW CLASS Antiphon.Tests.Application.AgentTaskLandReceiptWatermarkSafetyTests 223s tests=18 (CP-merge-subset-antiphon.server.landdelivery.tests-land-2)
SLOW CLASS Antiphon.Tests.Application.AgentTaskLandReceiptWatermarkTests 69s tests=36 (CP-merge-subset-antiphon.server.landdelivery.tests-land-2)
CHECKPOINT CP-merge-subset-antiphon.server.landdelivery.tests-land-3 commit=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 build=reused filter=/*/*/(AgentTaskLandReceiptTests*)/* executed=42 passed=42 failed=0 skipped=0 trx=/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/rows/CP-merge-subset-antiphon.server.landdelivery.tests-land-3/run.trx slot=granted waited=114s dirty=0 source=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 sourceState=clean buildSource=verified sourceMode=strict trxSha256=81c10edfb39ca904e28bbfa76f69e46f2998c2f16bedc0caab2023453b2c4f85
CHECKPOINT-TIMING CP-merge-subset-antiphon.server.landdelivery.tests-land-3 waited=114s executed=52.410s wall=166.629s
PHASES CP-merge-subset-antiphon.server.landdelivery.tests-land-3 slotWait=114s build=0s startup=17.7488864s testsWall=22.0772966s teardown=6.7875467s hostWall=46.6137299s
SLOW CLASS Antiphon.Tests.Application.AgentTaskLandReceiptTests 172s tests=42 (CP-merge-subset-antiphon.server.landdelivery.tests-land-3)
BUDGET wall=2224.795s execution=2049.634s admissionOnly=175.161s
unlisted: none (the tool ran no other build or test command)
wall: 37m04s  sequential-equivalent: 16m36s  builds: 1  max-concurrent-builds: 1  rows: 3 green 0 red 0 skipped
outputs: none
evidence: /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/projects/tests-Antiphon.Server.LandDelivery.Tests/report.md
verdict: GREEN exit=0
