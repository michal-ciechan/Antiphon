# Collapse the server's EF migrations into one baseline

Date: 2026-11-28. Base: `wip/migration-lane` at `af28280fb`. Measurements: the squash probe on
`wip/migration-squash-probe` (`0109e79d4`, local only) in `C:\src\antiphon-wt-f`.
Owner decision (2026-11-28): the numbers are enough; collapse the chain.

## Why

The probe replaced the 242 migrations in `server/Migrations` with one scaffolded baseline:

| | Chain (242 migrations) | One baseline |
|---|---:|---:|
| Migration files | 242 files, 20.3k lines | 1 file, 7.8k lines |
| Designer files | 193 files, 1.34M lines, 53 MB | 1 file, 13.4k lines |
| `Antiphon.Server.dll` | 36.3 MB | 22.9 MB |
| Server build, cold or after a one-line edit | 88-93 s, csc ~5.5 GB | 42 s, csc ~2.0 GB |
| One-line server edit, then `Antiphon.Tests` | 260-266 s | 47 s |
| Empty database to tip | 13.8 s | not measured; one migration |
| Up-to-date database, rerun | 0.16 s | unchanged |

Builds ran with `-m:1 -nodeReuse:false -p:UseSharedCompilation=false`, Debug. Production startup
on an existing database barely changes; the gain is every build, new databases and the test
database fixture.

## What the chain holds that a scaffolded baseline does not

The probe inventory (`scratchpad/migration-squash/before-custom-operations.csv`) flagged 43
migrations with hand-written content, at least 842 statement lines:

- **Durable objects** that a fresh database still needs: the transcript-summary maintenance table,
  functions and triggers (`20261114063858_AddSessionTranscriptSummaries`), indexes written in SQL
  (`20260925081051_AddTranscriptHotPathIndexes`, `20261108121426_Card1773TranscriptPromptStampIndex`),
  check constraints added by hand, `pg_stat_statements`, and seed rows (`AddWorkflowTemplates`
  `InsertData`, and any rows a `Sql` call inserts).
- **One-off data transformations** (backfills, renames of existing values). Every existing
  database has already run them. A fresh database has no rows to transform. They are dropped.
- **Downgrade refusals** (`Throw` in `Down`). The baseline's `Down` refuses as a whole.

The baseline keeps the first group, found by comparison with the old chain (S1), not by reading
the 43 files and guessing.

## Existing databases

EF applies every assembly migration whose ID is missing from `__EFMigrationsHistory`. An existing
database has the 243 legacy IDs and not the baseline ID, so without a cutover the server would run
the baseline's `CREATE TABLE` statements against a full schema and fail at startup. Databases that
exist:

- production: the desktop AppHost database, or server2 PostgreSQL after the CARD-1744 cutover;
- developer and worktree databases;
- restored backups and the restore drill: a snapshot taken before the squash has the legacy rows
  and no baseline row, for as long as snapshots are retained;
- test databases: always created fresh. The baked image key and the schema cache key include the
  migration IDs, so both invalidate by themselves.

**Upgrade first (owner, 2026-11-28).** Before any database runs the squashed build, it must have
been started at least once by a build that contains the whole legacy chain, so that every legacy
migration is applied. The minimum version is the last pre-squash commit that changed
`server/Migrations`; today that is `197eba7d5` (master, 2026-11-28, tip migration
`20261128054109_AddReviewNodeExecutionWarnings`). If another migration lands before the squash,
the minimum moves to that commit. The squash records the final value in the header of
`legacy-chain.txt`, in the refusal message below, in `docs/database-migrations.md` and in the
release notes. A database older than that is upgraded in two steps: run the minimum version once,
then the squashed build. The squashed build never upgrades a partial legacy chain itself.

**Startup rule: all or nothing** (`LegacyMigrationChain`, in `server/Infrastructure/Data`, called
in `Program.cs` immediately before `Database.Migrate()`). Before a baseline is recorded, a database either has every legacy
migration, ending with the expected tip, or it has none at all. Anything in between stops startup
before any change is made.

