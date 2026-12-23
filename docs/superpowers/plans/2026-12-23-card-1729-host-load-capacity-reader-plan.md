# CARD-1729 · Move the host load capacity query behind a port

Remove direct EF use from `server/Infrastructure/HostLoad/HostLoadCapacityReader.cs` and exercise its capacity decisions without a database. Keep one PostgreSQL witness for the query. This closes one Phase 9 read. **Keep CARD-1729 open.**

## Ground truth

Checked at `948a3f7c6154e9e040f4745a8fed1ba67a8e12d1` against the [card specification](../specs/2026-11-05-solution-split-by-dependency.md), [phase record](2026-12-01-card-1729-phase5-6.md#phase-8-antiphonserverapplication-skipped) and [Investigation](../../investigations/2026-12-23-card-1729-split-the-solution-by-external-dependency-production-projects-with-mirrored-test-projects.md).

| Assumption | What the checkout does | Consequence |
|---|---|---|
| The [final worklist](2026-12-05-card-1729-p9-outstanding.md) exhausted Application EF use. | Its search stopped at `server/Application`. The first match in [layers.txt](../../../tests/Antiphon.Tests/Layering/layers.txt) assigns all nine tracked HostLoad files to Application, including five using `AppDbContext`. | The reader is an Application dependency even in its current namespace. |
| The strict graph already rejects that dependency. | The Application edge still permits Persistence. `LayeringGuardEngine.cs:267–291` drops allowed references before computing listed and unlisted violations. All 12 guard tests passed against the offending reader. | A filtered view of those violations would pass vacuously. Check actual HostLoad syntax. |
| The reader just counts open seats. | [ReadAsync](../../../server/Infrastructure/HostLoad/HostLoadCapacityReader.cs) uses task rows for host, project and role occupancy. Runner seats come from live inventory. `HostLoadHistoryService.CurrentAsync` turns non-cancellation failures into unknown capacity. | Preserve the distinction. A successful HTTP response or zero advice alone cannot prove the query. |
| The full-seat test already uses a fake. | `C1514HostLoadHistoryTests:27–28,421–460` fakes the directory, but its class warms PostgreSQL and `WorldAsync` obtains an isolated DB and starts two loopback hosts. `BusyRecipientEventuallyReadsSameSample` checks ingestion visibility, never the open-task predicate. | Move the empty-row case out of the class hook. Verify the predicate directly. |

## Decisions

**D-1. Give Persistence one read.** Add `server/Application/Interfaces/IHostLoadCapacityStore.cs` in Core with `Task<IReadOnlyList<HostLoadCapacityTaskRow>> ListOpenTasksAsync(CancellationToken ct)` and the immutable record `HostLoadCapacityTaskRow(string? RunnerId, Guid? ProjectId, AgentTaskRole Role)`. Both types are public in `Antiphon.Server.Application.Interfaces` for cross-assembly use. The row has no wire representation.

Implement it in `server/Infrastructure/Data/HostLoadCapacityStore.cs` using the scoped `AppDbContext`. Move the reader's one untracked `AgentTasks` query intact. Select **(Dispatched or Working) and not CapacityWaitRetained** across all hosts, projects and roles, including specialists. Project just the three columns, preserve nulls and multiplicity, and materialize with `ToListAsync(ct)`. Leave ordering unspecified. No fallback, retry, write, new transaction, per-host query or escaping EF types.

The [Core](../../../src/Antiphon.Server.Core/Antiphon.Server.Core.csproj) and [Persistence](../../../src/Antiphon.Server.Persistence/Antiphon.Server.Persistence.csproj) globs already link those paths. `HostStatsCountersStore` includes queued and blocked tasks and lacks project ID. `SeatOccupancyStore` returns counts with different predicates. Reusing either would change results or widen unrelated contracts. Removing this port would push the database read back into the reader and its policy tests. One external I/O seam suffices. Reject a generic repository, a second capacity service and a compatibility constructor.

**D-2. Keep policy and composition separate.** Replace the reader's first constructor dependency and inline query with the port and one awaited call using the caller's token. Delete its Data and EF imports. Retain canonical runner keys, the null-runner desktop fallback, local budget and desktop directory aliases, declared/descriptor capacity, unknown inventory, occupied status rules, project and stage limits across runners, zero floors and clock. Leave `IHostLoadCapacityReader`, `HostLoadCapacityInput`, `HostLoadRecommendation` and the history consumer unchanged.

The bounded search for `HostLoadCapacityReader` in `server`, `src` and `tests` C# found the scoped binding in `HostLoadRegistration.cs:19`, one history consumer, two manual fixture bindings and one direct construction. Register the new scoped port beside `IHostStatsCountersStore` in **`server/Composition/AntiphonComposition.cs`**. Keep the adapter name out of Application-mapped `HostLoadRegistration.cs`. Mirror that binding in both `C1514HostLoadFixture.ConfigureReaders` and `C1514HostLoadWorld.RecreateServices` in `tests/Antiphon.Tests/TestHelpers/C1514HostLoadFixture.cs`. Migrate the direct test. Verify the final diff has no old constructor, bridge or second query implementation.

**D-3. Guard the directory in the existing census.** Add one real-tree test in `tests/Antiphon.Tests/Invariants/C1729LayeringGuardTests.cs`. Select every tracked C# path below `server/Infrastructure/HostLoad/` from the shared repository, including future subdirectories. Assert the reader is present and maps to Application. Use the cached `CheckoutSnapshot.Tree(path)` and Roslyn name syntax, including using directives, aliases and qualified names. Collect paths naming `AppDbContext` or `EntityFrameworkCore` or importing/qualifying `Antiphon.Server.Infrastructure.Data`. Ignore comments and literals. Compare the distinct, ordinal-sorted paths with exactly these four legacy files under that prefix.

- `HostLoadDerivedService.cs`
- `HostLoadHistoryService.cs`
- `HostLoadIngestPump.cs`
- `HostLoadTaskWindowObserver.cs`

Print the unexpected and stale paths. A fifth file must fail even if another is cleaned. Shrink the set with each later extraction. This local check works independently of strict mode without changing the graph, adding a general rule language or repeating Git or the full Roslyn analysis. A reader-only check misses new siblings. Deleting the global edge would break unrelated areas.

## Ordered slices

One reviewable slice S1 with two pushed commits. The paths below are relative to `tests/Antiphon.Tests/` unless specified. TestDesign should bind the witnesses and controls to the single table below.

1. **S1 red.** Commit the D-3 test `HostLoad_direct_database_users_are_confined_to_known_files` first. Run CP-1 on this SHA with unchanged production code. Require 12 passes and one assertion failure that identifies `HostLoadCapacityReader.cs` as the extra path (R-1). Missing files, build or fixture errors, a zero count or an already green guard invalidate this proof. Preserve the failing TRX.
2. **S1 green.** Apply D-1 and D-2 together with the test changes below, commit and push. Repeat CP-1 and run CP-2/3 on this SHA. The guard must see exactly the four remaining paths. Review the map for the new Core contract and Persistence implementation. Keep the existing graph and allowlist tests passing.

| Witness | File and test | Decisive result and discriminating defect |
|---|---|---|
| V-1 | Move `FullSeatsRecommendNothingWhenTaskRowsAreEmpty` and its nested `FullSeatDirectory` from `Application/C1514HostLoadHistoryTests.cs` to `Application/C1514HostLoadRecommendationTests.cs` (Unit). | Use a local empty port fake, `C1514Clock` and the `HostBudgetServiceTests.Create` pattern with `InMemoryDatabase`, unit of work, budget store and advisory locks. No DB hook, world or listener. Three occupied inventory sessions leave **0 seats, 3 host slots, 0 recommended** at low pressure. Deriving seats from empty task rows fails. |
| R-2 | Add `CapacityCountsHostProjectAndRoleIndependently` in the same Unit class. | Use `InMemoryDispatchConcurrencyShop.Service()` and its default limits (project 9, Code 5). Supply (null, P, Code), (local, Q, Code), (desktop, Q, Review), (other runner, P, Review). Read desktop for P/Code with local budget 8. Expect host 5, project 7 and stage 4. Assert the fake received the caller's non-default token. Ignoring the port, losing null folding or filtering project counts to this host fails. |
| V-2, R-3 | Add `CapacityStorePreservesOnlyOpenNonRetainedRows` to `Application/C1514HostLoadHistoryTests.cs` (Integration). | One existing world exercises both fixture registrations. Resolve the reader in a scope from `fixture.Host.App.Services` and the store and reader from `world.Services`. Seed a real project and committed tasks via a separate context. Read the store on a fresh scope. Compare the unordered **multiset** of exact triples. Include two equal dispatched rows, a working specialist with nullable fields, retained open rows and queued, blocked and terminal distractors. Assert no tracked tasks. Dropping either included status, widening retention, adding a specialist exclusion, deduplicating or losing a column must fail. |

Use the fixture's cancellation and disposal. No telemetry seed, ingestion, HTTP request or crash worker is required. Keep the history SQL visibility tests intact for rc. The integration case pays for the fixture to exercise both DI providers and the real SQL in one build. A separate mirror-only query test would miss the fixture wiring. Behavioral assertions protect preserved semantics. Only R-1 is expected to fail on the original source. Compiling defect variants belong to later Mutation, never the Code run.

## Existing tests affected

[CARD-1782 impact table](../../../tests/impacted-classes.json) and [usage](../../testing-and-build.md#impacted-classes-card-1782). Reader alone selects `C1514HostLoadHistoryTests` and `C1729LayeringGuardTests`. Adding the Unit destination, both new files, composition and fixture to the prospective path lookup returned 18 classes, complete, zero Windows filters. The other consumers include `C1514HostLoadApiTests`, `C1514HostLoadScriptTests`, `C1514TaskLoadWindowTests` and `HostTopConsumerUpgradeReplayTests`. Reconcile `scripts/antiphon impacted-classes --range <base>..<tip> --release-uncapped --json` for rc. No migration, public DTO or route, timing operation label, remote script function or statement budget changes. Some test-path matches conservatively select `TestTimingOperationLabelTests`. Keep the current single task read. No extra Code rows for impact analysis.

## Performance budget

Apply [performance standards](../../testing-and-build.md#performance-standards). Server batch, portable Any lane. `GET /api/runner-defaults` and `GET /api/session-runners` returned 200 with eligible Linux and Windows runners. Use live defaults without pinning a host or OS. The graph remains `Antiphon.Tests → Server → Persistence → Core` with Server also referencing Core. The server still hosts Application. Leave the wider server, Core and Persistence dependents to rc. No solution, project or selection policy edit.

Measured on the investigation SHA above, Debian 12 x64, 24 CPUs, .NET 9.0.23, Debug, analyzers off, max CPU count 6. Each row got a slot with 0 s reported wait. One sample per filter. Times in seconds from `report.json`, TRX, `build.log` and phase journals under ignored `.antiphon/checkpoints/c1729-<group>-base/`. Load is the one-minute average at start. These are planning observations, with **no measured p95 for the new methods**.

| Group and run ID | Load | Row wall | Host startup / tests / teardown | Result at base |
|---|---:|---:|---|---|
| guard · `CP-guard-base-20261223-083354-f981` | 21.80 | 503.84 including 457.09 build | 13.33 / 14.08 / 1.00 | 12 passed. Shared 2,844-file census 0.035, read 5.454, analysis 7.719. |
| unit · `CP-unit-base-20261223-084710-8f98` | 10.63 | 17.34 reused | 7.96 / 0.04 / 0.74 | 5 recommendation methods passed, each 0.027–0.037. |
| capacity · `CP-capacity-base-20261223-084219-dfa4` | 22.55 | 114.43 reused | 66.15 / 16.42 / 22.11 | Empty case passed in 0.688. Busy recipient failed in 15.679 with cancellation at `C1514HostLoadSqlProbe.cs:17`. |
| busy · `CP-busy-base-20261223-084431-bf7c` | 17.83 | 83.13 reused | 41.78 / 15.68 / 15.66 | Exact failed method alone passed on the same build. Keep both outcomes. |

The [CARD-2269 project cohort](2026-12-23-card-2269-evidence-and-scratch-retention-plan.md#performance-budget) measured 352 verified Linux Antiphon.Tests pairs, December 14–22, load 2.06–61.81. Build, driver, paired and wait p95 were 782.4, 140.6, 859.8 and 210 s respectively (paired p95 run `20261219-150330-04ec`, CP-2, `532bea52b91f02b13071ffedaee39f314d7b328d`). Use this proxy for the build tail. Retain the focused samples for the cheaper rows.

- **CP-1** allows 9 min including a typical 7.6 min build. Share the existing per-class lazy analysis once. Allow 14 s for the case paying the census, under 1 s each for the rest including the new cached scan. One Git census call per host under the existing limiter, one Linux process or about three starts on Windows (budget 1.8 s). Keep its 15 s wait and 5 s kill wait. No other CLI starts per case in setup, product or teardown.
- **CP-2** allows 1 min with launch, discovery and settlement. Budget under 1 s per in-memory case including preparation and disposal. Keep the existing 2 s class timeout. Fixed time drives freshness, with no sleeps. CP-1 and CP-2 need no PostgreSQL, seed, migration, clone or application host.
- **CP-3** allows 2 min. One assembly PostgreSQL image/readiness task (observed start 23.20–52.37 s within 42–66 s startup), one shared pair of in-process loopback hosts, one isolated template clone (0.32–0.43 s observed), world setup 0.28–3.25 s. Budget 1 s for clone and queue, 5 s for world setup, 4 s for seed and read, 1 s for world disposal and 23 s for host teardown. No migration replay on the measured image hits. Separate readiness, listener startup and cache-miss migration/restore times are unknown. Use the existing progress executor with a provisional 10 s quiet budget and `world.Token`. No product deadline is under test. CP-2/3 add zero per-case child processes on either OS. Docker uses the shared fixture API. Count build and test launchers separately.
- **Limits.** Target 27 min for the build and 29 min for a build plus driver (rounded twice the cohort p95). For standalone drivers use 1, 1 and 4 min respectively (twice 28.4, 17.34 and 114.43 s rounded up). Pin these driver `timeoutMinutes` and `timeouts.rowMinutes` 27 for the build in the ignored imported YAML when executing, since Markdown imports default to 27/15/15. Use a 29 min execution cap per invocation and a 36 min wall cap allowing 7 min for admission (twice 210 s). Keep admission distinct from execution. Exit 4 means unrun. Report any expected or observed selection over 30 min to Debug before repeating.
- Under CARD-1729 and CARD-1404 these are provisional proxies, including the inherited case limits and Windows costs. TestDesign should refine with comparable receipts. Capture red, green and the next three routine observations per available OS, then reassess against about twice p95. No timing-only runs. Keep ignored `.antiphon/checkpoints/<run-id>/` reports, TRX, build logs and `phase/` journals with SHA, host/load, OS, group, exact roster, outcomes, slot/build and driver times. Separate DB/Docker, filesystem, Git, loopback and teardown spans, missing measurements and remainder. Preserve failures and incomplete fixture records.

## Activation

This plan changes no running process. The production slice needs the normal **server** activation on the qualified rc tip. Follow the [CARD-0495 post-land check in section 0](../../orchestration-loop.md#0-what-the-orchestrator-may-read-and-what-it-must-send-out). Verify the landing receipt's rebased commit is included in the canonical rc checkout, check the expected running SHA and `land-v2` via `GET /api/version`, then probe `GET /api/hosts/{hostId}/load` for a live eligible host with known budget and inventory. Check actual recommendation capacity fields and freshness, since unknown capacity can still return 200. No restart on master land, runner rollout, client update, configuration change or migration.

## Known issues and deferred cost

- This reduces direct Application context users from **16 to 15**. The remaining files cover 2,572 source lines at this base (four HostLoad files, five Orchestration, four Supervision, one ExternalChanges, one WorkflowDefinitions). Some own writes, cursor progress or transaction visibility. The directory guard cannot detect further use inside the four exceptions. The separate global edge experiment reported **57 references from 28 files**, including non-EF types. These overlap the 16. Removing the permission needs broader ownership decisions than this read. CARD-2153 removed five references elsewhere.
- **1,333 of 10,079** Application test methods directly request isolated schemas. Indirect fixtures like the moved case escape that count. PostgreSQL semantics and fake eligibility have no measured split. The original roughly 2,800 estimate cannot price a conversion campaign. This slice removes one incidental world and spends one on the SQL contract. Claim no net full-suite saving.
- All **381** linked Data C# paths still hit full `P-SERVER`. A one-file Persistence change selected the whole roster with `executionEvidence=false`. CARD-1843 addressed mirror routing. Changing selection would need separate downstream coverage evidence. The operator skipped the Application assembly in Phase 8. Neither selection nor assembly work belongs here.
- The intermittent BusyRecipient cancellation needs separate Debug triage by the orchestrator. No timeout change, retry policy or credit as a capacity witness. Under [sole ownership](../../project-context.md#threat-model-operator-decision-2026-11-29), outside edits can invalidate the cached census and are unsupported. Repeated Git, hashing or path checks would add unnecessary complexity.

## TestDesign handoff

Append the verification design in this plan and retain one authoritative table. Bind R-1 to the real failing path and the behavior witnesses to their specific outputs. No production edit or mutant run in Plan.

### Checkpoints

All rows use the portable Any lane and native outputs. Import with `scripts/antiphon checkpoints import --plan <plan.md> --out .antiphon/checkpoints/c1729-capacity.yaml`. Apply only the budget pins above and set `build.slotWaitMinutes` to 7 in this ignored manifest. Run `scripts/antiphon checkpoints run .antiphon/checkpoints/c1729-capacity.yaml --expected-source-sha <full-HEAD> --total-timeout 29 --total-timeout-override-reason "CARD-1729 single build and shared output, paired p95 859.8s" --hard-wall-timeout 36` with `--rows CP-1` on red and all rows on green. The override accounts for sharing one build across all three rows (default derived total 34 min). Wait through exit 75. Reuse only within one SHA. Expect below describes green. The method prefixes were checked against the existing and proposed roster with no suffix collisions. Check exact names and counts in fresh TRX.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c1729-capacity/` | any-hostload-layer | `/*/*/C1729LayeringGuardTests/*` | R-1 | 13 executed, 0 failed/skipped | 13 | 9 |
| CP-2 | S1 | CP-1 | any-hostload-unit | `/*/*/C1514HostLoadRecommendationTests/(FullSeatsRecommendNothingWhenTaskRowsAreEmpty*)\|(CapacityCountsHostProjectAndRoleIndependently*)` | V-1, R-2 | 2 executed, 0 failed/skipped | 2 | 1 |
| CP-3 | S1 | CP-1 | any-hostload-sql | `/*/*/C1514HostLoadHistoryTests/CapacityStorePreservesOnlyOpenNonRetainedRows` | V-2, R-3 | 1 executed, 0 failed/skipped | 1 | 2 |

### Cost

Ordinary green floor **12 min**, plus **9 min** for the first red CP-1, **21 min** combined excluding admission and authoring. Two source versions require two builds. Sharing the green build avoids two further builds (about 15 min at the observed cost). TestDesign owns the separate post-land Mutation cost.
