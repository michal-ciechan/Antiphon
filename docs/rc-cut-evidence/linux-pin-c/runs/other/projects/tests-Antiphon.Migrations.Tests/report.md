antiphon-checkpoints 20261228-075836-d26c
--- checkpoint report ---
run: 20261228-075836-d26c   manifest: /work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/manifest.resolved.yaml
commit: 7501a3243271c5f54ef7e415ed87eef1f628a957  branch: feat/card-task-589b2fed  worktree: /work/worktrees/ws-31-d3  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 7501a3243271c5f54ef7e415ed87eef1f628a957 state=clean buildSource=verified sourceMode=strict
CHECKPOINT CP-merge-subset-antiphon.migrations.tests commit=7501a3243271c5f54ef7e415ed87eef1f628a957 build=ok filter=/*/*/(AddReviewRunExecutorClaimMigrationTests*)|(BaselineEquivalenceTests*)|(DatabaseReleaseMigrationTests*)|(HostLoadPendingEventsMigrationTests*)|(LegacyMigrationChainTests*)|(MigrationTargetModelTests*)|(MigrationWindowGuardTests*)|(WholeMigrationHistoryTests*)/* executed=35 passed=35 failed=0 skipped=0 trx=/work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/rows/CP-merge-subset-antiphon.migrations.tests/run.trx slot=granted waited=124s dirty=0 source=7501a3243271c5f54ef7e415ed87eef1f628a957 sourceState=clean buildSource=verified sourceMode=strict trxSha256=b324e3ae83fb143d72ce4395bb7ee61223027818fe2071944b5b6dd4ff84edd0
CHECKPOINT-TIMING CP-merge-subset-antiphon.migrations.tests waited=124s executed=69.050s wall=193.250s
PHASES CP-merge-subset-antiphon.migrations.tests slotWait=175s build=16.7443792s startup=2.8817735s testsWall=57.4910335s teardown=2.1871707s hostWall=62.5599779s
SLOW CLASS Antiphon.Migrations.Tests.BaselineEquivalenceTests 205s tests=6 (CP-merge-subset-antiphon.migrations.tests)
SLOW CLASS Antiphon.Migrations.Tests.LegacyMigrationChainTests 144s tests=14 (CP-merge-subset-antiphon.migrations.tests)
BUDGET wall=3961.599s execution=2241.172s admissionOnly=1720.426s
unlisted: none (the tool ran no other build or test command)
wall: 66m01s  sequential-equivalent: 3m13s  builds: 1  max-concurrent-builds: 1  rows: 1 green 0 red 0 skipped
outputs: none
evidence: /work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/projects/tests-Antiphon.Migrations.Tests/report.md
verdict: GREEN exit=0
