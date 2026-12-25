antiphon-checkpoints 20261225-111410-eef0
--- checkpoint report ---
run: 20261225-111410-eef0   manifest: /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/manifest.resolved.yaml
commit: 5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0  branch: feat/card-task-f815569f  worktree: /work/worktrees/ws-29-d7  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 state=clean buildSource=verified sourceMode=strict
CHECKPOINT CP-merge-subset-antiphon.server.persistence.tests commit=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 build=ok filter=/*/*/(AppDbContextModelTests*)|(ReviewLearnMergedAtMigrationTests*)|(ReviewOutboxSchemaTests*)|(ReviewTriggerCoverageStoreTests*)|(ReviewTriggerStoreTests*)|(SessionTranscriptSummaryMigrationInvariantTests*)/* executed=36 passed=36 failed=0 skipped=0 trx=/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/rows/CP-merge-subset-antiphon.server.persistence.tests/run.trx slot=granted waited=77s dirty=0 source=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 sourceState=clean buildSource=verified sourceMode=strict trxSha256=6e00d29c23f6f7f73cdabac7bc9572c5df879813413c861b1f6a65e44bf920e9
CHECKPOINT-TIMING CP-merge-subset-antiphon.server.persistence.tests waited=77s executed=59.642s wall=136.711s
PHASES CP-merge-subset-antiphon.server.persistence.tests slotWait=167s build=14.1014898s startup=20.265724s testsWall=28.5537147s teardown=5.2132905s hostWall=54.0327292s
SLOW CLASS Antiphon.Tests.Migrations.AppDbContextModelTests 65s tests=22 (CP-merge-subset-antiphon.server.persistence.tests)
BUDGET wall=2224.795s execution=2049.634s admissionOnly=175.161s
unlisted: none (the tool ran no other build or test command)
wall: 37m04s  sequential-equivalent: 2m16s  builds: 1  max-concurrent-builds: 1  rows: 1 green 0 red 0 skipped
outputs: none
evidence: /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/projects/tests-Antiphon.Server.Persistence.Tests/report.md
verdict: GREEN exit=0
