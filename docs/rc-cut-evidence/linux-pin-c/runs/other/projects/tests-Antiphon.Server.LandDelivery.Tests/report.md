antiphon-checkpoints 20261228-075836-d26c
--- checkpoint report ---
run: 20261228-075836-d26c   manifest: /work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/manifest.resolved.yaml
commit: 7501a3243271c5f54ef7e415ed87eef1f628a957  branch: feat/card-task-589b2fed  worktree: /work/worktrees/ws-31-d3  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 7501a3243271c5f54ef7e415ed87eef1f628a957 state=clean buildSource=verified sourceMode=strict
CHECKPOINT CP-merge-subset-antiphon.server.landdelivery.tests-land-1 commit=7501a3243271c5f54ef7e415ed87eef1f628a957 build=ok filter=/*/*/(AgentTaskLandHeldNotificationTests*)|(AgentTaskLandNotificationParkFollowUpTests*)|(AgentTaskLandNotificationPersistenceTests*)|(AgentTaskLandNotificationReconcileLoadTests*)/* executed=32 passed=32 failed=0 skipped=0 trx=/work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/rows/CP-merge-subset-antiphon.server.landdelivery.tests-land-1/run.trx slot=granted waited=0s dirty=0 source=7501a3243271c5f54ef7e415ed87eef1f628a957 sourceState=clean buildSource=verified sourceMode=strict trxSha256=083a838d291e8204ea381a6e5fa2f4f6ea21fe7cf60ac44f9dec9ee4293f122b
CHECKPOINT-TIMING CP-merge-subset-antiphon.server.landdelivery.tests-land-1 waited=0s executed=94.324s wall=94.332s
PHASES CP-merge-subset-antiphon.server.landdelivery.tests-land-1 slotWait=48s build=20.5654274s startup=18.6228908s testsWall=45.1128333s teardown=24.4835192s hostWall=88.2192439s
SLOW CLASS Antiphon.Tests.Application.AgentTaskLandHeldNotificationTests 72s tests=11 (CP-merge-subset-antiphon.server.landdelivery.tests-land-1)
CHECKPOINT CP-merge-subset-antiphon.server.landdelivery.tests-land-2 commit=7501a3243271c5f54ef7e415ed87eef1f628a957 build=reused filter=/*/*/(AgentTaskLandNotificationRescanTests*)|(AgentTaskLandReceiptWatermarkSafetyTests*)|(AgentTaskLandReceiptWatermarkTests*)/* executed=55 passed=55 failed=0 skipped=0 trx=/work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/rows/CP-merge-subset-antiphon.server.landdelivery.tests-land-2/run.trx slot=granted waited=68s dirty=0 source=7501a3243271c5f54ef7e415ed87eef1f628a957 sourceState=clean buildSource=verified sourceMode=strict trxSha256=88f7eb341d0a8f239bdf39823034da732f8b818b361291ff1b6c92bb6a4aca74
CHECKPOINT-TIMING CP-merge-subset-antiphon.server.landdelivery.tests-land-2 waited=68s executed=85.878s wall=153.917s
PHASES CP-merge-subset-antiphon.server.landdelivery.tests-land-2 slotWait=68s build=0s startup=18.6885888s testsWall=56.3437356s teardown=5.3163758s hostWall=80.3487002s
SLOW CLASS Antiphon.Tests.Application.AgentTaskLandReceiptWatermarkSafetyTests 176s tests=18 (CP-merge-subset-antiphon.server.landdelivery.tests-land-2)
SLOW CLASS Antiphon.Tests.Application.AgentTaskLandReceiptWatermarkTests 116s tests=36 (CP-merge-subset-antiphon.server.landdelivery.tests-land-2)
CHECKPOINT CP-merge-subset-antiphon.server.landdelivery.tests-land-3 commit=7501a3243271c5f54ef7e415ed87eef1f628a957 build=reused filter=/*/*/(AgentTaskLandReceiptTests*)/* executed=42 passed=42 failed=0 skipped=0 trx=/work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/rows/CP-merge-subset-antiphon.server.landdelivery.tests-land-3/run.trx slot=granted waited=73s dirty=0 source=7501a3243271c5f54ef7e415ed87eef1f628a957 sourceState=clean buildSource=verified sourceMode=strict trxSha256=8d10329a7c38864bfe58f670ed65f99986dbbaf85e56a4cfa70537b30496fabf
CHECKPOINT-TIMING CP-merge-subset-antiphon.server.landdelivery.tests-land-3 waited=73s executed=43.675s wall=116.816s
PHASES CP-merge-subset-antiphon.server.landdelivery.tests-land-3 slotWait=73s build=0s startup=11.3669795s testsWall=20.3465749s teardown=5.1528344s hostWall=36.8663891s
SLOW CLASS Antiphon.Tests.Application.AgentTaskLandReceiptTests 151s tests=42 (CP-merge-subset-antiphon.server.landdelivery.tests-land-3)
BUDGET wall=3961.599s execution=2241.172s admissionOnly=1720.426s
unlisted: none (the tool ran no other build or test command)
wall: 66m01s  sequential-equivalent: 6m05s  builds: 1  max-concurrent-builds: 1  rows: 3 green 0 red 0 skipped
outputs: none
evidence: /work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/projects/tests-Antiphon.Server.LandDelivery.Tests/report.md
verdict: GREEN exit=0
