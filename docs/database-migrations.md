# EF Core database migrations

## Add a migration

Change the EF model in `server/Infrastructure/Data` and its entity mappings. From the repository root, restore the pinned tool and scaffold the migration with the EF CLI.

```text
dotnet tool restore
scripts/antiphon build-slot --label migration-scaffold -- dotnet ef migrations add <DescriptivePascalCaseName> --project src/Antiphon.Server.Persistence --startup-project server --output-dir ../../server/Migrations
```

`dotnet-ef` is pinned to 9.0.20 in `.config/dotnet-tools.json`. `DotnetToolManifestContractTests` checks the exact pin and its major-version match with the server’s EF Design package. If desktop Aspire is holding the build outputs open, follow the stop and restart steps in [bootstrap](bootstrap.md#creating-ef-migrations).

Keep the generated `yyyyMMddHHmmss_Name` ID, migration, designer and updated `AppDbContextModelSnapshot.cs` together in `server/Migrations`. The migrations assembly is `Antiphon.Server.Persistence` (CARD-1729 phase 3), which compiles `server/Migrations` by link, so the EF CLI takes that project, the server as startup project, and `--output-dir ../../server/Migrations`. Review the generated operations and any data SQL. Every new ID must sort after master’s latest migration. If master lands a newer migration first, remove and re-scaffold the unpublished migration on the updated base. Keep published history intact.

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
dotnet ef migrations script 0 --project src/Antiphon.Server.Persistence --startup-project server --configuration Release --no-build --output (Join-Path $PWD $fixture)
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
