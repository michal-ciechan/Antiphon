# EF Core database migrations

## Add a migration

Change the EF model in `server/Infrastructure/Data` and its entity mappings. From the repository root, restore the pinned tool and scaffold the migration with the EF CLI.

```text
dotnet tool restore
scripts/antiphon build-slot --label migration-scaffold -- dotnet ef migrations add <DescriptivePascalCaseName> --project src/Antiphon.Server.Migrations --startup-project server --output-dir ../../server/Migrations
```

Then cut the designer model copies that are no longer needed:

```text
scripts/antiphon slim-migration-designers
```

Each designer's `BuildTargetModel` is a copy of the whole model, about 750 KB of generated code. EF reads it only to generate the SQL of data operations (`InsertData`, `UpdateData`, `DeleteData`): a migration's Up reads its own copy, and its Down reads the previous migration's. `dotnet ef migrations remove` rebuilds the snapshot from the second newest copy. The command keeps the copies of the two newest migrations, of each migration whose Up has data operations, and of each migration whose successor's Down has them. It cuts every other copy and leaves the attributes EF uses to find the migration. Without a copy, EF builds an empty model and generates byte-identical SQL. That was checked for all 109 migrations when the copies were first cut (2026-12-23): the migrations folder went from 71 MB to 4 MB. `MigrationTargetModelTests` fails when a copy that is not needed is left, or when a needed one is missing. While a migration still has its copy, the test also checks that its SQL is the same without it. `migrations remove` takes out one migration at a time. Before you remove a second one, run the command: it prints the git command that restores the copy the next removal needs.

