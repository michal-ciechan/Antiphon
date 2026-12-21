# CARD-2290 durable disk alerts, ledger only

The December 21 decision replaces the two-writer S1 design from the parked
5028c2050b36166654769e37e9f002b441d59690. Only PostgreSQL can create a durable
crossing. An observation and its pending alert commit together. Keep the first
identity and payload through low samples, retries and restart. A fresh recovery
rearms the threshold. Coalesce recrossings while an alert is pending.
Keep a bounded in-memory queue while the ledger is unavailable. An observation
lost to both a failed commit and process death cannot be replayed. Never publish
from the queue. Leave the 20 GiB hold and all admission rules alone.

## Verification design

Use the S1 I-1 through I-14 cases with the fallback scenarios replaced by
ledger outage, later-sample restart and queue overflow witnesses. The S1
Critical receipt is the existing broker routing stamp. Provider receipts and
admission are outside this change. Use the existing single active flusher
handoff during rollout. Restart the server after applying the additive schema.

- V-1. Force route intake refusal and replace the poller and cache. A later low
  sample must replay the first UUID, with one stored alert. CP-1 fails here.
- V-2. Exercise the production ledger, indexed replay, route settlement and
  alert lifetime, including the 15% Warning and 8% Critical crossings.
- R-1. Exercise capture failure, recovery, coalescing, replay races, stale
  observations, rollback and invalid rows. During ledger failure require zero
  independent inserts or sends. Preserve existing volume and escalation tests.
- R-2. Exercise fresh install, upgrade and model agreement through the migration
  selector. Inspect Down and ordering against the latest master migration.

## Performance budget

Provisional estimates from the parked S1 plan are nine minutes for each server
build and test row and seven for migrations. Use one migrated PostgreSQL template
per process, disposable clones, synthetic samples, a fake clock and in-process
routing. No real adapter, live disk changes or per-case CLI. Keep measured row,
queue and build costs in the checkpoint receipts. Run matched impact rows at the
green tip, sharing verified builds. No platform-specific production branch.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S1-red | tests/Antiphon.Tests -> bin-c2290-red/ | red | `/*/Antiphon.Tests.Application/WorkspaceDiskAlertIntakeTests/pending_crossing_keeps_its_id_after_restart` | V-1 | original ID assertion fails | 1 | 9 | true |
| CP-2 | S1 | tests/Antiphon.Tests -> bin-c2290-green/ | green | `/*/Antiphon.Tests.Application/(WorkspaceDiskAlertIntakeTests*)\|(HostStatsPollServiceTests*)\|(AlertRoutingTests*)/*` | V-1 V-2 R-1 | all pass | 14 | 9 | true |
| CP-3 | S1 | tests/Antiphon.Migrations.Tests -> bin-c2290-migrations/ | migration | `/*/Antiphon.Migrations.Tests/WholeMigrationHistoryTests/*` | R-2 | all pass | 4 | 7 | true |
