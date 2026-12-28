antiphon-checkpoints 20261228-075836-d26c
--- checkpoint report ---
run: 20261228-075836-d26c   manifest: /work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/manifest.resolved.yaml
commit: 7501a3243271c5f54ef7e415ed87eef1f628a957  branch: feat/card-task-589b2fed  worktree: /work/worktrees/ws-31-d3  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 7501a3243271c5f54ef7e415ed87eef1f628a957 state=clean buildSource=verified sourceMode=strict
CHECKPOINT CP-merge-subset-antiphon.server.persistence.tests commit=7501a3243271c5f54ef7e415ed87eef1f628a957 build=ok filter=/*/*/(AppDbContextModelTests*)|(ReviewLearnMergedAtMigrationTests*)|(ReviewOutboxSchemaTests*)|(ReviewTriggerCoverageStoreTests*)|(ReviewTriggerStoreTests*)|(SessionTranscriptSummaryMigrationInvariantTests*)/* executed=36 passed=36 failed=0 skipped=0 trx=/work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/rows/CP-merge-subset-antiphon.server.persistence.tests/run.trx slot=granted waited=0s dirty=0 source=7501a3243271c5f54ef7e415ed87eef1f628a957 sourceState=clean buildSource=verified sourceMode=strict trxSha256=2f4dee721833c290e73098d55c9328b256b99064b4d91df9ace597569e6e8a67
CHECKPOINT-TIMING CP-merge-subset-antiphon.server.persistence.tests waited=0s executed=92.097s wall=92.150s
PHASES CP-merge-subset-antiphon.server.persistence.tests slotWait=39s build=15.0657963s startup=55.7874479s testsWall=16.2384987s teardown=13.8807208s hostWall=85.9066676s
CHECKPOINT CP-cut-RequestedModelAliasAgentIndexTests commit=7501a3243271c5f54ef7e415ed87eef1f628a957 build=reused filter=/*/*/RequestedModelAliasAgentIndexTests/* executed=1 passed=1 failed=0 skipped=0 trx=/work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/rows/CP-cut-RequestedModelAliasAgentIndexTests/run.trx slot=granted waited=306s dirty=0 source=7501a3243271c5f54ef7e415ed87eef1f628a957 sourceState=clean buildSource=verified sourceMode=strict trxSha256=848086ecb0c7ccee5e5ac1a15cba679de0686b629506a50379859c575694b337
CHECKPOINT-TIMING CP-cut-RequestedModelAliasAgentIndexTests waited=306s executed=46.422s wall=352.722s
PHASES CP-cut-RequestedModelAliasAgentIndexTests slotWait=306s build=0s startup=17.805348s testsWall=13.1633643s teardown=8.8170817s hostWall=39.785794s
BUDGET wall=3961.599s execution=2241.172s admissionOnly=1720.426s
unlisted: none (the tool ran no other build or test command)
wall: 66m01s  sequential-equivalent: 7m24s  builds: 1  max-concurrent-builds: 1  rows: 2 green 0 red 0 skipped
outputs: none
evidence: /work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/projects/tests-Antiphon.Server.Persistence.Tests/report.md
verdict: GREEN exit=0
