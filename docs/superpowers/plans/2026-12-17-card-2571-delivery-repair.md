# CARD-2571 delivery repair after Review cad67861

Repair base `d5d62445a58d8ccbb1a69abc01f3cc5a9f1a0096`. Run
`scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-17-card-2571-delivery-repair.md --after red --expected-source-sha "$(git rev-parse HEAD)"`
after the four test commits. The red selection exercises the unchanged production code.

## Verification design

- R-18 interrupts a trusted webhook before posting and after acceptance. Restart with no polling enrollment
  and a changed head. Replaying the event must deliver the complete original reply once without rechecking.
- R-19 interrupts the oldest post on every pass through the command and global queues. The other summary,
  ordinary reply and finding sync must progress immediately. Automatic sends stop at five.
- R-20 starts at five identity failures. Observe the second PostgreSQL worker blocked on the first worker's
  claim before releasing the sixth read. Only an authorized request may reconcile after suspension.
- R-21 uses the GitHub adapter for a settled finding whose author claim falls on repository page eleven.
  Expect the verdict and publication, or an explicit failure if the PR itself exhausts the incremental listing.

## Performance budget

Use the shared polling host, isolated PRs, existing PostgreSQL fixture and in-process HTTP. No new CLI
launches per test. Retain existing deadlines. Review cad67861 measured 47m16s for the full earlier range,
including 410s on CP-26. Split the repair verification by group and keep the earlier performance Debug
obligation. Estimates are provisional for CARD-2571 using the prior 744s cold build and one minute for the
focused selection. Keep the checkpoint report, admission and execution times and TRX. Unknown phases remain
unmeasured.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-36 | red | `tests/Antiphon.Tests -> bin-c2571-ff12-red/` | blockers | `/*/*/ReviewPollingApiTests/(C2571_redelivered_webhook*)\|(C2571_interrupted_posts*)\|(C2571_waiting_worker*)\|(C2571_on_demand_claims*)` | R-18 to R-21 | four blockers before repair | 7 | 14 |