| History table | Action |
|---|---|
| absent or empty, and no tables in the application schema | fresh database: `Migrate` applies the baseline |
| absent or empty, but application tables exist | refuse startup: the schema is not a database this build can identify |
| contains the baseline ID, with any or none of the legacy IDs | already cut over or created after the squash: nothing. Recording the baseline means the legacy chain was accepted once; from then on only the baseline and what follows it count, and the legacy rows are never read again |
| contains exactly the 243 legacy IDs, ending with the expected tip, no baseline | insert the baseline row (same `ProductVersion` format) in one transaction, log `legacy-chain-cutover: baseline recorded`, then `Migrate` applies only what follows the baseline |
| contains some legacy IDs but not all (including every ID except the tip) | refuse startup: name the missing IDs and say "start `<minimum version>` once to finish the legacy migrations, then start this build" |
| no baseline, and IDs that are not in the legacy chain (with or without the chain) | refuse startup: name the unknown IDs; only no history, the exact legacy chain, or the baseline may start |

The refusal is an exception with a fixed `legacy-chain-incomplete:` prefix, raised before
`Migrate()` and before seeding, so the history and schema are untouched.

The legacy rows stay in the history table. A rollback to a pre-squash build then finds all of its
migrations applied and starts normally; EF ignores the extra baseline row. The 243 IDs are
committed as `server/Migrations/legacy-chain.txt` (one per line, sorted), the list the rule and the
tools read.

## Slices

S1 can land on its own before the squash. S2 to S4 land together: the squash without the cutover
breaks every existing database on startup.

### S0: preconditions (no code)
- No open branch or task has changes under `server/Migrations/**`, `AppDbContext.cs` or mapped
  `*Model.cs`. Hold new migration work from the start of S2 until it lands.
- Production history equals the source chain: `scripts\antiphon.cmd deploy-local --report` passes.
  That is, production has run the minimum version. Do the same for every developer database that
  should survive: start the minimum version once against it.
- A fresh production snapshot exists (`postgres-snapshot.ps1`), and the CARD-1744 state (which
  host is the writer) is written down in the task.

### S1: equivalence harness on the old chain (lands first)
- Freeze the old chain as a fixture: `dotnet ef migrations script` of the whole chain into
  `tests/Antiphon.Migrations.Tests/Fixtures/legacy-chain.sql` (about 283 KB), plus
  `server/Migrations/legacy-chain.txt`.
- `BaselineEquivalenceTests` builds database A by running the fixture SQL on an empty database and
  database B by `MigrateAsync` from the assembly, then requires equality of:
  - the catalog: tables, columns (type, nullability, default, collation, identity), constraints
    including check expressions, index definitions, sequences, views, functions with their
    bodies, triggers and extensions. Extend `WholeMigrationHistoryTests.CatalogAsync` and share it;
  - a normalized `pg_dump --schema-only` of both, as the backstop for anything the catalog query
    misses;
  - the data in every table except `__EFMigrationsHistory` (seed rows).
- On the old chain A and B come from the same migrations, so the test is green. That proves the
  harness before it judges the baseline.

### S2: the baseline
- Delete the 243 migrations and their designers. Keep `AppDbContextModelSnapshot.cs`.
- `dotnet ef migrations add Baseline --project server` with an ID later than
  `20261128054109_AddReviewNodeExecutionWarnings` and earlier than any migration still in
  flight (use the landing timestamp).
- Add the durable objects from the old chain to the baseline's `Up` as `migrationBuilder.Sql`,
  one block per source migration, each with a comment naming that migration. Iterate until
  `BaselineEquivalenceTests` is green. `Down` throws before changing anything.
- `dotnet ef migrations has-pending-model-changes` reports none, and the snapshot is unchanged.

