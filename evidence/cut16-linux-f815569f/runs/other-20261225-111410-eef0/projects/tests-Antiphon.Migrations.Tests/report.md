antiphon-checkpoints 20261225-111410-eef0
--- checkpoint report ---
run: 20261225-111410-eef0   manifest: /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/manifest.resolved.yaml
commit: 5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0  branch: feat/card-task-f815569f  worktree: /work/worktrees/ws-29-d7  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 state=clean buildSource=verified sourceMode=strict
CHECKPOINT CP-merge-subset-antiphon.migrations.tests commit=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 build=ok filter=/*/*/(AddReviewRunExecutorClaimMigrationTests*)|(BaselineEquivalenceTests*)|(LegacyMigrationChainTests*)|(MigrationTargetModelTests*)|(MigrationWindowGuardTests*)|(RestrictCapabilityScopeDeleteMigrationTests*)|(WholeMigrationHistoryTests*)/* executed=31 passed=31 failed=0 skipped=0 trx=/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/rows/CP-merge-subset-antiphon.migrations.tests/run.trx slot=granted waited=93s dirty=0 source=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 sourceState=clean buildSource=verified sourceMode=strict trxSha256=c9fcf3e88eaea6eb468e98cc00be7b7bf64c861749f569b5da9d2dda1b8d9762
CHECKPOINT-TIMING CP-merge-subset-antiphon.migrations.tests waited=93s executed=84.997s wall=178.093s
PHASES CP-merge-subset-antiphon.migrations.tests slotWait=138s build=19.1984615s startup=3.1589067s testsWall=74.2505004s teardown=2.2999651s hostWall=79.7093723s
SLOW CLASS Antiphon.Migrations.Tests.BaselineEquivalenceTests 293s tests=6 (CP-merge-subset-antiphon.migrations.tests)
SLOW CLASS Antiphon.Migrations.Tests.LegacyMigrationChainTests 173s tests=11 (CP-merge-subset-antiphon.migrations.tests)
SLOW CLASS Antiphon.Migrations.Tests.AddReviewRunExecutorClaimMigrationTests 80s tests=2 (CP-merge-subset-antiphon.migrations.tests)
BUDGET wall=2224.795s execution=2049.634s admissionOnly=175.161s
unlisted: none (the tool ran no other build or test command)
wall: 37m04s  sequential-equivalent: 2m58s  builds: 1  max-concurrent-builds: 1  rows: 1 green 0 red 0 skipped
outputs: none
evidence: /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/projects/tests-Antiphon.Migrations.Tests/report.md
verdict: GREEN exit=0
