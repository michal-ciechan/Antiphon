# CARD-2173 · DbRateSampler logs a PostgresException every minute when pg_stat_statements is not installed

## Outcome

Confirmed the historical `42P01` mechanism on PostgreSQL 16.16. The reported minute-by-minute failure is fixed on assigned master `2a09b97083b74d4b5d149d2f96242821403aa41a`. A separate configuration, with the extension created and `pg_stat_statements.max` set but the library absent from preload, still makes the probe return true and the counter query fail with `55000`. The current sampler backs off after that error, so this can recur at the hourly recheck. That configuration is a follow-up under CARD-2197.

## Card and source evidence

- The board returned CARD-2173 as Backlog. `card history` revision 2 records the external issue closing on November 30. Revision 3 records the tracker reopening it later that day. The card discussion returned one row, `9d1d90e0-1029-4ab6-abbf-3655c7b2fd29`, with the author's request to test the landed change before closing. GitHub shows the original close by `53fa941`, the test-review reopen, a December 1 review update, and the follow-up commits. Neither discussion includes a new failing deployment sample. [Issue #83](https://github.com/michal-ciechan/Antiphon/issues/83)
- `scripts/antiphon card search 'pg_stat_statements' --board Antiphon --all` returned 24 cards. CARD-2197 tracks the probe's `55000` false positive and false resume on a created but unloaded extension. CARD-0705 documents dev compose preload and extension creation. CARD-1987 commissioned the sampler and rate endpoint. The CARD-2197 discussion was empty.
- Before the fix, the sampler submitted the counters query at startup and every tick. With no visible `pg_stat_statements_info` relation, PostgreSQL failed the command with `42P01`. EF Core's async SQL enumerator logs query failures with the exception before rethrowing to the sampler. The sampler caught the exception, recorded a gap and logged an informational reason. The next tick took the same path. The default interval is 60 seconds. [Historical sampler, lines 44–68, 83–85 and 114–125](https://github.com/michal-ciechan/Antiphon/blob/d38cc7d7db0fcdb7e04304ffc985894e40c6cd6e/server/Infrastructure/Supervision/DbRateSampler.cs#L44) · [Snapshot SQL](../../server/Infrastructure/Data/PgStatStatementsSnapshot.sql#L4) · [EF Core 9.0.21 async enumerator](https://github.com/dotnet/efcore/blob/v9.0.21/src/EFCore.Relational/Query/Internal/FromSqlQueryingEnumerable.cs#L311) · [EF Core logging event](https://github.com/dotnet/efcore/blob/v9.0.21/src/EFCore/Diagnostics/CoreLoggerExtensions.cs#L349) · [Sampler settings](../../server/Application/Settings/DbRateSettings.cs#L8)
- `53fa94124d6e810a4fb6109fc919657854e1ba55` shipped the startup probe, backoff, API availability and operator documentation. `bc4060fab9b919efc8519ce9b4c009fee273305e` added the preload setting check and deferred the resume transition until the counters command answers. Both are ancestors of the assigned revision. Today an unavailable probe returns before the counter query, and while off the sampler skips ticks before creating a DB scope. The first transition off publishes `extension-missing` and warns once. The recheck defaults to 60 minutes. [Sampler probe and counter path](../../server/Infrastructure/Supervision/DbRateSampler.cs#L63) · [Probe SQL and warning](../../server/Infrastructure/Supervision/DbRateSampler.cs#L123) · [Availability state machine](../../server/Infrastructure/Supervision/DbRateSampler.cs#L196)
- The [diagnostics endpoint](../../server/Api/Endpoints/DiagnosticsEndpoints.cs#L64) reports `available: false` and `unavailableReason: "extension-missing"` while off. Repository search found no client call to that route. [Operator documentation](../logs.md#L58) already describes both installation requirements. [Dev Compose](../../docker-compose.dev.yml#L16) preloads the library and the [Baseline migration](../../server/Migrations/20261128220532_Baseline.cs#L7482) creates the extension where its package is available.

The description is accurate for the historical missing-relation case. The quoted `42P01` proves the relation was unresolved by the sampling connection. It does not establish the server's preload configuration. Creating the extension without preloading it ordinarily yields `55000`, as the reproduction shows. The report's 66 occurrences in six hours are operator evidence. The full time series and affected deployment's build, extension schema and settings were unavailable, so the reported one-minute cadence cannot be inferred from that count alone.

## Linux reproduction

Used the locally cached `postgres:16` image, repo digest `sha256:ce81150802644ddfac1db4da9e63be6f2a3818aa6ee98a7a28838aeea65dc37a` (PostgreSQL 16.16). Ran it as a foreground `docker run --rm --pull=never --network none` with an isolated cluster and Unix socket, no host port or host volume. `initdb -A trust` applied only inside the isolated container. The SQL ran via `psql -X -U probe -d postgres -At -v VERBOSITY=verbose` as a nonsuperuser. The counters SQL was the exact historical snapshot through the line before `-- @@split@@` from `53fa94124d6e810a4fb6109fc919657854e1ba55^`. The probe SQL was extracted from the assigned sampler's `ProbeSql` constant. After the no-extension run, created the extension as the cluster owner. Used `pg_ctl` to restart that same scratch cluster with the indicated `-c` flags.

Catalog columns are relation present, function present and `current_setting('pg_stat_statements.max', true)`. The failing counters runs were forced independently of the probe to expose the original behavior.

| Scratch cluster state | Catalog result | Master probe | Counters output |
|---|---|---|---|
| No extension and no preload | `f / f / NULL` | `f` | `ERROR: 42P01: relation "pg_stat_statements_info" does not exist` |
| Extension created, no preload | `t / t / NULL` | `f` | `ERROR: 55000: pg_stat_statements must be loaded via shared_preload_libraries` |
| Extension created, no preload, `-c pg_stat_statements.max=5000` | `t / t / 5000` | `t` | Same `55000` |
| Extension created, `-c shared_preload_libraries=pg_stat_statements -c pg_stat_statements.max=5000` | `t / t / 5000` | `t` | Succeeded, 2 rows in this run |

A second run interleaved three probes with two counters calls on one connection per state. The results stayed `false / 42P01 / false / 42P01 / false`, `false / 55000 / false / 55000 / false`, and `true / 55000 / true / 55000 / true` for the first three states, respectively. PostgreSQL supplies the configured custom setting even when the library is absent from preload. The [sampler's exception handling](../../server/Infrastructure/Supervision/DbRateSampler.cs#L112) maps `55000` to off, and [the resume path](../../server/Infrastructure/Supervision/DbRateSampler.cs#L86) requires the counters call to answer. For the configured-but-unloaded case, this reconstructs one failing counters command at startup and one per recheck with no false resume or repeated sampler warning. The scratch reproduction captures SQL errors. It does not measure application EF log volume for that configuration.

## Focused verification

Ran the existing sampler wiring class on `45b456d0d4c1082450cce9e513b5fbfb3bcc2a7d`, whose source and tests match the assigned master. The build-slot lease was held for 606 seconds. The launcher reported that `dotnet run` used the default MSBuild node count for its implicit build.

```sh
scripts/antiphon build-slot --label card-2173-db-rate-sampler -- \
  dotnet run --project tests/Antiphon.Tests -p:UseAppHost=false -- \
  --treenode-filter '/*/Antiphon.Tests.Infrastructure/DbRateSamplerWiringTests/*'
```

TUnit executed 6 cases in 17.557 seconds with 6 passed, 0 failed and 0 skipped. They cover one warning and later tick suppression for a missing extension, the usual created-but-unloaded state, and no false resume or second warning after a failing recheck. The unit fixture intercepts DB calls. The scratch PostgreSQL run above supplies the server behavior. [Wiring witnesses](../../tests/Antiphon.Tests/Infrastructure/DbRateSamplerWiringTests.cs#L28)

## Scope and disposition

The sampler reads PostgreSQL metadata and statistics and writes only the process-local [rate window](../../server/Infrastructure/Data/DbRateWindow.cs#L22). The [server registers the sampler and window](../../server/Composition/AntiphonComposition.cs#L963). The diagnostics endpoint reads the window. The `pg-qps` tool shares the snapshot SQL and runs independently of the sampler's availability state. The probe and counters run as separate reads, and the counters result controls the resume transition. No shared durable state is updated by the probe.

CARD-2173 needs zero additional implementation slices, no migration and no restart for this investigation. Activating the already-landed code on a stale installation is a server rollout. Enabling the rates themselves requires PostgreSQL preload and its restart, plus extension creation in the application database. The affected installation's actual build and post-rollout logs remain unverified. The operator's tracker closure decision can use the recorded test evidence.

## Not done, noted

CARD-2197 follow-up candidate — cover the configured-but-unloaded case, where the expected zero counters calls per probe would fail with one actual call and SQLSTATE `55000`; the current fake marks an unloaded library's setting absent by construction. [Sampler wiring test fake](../../tests/Antiphon.Tests/Infrastructure/DbRateSamplerWiringTests.cs#L225)