### S3: the cutover
- `LegacyMigrationChain.EnsureBaselineRecorded` per the rule above, called from `Program.cs`.
- Tests in `Antiphon.Migrations.Tests`, each on a database built from `legacy-chain.sql`:
  - full legacy history: the cutover inserts one row, `Migrate` runs no DDL (the
    `MigrationCommands` interceptor from `WholeMigrationHistoryTests`), the legacy rows are
    unchanged, and the catalog equals a fresh baseline database's;
  - running it again is a no-op;
  - with the tip row deleted (the tip migration's schema also undone, from a fixture cut at the
    previous migration): startup refuses with `legacy-chain-incomplete:`, names the missing ID and
    the minimum version, and the history, schema and data are unchanged;
  - with a row from the middle deleted: the same refusal;
  - with the baseline row present and some or all legacy rows deleted: starts, applies nothing
    before the baseline, and changes nothing;
  - application tables but an empty history: refuses;
  - fresh database: only the baseline is applied;
  - with legacy rows and the baseline present, every legacy ID is still recorded, so a
    pre-squash build has nothing pending (rollback).

### S4: tools, tests and docs
- `DeployLocal` check 4 and the `Server2PostgresDeploy` phase-3 history read treat IDs in
  `legacy-chain.txt` as known, not as `database-only migrations`.
- Retire the per-migration tests that target legacy migrations: in `Antiphon.Migrations.Tests`
  the CallerReportSettlementReceipt, LandVerificationFailure, RequestedModelAlias (both),
  ReviewEngine and SessionTranscriptSummary tests and `ReviewEngineDetach`; in `Antiphon.Tests`
  the five files the probe had to exclude (`Migrations/CommitOnSettleMigrationTests.cs`,
  `AgentTui/AgentTuiModelArgumentMigrationTests.cs`, `Application/HerdrPlacementSettingsTests.cs`,
  `Application/HerdrSupervisionFailureEvidenceTests.cs`,
  `Application/WorkerWorkspaceDefaultMigrationShapeTests.cs`). Tests in them that check the
  current schema rather than a migration move to the model tests.
- `MigrationWindowGuardTests` and `MigrationDatabase`: the window starts at the baseline, and the
  baseline has no predecessor template. The whole-history checks stay: empty to tip is now
  empty to baseline plus what follows.
- `docs/database-migrations.md`: a "Baseline and legacy chain" section with the minimum version
  to run first, the all-or-nothing startup rule, the rollback behaviour and when the legacy pieces
  can go (S6).
- Re-record the land graph, regenerate `tests/derived-impact-index.json` and the impacted-classes
  rows, and refresh the class costs of retired tests.

### S5: rollout
- Land S2-S4 together. Deploy per the AppHost runbook or the server2 runbook, whichever is the
  writer.
- Check the startup log for `legacy-chain-cutover: baseline recorded`, then
  `deploy-local --report`, and that the history has 244 rows.
- Rollback: deploy the previous build. It finds its 243 migrations applied and starts. Its
  `deploy-local --report` names the baseline as database-only, which is expected.

### S6: later
- Keep `legacy-chain.txt`, `legacy-chain.sql` and the cutover while any pre-squash snapshot is
  within retention. After that, delete them and the cutover; optionally delete the legacy history
  rows.
- Squash again when the chain after the baseline gets long, with the same harness.

## Verification per landing

- `Antiphon.Migrations.Tests` whole, plus the classes `impacted-classes --file-list` selects for
  the change; land-graph `--check`; the nightly and RC policy checks (C1313).
- Build timings repeated on the landed tree to confirm the probe numbers.

## Risks

- **Missed durable SQL.** The catalog comparison, the `pg_dump` backstop and the data comparison
  all have to pass. Grants, comments and ownership are covered only by the dump.
- **In-flight migrations.** A branch scaffolded on the old chain conflicts in the snapshot and
  sorts before the baseline. The existing rule applies: re-scaffold on the updated base.
- **Restored old snapshots.** A snapshot with the whole legacy chain is cut over at startup. An
  older one is refused and must first run the minimum version once. S6 must not remove the
  cutover while such a snapshot could be restored.
- **Mixed versions.** Old and new builds can run against the same database in either order,
  because the legacy rows stay.
