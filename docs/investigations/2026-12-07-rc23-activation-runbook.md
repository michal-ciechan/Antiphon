# rc23 activation runbook — 2026-12-07

**Recommendation:** Keep the operator’s selected target, `rc/2026-12-07.23` at `45a97f99ef4438523e20cafa1e1e716235cf133a`. Before opening a production window, confirm the live migration ledger and rehearse the two-start upgrade and restore on an isolated clone at the exact SHAs. Record the known PR-status regression and failed Impact run in the activation record. The observed production topology calls for an AppHost upgrade on the desktop and a separate staged runner rollout on server2. Moving the production API to server2 requires the CARD-1744 cutover window.

## What was verified

| Evidence | Result |
|---|---|
| Public `GET /api/version`, 2026-12-07 | `{"version":"5c0883bf203d122fdc7d4556e79087af2a683669",…,"capabilities":["land-v2","operator-shutdown-v1"]}` |
| Public `GET /api/session-runners` | Direct runner `desktop` advertises Herdr, and phone-home runner `server2` advertises workspace/repository and transcript capabilities. Both report Codex `0.170.0`. No connected `desktop-win` was observed. |
| December 6 desktop host survey | Task `18dd3a8e` report, lines 14–21 and 41–45, records PostgreSQL production connections only from the desktop server. The November 30 rehearsal, task `41af0c3b` report, lines 49–59, also identifies desktop AppHost as the sole writer. The live runner IDs and public SHA still match that topology. |
| Host and database | **Topology A2.** Production API is the desktop AppHost's server at 17202 behind the current public origin. The same AppHost serves the built client at 17203 and dashboard at 17205. The independent Windows runner is on 17204. Production PostgreSQL 16.14 is on the **server2 host Docker daemon**, container `antiphon-server2-postgres-postgres-1`, project `antiphon-server2-postgres`, volume `antiphon-server2-postgres_pgdata`, tailnet port 5432. The persistent phone-home runner is a separate project, `antiphon-runner`. The old desktop database and volume were removed. [Topology and cutover notes](../docker-stack.md#production-deployment-contract-card-1221) · [Database verification](2026-11-24-server2-db-backup-verification.md#1-what-production-uses) · [Desktop teardown](2026-11-24-desktop-postgres-teardown.md#pre-checks-all-passed-2026-11-24-0940z) |
| CARD-1744 | The DB move was CARD-1407. After the distinct CARD-1744 window the production API would be `antiphon-server2-server-server-1`, loopback 17400, with direct sidecar `antiphon-server2-server-server-session-runner-1` and the same host PostgreSQL. The public vhost, desktop maintenance marker and `desktop-win` supervision would change. Reconfirm ownership on the host before executing commands. [Production topology B](../docker-stack.md#production-server-on-the-server2-host-card-1744) |
| Git identity | `git ls-remote origin refs/heads/rc/2026-12-07.23` returned the exact requested pin. The first-parent chain is `ad7dcaf2ccb2e5a94c22d0102e26429b71d74219` → `6e8655de71cc8cc3cbfd7bc5c6620ae83ef6c482` → `cb252b851eac02869f0ce353514b3ce34a373003` → `45a97f99ef4438523e20cafa1e1e716235cf133a`. The three picks fix the iowait stream type, deliberate Codex credential overlays and review-trigger UI lint. |

The stored reports can be read through `GET /api/agent-tasks/41af0c3b` and `GET /api/agent-tasks/18dd3a8e`. The cited line numbers start at the first line of each response's `result` string.

### Live ledger boundary

The approved route is the desktop's existing SSH Docker context `antiphon-server2` or an owning server2 host shell, with `psql` inside the identified host PostgreSQL container. This worktree is in the runner. `docker context ls --format '{{.Name}}'` returned only `default`, the nested daemon. A strict read-only SSH probe of the documented `mc@server2` host route exited 255 because this runner has no trusted host key. The HTTP diagnostics document DB rates, and provide no ledger or SQL route. No connection string, token or credential was retrieved. **Current ledger, exact table counts, current total database size and live configuration names remain host checks.** [HTTP ops](../ops-http.md#the-jobs-you-have) · [Verified Docker context](2026-11-24-server2-db-backup-verification.md#3-fresh-backup-taken-now-through-the-sanctioned-mechanism)

Latest retrieved ledger receipt is `41af0c3b`, 2026-11-30. Production and the untouched restore had **242** IDs, max expected from the old binary's compiled history `20261125151517_AddCallerReportSettlementReceipt`, and **no** `20261128054109_AddReviewNodeExecutionWarnings`. The latter was the only frozen ID missing on the restore. The old public SHA is consistent with that history. Only a live ledger comparison can distinguish it from a database that subsequently saw a different binary.

### Qualification and activation authority

The launch delegate `eec4ac16-f6ff-47f1-acf9-f77ed30a2988` settled successfully after starting the Impact run. Its report lines 9–26 record the pin, candidate `rc-2026-12-07.23-45a97f99ef44` and **zero release-gate credit**. The follow-up task `c9ce42d7` brief, line 1, records native completion on 2026-12-07 at **06:35 UTC, exit 1**, with three failed chunks. The final native receipt and TRX files remain in the desktop candidate log root. Check them with `qualification-observe` before the window.

| Chunk | Evidence and impact at the pin | Master repair |
|---|---|---|
| `antiphon-ordinary-all-group-81` | Dispatch fixture omitted registration of the remote spill courier store. Production registered it. `4958e4e7` report lines 1–9 and the investigation identify the failing fixture. | `fb53412939` [Fixture investigation](2026-12-07-why-missed-remote-spill-courier-store.md) |
| `antiphon-ordinary-all-group-123` | **Product regression.** `ReviewCliFailureWorkflowTests` reproduced 2 pass / 1 fail on the exact pin. The correlation ID precedes the chain reason at `45a97f99:server/Application/Review/Execution/ReviewReviewSteps.cs:740`. The 140-character PR status can omit the CLI's `exit 7` even though node diagnostics still contain it. `cc33e317` report lines 1–15 confirms the production fix and 3/3 green on the separate repair branch. | `85a5c0dac96f9679f1c76649d781aa7dce1720d1`. The fix changes server code. |
| `server-persistence-all` | CARD-2344 fixture replayed to `20261203214057` and queried with today's model, which selects `PlacedBy` from the later `20261206170000` migration. A normal rc23 startup applies both. `2d46e8c8` report lines 1–16 records red on master and 6/6 green with the fixture fix. | `9926fff57e7506560174c212436e07b1883a3115`, test code only. |

The restart and deploy commands require host admission, health and exact SHA. The documented startup-path picks additionally require the native source probe and restore rehearsal. These are local activation checks. A failed or Impact run earns no `rc-release` credit and cannot support a pre-release tag, GitHub publication or promotion. The publisher requires an exact-candidate, credit-bearing green with exit 0, complete coverage, tests passed and report delivered. Interim verification uses distinct scheduled-master readiness and qualification receipts. It supplies no waiver for rc23 and stays off under existing policy. There is no activation override flag in either restart command. Use `--expected-server-sha` for identity and record the operator's decision for this SHA, the actual native result and the remaining product regression, the rehearsal result and receipts, and separately the observed activation. Tags, publish and promote remain human-only. [Release credits](../release-gates.md#two-lanes-two-kinds-of-credit) · [Startup-path picks](../release-gates.md#startup-path-rc-picks) · [Release identity](../release-gates.md#release-identity-is-not-local-activation) · [Interim verification](../release-gates.md#interim-verification-rounds)

## Version and migration path

For a ledger equal to the frozen legacy manifest minus the last ID:

1. Start **`197eba7d5bb15f356606ef7258ac0006d07842c7`** once against that database. It applies the single missing migration to `ReviewNodeExecutions`, taking the ledger to 243 IDs. Stop it after the ledger and startup checks pass.
2. Start **`45a97f99ef4438523e20cafa1e1e716235cf133a`**. Startup checks that the unsquashed ledger matches the 243-ID embedded manifest. It records `20261128220532_Baseline` and retains all legacy IDs. EF then applies 33 post-baseline migrations, for **277** total. There is no required standalone baseline startup. `869949128a7730453a545a0147b39cf0e8c79349` was the rehearsal's baseline-only observation and reached 244.
3. If 243 exact legacy IDs are already present, start rc23 directly. If a baseline is already present, compare all IDs with the manifest and rc23 migrations, and confirm no future or unknown schema before starting. An unexplained missing ID, branch migration, later migration, or application tables without history stops this path. A truly empty isolated developer database can initialize from rc23's baseline.

The November 30 clone refused pre-baseline master at 242 with `legacy-chain-incomplete` and named the missing migration. The same clone reached 243 on `197eba7d5` in 58.12 s and 244 on the baseline build in 51.55 s. Rehearsed successor builds applied the two GH-62 changes, dispatcher receipts and polling claims through 248 in separate starts. The guard runs before EF migration and seeding. Once the baseline is recorded it trusts the marker, which makes the external check for unfamiliar later IDs important. [Database migrations](../database-migrations.md#baseline-and-legacy-chain) · Source at rc23 `server/Infrastructure/Data/LegacyMigrationChain.cs:17–71`, `server/Program.cs:272–298`, and `src/Antiphon.Server.Persistence/Antiphon.Server.Persistence.csproj:19–23`. Evidence `41af0c3b` report lines 18–45.

### Migration inventory against the 242-ID receipt

The migration IDs below are also the filenames under `server/Migrations` at rc23, with the stepping-stone file at `197eba7d5`. Line numbers refer to `Up`. **Unmeasured** means an existing table needs the live count in step 1. **New** means the migration creates the table, so the starting row count is zero after creation. Existing and newly introduced tables must be distinguished from one another on any ledger already beyond the historical receipt. Historical counts in this table are from November 30.

| Migration ID | Operation and affected relation counts | Evidence |
|---|---|---|
| `20261128054109_AddReviewNodeExecutionWarnings` | Nullable `text[]` column on `ReviewNodeExecutions` (unmeasured). | 11–18, rehearsed |
| `20261128220532_Baseline` | Ledger INSERT only on this path, `__EFMigrationsHistory` 243 → 244. The baseline's full creation DDL applies only to a fresh database. | `LegacyMigrationChain.cs:55–71`, rehearsed |
| `20261128222819_AddReviewPackTaskBinding` | Three nullable columns, filtered index and FK on `AgentTasks` (34,997) referencing `ReviewRuns` (0). | 14–47, rehearsed |
| `20261129075621_BindReviewRepositoryIdentity` | Nullable column and filtered index on `ReviewSubjects` (unmeasured). | 13–25, rehearsed |
| `20261129092214_AddDispatcherAdmissionReceipts` | New `AgentTaskAdmissionAlerts` and `AgentTaskAdmissionRetries`, each with a PK. | 14–48, rehearsed |
| `20261130042222_ClaimReviewPollingCommands` | New `ReviewPollingCommandClaims` with PK, and status normalization UPDATE on `ReviewNodeExecutions` (unmeasured). | 13–31, rehearsed |
| `20261130111006_AcknowledgeReviewPollingCommands` | Four nullable columns and a nonnullable constant-default attempts column on new `ReviewPollingCommandClaims`. | 16–46, clone pending |
| `20261130123310_EnforceOneOpenReviewRunPerPullRequest` | Two nullable columns and partial unique index on `ReviewRuns` (0). Backfills from `ReviewSubjects` and reads `ReviewIterations` (both unmeasured). Temporary work table, closes duplicate/unbound runs, updates `ReviewGates` and updates/inserts `ReviewNodeExecutions` (both unmeasured). | 17–94, clone pending |
| `20261130133901_ScopeReviewWorkflowRevisions` | Four nullable columns, replace hash index and add scoped index on `ReviewWorkflowRevisions` (unmeasured). | 17–63, clone pending |
| `20261130195809_AddScheduleDelegateKind` | Nullable payload and constant-default flag on `Schedules`, nullable task ID on `ScheduleFires` (both unmeasured). | 14–31, clone pending |
| `20261201064722_AddReviewRunDryRun` | Two nonnullable columns with false/empty-array defaults on `ReviewRuns` (0). | 14–26, clone pending |
| `20261201091017_AddScheduleReviewRunKind` | Nullable columns on `Schedules` and `ScheduleFires` (both unmeasured). | 14–24, clone pending |
| `20261201155910_AddReviewSourcePinEvents` | New `ReviewSourcePinEvents` with PK and index. | 15–39, clone pending |
| `20261201182010_AddReviewRunPendingWorkflowRevision` | Nullable column on `ReviewRuns` (0). | 14–18, clone pending |
| `20261203013701_AddReviewCliProfiles` | Nullable columns on `ReviewRuns` (0) and `ReviewNodeExecutions` (unmeasured). | 13–32, clone pending |
| `20261203024246_AddReviewSourcePinEventDrafts` | Three nullable columns on new `ReviewSourcePinEvents`. | 14–31, clone pending |
| `20261203035617_AddReviewModelCache` | Nullable column on `ReviewRuns` (0), nullable and constant-default columns on `ReviewNodeExecutions` (unmeasured). New `ReviewModelCacheEntries` with PK and two indexes. | 14–84, clone pending |
| `20261203083551_AddReviewOutboxEvents` | New `ReviewOutboxEvents` with PK, identity sequence, unique and filtered indexes. | 15–43, clone pending |
| `20261203115511_AddByoaKeys` | New `ByoaKeys` and `ByoaKeyRequests` with PKs, FK and indexes. | 14–93, clone pending |
| `20261203115823_AddCheckFactsSnapshot` | Nullable text column on `AgentTasks` (34,997). | 11–17, clone pending |
| `20261203155725_AddReviewArtifactBlobs` | New `ReviewArtifactBlobs` with PK and index. | 14–35, clone pending |
| `20261203162654_AddSubscriptionQuotaObservations` | New `SubscriptionQuotaObservations` with PK and index. | 14–40, clone pending |
| `20261203181457_AddByoaViaKeyIds` | Nullable columns on `ReviewGates` and `ReviewFindingEvents` (both unmeasured), and new `ByoaKeyRequests`. | 14–31, clone pending |
| `20261203200639_MaintainReviewOutbox` | Replace pending index, add indexes and nullable/constant-default columns on new `ReviewOutboxEvents`. New `ReviewConfigObservations` with composite PK. | 14–91, clone pending |
| `20261203211612_AddReviewRunTemplateSnapshot` | Nullable column on `ReviewRuns` (0). | 11–15, clone pending |
| `20261203214057_TrackReviewHostThreadResolution` | Nullable column and UPDATE of accepted rows on `ReviewFindings` (unmeasured). | 13–25, clone pending |
| `20261205210601_AddReviewTriggerCoverageNotes` | New `review_trigger_coverage_note` with PK and indexes. | 15–44, clone pending |
| `20261205215855_AddReviewTriggerPolicy` | New `review_repository`, `review_trigger_decision`, `review_trigger_rule` and `review_trigger_rule_revision` with PKs, FK and indexes. | 14–122, clone pending |
| `20261205223500_AddReviewBehindAndSeenRepositories` | Two nullable columns on `ReviewRuns` (0), new indexed `review_repository_event_bucket` with FK to new `review_repository`. | 12–33, clone pending |
| `20261206005022_AddReviewTriggerOverrides` | Nullable column on `ReviewRuns` (0). New `review_trigger_override` and `review_trigger_override_decision` with PKs and indexes. | 14–93, clone pending |
| `20261206013000_AddReviewTriggerRepositoryPolicy` | Two nullable JSONB columns on new `review_repository`, and new `review_trigger_budget` with composite PK. | 12–24, clone pending |
| `20261206140000_AddReviewNodeCostSource` | Nullable column on `ReviewNodeExecutions` (unmeasured). | 13–18, clone pending |
| `20261206170000_AddReviewFindingPlacement` | Three nullable columns on `ReviewFindings` (unmeasured). | 13–31, clone pending |
| `20261206190000_AddReviewCredentialProfiles` | Nullable columns on `ReviewRuns` (0) and `ReviewNodeExecutions` (unmeasured), index on the latter. | 13–31, clone pending |
| `20261206200000_AddReviewCredentialFingerprints` | Nullable column on `ReviewNodeExecutions` (unmeasured). | 13–18, clone pending |

The two GH-62 migrations took **136 ms** in EF DDL statements, including **100 ms** for the `AgentTasks` index, **6 ms** for the FK and **25 ms** for the `ReviewSubjects` index. Sampled lock holds were `AgentTasks` AccessExclusive **499–504 ms**, `ReviewRuns` ShareRowExclusive **394–399 ms** and `ReviewSubjects` AccessExclusive **49–54 ms**. The whole migration phase took **11.62 s** on the restored clone. Those are reference measurements at the old cardinalities. A 5 s `lock_timeout` in the early migrations bounds lock acquisition for a statement, not time holding a granted lock. The later column additions with nullable or constant defaults avoid a heap rewrite in PostgreSQL 16. Ordinary index builds and FK validation can scan and block writes, and UPDATEs still create new row versions. Measure the duplicate-run closure, workflow index replacement, AgentTasks column addition, findings backfill and node credential index on a current-size clone, along with the complete startup. [Rehearsal `41af0c3b` report lines 22–45](https://antiphon.desktop.codeperf.net/api/agent-tasks/41af0c3b) · [PostgreSQL 16 ALTER TABLE](https://www.postgresql.org/docs/16/sql-altertable.html) · [PostgreSQL 16 CREATE INDEX](https://www.postgresql.org/docs/16/sql-createindex.html)

The December 6 production catalog estimated **5,509,465** live rows and **4,400 MiB** total for `TranscriptEntries`. Neither the stepping stone nor the rc23 upgrade path issues transcript table DDL or a full heap rewrite. `git ls-tree -r --name-only 45a97f99 server/Migrations` excludes `20261207030000_AddTranscriptEffectiveTimeIndex`; the same check at `origin/master` includes it. Existing startup and session transcript catch-up work can still spend time on those rows. [Production transcript measurements](../superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md#evidence)

## Execute in order

Run the Windows blocks in PowerShell 7 from an independent owning shell, outside any delegate Job Object. Run host Docker commands on server2's **host** daemon. In command examples `$prodEnv`, `$gateConfig`, `$archive`, `$recoveryId`, `$orchestratorId` and `$holdUntilUtc` come from the owning operator or the immediately preceding receipt. Pass private configuration by path. Check each native exit before issuing the next command.

### 1. AUTONOMOUS (orchestrator) — verify the refs, writer, ledger and capacity

From `C:\src\Antiphon` on desktop:

```powershell
Set-Location 'C:\src\Antiphon'
$old = '5c0883bf203d122fdc7d4556e79087af2a683669'
$pre = '197eba7d5bb15f356606ef7258ac0006d07842c7'
$pin = '45a97f99ef4438523e20cafa1e1e716235cf133a'
$api = 'https://antiphon.desktop.codeperf.net'
$direct = 'http://127.0.0.1:17202'
$prod = 'antiphon-server2-postgres-postgres-1'
$stage = 'C:\Users\lndco\antiphon-snapshot-staging'
$destination = 'C:\Users\lndco\antiphon-backups'
$rcRef = 'refs/heads/rc/2026-12-07.23'
$projectId = 'd4ea7ae9-e769-474b-95b9-aa25fbc1303f'

git status --porcelain
git rev-parse HEAD
git ls-remote origin $rcRef
git fetch --no-tags origin $rcRef
git rev-parse FETCH_HEAD
git cat-file -e "${pre}^{commit}"
git cat-file -e "${old}^{commit}"
Get-Item logs/apphost.restart.lock, logs/apphost.launch.lock -ErrorAction SilentlyContinue
Test-Path 'C:\Antiphon\runner\phone-home.json'
Invoke-RestMethod "$direct/health"
Invoke-RestMethod "$direct/api/version"
Invoke-RestMethod "$api/api/version"
Invoke-RestMethod "$api/api/session-runners"
docker --context antiphon-server2 version
docker --context antiphon-server2 inspect --format '{{.Name}} {{index .Config.Labels "com.docker.compose.project"}} {{range .Mounts}}{{.Name}}:{{.Destination}} {{end}}' $prod
```

On the trusted server2 host, compare `docker ps --format '{{.Names}} {{.Ports}}'` with the public vhost upstream. If Linux 17400 answers, require the owning vhost and active DB client to identify which process is serving. On A2, require the exact old SHA from 17202 and public API and no phase-2 phone-home file. Public `/health` returned the client HTML here, so use the direct server health endpoint and require its health body. On B, require the Linux 17400 probe directly and desktop 17202 stopped. Confirm the production database name, cluster, volume and writer before any snapshot.

Run this bounded read-only SQL through the trusted desktop context. It returns the full ledger, count and max, exact counts of existing migration-touched relations other than the large transcript table, catalogs' estimated transcript rows and database bytes. Missing tables are explicit in the catalog output. On server2 itself the equivalent is `docker exec -i` with the same container and `psql` arguments.

```powershell
@'
BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY;
SET LOCAL statement_timeout = '15s';
SET LOCAL lock_timeout = '2s';
SELECT current_database(), current_setting('server_version'),
       pg_database_size(current_database());
SELECT count(*), max("MigrationId"),
       bool_or("MigrationId" = '20261128054109_AddReviewNodeExecutionWarnings'),
       bool_or("MigrationId" = '20261128220532_Baseline')
FROM public."__EFMigrationsHistory";
SELECT "MigrationId" FROM public."__EFMigrationsHistory" ORDER BY "MigrationId" COLLATE "C";
WITH wanted(name) AS (VALUES
 ('AgentTasks'), ('ReviewRuns'), ('ReviewSubjects'), ('ReviewIterations'),
 ('ReviewNodeExecutions'), ('ReviewGates'), ('ReviewWorkflowRevisions'),
 ('ReviewFindings'), ('ReviewFindingEvents'), ('Schedules'), ('ScheduleFires'),
 ('AgentTaskAdmissionAlerts'), ('AgentTaskAdmissionRetries'), ('ReviewPollingCommandClaims'),
 ('ReviewSourcePinEvents'), ('ReviewModelCacheEntries'), ('ReviewOutboxEvents'),
 ('ByoaKeys'), ('ByoaKeyRequests'), ('ReviewArtifactBlobs'), ('SubscriptionQuotaObservations'),
 ('ReviewConfigObservations'), ('review_trigger_coverage_note'), ('review_repository'),
 ('review_trigger_decision'), ('review_trigger_rule'), ('review_trigger_rule_revision'),
 ('review_repository_event_bucket'), ('review_trigger_override'),
 ('review_trigger_override_decision'), ('review_trigger_budget'), ('TranscriptEntries'))
SELECT w.name, CASE WHEN s.relid IS NULL THEN 'absent' ELSE 'present' END,
       s.n_live_tup, pg_total_relation_size(s.relid)
FROM wanted w LEFT JOIN pg_stat_user_tables s ON s.schemaname = 'public' AND s.relname = w.name
ORDER BY w.name;
SELECT format('SELECT %L, count(*) FROM %I.%I', relname, schemaname, relname)
FROM pg_stat_user_tables
WHERE schemaname = 'public' AND (
    relname IN ('AgentTasks', 'Schedules', 'ScheduleFires', 'ByoaKeys', 'ByoaKeyRequests',
                'SubscriptionQuotaObservations', 'AgentTaskAdmissionAlerts', 'AgentTaskAdmissionRetries')
    OR relname LIKE 'Review%' OR relname LIKE 'review\_%')
ORDER BY relname
\gexec
SELECT client_addr, application_name, state, count(*)
FROM pg_stat_activity
WHERE datname = current_database() AND backend_type = 'client backend' AND pid <> pg_backend_pid()
GROUP BY 1, 2, 3 ORDER BY 1, 2, 3;
COMMIT;
'@ | docker --context antiphon-server2 exec -i $prod psql -X -qAt -v ON_ERROR_STOP=1 -U antiphon -d antiphon
if ($LASTEXITCODE) { throw 'Production read-only preflight failed' }
```

Use this helper for subsequent exact set comparisons. Save the pre-window ledger outside the repo.

```powershell
function Read-ProductionLedger {
    'BEGIN READ ONLY; SET LOCAL statement_timeout = ''10s''; SELECT "MigrationId" FROM public."__EFMigrationsHistory" ORDER BY "MigrationId" COLLATE "C"; COMMIT;' |
        docker --context antiphon-server2 exec -i $prod psql -X -qAt -v ON_ERROR_STOP=1 -U antiphon -d antiphon
    if ($LASTEXITCODE) { throw 'Production ledger read failed' }
}
$legacy = @(git show "${pin}:server/Migrations/legacy-chain.txt" | Where-Object { $_ -match '^\d{14}_' })
$rcMigrations = @(git ls-tree -r --name-only $pin server/Migrations |
    ForEach-Object { if ($_ -match '/(\d{14}_[^.]+)\.Designer\.cs$') { $Matches[1] } })
$expected = $legacy + $rcMigrations
$ledgerBefore = @(Read-ProductionLedger)
if ($legacy.Count -ne 243 -or $rcMigrations.Count -ne 34) { throw 'Unexpected source migration inventory' }
$legacyTip = '20261128054109_AddReviewNodeExecutionWarnings'
$legacyBeforeTip = @($legacy | Where-Object { $_ -cne $legacyTip })
```

Require the observed ledger to match one of the supported cases above. On the likely path, `Compare-Object $legacyBeforeTip $ledgerBefore -CaseSensitive` returns nothing. Before altering a production setting, compare only setting names with the pinned source (step 2). **Stop / rollback:** stop at any ambiguous writer, missing host access or unexpected ledger. At this point no service or data change needs undoing.

### 2. HUMAN-ONLY — approve the window and bind the exact-pin clone rehearsal

Use a verified, representative recent archive on isolated PostgreSQL and retain a fresh quiesced archive for step 4. A standard restore check from the desktop is:

```powershell
.\scripts\antiphon.cmd postgres-snapshot --plain --execute --restore-drill --target server2 --staging-path $stage
```

This checks the most recent archive in the configured destination in a network-none scratch container. For application startup, restore the same exact archive into the separate documented drill compose project on server2 and connect only the isolated application harness. Keep the scratch env file mode 0600, use the PostgreSQL image pinned in step 1 and set the clone-only DB connection through the approved secret path. Use isolated server ports and state/keys. Fence all paths to production DB, runner, Kafka, GitHub and real provider credentials. Example restore on the owning host with a verified dump available through an owner-private path `$cloneArchive`:

```sh
docker compose --env-file "$drillEnv" -f docker-compose.server2-postgres-drill.yml -p antiphon-server2-postgres-drill up -d
docker inspect --format '{{.Name}} {{index .Config.Labels "com.docker.compose.project"}} {{range .Mounts}}{{.Name}}:{{.Destination}} {{end}}' antiphon-server2-postgres-drill-postgres-1
docker exec antiphon-server2-postgres-drill-postgres-1 pg_isready -U antiphon -d antiphon
docker exec -i antiphon-server2-postgres-drill-postgres-1 pg_restore --exit-on-error --no-owner --no-acl -U antiphon -d antiphon < "$cloneArchive"
```

Require the named drill volume, empty scratch database before restore, and the verified PostgreSQL image. The command above is the application rehearsal's clone restore, separate from the snapshot tool's network-none restore verification. Start the exact builds in the version path against the clone and record EF IDs, migrated counts, per-DDL and total startup times and sampled `pg_locks`. Check the closure/backfill outputs from the inventory, the review-detail cast and a rollback restore boot at `$old`. Use a scratch-only review run with node executions to cover the old reader and the bounded PR status behavior. Verify candidate startup against each target's effective settings. When startup-path changes apply, run the native Windows probe and the fresh-process `restore Antiphon.AppHost` rehearsal from the exact clean pin per the owner. Confirm the Windows Full lock and broker are free before scheduling a desktop restart. [Native rehearsal commands](../release-gates.md#startup-path-rc-picks) · [DB clone recipe](../docker-stack.md#scratch-restore-drill)

For the Linux app rehearsal, provision an owned internal network and attach only the scratch app and scratch Postgres. For each `$trialSha`, use a clean source tree `$trialRoot` at that SHA and a private `$trialEnv` with a clone-only connection to `rc23-drill-db:5432`. Set `SessionRunner__Enabled`, `PhoneHomeRunner__Enabled`, `Hangfire__ServerEnabled`, `Schedules__Enabled`, `ChannelBridge__Enabled` and `Review__Polling__Enabled` false for the migration-only pass. Bind the app to port 8080 in the container. Restore and test the old build on a second clean restore of the archive for the rollback proof.

```sh
docker network create --internal rc23-activation-drill
docker network connect --alias rc23-drill-db rc23-activation-drill antiphon-server2-postgres-drill-postgres-1
test "$(git -C "$trialRoot" rev-parse HEAD)" = "$trialSha"
scripts/antiphon build-slot --label rc23-drill-image -- docker build --build-arg "SOURCE_REVISION=$trialSha" -t "rc23-drill:$trialSha" "$trialRoot"
docker run -d --name "rc23-drill-app-$trialSha" --network rc23-activation-drill --env-file "$trialEnv" "rc23-drill:$trialSha"
docker exec "rc23-drill-app-$trialSha" curl -fsS http://127.0.0.1:8080/health
docker exec "rc23-drill-app-$trialSha" curl -fsS http://127.0.0.1:8080/api/version
docker stop "rc23-drill-app-$trialSha"
```

Create and attach the network once for the rehearsal, then run the per-build block in order through the leased build lane. Wait for startup and collect the receipt before stopping each app. Clean up only the rehearsal-owned resources under the drill runbook.

Record the failed Impact receipt without changing its flags. From the desktop qualification owner use `dotnet exec $cli qualification-observe --task-root $rc.taskRoot --state-root $rc.stateRoot`, where the launch report's task root supplies the structured paths. An observer exit 0 can describe a failed native run. Record the outbox fixture, remote spill fixture and the product status-text regression individually. [Qualification observation contract](../release-gates.md#inspecting-and-stopping-a-qualification)

Configuration preflight:

- The pinned `server/appsettings.json` adds PostgreSQL timeout defaults, disk pressure thresholds and cleanup settings. Delegation options bind with defaults and validate shapes and Windows paths. Review adds optional credential/trigger profile configuration. Empty profiles use the existing default, and configured profile rows must have a valid credential source and trigger target. No new unconditional startup key was found in those changed settings. Compare the actual AppHost and server user-secret **names** using the approved settings reader's names-only projection. Do not run a raw `dotnet user-secrets list` to the terminal. Preserve the existing server2 DB endpoint, `ANTIPHON_SKIP_DEV_POSTGRES=1` on A2, runner and phone-home keys, operator token custody, and the existing protected key ring. [Delegation validation](../../server/Application/Settings/DelegationSettingsRegistration.cs#L17) · [Review validation](../../server/Api/ReviewChainRegistration.cs#L47) · [Data protection alias contract](../agent-credentials.md#key-ring-settings-renamed-2026-12-01)
- Topology B's checked-in compose changes its four `AgentTui__KeyRingPath` / `AgentTui__KeyProtection__*` mappings to `DataProtection__*`, which retain the old aliases, and defaults runner worktree retention to report-only. Check the private env file's key names without values. Use `docker inspect --format '{{range .Config.Env}}{{println (index (split . "=") 0)}}{{end}}' antiphon-server2-server-server-1 | sort -u` on an existing B host and `sed -nE 's/^([A-Za-z_][A-Za-z0-9_]*)=.*/\1/p' "$prodEnv" | sort -u` for a conventional compose env file. Compare names with `docker-compose.server2-server.yml` at rc23. The deploy command must see the correct `SOURCE_REVISION`, the existing certificate/key and operator token file references, PostgreSQL and runner connection keys, and the desktop-win home and secret keys. Verify the production certificate through the deploy validator. Keep only one Hangfire worker, with PostgreSQL storage and recurring job continuity verified where B is in use. [Production env contract](../docker-stack.md#environment-key-names)
- The runner's pinned executable versions in `45a97f99:docker/session-runner-grok/Dockerfile:98,104,153` are Grok **1.0.41**, Claude Code **2.1.327** and Codex **0.170.0**. This runner's `grok --version`, `claude --version` and `codex --version` matched. The public census reported desktop Codex 0.170.0. Those image version pins do not change from the old server SHA. No independent CLI upgrade is required before rc23. Read the installed desktop versions before its restart and smoke the provisioned agent kinds after. A later CLI change has its own build, native qualification and rollout order. [CLI upgrade policy](../cli-upgrade.md)

From the approved desktop operator profile, compare the production user-secret **names** with the committed configuration and validators. Keep the output private to the window log.

```powershell
foreach ($store in 'aspire-antiphon-apphost', 'antiphon-server') {
    $settingsFile = Join-Path $env:APPDATA "Microsoft\UserSecrets\$store\secrets.json"
    if (Test-Path -LiteralPath $settingsFile -PathType Leaf) {
        $settingsMap = Get-Content -Raw -LiteralPath $settingsFile | ConvertFrom-Json -AsHashtable
        $settingsMap.Keys | Sort-Object | ForEach-Object { "$store/$_" }
        Remove-Variable settingsMap
    }
}
git diff 5c0883bf 45a97f99 -- 'server/appsettings*.json' docker-compose.server2-server.yml docker-compose.server2-runner.yml
```

**Stop / rollback:** no production outage if the exact-pinned clone fails, the data changes or lock time exceed the reviewed window, the rollback boot fails, native startup proof is missing, or prerequisites cannot be shown. Keep the current serving build in that case.

### 3. AUTONOMOUS (orchestrator) — drain work before the database window

Announce the write hold and pause the producers. Cover every standing orchestrator and every landable project. Use the approved worker/schedule controls during the window and let existing in-flight jobs finish.

```powershell
.\scripts\antiphon.cmd keep-six --hold --agent $orchestratorId --reason 'rc23 database activation window' --until $holdUntilUtc
Invoke-RestMethod "$api/api/orchestrators/keep-six"
(Invoke-RestMethod "$api/api/agent-tasks?projectId=$projectId&landPending=true").items
Invoke-RestMethod "$api/api/agent-tasks/pipeline?projectId=$projectId"
Invoke-RestMethod "$api/api/session-runners"
.\scripts\antiphon.cmd recover-repository-children --repository 'C:\src\Antiphon'
```

A keep-six hold suppresses refilling. Manually halt dispatch, land admission, queue-producing schedule firings, webhook triggers and external automation across the window. Drain pre-existing queued work and all requested/running lands. The canonical repo must be clean, with no half-reset worktree or uncertain child. Stop or defer review runs with queued outbox effects and snapshot or scheduled maintenance jobs that would overlap the window. The operator owns external scheduler or gateway changes. Close user/API writes and pause channel ingress and outbound retries at the confirmed gateway and bridge, retaining broker offsets and queued deliveries. `am-service` is a separate deployment. If the gateway must be stopped under its owner, use `cd /home/mc/antiphon-messaging && docker compose stop messaging-service` on the confirmed gateway host, then `docker compose start messaging-service` at release. Record expected consumer groups and backlog before/after. Keep public ingress fenced through candidate verification and validate runner auth/catch-up before restoring dispatch.

For an enabled Antiphon schedule that would enqueue during the hold, the owning operator can record its ID with `scripts\antiphon.cmd schedule get <id> --json`, use `schedule disable <id>` before the drain and restore only that schedule with `schedule enable <id>` after acceptance. Check independent schedulers and Hangfire separately. The dispatcher and land workers are registered at startup, so the hold depends on empty eligible queues and gated producers before both starts. [Schedule CLI](../../scripts/lib/Antiphon.Nightly/ScheduleCli.cs#L5) · [Hosted workers](../../server/Composition/AntiphonComposition.cs#L1541)

Snapshot the **inventory** of task/session IDs, runner/store/launch generation, outstanding prompts and side effects. Allow working delegates to finish and report. Keep proven idle, detached sessions and their runner manifests. Stop admitting new turns so no task crosses the snapshot cutoff mid-delivery. Graceful server stop drains in-flight launches within its configured bound, returns phone-home `server_stopping`, and allows a received Starting launch to reattach. A launch the runner never got can fail. Detached Windows PtyHosts and Herdr survive AppHost stop and normal runner restart. Reconnect alone does not prove delivery. Require catch-up List, generation match, and transcript-confirmed UserPrompt where a turn delivery is in doubt. Pending message obligations must be preserved. [Session shutdown and catch-up](../session-runtime-invariants.md#L1082) · [Restart/land ownership](../orchestration-loop.md#orchestrator-operational-autonomy-restart-rollout)

**Stop / rollback:** abort the window if there are open lands or ambiguous working/launching seats after the drain budget, or an independent writer cannot be held. Lift only the holds owned by the window after validating the original service. `--kill-sessions`, settings or budget edits outside the documented rollout operations, and stopping standing agents remain human-only absent the specific CARD-0934 server2 drain-cap procedure.

### 4. HUMAN-ONLY — stop the sole writer and take the fresh rollback point

For A2, from independent desktop PowerShell with both AppHost locks clear:

```powershell
.\scripts\antiphon.cmd set-apphost-maintenance --enter-if-absent
.\scripts\antiphon.cmd restart-apphost --stop-only --expected-server-sha $old
Get-NetTCPConnection -State Listen -LocalPort 17202,17203,17205 -ErrorAction SilentlyContinue
```

For B, keep desktop maintenance and its logon/watchdog protections in place. On the server2 host, stop just the confirmed production API writer after its graceful shutdown using the existing private operator token path and the documented `POST /api/operator/shutdown` procedure. If the service is still running after that bounded stop, run `docker compose --env-file "$prodEnv" -f docker-compose.server2-server.yml -p antiphon-server2-server stop server` from the serving compose directory. Check that loopback 17400 is closed and the writer is stopped. Keep both the direct sidecar and the persistent phone-home runner up. [Operator shutdown](../ops-http.md#L181) · [AppHost deliberate downtime](../apphost-runbook.md)

Repeat the step 1 read of `pg_stat_activity` and the ledger. Require no remaining application writers, active external jobs, in-memory Hangfire work or transactions that can span the cutoff. Hangfire and the server-hosted schedule and dispatcher workers stop with their host. Repeated observations should show the same held state. After the snapshot, controlled startup/migration writes are expected. Keep queues drained and intake paused at both starts. Verify that the staging, snapshot and recovery paths are owner-private and have space:

- Use `Get-PSDrive -Name C` on the desktop and, on the server2 host, `docker info --format '{{.DockerRootDir}}'` followed by `df -B1 <docker-root>` and `docker exec antiphon-server2-postgres-postgres-1 df -B1 /tmp /var/lib/postgresql/data`. Check the OneDrive volume/quota if using the configured copy.
- Let `D` be the current `pg_database_size` and `A` a conservative current archive size bound from the clone/backup receipts. Allow at least **2 × A** free on the Windows staging/destination volume for the staged and published copy, plus **A** on the same volume if also holding a local OneDrive copy. Allow **2 × A** in the source container's writable data filesystem for dump plus verification transfer, and another **D + A** on the recovery host for one clone/restore and the uploaded archive, with additional space for WAL and indexes. Add the budgets when volumes share a filesystem or more than one clone is retained. These are space budgets, not measured peak usage. Rehearsal provides the operational reserve.
- November 30 recorded **1,035,402,216 bytes**, dump and verified copy **32m 53s**, scratch restore **14m 11s**. November 24's **905,456,635-byte** dump took **390 s**. The last independently verified total DB size here was **4,845,394,967 bytes** on November 24, and the transcript table alone was 4,400 MiB on December 6. Use today's size and rehearsal times to reserve the window. As a historical envelope the November 30 snapshot plus drill took **47 minutes**, and two AppHost starts at 3–5 minutes each give **53–57 minutes** before smoke, migration timing differences or rollback. Keep a separate tested restore interval available. [Historical transfer and size](2026-11-24-server2-db-backup-verification.md) · Evidence `41af0c3b` report lines 3–16, 78–92.

Run from the desktop with the trusted remote context:

```powershell
.\scripts\antiphon.cmd postgres-snapshot --plain --execute --one-drive-copy --target server2 --staging-path $stage --destination $destination
.\scripts\antiphon.cmd postgres-snapshot --plain --execute --restore-drill --target server2 --staging-path $stage --destination $destination
Get-Item -LiteralPath $archive
Get-FileHash -Algorithm SHA256 -LiteralPath $archive
```

Set `$archive` to the **exact** `C:\Users\lndco\antiphon-backups\antiphon-<UTC>.dump` identified by the successful snapshot receipt. Confirm that the drill selected it, and that the copied file under `C:\Users\lndco\OneDrive\Backups\antiphon-postgres` hashes to the same digest. Record cutoff, ledger, row/sequence samples, source SHA, archive bytes and SHA-256 in the private window log. Serialize the daily Windmill backup against this interval so the drill cannot select an intervening archive. [Snapshot implementation and paths](../../scripts/lib/Antiphon.Nightly/PostgresSnapshotRun.cs#L489) · [Backup retarget](../docker-stack.md#server2-host-postgres-card-1406)

**Stop / rollback:** if snapshot, restore verification, free space or drained-writer proof fails, resume only the verified old writer on the original DB, then reopen intake. After either upgrade build has started use step 9.

### 5. AUTONOMOUS (orchestrator) — finish the legacy chain if the ledger requires it

For A2, retain the production connection through AppHost's existing private configuration. With AppHost stopped, clean canonical checkout verified, and window controls in force:

```powershell
git switch --detach $pre
if ((git rev-parse HEAD) -cne $pre) { throw 'Wrong stepping-stone source' }
.\scripts\antiphon.cmd restart-apphost --expected-server-sha $pre
$applied = @(Read-ProductionLedger)
if ($applied.Count -ne 243 -or (Compare-Object $legacy $applied -CaseSensitive)) {
    throw 'Stepping-stone ledger mismatch'
}
Invoke-RestMethod "$direct/health"
Invoke-RestMethod "$direct/api/version"
.\scripts\antiphon.cmd restart-apphost --stop-only --expected-server-sha $pre
```

Require only the warnings migration was added. Recheck that the old writer has drained before proceeding. If B is the confirmed topology and the live ledger requires this build, first rehearse the exact old image under B's production-compatible Compose settings against a clone. Use the production deploy gate with the clean stepping-stone source and a private env stamped `SOURCE_REVISION=$pre`, verify at 17400 and stop just the server as in step 4. The November 30 receipt proves the startup on scratch, and did not exercise that image swap on B. A first-time B cutover from today's A2 should complete the stepping stone with the sole desktop writer before bringing up Linux.

**Stop / rollback:** stop at a failed start, mismatched SHA, lock timeout, changed writer census or different ledger. Use step 9 once a migration or startup write might have happened.

### 6. AUTONOMOUS (orchestrator) — activate the pinned API and its client

For the observed A2 topology, with the sole source root clean and the same database confirmed:

```powershell
git switch --detach $pin
if ((git rev-parse HEAD) -cne $pin) { throw 'Wrong rc23 source' }
.\scripts\antiphon.cmd restart-apphost --expected-server-sha $pin
Invoke-RestMethod "$direct/health"
$v = Invoke-RestMethod "$direct/api/version"
if ($v.version -cne $pin -or $v.capabilities -cnotcontains 'land-v2') { throw 'Server identity or capability mismatch' }
$applied = @(Read-ProductionLedger)
if ($applied.Count -ne $expected.Count -or (Compare-Object $expected $applied -CaseSensitive)) {
    throw 'rc23 ledger does not match the rehearsed full path'
}
.\scripts\antiphon.cmd client-mode --status
.\scripts\antiphon.cmd verify-dev-stack --skip-browser
```

The ledger equality above is for the historical full-legacy path. If starting from an approved baseline database with no retained legacy IDs, use its rehearsed expected set including all rc23 entries and whichever frozen rows were already present. Expect `legacy-chain-cutover: baseline recorded 20261128220532_Baseline` when entering with only legacy rows. Inspect startup logs and health and wait for the Vite build/watch status to report a fresh successful bundle at 17203. Confirm 17205 and runner 17204. On A2 `verify-dev-stack` honors `ANTIPHON_SKIP_DEV_POSTGRES=1` and checks the configured database endpoint. [Built client and restart outcomes](../apphost-runbook.md#verify-health-and-the-code-actually-loaded) · [Verifier skip logic](../../scripts/lib/Antiphon.Nightly/DevStackVerify.cs#L109)

If **B is already established**, use the approved production compose env and a clean server2 host checkout at the requested SHA. Pin the source revision in the untracked env file through its owner. From that checkout:

```sh
pin=45a97f99ef4438523e20cafa1e1e716235cf133a
git status --porcelain
test "$(git rev-parse HEAD)" = "$pin"
scripts/antiphon deploy-server2-server --what-if --env-file "$prodEnv" --expected-server-sha "$pin"
scripts/antiphon deploy-server2-server --execute --env-file "$prodEnv" --expected-server-sha "$pin"
scripts/antiphon restart-linux-server --config "$gateConfig" --expected-server-sha "$pin" --what-if
curl -fsS http://127.0.0.1:17400/health
curl -fsS http://127.0.0.1:17400/api/version
```

`deploy-server2-server` builds and recreates through Compose and verifies 17400. Its production compose also owns the direct sidecar. Account for that sidecar's sessions before its image is rebuilt. `restart-linux-server` is the existing-container SHA gate, implemented in `LinuxServerRestart.cs` since unit 64. Even `--execute` cannot replace a running container with a new image. If the expected SHA already serves it is a no-op. A moved tag or same old image will refuse. The embedded client travels in the server image. [Linux SHA gate](../docker-stack.md#linux-server-sha-restart-gate-card-1745) · [Deploy command declaration](../../scripts/lib/Antiphon.Nightly/Server2ServerDeploy.cs#L4)

**HUMAN-ONLY topology decision.** On A2 the above Linux production deployment is part of the CARD-1744 single-writer move, with its own P-1–P-15, vhost switch, key custody, desktop-win supervision and rollback. An rc23 upgrade in A2 leaves the desktop as the sole writer. If the operator separately commissions CARD-1744, run its amended phases at the exact tested pin after preparing the sidecar and ingress, with the desktop stopped before starting Linux. While B serves, desktop 17204 can be upgraded on the desktop checkout as a runner. A 17202/17203/17205 developer launch would require a separately isolated database and runner setup under the AppHost guards. The production desktop maintenance and phase-2 phone-home file stay in place while B serves. [CARD-1744 cutover](../superpowers/plans/2026-11-08-card-1744-cutover-plan.md#2-preconditions) · [Desktop phase-2 guards](../superpowers/plans/2026-11-18-card-1744-runbook-g1-g3-amendment.md) · [AppHost maintenance](../apphost-runbook.md#scheduled-tasks-and-deliberate-downtime)

**Stop / rollback:** AppHost exit 3 requires ownership/lock inspection, exit 1 may leave a launching child, and exit 5 retains the lock. Resolve the actual process and startup log before retrying or releasing the fence. Unhealthy API, unexpected version, unsupported ledger, failed migration, invalid client build, or a rogue second writer stops reopening. Use step 9 for schema rollback.

### 7. AUTONOMOUS (orchestrator) — refresh the desktop runner, verify and release the DB hold

From the canonical checkout at the rc23 pin, after the API, ledger and client pass, and when no native qualification lease or shared AppHost lock owns the desktop:

```powershell
.\scripts\antiphon.cmd restart-session-runner
.\scripts\antiphon.cmd restart-session-runner --wait-only --timeout-sec 180
.\scripts\antiphon.cmd check-daemon-build
$runner = Invoke-RestMethod 'http://127.0.0.1:17204/capabilities'
$runner.build.commitSha
Invoke-RestMethod "$api/api/session-runners"
```

Use `restart-session-runner --hard` in place of the first command when the supervisor itself needs refreshing, including the first SHA-stamped restart per the owner or the approved CARD-1744 phone-home switch. Leave `--kill-sessions` off. Require the expected runner SHA, advertised features, build-slot health and detached session re-adoption from manifests and Herdr sidecars. On B, check `desktop-win` registration and use the direct sidecar status on 17400 in addition to the persistent `server2` status. On A2, check the server2 phone-home runner has recovered after the API restart and has a successful catch-up List. Compare with the inventory from step 3. [Desktop runner supervision](../apphost-runbook.md#restart-only-the-runner)

Record the public `/api/version` exact SHA with `land-v2` and `operator-shutdown-v1`, and signed-in API, worktree and review-detail reads. Compare the built client SHA/source and require server-side boot/migration logs to agree. For a land-v2 smoke, the capability/admission check is read-only. A real land should be an already approved exact-source canary after reopening, with authenticated `delegate land <id> --expected-source-sha <full-sha>`, then `delegate status <id>` to verify request identity and settlement. An empty queue is sufficient to leave the mutating smoke pending. [Land v2 wire contract](../ops-http.md#L232)

On acceptance, the A2 operator clears only the maintenance marker created by this window with `scripts\antiphon.cmd set-apphost-maintenance --clear`. On B the desktop marker stays. Release the ingress and job holds once the single writer, database and runner proofs pass. Restore schedule and gateway settings using each owner's recorded before state. Check Hangfire has one worker and its expected recurring jobs, and the gateway bridge has a single active consumer where enabled, with retained offsets and no duplicate sends. Clear each window keep-six hold with `scripts\antiphon.cmd keep-six --clear-hold --agent $orchestratorId`. Take a first bounded dispatch and verify the expected runner and transcript-confirmed delivery before regular load resumes.

**Stop / rollback:** if runner re-adoption or auth fails, keep dispatch fenced, inspect the old manifest/ownership and repair the runner handoff. A timeout in observation does not cancel adoption. A runner failure alone does not justify restoring a healthy API database. If the operator invokes schema rollback after traffic resumed, reconcile post-cutoff writes and external effects before switching the writer in step 9.

### 8. AUTONOMOUS (orchestrator) — separately roll the persistent server2 runner

A2 has one server2 upgrade surface in normal use, `antiphon-runner`, separate from PostgreSQL. The rc23 diff changes runner source and the runner image, including the native workspace-holder probe, `libcap2-bin` and packaged file capabilities. Its runner compose adds host-stat volume samples and a default-off scheduled workspace execution setting. The shared `build-slots` broker adds `init: true` for CARD-2090. Use the matching rc23 runner image and compose to activate these changes. These are runner changes and not a DB or external CLI prerequisite for starting the API. PostgreSQL needs no image upgrade for rc23. [Runner Dockerfile](../../docker/session-runner-grok/Dockerfile) · [Broker declaration](../../docker-compose.server2-runner.yml#L181) · [Broker idle gate](../docker-stack.md#shared-build-slot-broker-probe)

Start after the API/DB window has released its global dispatch hold. Follow CARD-0934 continuously admitting ordinary work. Coordinate the **separate** short quiet window for shared build-slot producers before gate 1, including other tenants and queued requests. From the owning shell, confirm the host prerequisites and census:

```sh
pin=45a97f99ef4438523e20cafa1e1e716235cf133a
scripts/antiphon deploy-server2 --rolling --sha "$pin" --phase check-census
scripts/antiphon deploy-server2 --rolling --sha "$pin" --phase check-host-jq
ssh mc@server2 'docker exec antiphon-runner-session-runner-1 curl -fsS --max-time 10 http://build-slots:8080/build-slots'
ssh mc@server2 'docker inspect -f "{{.Id}} {{.State.StartedAt}}" antiphon-runner-session-runner-1'
scripts/antiphon deploy-server2 --rolling --sha "$pin" --phase deploy-temp
ssh mc@server2 'docker inspect -f "{{.Id}} {{.State.StartedAt}}" antiphon-runner-session-runner-1'
```

Require broker `occupied=0`, `waiters=[]` with acknowledged producers and unchanged standing container identity across temp deployment. Confirm temp's full SHA, readiness and installed Codex, PowerShell and .NET with the smoke block in the owner. Run a sanctioned pinned Plan canary using `scripts/antiphon delegate create --role Plan --worktree --runner server2-temp --card <sanctioned-card> --goal <bounded-goal>` and read `delegate status` for its receipt. Only when temp is healthy and accepting, apply the following phases sequentially:

```sh
scripts/antiphon deploy-server2 --rolling --sha "$pin" --phase drain-old --wait-idle-minutes 240
scripts/antiphon runner-slots list --runner-id server2
scripts/antiphon deploy-server2 --rolling --sha "$pin" --phase redeploy-old
scripts/antiphon runner-drain status --runner-id server2
scripts/antiphon verify-card0849-caches --case Both --sha "$pin"
```

Require all three old counters zero before redeploy. The staged cap handles only exact remaining server2 seats as authorized by CARD-0934. Record any session release. Direct container replacement can terminate sessions, hence the drain. Re-run the pinned Plan canary on `server2` and check registration and tool versions. Honor smoke/Both before moving scheduling back and draining temp:

```sh
scripts/antiphon deploy-server2 --rolling --sha "$pin" --phase drain-temp --wait-idle-minutes 240
scripts/antiphon deploy-server2 --rolling --sha "$pin" --phase retire-temp --dry-run
```

Require main accepting new work and temp container absence. Apply the Ready preview using its exact operation ID within 15 minutes, with process-scoped enablement:

```sh
ANTIPHON_VOLUME_RETIREMENT_APPLY="enabled-${operationId}" scripts/antiphon deploy-server2 --rolling --sha "$pin" --phase retire-temp --retirement-proof "$operationId"
```

Record the host and volume proof. `RecycleUnpublishedWork`, `RecycleWorktreeDirty` or `RecycleGitAuditUnknown reason=registry-missing` stop retirement. Any other refusal gets the owner's single fresh preview/apply recovery before escalation. The human owns `retirement-origins.json`, unrelated volume deletion, and any bare land-graph `-Update` outside the approved landing path. [Staged rollout gates and recovery](../docker-stack.md#staged-server2-rolling-rollout-card-0934) · [Operational autonomy](../orchestration-loop.md#orchestrator-operational-autonomy-restart-rollout)

**Stop / rollback:** before old changes, leave old accepting if temp fails. If new main smoke fails while healthy temp accepts, redirect to temp with `scripts/antiphon runner-drain drain --runner-id server2 --redirect-to server2-temp --reason 'rc23 post-upgrade smoke failed'` and stop. Keep a verified accepting runner through recovery. Restore a previously known-good image through the same staged policy. Neither the broker change nor runner rollback changes the database.

### 9. HUMAN-ONLY — restore the rollback point if the schema upgrade must be reversed

The prior binary became healthy in the November 30 scratch run, yet a review detail GET returned **HTTP 500** when a node's persisted `Status` was `Superseded`, outside that binary's enum. `20261130042222_ClaimReviewPollingCommands` in rc23 does contain the normalization to `Skipped` and `Outcome='superseded'`. The rehearsal's same-run read returned 200 after that repair. This establishes the enum failure mechanism and its repair, without establishing old-reader compatibility for all of rc23. Backfills also modify review state, including closing some runs. Treat the exact quiesced snapshot and proven restore as the rollback path. Production does not run migration `Down`. [Rehearsal `41af0c3b` report lines 37–45 and 130–151](https://antiphon.desktop.codeperf.net/api/agent-tasks/41af0c3b) · [Migration rollback guidance](../database-migrations.md#expand-within-a-major-contract-at-a-major-cut)

1. Keep or reapply the step 3 holds and stop the current writer at its **observed** source SHA. On A2 use `scripts\antiphon.cmd restart-apphost --stop-only --expected-server-sha <observed-sha>` from its matching canonical HEAD. If a failed launch is still active, establish ownership using the restart locks and owner procedure first. On B stop the Linux writer as in step 4 and confirm no production-compose backend. If rolling the vhost back to desktop after CARD-1744, hold public ingress and run its phase-2 runner rollback before AppHost, then the R-2/R-3 settings, vhost and path restoration. [B-to-A2 rollback](../docker-stack.md#production-server-on-the-server2-host-card-1744)
2. Select the exact recorded quiesced dump. Verify SHA-256 and cutoff before restoring into an operator-provisioned separate recovery PostgreSQL instance, with the same major version, compatible extensions and fresh storage. Bind the full container ID to `$recoveryId` from its provisioned receipt. Verify the container ID, mounts, image and nonproduction identity on the trusted context before taking any restore action. Preserve the upgraded database and its volume for reconciliation. From desktop:

   ```powershell
   Get-FileHash -Algorithm SHA256 -LiteralPath $archive
   docker --context antiphon-server2 inspect --format '{{.Id}} {{.Name}} {{.Image}} {{range .Mounts}}{{.Name}}:{{.Destination}} {{end}}' $recoveryId
   $recoveryDb = 'antiphon_recovery_' + (Get-Date -AsUTC -Format 'yyyyMMddHHmmss')
   docker --context antiphon-server2 cp $archive "${recoveryId}:/tmp/antiphon-rollback.dump"
   docker --context antiphon-server2 exec $recoveryId pg_restore --list /tmp/antiphon-rollback.dump
   docker --context antiphon-server2 exec $recoveryId createdb -U antiphon -T template0 $recoveryDb
   docker --context antiphon-server2 exec $recoveryId pg_restore --exit-on-error --no-owner --no-acl -U antiphon -d $recoveryDb /tmp/antiphon-rollback.dump
   'BEGIN READ ONLY; SELECT "MigrationId" FROM public."__EFMigrationsHistory" ORDER BY "MigrationId" COLLATE "C"; COMMIT;' |
       docker --context antiphon-server2 exec -i $recoveryId psql -X -qAt -v ON_ERROR_STOP=1 -U antiphon -d $recoveryDb
   ```

   Compare the ledger, extension versions, archive table/count samples, sequence values and expected cutoff with the step 4 receipt. Verify access and Data Protection custody with the old host configuration. Reconcile any post-cutoff database activity and external effects such as landed commits, messages and review publishes before reopening. Repoint the sole writer through the approved private configuration mechanism. On A2 this is AppHost's `ConnectionStrings:DefaultConnection` from `aspire-antiphon-apphost`. Keep the original credential material outside shell history and output.
3. On A2, `git switch --detach $old` and run `scripts\antiphon.cmd restart-apphost --expected-server-sha $old` from the canonical root. If staying on B, restore the old verified B image and compose revision against the recovery endpoint through the production deploy gate and verify its exact SHA. Require health, application auth, signed-in review detail, DB identity, correct client and runner catch-up with one writer. Clear only this window's holds when approved. If recovery validation fails, keep ingress fenced and preserve both databases and the archive.

## What rc23 includes and what the next cut would add

Comparison at the refreshed `origin/master` **`207be140e3d4b32d2b0ddf8530838bbdc02b0f22`**. `git log 45a97f99..origin/master --oneline` and `git rev-list --count 45a97f99..origin/master` gave **198** master-only commits, including land-graph/impact regeneration and integration merges. The rc24 ref had no remote match at the observation. The comparison is a preview of a cut from this master, which still needs its own exact pin and qualification.

| Operator item | rc23 membership |
|---|---|
| CARD-2125 capability administration | **Excluded.** Operator authorization and credential publication/confirmation changes, including `6a15ffcc85`, `aba962da95`, `61bd4d046f`, and the landing impact commit `22f82a67349ecbd4b89f2f00826cfff2e8e614cc`, are beyond the pin. |
| CARD-2090 Docker init | **Included in source.** `3b86c485899501ab4e8605e5a654271833974b77` and `e67c330040` are ancestors. Broker recreation at its idle gate activates `init: true`. |
| CARD-2119 iowait | **Included.** `ff375c979faea78dd6187579a4f7c5d03da07f41` is an ancestor and rc-only `6e8655de71` disambiguates the sample stream type. Probe the attention feed after the server upgrade. |
| Transcript effective timestamp index | **Excluded.** `935fc596b6` introduces it and later master commits refine prebuild/adoption and downgrade. No online index prebuild against production is part of rc23. |
| Review work #157–#178 | **#157 and #158 included.** Named profiles/caps and hot reload/fingerprints are `ea7ff01152` and `e47b24f540`. **#159–#178 excluded.** Master adds encrypted user-managed credentials, layered policy, pack ranking and prompt-cache work, per-file interdiff, caps, evals, trace/cost and BYOA UX, per-call records, context planning, API reviewer transport, team/facet layers, anchored prompt patches, provenance locks and effective config view. |

Other master-only groups include the three rc23 qualification repairs listed above, API 404 JSON and no-cache behavior (#180), review layer guards and prompt preview/changes (#179 and #181), card question UI (#182), CARD-1729 service persistence moves, delegate watch bounds, and checkpoint/compiler/Windows teardown performance and reliability work. Source comparison commands:

```sh
git log 45a97f99..origin/master --oneline
git log 45a97f99..origin/master --oneline -- server/Migrations
git log 5c0883bf..45a97f99 --oneline --grep='(#15[7-9])\|(#16[0-9])\|(#17[0-8])'
git ls-remote origin refs/heads/rc/2026-12-07.24
```

## Not done, noted

No production write, restart, dump, restore, migration, tag or publish was run during this investigation. The current host measurements and clone proof are execution gates. The separately landed PR-status fix remains outside this pin.

--- next stage ---
next: none
handoff: From the trusted desktop Docker context, run step 1's read-only production ledger and writer census, then bind the exact-pin clone rehearsal and rollback receipt before opening the rc23 window.
artifact: docs/investigations/2026-12-07-rc23-activation-runbook.md
