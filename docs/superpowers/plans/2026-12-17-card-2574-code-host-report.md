# CARD-2574 · Code host calls for operators

Base `3a0a7dd439b26535c19e378afa43a4bbb8d17abb` has [caller attribution](2026-12-16-card-2574-code-host-callers.md). Add a read-only report alongside review stats. Use the same safe fields and elapsed time as the guarded GitHub HTTP instrumentation. Preserve the original operations and measure requests independently of the exporter and debug logging.

Keep one FIFO window per server instance, up to 8,192 completed measurements, with an observed count so rollover is visible. This covers more than the card's 5,259 slow calls in a sample while bounding retained memory even if traffic surges. No claim about hours of coverage. Copy immutable samples under a short lock and compute distributions outside it on demand. Use the existing review percentile rules. The endpoint and caller filters intersect. Show 50 calls per page, newest first, with an exclusive sequence cursor so arrivals do not shift the next page. Reset on process restart. Retain no URLs, raw paths, headers, payloads or exception text. Run and delivery UUIDs and normalized event names belong only in the operator report and debug logs.

The instance singleton keeps all transient adapters, the review stats API and the Prometheus gauge on one history. Removing it would split counts between adapters or force each reader to maintain its own history. Use ReviewReadScope.IsOperator on the API. The page lives at `/reviews/stats/code-host`, linked from live review runs. The report never polls GitHub. No storage migration, OS-selected behavior, change to budget policy or CARD-2588 work.

## Performance budget

Use fake HTTP handlers, deterministic clocks and in-memory TestServer. The new API scenario shares one server across access, empty, populated and rollover checks with Prometheus off. The existing exporter test requires its own enabled server. No database, child process or sleeps in the new adapter cases. Vitest uses MSW and settles query work. CP-8 rebuilds the client before the affected E2E contract class, whose shared Kestrel fixture owns the isolated runner and Postgres. Use the checkpoint defaults and record slot, build, execution, logs and individual TRX timings in `.antiphon/checkpoints/`. Unknown subphases remain unknown. No timeout changes. Server build estimates follow the sibling plan and 784 s p90 census, client estimates follow CARD-2556. Small sample, no measured p95. Check these provisional costs against both runs for CARD-2574. Run S3 separately at the same implementation SHA for the client bundle and contract fixture.

## Verification design

- V-1 · GitHubCodeHostTests.C2574_operator_report* covers authentication, operator authorization, empty and no-store responses, both URL forms, per-method endpoint and caller totals, percentiles, exact body byte counts, writes, GraphQL, revalidation, failures and safe correlation.
- V-2 · The same test checks intersecting filters, evicted groups, a shared window across adapters, bounded pages and an insertion between reads.
- V-3 · C2574_report_clock_failure* forces the report clock to throw during success and disposal. Require exactly two sends, original outcomes, independent logs and all four original instruments.
- V-4 · C2574_prometheus* checks separate p50, p95 and max seconds for a caller and normalized endpoint, and excludes private data.
- V-5 · CodeHostStats.test.tsx exercises the stats page over HTTP, breakdowns, drill-down, paging, refresh, no data and denial.
- R-1 · Existing GitHubCodeHostTests, ReviewStatsPage.test.tsx and ObservabilityCompositionTests. Inspect the three send and body paths, report bounds, label set, operator gate and route wiring.
- R-2 · Final policy, platform, mechanical, layer, category and cleanup guards plus ContractSnapshotTests for the endpoint and client API globs. Audit the actual diff, OS declarations, evidence and merge tree.

### Checkpoints

Run `scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-17-card-2574-code-host-report.md --after S1 --expected-source-sha <committed SHA>` and repeat for S2 and S3. S1 is pre-fix, S2 and S3 use the same implemented tree.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c2574-report-red/` | report-red | `/*/Antiphon.Tests.Review/GitHubCodeHostTests/*` | V-1, V-2, V-3, V-4, R-1 | 75 passed, 3 missing report assertions fail | 78 | 14 | false |
| CP-2 | S1 | n/a | page-red | `sh scripts/antiphon test-client --typecheck-project client/tsconfig.app.json --lint-path client/src/features/review/stats CodeHostStats.test.tsx ReviewStatsPage.test.tsx` | V-5, R-1 | 7 passed, 3 missing page assertions fail | n/a | 5 | false |
| CP-3 | S2 | `tests/Antiphon.Tests -> bin-c2574-report-green/` | report | `/*/Antiphon.Tests.Review/GitHubCodeHostTests/*` | V-1, V-2, V-3, V-4, R-1 | 78 passed | 78 | 14 | false |
| CP-4 | S2 | n/a | page | `sh scripts/antiphon test-client --typecheck-project client/tsconfig.app.json --lint-path client/src/features/review/stats --lint-path client/src/features/review/ReviewRunsPage.tsx --lint-path client/src/api/reviewStats.ts --lint-path client/src/App.tsx CodeHostStats.test.tsx ReviewStatsPage.test.tsx` | V-5, R-1 | 10 passed | n/a | 5 | false |
| CP-5 | S2 | CP-3 | observability | `/*/Antiphon.Tests.Api/ObservabilityCompositionTests/*` | R-1 | 4 passed | 4 | 1 | false |
| CP-6 | S2 | CP-3 | guards | `/*/*/(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)\|(TestLaneCategoryGuardTests*)/*` | R-2 | 86 passed | 86 | 3 | false |
| CP-7 | S2 | `tests/Antiphon.Tests.Invariants -> bin-c2574-report-cleanup/` | cleanup | `/*/*/TestFixtureCleanupGuardTests/*` | R-2 | 1 passed | 1 | 2 | false |
| CP-8 | S3 | n/a | bundle | `npm --prefix client run build` | R-2 | exit 0 | n/a | 5 | true |
| CP-9 | S3 | `tests/Antiphon.E2E -> bin-c2574-report-contracts/` | contracts | `/*/Antiphon.E2E/ContractSnapshotTests/*` | R-2 | 8 passed | 8 | 14 | true |

## Pending for SourceLanding Mutation

- PC-1 (V-1) omit the operator check, expose a raw path, omit a send path, count 304 representation bytes, collapse the caller dimension, substitute maximum for p95 or drop a correlation ID.
- PC-2 (V-2) use a per-adapter queue, omit eviction, union the filters or include the cursor again.
- PC-3 (V-3) allow the report clock failure to escape or suppress existing measurements or logs.
- PC-4 (V-4) omit the recent gauge, mix caller timings, swap statistics or emit milliseconds.
- PC-5 (V-5) swap byte columns, lose a run link, omit a filter, keep a stale cursor or show empty data after denial.