`dotnet-ef` is pinned to 9.0.20 in `.config/dotnet-tools.json`. `DotnetToolManifestContractTests` checks the exact pin and its major-version match with the server’s EF Design package. If desktop Aspire is holding the build outputs open, follow the stop and restart steps in [bootstrap](bootstrap.md#creating-ef-migrations).

Keep the generated `yyyyMMddHHmmss_Name` ID, migration, designer and updated `AppDbContextModelSnapshot.cs` together in `server/Migrations`. The migrations assembly is `Antiphon.Server.Migrations` (`AppDbContext.MigrationsAssembly`; it left `Antiphon.Server.Persistence` so a data-layer edit no longer recompiles the migrations), which compiles `server/Migrations` by link, so the EF CLI takes that project, the server as startup project, and `--output-dir ../../server/Migrations`. Review the generated operations and any data SQL. Every new ID must sort after master’s latest migration. If master lands a newer migration first, remove and re-scaffold the unpublished migration on the updated base. Keep published history intact.

## Expand within a major, contract at a major cut

Within a major, add schema without removing existing data or breaking the previous server during a rollout: minor releases roll out and roll back against one database, so the previous build must keep working on the new schema. Introduce new storage alongside existing storage and backfill where needed. Review generated drops, renames and constraints for compatibility with existing rows and writers. Drops and renames of old shapes (the contract step) wait for the next major cut, where the [major upgrade contract](release-gates.md#major-versions-and-upgrades) guarantees every installation first ran the last release of the previous major; list them in that major's release note.

"Down must fail safely" is guidance, not an enforced rule. Production never runs `Down`, no check reads `Down` bodies, and some current migrations' `Down` drops populated columns. Prefer a `Down` that reverses only where reversal preserves data and otherwise throws a clear exception before making changes.

`AdditiveMigrationRuleWitnessTests` pins the written rule, ordering requirement and verification instructions in the guides and stage briefs. Code and Review inspect the actual operations and run the affected checks. Migration-specific tests can exercise a safe reversal or a refusal where that behavior matters. See the [additive rule and downgrade selector](testing-and-build.md#additive-migrations-operator-rule-2026-11-07).

## Check the landing inputs

Changes under `server/Migrations/**`, to `AppDbContext.cs`, to the mapped `*Model.cs` files, or to the migration lane and its linked helpers select the `migrations` row in `tests/impacted-classes.json`. Resolve the affected checks with `scripts/antiphon impacted-classes --range <base>..<tip> --json`. Merge adds `--merge-subset` and runs the emitted filters as checkpoint rows. The row selects the whole-history checks, the migration window guard, and affected model and integration tests.

Scaffolding adds compiled files to the land verification graph. Use `scripts/antiphon land-graph-audit --check` on the batch. If only the batch’s own records differ, use the prescribed `land-graph-land-refresh --base <batch-base>` before land. Merge also regenerates `tests/derived-impact-index.json` with `scripts/antiphon regenerate-derived-impact-index`, commits it when changed and verifies it with `DerivedImpactIndexTests`. Follow the [land-graph refresh procedure](orchestration-loop.md#land-graph-refresh) and [Merge verification steps](orchestration-loop.md#merge-verification-is-short-2026-11-18).

## Apply and verify

The server applies pending migrations to its configured PostgreSQL database on startup and then seeds initial data. In this checkout, [server startup](../server/Program.cs) calls EF Core’s synchronous `Database.Migrate()`. The test database fixture and historical test helper use `MigrateAsync`. EF records applied IDs in `__EFMigrationsHistory`.

- **Desktop.** Start or restart AppHost from the canonical checkout to apply the migrations in the server it builds. Follow the [AppHost runbook](apphost-runbook.md). Use `scripts\antiphon.cmd deploy-local --report` to compare the checkout’s migration IDs with production without restarting. Verify the running SHA and check startup logs and migration history after activation.
- **Production on server2.** After the CARD-1744 cutover, the production server container applies migrations on startup against server2 PostgreSQL. Use the production deploy or `scripts/antiphon restart-linux-server` procedure. Before cutover the desktop AppHost is the production writer. The desktop rollback path after cutover requires stopping the Linux writer first. Follow the [server2 production and rollback runbook](docker-stack.md#production-server-on-the-server2-host-card-1744).

## Baseline and legacy chain

**Upgrade first.** Before starting a build that contains the baseline, run a build that contains
the complete legacy chain at least once against each existing database. The minimum version is
`197eba7d5`, whose final migration is `20261128054109_AddReviewNodeExecutionWarnings`. Apply this
step to developer and worktree databases and to restored pre-squash backups.

A fresh database starts at the baseline. If an existing database has the full legacy history,
startup records the baseline in one transaction, retains the old entries for rollback, and logs
`legacy-chain-cutover: baseline recorded`. Without the baseline, the history must be all or
nothing: no history at all, or exactly the legacy chain ending at its tip. A partial legacy history,
migrations the legacy chain does not contain (for example from a branch build), or application tables
with no history stop startup with `legacy-chain-incomplete:` before migration or seeding. The message
names the missing or unknown IDs and the build to start first.

For a release with a minimum upgrade version, the same startup check reads the
last release under the history lock before recording the baseline, migrating or
seeding. A missing stamp table or row on an existing installation means major 0.

On an empty database a tagged build creates the history table and writes
`installing <tag>` to the stamp row in one transaction before the first migration.
The stamp migration preserves that row. If startup stops or the first final
write fails, restart the same release. The marker never satisfies another
release's minimum. A build with no minimum still skips the compatibility check.

After seeding and one-time conversions, a release upserts its tag, including on
rollback. Check it with `SELECT "Release" FROM "DatabaseReleaseStamps" WHERE "Id"`.
A `database-release-write-failed` warning leaves the server running. Fix the write
failure and restart that release before upgrading to a major that requires it.

Once the baseline is recorded, startup trusts it and applies only later pending migrations.
The legacy entries can then be absent. Keep them during the rollback window so a pre-squash build
finds its complete history and can start normally. Keep the cutover and frozen files while any
pre-squash snapshot can still be restored under retention.

The deployment report accepts the frozen IDs as known history and still requires each current
assembly migration, including the baseline, to be recorded.

The baseline is the first instance of the general major-version contract: before a new
major, run the last release of the previous major, and that major's release note names the
minimum version. One-time conversions that need the running application, and so cannot be
migrations, are listed for removal at the next major. See
[Major versions and upgrades](release-gates.md#major-versions-and-upgrades).

## How the current test database works

1. `TestDbFixture` starts one isolated PostgreSQL container per test process that needs the shared database. Selections that never request the database can run without a container.
2. Startup first looks for the local baked image `antiphon-test-pg:<key>`, which contains migrated `antiphon_test` and protected `antiphon_tmpl`. The key includes the migration IDs and their `Up` operations, the base PostgreSQL image, a format version and the EF and Npgsql versions. The fixture checks the baked database’s migration history against the assembly.
3. Without a baked image, startup tries the host-local SQL schema cache. It restores a dump of the migrated schema and data and checks the same history. A cache miss or failed restore falls back to migrating a fresh database. A baked image with wrong history also falls back to migration. The fixture can publish the SQL dump and bake an image for later processes.
4. The fixture protects `antiphon_tmpl` by disabling connections. `CreateIsolatedSchemaAsync` gives each caller a separate database cloned from that template with PostgreSQL `STRATEGY FILE_COPY`. The background clone pool keeps up to 20 fresh clones ready by default. Each clone is handed out once and disposed after use. A pool miss clones on demand.

Use `ANTIPHON_TEST_PG_IMAGE=off` to disable image lookup and baking, `ANTIPHON_TEST_SCHEMA_CACHE=off` to disable SQL cache reads and writes, and `ANTIPHON_TEST_PG_POOL=off` to disable clone prefill. See the [fixture details](testing-and-build.md#lazy-postgresql-and-restart-preflight-cache-card-0476).

## Migration testing policy (2026-11-28)

The `migrations` suite in nightly and RC runs `tests/Antiphon.Migrations.Tests` in one process. Its PostgreSQL fixture applies the baseline from `template0`, takes a template before each later migration that declares a required predecessor, and continues forward to tip. Each test works in a disposable clone. The fixture builds the templates once per process and bypasses the baked tip and schema cache.

Keep individual data tests only for recent migrations. `MigrationWindowGuardTests` defines the union of the last `RecentMigrationCount` migrations by ID (five) and all migrations whose ID timestamps are within `RecentMigrationDays` (seven) of the newest migration’s ID timestamp, inclusive. The newest ID anchors the window.

Once a migration leaves the window, treat its upgrade as already applied across existing databases. Retire its individual data tests, including row-by-row forward and reverse checks. The guard test fails when a new migration pushes a tested migration out of the window and names the per-migration test to delete. Delete the named tests.

The migration lane always runs two whole-history checks:

- **Empty to tip.** Start with an empty database and apply the full migration chain. Verify that the tip matches the current EF model and that the actual PostgreSQL schema matches the expected schema. This check must exercise migration replay even when a cached or baked tip is available.
- **Tip to tip.** Run the migrator on an already-migrated database. Verify that it applies zero migrations and leaves the migration history, schema and data unchanged.

Run the lane with `scripts/antiphon build-slot --label migrations -- dotnet run --project tests/Antiphon.Migrations.Tests`.

### Reproduce the frozen legacy chain

Run these commands in PowerShell from the last checkout containing the complete legacy chain, at 197eba7d5.
The pinned EF CLI generates the non-idempotent replay from migration zero through the assembly
tip. The manifest comes from its history inserts. `BaselineEquivalenceTests` checks that the
manifest, fixture inserts, and replayed ledger agree, then compares the fixture database with one
migrated by the current assembly. The migration lane reads both fixtures from the checkout.
Three handwritten SQL operations omit the final semicolon. EF executes those operations as
separate commands during migration, so the recipe adds the terminators before replaying the script
with `psql`.

```powershell
dotnet tool restore
if ($LASTEXITCODE) { throw 'EF tool restore failed' }
dotnet build server -c Release '-m:1' '-nodeReuse:false' '-p:UseSharedCompilation=false'
if ($LASTEXITCODE) { throw 'Server build failed' }

# Use local, unused endpoints if EF resolves the context through the design-time host.
$env:ConnectionStrings__DefaultConnection = 'Host=127.0.0.1;Port=1;Database=ef_design_only;Username=unused'
$env:SessionRunner__BaseUrl = 'http://127.0.0.1:1'
$env:Delegation__CheckInterpreterEnabled = 'false'
$env:Delegation__DiagnoseEnabled = 'false'
$env:Delegation__OutputDistillerEnabled = 'false'

$fixture = 'tests/Antiphon.Migrations.Tests/Fixtures/legacy-chain.sql'
New-Item -ItemType Directory -Force (Split-Path -Parent $fixture) | Out-Null
dotnet ef migrations script 0 --project src/Antiphon.Server.Migrations --startup-project server --configuration Release --no-build --output (Join-Path $PWD $fixture)
if ($LASTEXITCODE) { throw 'EF migration script failed' }
$sql = [IO.File]::ReadAllText((Resolve-Path $fixture)).ReplaceLineEndings("`n")
$sql = [regex]::Replace($sql, '(?m)^[ \t]+$', '').TrimEnd("`n") + "`n"
# AgentQueuesFoundation's two composite foreign keys.
$sql = [regex]::Replace($sql, '(?m)^ON DELETE SET NULL \("(ActiveWorkflowRunId|CurrentStageId)"\)$', '$0;')
# ExtendChannelOutboundRecovery's metadata backfill.
$sql = [regex]::Replace($sql, '(?m)^WHERE "State" = 4(?=\n\nCREATE INDEX "IX_ChannelOutboundDeliveries_MetadataRepair")', '$0;')
$pattern = @'
INSERT INTO "__EFMigrationsHistory" \("MigrationId", "ProductVersion"\)\s+VALUES \('([^']+)', '[^']+'\);
'@
$ids = [string[]][regex]::Matches($sql, $pattern).ForEach({ $_.Groups[1].Value })
if ($ids.Length -eq 0) { throw 'The script contains no migration history inserts' }
[Array]::Sort($ids, [StringComparer]::Ordinal)
[IO.File]::WriteAllText((Resolve-Path $fixture), $sql)
Set-Content server/Migrations/legacy-chain.txt (@("# Minimum version: 197eba7d5; tip: $($ids[-1])") + $ids)
```

## Write a test for a new migration

Add a data test when the migration transforms existing data or must preserve data through a schema change. Mark the class with `[MigrationTarget(Target, needsPredecessor: true)]` using the exact migration ID and call `MigrationDatabase.ClonePredecessorAsync(Target, ct)`. Seed representative rows using columns and values valid at the predecessor, apply the new migration, and assert the exact transformed values and the data and relationships that must survive. Include relevant nulls, defaults or backfill boundaries. If reversal is part of the contract, assert that it preserves the data or refuses before changing it.

The whole-history checks cover ordinary schema-only additions. Retire the migration’s individual tests when it leaves the recent window.

## Transcript effective-time index

**Verify a usable index before starting the candidate server in production.**
Migration `20261207030000_AddTranscriptEffectiveTimeIndex` adopts an index by
the identity below. The canonical name is preferred and an equivalent index
with another name is accepted. PostgreSQL logs the adopted name and OID, and
EF records the migration in the same transaction. A conflicting relation
under the canonical name or an unusable equivalent without a usable match
requires operator intervention. The migration preserves these relations.

Without a matching index, startup builds it transactionally only when
`pg_total_relation_size` is below 8 MiB (8,388,608 bytes) and the table has
at most 100,000 visible rows. The size includes the heap, indexes and TOAST,
so a mostly emptied heap after retention cannot pass based on its row count.
The migration checks the catalog and physical size again under a lock that
blocks writes and competing builds before it counts or creates. The session
setting `antiphon.transcript_index_inline_rows` can lower the row limit.
The migration sets a 2-second lock timeout before it reads the catalog. It sets
a 5-second statement timeout only around the inline size check, the bounded row
count, and `CREATE INDEX`. Adopting an index that already matches does not use
that statement timeout: the read can stall on a busy host, and this migration
shares the EF transaction with every later migration. A refusal leaves the index
and EF history untouched.

1. Keep the previous server serving. Verify the published server SHA, the
   database, the application schema and table owner. Require the applied EF
   ledger through the immediate predecessor of
   `20261207030000_AddTranscriptEffectiveTimeIndex` in the published build's
   ordered migration list.

   From the repository root, set `published_sha` to the verified build's full
   source SHA. This command reads its EF migration metadata and prints the ID
   immediately before the transcript index migration. Stop if it prints no ID.

   ```sh
   git grep -h -F '[Migration("' "$published_sha" -- ':(glob)server/Migrations/*.Designer.cs' | awk -F '"' '{print $2}' | LC_ALL=C sort | awk '$0 == "20261207030000_AddTranscriptEffectiveTimeIndex" { if (previous) print previous; exit } { previous = $0 }'
   ```

   Run the ledger query in the verified database and application schema.

   ```sql
   SELECT "MigrationId" FROM "__EFMigrationsHistory" ORDER BY "MigrationId";
   ```

   Compare the result with the published build's ordered migration list through
   that predecessor, inclusive. Omit the final `awk` stage above to print the
   full list. Exclude only retained legacy IDs listed in
   `server/Migrations/legacy-chain.txt` at the same SHA. Stop if the remaining
   ledger differs from the expected prefix, including any missing or extra ID.
   Use the predecessor ID only for this ledger check. If a production database
   migration must be rolled back, restore the pre-migration snapshot. Never
   run `dotnet ef database update <id>` against production.

   Confirm capacity on the database, temporary and WAL volumes.
   Reserve at least 3 GiB or twice the measured
   incremental peak, whichever is higher. Check for long transactions,
   same-table maintenance and replica lag. Assign one operator to the index
   throughout inspection, prebuild and recovery. Pause other DDL on the table
   and its indexes, including renames, rebuilds and drops.

2. In an autocommit `psql -X` session as the table owner, set `app_schema` to
   the verified schema. Inventory all indexes on the table and every relation
   that can occupy a reserved name. Investigate an occupied legacy
   `_invalid` name before creating an index.

   ```sql
   \set ON_ERROR_STOP on
   \set AUTOCOMMIT on
   \set app_schema public
   SET search_path TO pg_catalog;
   SET lock_timeout = '2s';
   SET statement_timeout = '15min';

   SELECT c.oid, c.relname, c.relkind, i.indisvalid, i.indisready, i.indislive,
          i.indisunique, i.indisexclusion, pg_get_indexdef(i.indexrelid) AS definition
   FROM pg_class c
   JOIN pg_namespace n ON n.oid = c.relnamespace
   LEFT JOIN pg_index i ON i.indexrelid = c.oid
   WHERE n.nspname = :'app_schema'
     AND (i.indrelid = to_regclass(format('%I.%I', :'app_schema', 'TranscriptEntries'))
          OR c.relname IN ('IX_TranscriptEntries_AgentSessionId_EffectiveTimestamp',
                           'IX_TranscriptEntries_AgentSessionId_EffectiveTimestamp_invalid'))
   ORDER BY c.relname;
   ```

3. Use the same identity check for adoption, interrupted-build recovery and
   manual rollback. Start with `index_state ready` and an empty
   `index_name` to list every usable match. A usable match means there is no
   need to create another index. If the inventory shows an occupied
   canonical name but that name is missing from the usable results, stop
   and investigate before activation. For recovery, set `index_name` to
   the exact name from the inventory and use `index_state interrupted`.
   That state accepts matching invalid, live indexes whether ready or unready.

   ```sql
   \set index_state ready
   \set index_name ''
   SELECT c.oid, c.relname, t.oid AS table_oid, c.relowner AS owner_oid,
          i.indisvalid, i.indisready, i.indislive
   FROM pg_class t
   JOIN pg_index i ON i.indrelid = t.oid
   JOIN pg_class c ON c.oid = i.indexrelid
   JOIN pg_am a ON a.oid = c.relam
   JOIN pg_opclass session_opc ON session_opc.oid = i.indclass[0]
   JOIN pg_opclass timestamp_opc ON timestamp_opc.oid = i.indclass[1]
   WHERE t.oid = to_regclass(format('%I.%I', :'app_schema', 'TranscriptEntries'))
     AND (:'index_name' = '' OR c.relname = :'index_name')
     AND c.relkind = 'i' AND c.relowner = t.relowner AND c.relnamespace = t.relnamespace
     AND a.amname = 'btree'
     AND NOT i.indisunique AND NOT i.indisexclusion
     AND i.indnatts = 2 AND i.indnkeyatts = 2 AND i.indpred IS NULL
     AND i.indoption::text = '0 0' AND i.indcollation::text = '0 0'
     AND session_opc.opcnamespace = 'pg_catalog'::regnamespace
     AND session_opc.opcname = 'uuid_ops'
     AND timestamp_opc.opcnamespace = 'pg_catalog'::regnamespace
     AND timestamp_opc.opcname = 'timestamptz_ops'
     AND pg_get_indexdef(i.indexrelid, 1, false) = '"AgentSessionId"'
     AND pg_get_indexdef(i.indexrelid, 2, false) = 'COALESCE("Timestamp", "CreatedAt")'
     AND pg_get_expr(i.indexprs, i.indrelid) = 'COALESCE("Timestamp", "CreatedAt")'
     AND i.indislive
     AND ((:'index_state' = 'ready' AND i.indisvalid AND i.indisready)
          OR (:'index_state' = 'interrupted' AND NOT i.indisvalid));
   ```

4. If there is no usable match, resolve any interrupted equivalent by the
   manual removal procedure below. Once both reserved names are free and
   no equivalent index remains, submit this command by itself. Monitor
   `pg_stat_progress_create_index`, writer waits and errors, disk reserve,
   temporary and WAL space and replica lag. If it is interrupted, keep the
   previous server serving, verify the interrupted index by name and OID
   and remove it concurrently. Address the interruption cause before retrying.

   ```sql
   CREATE INDEX CONCURRENTLY "IX_TranscriptEntries_AgentSessionId_EffectiveTimestamp"
   ON :"app_schema"."TranscriptEntries" ("AgentSessionId", (COALESCE("Timestamp", "CreatedAt")));
   ```

5. Record the ready match's name and OID. When several usable matches exist,
   EF chooses the canonical name first and the lowest OID otherwise. Run
   `ANALYZE :"app_schema"."TranscriptEntries";` separately under the same
   time limits to populate expression statistics. Activate the approved
   server SHA through the production runbook and verify version, readiness,
   exactly one EF history entry and the adopted OID in the PostgreSQL log.
   Compare matched 15-minute windows for seed, policy and boot latency and
   shared blocks, append p95, waits and errors.

### Manual index removal

Application rollback uses the previous server version with the additive index
still present. Production database rollback uses the snapshot restore in step 1.
To remove an index explicitly, keep the previous server
serving and pause other DDL on the table and its indexes throughout the
procedure. Confirm that the candidate server no longer depends on the seek.

Set `index_name` to the exact name to remove. Run the identity query in step 3
with `index_state ready` for a usable index or `interrupted` for a failed
build. Require exactly one row and record the OID, schema and name. Immediately
before the drop, rerun the same check and confirm that the OID and name still
match. If the identity or OID changed, stop for investigation. Submit the
schema-qualified drop by itself in the same autocommit session. PostgreSQL
resolves the name at execution time, so keep other index DDL paused through
completion.

```sql
DROP INDEX CONCURRENTLY :"app_schema".:"index_name";
```

Run the inventory again and confirm the recorded OID is gone. Preserve any
mismatched or non-live relation for investigation.

## CARD-2906 queue probe indexes

Migration `AddHotProbeIndexes` adds four partial indexes. A separate migration,
`AddCompletionHoldIndex` (CARD-2919), adds the deadline index for pending
completion notes using the same procedure, `IndexHistoricalLandEvents` adds
the one for land events from before land requests, and `IndexTaskAgentAndParent`
(CARD-2941) adds the two for the tasks of an agent and of a parent session.
It also drops `IX_AgentTasks_AgentId` when that is still the index on tasks that
asked for a model alias. Startup skips an
index that already matches and is valid. It raises when a matching index is
invalid, or when a relation with the expected name does not match this
identity. `Down` does not drop the indexes. A previous server keeps working
with them present.

The predicates are:

```text
IX_AgentTasks_ReleasedSeatAnswer
(("ReleasedSeatAnswerId" IS NOT NULL) AND ("ReleasedSeatAnswer" IS NOT NULL))

IX_AgentTasks_UnreleasedWorkspaceSlot
(("RemoteWorkspaceSlotId" IS NOT NULL) AND ("RemoteWorkspaceSlotReleasedAt" IS NULL))

IX_SessionQueuedMessages_DeliveredSpillReceipt
(("Status" = 1) AND ("DeliveryVerdict" = 0) AND ("RemoteSpillBody" IS NOT NULL) AND ("DeliveryAttempts" > 0))

IX_SessionQueuedMessages_InterruptedSent
(("Status" = 1) AND ("DeliveryVerdict" IS NULL) AND ("LastDeliveryStartedAt" IS NOT NULL))

IX_SessionQueuedMessages_CompletionHold
(("Status" = 0) AND ("DeliveryAttempts" = 0) AND ("SourceTaskId" IS NOT NULL) AND ("ContentDigest" IS NOT NULL) AND ("HoldUntil" IS NOT NULL))

IX_AgentTaskEvents_HistoricalLand
(("LandRequestId" IS NULL) AND ("Type" = ANY (ARRAY[21, 22, 24, 29, 30])))

IX_AgentTasks_AgentId_Assigned
("AgentId" IS NOT NULL)

IX_AgentTasks_ParentSessionId
("ParentSessionId" IS NOT NULL)
```

For each missing index, startup reads `pg_relation_size` (the heap only, not
TOAST or other indexes). When that heap is below 1 GB (1,073,741,824 bytes),
startup runs plain `CREATE INDEX`. The migration sets `lock_timeout` to 5
seconds and `statement_timeout` to 60 seconds, then restores both. Plain
`CREATE INDEX` takes `SHARE`, which blocks writes for the build and does not
block `SELECT`. Only `AddHotProbeIndexes` checks `AgentTasks` first. A refusal rolls the
migration transaction back, so an earlier create does not remain.

A heap that is not below 1 GB raises before `CREATE INDEX`. Build that index
with `CREATE INDEX CONCURRENTLY` (below). Concurrent creation takes
`SHARE UPDATE EXCLUSIVE`: it blocks other DDL and `VACUUM`, and does not
block `SELECT`, `INSERT`, `UPDATE`, or `DELETE`. Watch
`pg_stat_progress_create_index`.

An invalid index left by a failed `CREATE INDEX CONCURRENTLY` under the same
name makes startup raise. Drop that index with `DROP INDEX CONCURRENTLY`,
then create it again. Do not let startup drop it.

Set `app_schema` to the application schema. Submit each missing index by
itself, as the table owner, in an autocommit session.

```sql
\set app_schema public

CREATE INDEX CONCURRENTLY "IX_AgentTasks_ReleasedSeatAnswer"
ON :"app_schema"."AgentTasks" ("ReleasedSeatAnswerAcceptedAt", "Id")
WHERE (("ReleasedSeatAnswerId" IS NOT NULL) AND ("ReleasedSeatAnswer" IS NOT NULL));

CREATE INDEX CONCURRENTLY "IX_AgentTasks_UnreleasedWorkspaceSlot"
ON :"app_schema"."AgentTasks" ("CompletedAt", "Id")
WHERE (("RemoteWorkspaceSlotId" IS NOT NULL) AND ("RemoteWorkspaceSlotReleasedAt" IS NULL));

CREATE INDEX CONCURRENTLY "IX_SessionQueuedMessages_DeliveredSpillReceipt"
ON :"app_schema"."SessionQueuedMessages" ("AgentSessionId")
WHERE (("Status" = 1) AND ("DeliveryVerdict" = 0) AND ("RemoteSpillBody" IS NOT NULL) AND ("DeliveryAttempts" > 0));

CREATE INDEX CONCURRENTLY "IX_SessionQueuedMessages_InterruptedSent"
ON :"app_schema"."SessionQueuedMessages" ("AgentSessionId", "LastDeliveryStartedAt", "Sequence")
WHERE (("Status" = 1) AND ("DeliveryVerdict" IS NULL) AND ("LastDeliveryStartedAt" IS NOT NULL));

CREATE INDEX CONCURRENTLY "IX_SessionQueuedMessages_CompletionHold"
ON :"app_schema"."SessionQueuedMessages" ("AgentSessionId", "HoldUntil")
WHERE (("Status" = 0) AND ("DeliveryAttempts" = 0) AND ("SourceTaskId" IS NOT NULL) AND ("ContentDigest" IS NOT NULL) AND ("HoldUntil" IS NOT NULL));

CREATE INDEX CONCURRENTLY "IX_AgentTaskEvents_HistoricalLand"
ON :"app_schema"."AgentTaskEvents" ("AgentTaskId", "At")
WHERE (("LandRequestId" IS NULL) AND ("Type" = ANY (ARRAY[21, 22, 24, 29, 30])));

CREATE INDEX CONCURRENTLY "IX_AgentTasks_AgentId_Assigned"
ON :"app_schema"."AgentTasks" ("AgentId")
WHERE ("AgentId" IS NOT NULL);

CREATE INDEX CONCURRENTLY "IX_AgentTasks_ParentSessionId"
ON :"app_schema"."AgentTasks" ("ParentSessionId")
WHERE ("ParentSessionId" IS NOT NULL);
```

Restart the server after the indexes are valid. Startup skips them and
records the migration. A name that exists but does not match this identity
also raises; do not rename over it inside the migration.
