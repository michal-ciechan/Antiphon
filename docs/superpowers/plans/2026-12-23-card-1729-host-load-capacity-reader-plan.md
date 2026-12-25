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

## Verification design

### Inspection

Read at `52adbc69fb619f26cd0da1697118eb5ef24d867f`. The new methods and port are S1 work. The observations in [Performance budget](#performance-budget) are the baseline.

| Bodies read | Boundary and evidence |
|---|---|
| C1729LayeringGuardTests, C1729LayeringRepository.ReadCensus, CheckoutSnapshot.Tree/ParseAll, LayeringGuardEngine.MapFiles/Analyze and layers.txt | R-1 uses the real first-match map and cached syntax. The permitted Application → Persistence edge hides these references from both violation lists. |
| HostLoadCapacityReader.ReadAsync, HostLoadRunnerKeys.Canonical, HostBudgetService.EffectiveAsync/Limit, RunnerSlotService.OccupiesCapacity, HostLoadRecommendation.Evaluate and HostLoadHistoryService.CurrentAsync | V-1 and R-2 separate inventory from task occupancy. Call the reader directly so the history fallback cannot hide an exception. |
| C1514HostLoadHistoryTests, C1514HostLoadRecommendationTests, FullSeatDirectory, HostBudgetServiceTests.Create, InMemoryHostBudgetStore, InMemoryDispatchConcurrencyShop.Service, BoundSettings, ReadEffectiveAsync and CombinedParallel | CP-2 uses real limits and arithmetic with in-memory inputs. The shop's project limit is 9 and Code limit is 5. Supply the local budget of 8 separately. |
| C1514HostLoadFixture.WorldAsync/ConfigureReaders, C1514HostLoadWorld.InitializeAsync/RecreateServices/Db/DisposeAsync, TestDbFixture warmup and clone, C1514HostLoadProgressExecutor, C1514HostLoadSqlProbe and AgentTask mapping | V-2 and R-3 use one committed seed, both providers and a fresh scoped read. BusyRecipient exercises a held sample insert, a different query. |
| Core and Persistence compile globs, AntiphonComposition and HostLoadRegistration | Review the production scoped binding, layer assignments, constructor migration and single three-column read with cancellation. Neither manual provider boots production composition. |

### Delivery inventory

Zero changed deliveries. The reader awaits a materialized list from committed AgentTasks and returns capacity to its caller. There is no enqueue, durable handoff, recovery or session input. CP-2 substitutes task rows and directory inventory. CP-3 exercises actual PostgreSQL. Neither claims a delivery receipt.

### Proves it works now

V-1 · CP-2 Unit · `C1514HostLoadRecommendationTests.FullSeatsRecommendNothingWhenTaskRowsAreEmpty`

Move the method and its nested FullSeatDirectory fake together. Use a fresh in-memory budget unit of work, store and locks, a recording capacity store returning no rows and C1514Clock at T0. Read grok-linux without project or role. Its three declared seats are occupied by Running, Starting and AwaitingInput. Assert RunnerSeatsRemaining **0** and HostRemaining **3** before evaluating advice. Use matching host keys, T0 for both observations and now, CPU 10/10/10, no launches and host-only scope. Require CpuHeadroom **6**, no capacity_unknown reason and RecommendedAdditionalTasks **0**. This makes stale inputs or unknown capacity distinguishable from full seats.

V-2 · CP-3 Integration · `C1514HostLoadHistoryTests.CapacityStorePreservesOnlyOpenNonRetainedRows`

Use one default world under `[C1514ProgressBudget(10_000)]`. Resolve IHostLoadCapacityReader in a scope from `world.ApiServices` (fixture.Host.App.Services). In `world.Db(false)` seed one Project as in DispatchConcurrencyShop.SeedProjectsAsync and the R-3 tasks using the AddTasksAsync field pattern with each RootTaskId equal to its unique Id. Await SaveChangesAsync with world.Token and dispose that context. In a new scope from world.Services resolve the reader, IHostLoadCapacityStore and AppDbContext. Await ListOpenTasksAsync once with world.Token. Compare the rows first, then require **zero** tracked AgentTask entries on that same scoped context. Dispose scopes and world. No tracker clearing or second context for the tracking assertion.

### Guards the regression

R-1 · CP-1 RepositoryInvariant/Unit · `C1729LayeringGuardTests.HostLoad_direct_database_users_are_confined_to_known_files`

**Pre-fix red is mandatory.** Push only the D-3 test on top of this plan. With the original AppDbContext constructor, Data and EF imports and inline query intact, require the reader present and mapped to Application. Scan the entire tracked HostLoad prefix recursively (nine files here) once per cached tree. Match D-3 names including aliases and qualifications, excluding trivia and literals. Compare the exact distinct ordinal paths to the four D-3 exceptions and report both set differences. Require 13 executed, 12 passed, one failure at that comparison with **only** `server/Infrastructure/HostLoad/HostLoadCapacityReader.cs` unexpected and no stale paths. Preserve that TRX and SHA. A missing reader, wrong map, setup error or green baseline invalidates the proof. On the fix SHA the same assertion must report neither difference and all 13 must pass.

R-2 · CP-2 Unit · `C1514HostLoadRecommendationTests.CapacityCountsHostProjectAndRoleIndependently`

Use the same in-memory budget pattern and default runner keys. Let P and Q be the shop's ProjectP and ProjectQ. Inject the shop's Service() and call ReadAsync with a live non-default token. The fake returns exactly (null, P, Code), (local, Q, Code), (desktop, Q, Review), (grok-linux, P, Review). Read desktop for P/Code. Require the recorded token sequence to equal the singleton caller token, then HostRemaining **8 − 3 = 5**, ProjectRemaining **9 − 2 = 7**, StageRemaining **5 − 1 = 4**. The extra remote task belongs to P and the other Code task belongs to Q. Assert the individual fields before any recommendation clamp.

R-3 · CP-3 Integration · `C1514HostLoadHistoryTests.CapacityStorePreservesOnlyOpenNonRetainedRows`

Use one real project P and nine tasks. All rows have CapacityWaitRetained false except the retained pair. Compare a frequency map of complete (RunnerId, ProjectId, Role) records to the literal expected multiset below. Report missing and extra triples with multiplicity. No ordering assumption, set conversion or expected result generated by the product predicate.

| Committed status | Triples seeded | Expected multiset |
|---|---|---|
| Dispatched | D = (grok-linux, P, Code) twice with different task IDs | D × 2 |
| Working | W = (desktop, P, Review) and S = (null, null, Check) | W × 1 and S × 1 |
| Retained Dispatched and retained Working | RD = (rd, P, Code) and RW = (rw, P, Review) respectively | Neither |
| Queued, Blocked and Succeeded | (q, P, Code), (b, P, Code) and (s, P, Code) respectively | None |

### Guard inventory

The reader's presence and layer, valid seeding and service resolution are prerequisites. The following are the independent decisions under test. No dispatch, reservation or recovery guard changes.

| Guard | Decision and invariant | Control |
|---|---|---|
| G-1 | D-3 / R-1 · The Application reader cannot name EF directly | PC-1 |
| G-2 | D-3 / R-1 · The directory permits exactly the named paths, even at constant count | PC-2 |
| G-3 | D-2 / V-1 · Occupied inventory consumes runner seats independently of task rows | PC-3 |
| G-4 | D-2 / R-2 · One store call receives the caller token | PC-4 |
| G-5 | D-2 / R-2 · Host occupancy folds null, local and desktop | PC-5 |
| G-6 | D-2 / R-2 · Project occupancy spans runners | PC-6 |
| G-7 | D-2 / R-2 · Stage occupancy intersects project and role | PC-7 |
| G-8 | D-1 / R-3 · Dispatched tasks qualify | PC-8 |
| G-9 | D-1 / R-3 · Working tasks qualify | PC-9 |
| G-10 | D-1 / R-3 · Other statuses stay out | PC-10 |
| G-11 | D-1 / R-3 · Retention disqualifies either open status | PC-11 |
| G-12 | D-1 / R-3 · Specialists qualify on the same terms | PC-12 |
| G-13 | D-1 / R-3 · Projection preserves the exact nullable triple | PC-13 |
| G-14 | D-1 / R-3 · Equal triples retain task multiplicity | PC-14 |
| G-15 | D-1 / V-2 · The read leaves no tracked tasks | PC-15 |

### Positive controls

**15 guards, 15 mapped, 0 missing, 0 duplicate PC maps.** Each PC has one variant A and one parameterless case. All are `higher-tier-required` (`binding-missing`), **binding required after Code**. At confirmed operation O and landed L, the [binder](../../mechanical-pc-contract.md) resolves the reviewed code to exact edits, allowed paths, hashes, phase commands, build identities and assertion sites. Keep the tests unchanged. PC-1–2 use fresh test hosts over tracked files. PC-3–7 change only ReadAsync. PC-8–15 change only ListOpenTasksAsync. All other conditions remain fixed.

| PC | Compiling defect and reachability | Detecting filter | Decisive red |
|---|---|---|---|
| PC-1 | Add an internal static System.Type property returning typeof(global::Microsoft.EntityFrameworkCore.DbContext) inside the reader. No Data import or AppDbContext token can mask an EF-only miss. | `/*/*/C1729LayeringGuardTests/HostLoad_direct_database_users_are_confined_to_known_files` | Path equality finds only HostLoadCapacityReader.cs unexpected, none stale. |
| PC-2 | Exchange the complete contents of HostLoadIngestPump.cs and HostLoadRegistration.cs. Both tracked files compile in the same namespace. The reader stays clean and four files still match. | `/*/*/C1729LayeringGuardTests/HostLoad_direct_database_users_are_confined_to_known_files` | Path equality reports HostLoadRegistration.cs unexpected and HostLoadIngestPump.cs stale. |
| PC-3 | In the available-inventory branch subtract open.Count from seats. All three sessions exist with no task rows. | `/*/*/C1514HostLoadRecommendationTests/FullSeatsRecommendNothingWhenTaskRowsAreEmpty` | RunnerSeatsRemaining 0 → 3 with host still 3. |
| PC-4 | Pass CancellationToken.None only to the port. The fake still returns all four rows. | `/*/*/C1514HostLoadRecommendationTests/CapacityCountsHostProjectAndRoleIndependently` | Recorded tokens [caller] → [None]. |
| PC-5 | Exclude null runner IDs from hostOccupied. Both explicit aliases still fold. | `/*/*/C1514HostLoadRecommendationTests/CapacityCountsHostProjectAndRoleIndependently` | HostRemaining 5 → 6. |
| PC-6 | Restrict the project count to the selected canonical host, retaining the null fallback. P loses only the remote Review. | `/*/*/C1514HostLoadRecommendationTests/CapacityCountsHostProjectAndRoleIndependently` | ProjectRemaining 7 → 8. |
| PC-7 | Count the selected role without its project predicate in the stage subtraction. Q contributes another Code. | `/*/*/C1514HostLoadRecommendationTests/CapacityCountsHostProjectAndRoleIndependently` | StageRemaining 4 → 3. |
| PC-8 | Keep only Working in the status test. Both D tasks pass retention. | `/*/*/C1514HostLoadHistoryTests/CapacityStorePreservesOnlyOpenNonRetainedRows` | Multiset loses D × 2. |
| PC-9 | Keep only Dispatched. The ordinary W distinguishes this from excluding specialists. | `/*/*/C1514HostLoadHistoryTests/CapacityStorePreservesOnlyOpenNonRetainedRows` | Multiset loses W and S. |
| PC-10 | Admit Queued alongside the two statuses inside the retention gate. The q row is unretained. | `/*/*/C1514HostLoadHistoryTests/CapacityStorePreservesOnlyOpenNonRetainedRows` | Multiset gains (q, P, Code) once. |
| PC-11 | Remove the retention predicate alone. RD and RW satisfy the status test. | `/*/*/C1514HostLoadHistoryTests/CapacityStorePreservesOnlyOpenNonRetainedRows` | Multiset gains RD and RW once each. |
| PC-12 | Add Where(AgentTaskRoles.NotSpecialist) before projection. Check is the only matching specialist. | `/*/*/C1514HostLoadHistoryTests/CapacityStorePreservesOnlyOpenNonRetainedRows` | Multiset loses only S. |
| PC-13 | Coalesce the projected runner to desktop on null. Only S has no runner. | `/*/*/C1514HostLoadHistoryTests/CapacityStorePreservesOnlyOpenNonRetainedRows` | Multiset replaces S with (desktop, null, Check). |
| PC-14 | Return Distinct().ToList() on the materialized records. D has two task IDs but equal record values. | `/*/*/C1514HostLoadHistoryTests/CapacityStorePreservesOnlyOpenNonRetainedRows` | D frequency 2 → 1. |
| PC-15 | Materialize filtered entities with AsTracking().ToListAsync(ct) then project in memory. Removing AsNoTracking alone on scalar fields would be equivalent. | `/*/*/C1514HostLoadHistoryTests/CapacityStorePreservesOnlyOpenNonRetainedRows` | Multiset passes, scoped tracked AgentTask count 0 → 4. |

Code runs ordinary V/R only. Review judges the diff, ordinary evidence and pending recipes. Post-land SourceLanding Mutation runs **all 15** separately under the [phase contract](../../testing-and-build.md#mutation-stage-positive-control-execution-card-0451). Use the CP-1 project with only the literal filter above, minimum 1, local inherited execution and one leased build per phase. Baseline green, break and rebuild for red, restore exact bytes even on failure, then rebuild for green. Demand exits 0/1/0, one executed each, failures 0/1/0 at the specified assertion, no companions or skips. A survivor, wrong failure, fixture error, timeout, stale output or missing case earns no credit. Keep fresh phase reports, CHECKPOINT lines, TRX, logs, loaded output identities and restoration evidence in the assigned external root. Never commit or push from the snapshot.

### Out of scope

**Preserve the intermittent red.** On the unchanged investigation build, `BusyRecipientEventuallyReadsSameSample` failed in `CP-capacity-base-20261223-084219-dfa4` at the SQL hold in `C1514HostLoadSqlProbe.cs:17` with cancellation, then passed alone in `CP-busy-base-20261223-084431-bf7c`. Both observations stand. Separate Debug owns it. Keep the test intact for rc, without retry, known-flaky exemption, timeout change or credit toward CP-3.

Leave the four legacy exceptions, global graph, other reader branches and history transport outside S1. Review unchanged policy and the absence of a bridge, retry, write or second query by diff. A repeated Git census, hash or path check against unsupported outside edits adds complexity under CARD-2590.

### Existing tests affected

The three classes in [Checkpoints](#checkpoints) are the entire ordinary selection. The full-seat method must exist only in the Unit destination. Preserve the history class's other methods, shared fixture and limiters. The [CARD-1782 inventory](#existing-tests-affected) and derived index also reach fixture and composition consumers including C1514HostLoadApiTests, C1514HostLoadScriptTests, C1514TaskLoadWindowTests, HostTopConsumerUpgradeReplayTests and PostgresConnectionPolicyGuardTests. Reconcile the final range for rc. No migration, wire DTO, route, operation label (TestTimingOperationLabelTests is a path match), remote script function or statement budget changes.

### Checkpoint execution

Use the [single table above](#checkpoints). **Correction to the run example** — [ParseDuration and BoundedMinutes](../../../tools/Antiphon.Checkpoints/Program.cs#L721-L758) treat bare numbers as seconds and round up to minutes. Both bare values would give one minute. Use these suffixed flags. After import set only `build.slotWaitMinutes` to 7, `timeouts.rowMinutes` to 27 and CP-1/2/3 `timeoutMinutes` to 1/1/4 in the ignored YAML. Keep the native build and the exact filters. Run on each committed, pushed HEAD with `--rows CP-1` for red as shown, omitting that pair for green.

```sh
scripts/antiphon checkpoints run .antiphon/checkpoints/c1729-capacity.yaml \
  --rows CP-1 --expected-source-sha "$(git rev-parse HEAD)" \
  --total-timeout 29m --hard-wall-timeout 36m \
  --total-timeout-override-reason "CARD-1729 single build and shared output, paired p95 859.8s"
```

Derived totals are 30 min red and 34 min green. The 29 min execution cap allows a separate 7 min admission margin within 36 min wall. Wait on the same run through exit 75. Exit 4 means unrun. Keep separate run IDs and unedited CHECKPOINT lines with verified build provenance and fresh TRX per row. Match the exact roster including both CP-2 suffix operands. Green requires **13 + 2 + 1 = 16 passes** with no missing, extra, duplicate or skipped cases.

### Cost

**Code floor 12 min** green (9 + 1 + 2), **21 min** including the required 9 min red. **Mutation floor 413.2 min**, **425.2 min combined** or **434.2 min including red**. These provisional sums exclude admission, authoring, binding and reporting. No invocation receives an aggregate deadline.

The [focused samples](#performance-budget) project 503.84 s for CP-1 including the 457.09 s build, 17.34 s for CP-2 and 114.43 s for CP-3 including fixture overhead. Serial green is about 10.6 min, red plus green 19.0 min. Retain the mixed SQL sample including its failure as a planning proxy. Sharing the green build saves about **15.2 min**. The moved case and new SQL case cancel out in the full-suite world count. The TestDesign import built the checkpoint tool in 78 s on this mirror. Budget that separately on a cold launcher cache.

| Exact filters above | Build + driver proxy per phase | Three phases + 1 min edit and restoration per PC, rounded up to 0.1 min | Subtotal |
|---|---:|---:|---:|
| PC-1–2 · guard | 503.84 s | 2 × 26.2 min | 52.4 min |
| PC-3–7 · Unit | 474.43 s | 5 × 24.8 min | 124.0 min |
| PC-8–15 · SQL | 571.52 s | 8 × 29.6 min | 236.8 min |

Each of the 45 Mutation phases is a separate method build/run. No reuse savings assumed. Allow 29 min execution and 7 min admission per phase. The [narrower Linux cohort](2026-12-23-card-2269-evidence-and-scratch-retention-plan.md#cost) has 69 verified single-row pairs, median build 438.0 s and pair p95 901.8 s. Retain the larger 352-pair bound and the distinct driver budgets above. Neither cohort measures these methods, forced rebuilds or Windows. The table estimates are planning costs. Timeout targets use twice the cited p95 or provisional samples.

**[R10 and R11](../../test-performance-standards.md#testdesign)**

- **1–4.** CP-1 pays 1/0/0 Linux and about 3/0/0 Windows setup/product/teardown starts once per test host for real checkout membership (0.035 s Linux census, about 1.8 s Windows). The added scan starts none. Each CP-2 case and CP-3 use 0/0/0 local children on both systems. Count the launcher, dotnet build, dotnet run and test host separately from cases. CP-3 shares one Testcontainers startup and two in-process listeners per session. Container-side readiness and possible cache restore or dump are assembly costs. Clone once, seed directly, skip sample replay and worker launches. Empty and four-row fakes suffice for CP-2.
- **5–8.** Use C1514Clock and the shop's fixed policy clock. Await calls, commit and disposal without new sleeps or deadlines. Only tracked membership needs the existing Git call. Assert decisions, never command text. Reuse mapped trees and one task list. Scan names once per file and use fixed count passes or a frequency map over rows. Doubling rows should double work. Avoid nested scans.
- **9–12.** Independent Unit cases own clocks, rows, tokens and services. Keep ProcessSpawnLimit width 1 on CP-1 for checkout Git and CP-3 for the shared host class and its worker siblings. Keep C1514HostLoadServer serialization for the mutable current world. No new limiter. Two ordinary builds at distinct SHAs, at most one cold start in the same worktree, four drivers total. The guard class shares its census. Only the two changed Unit methods and one SQL method need the other drivers.
- **Gaps.** D-1 supplies the needed seam. Keep phase targets and inherited limits provisional under CARD-1729/CARD-1404. Collect red, green and the next three routine observations per available OS as in Performance budget. Record run, SHA, roster, load, admission, build, discovery, setup, Git, filesystem, database, listener, body and teardown timings, missing spans as unknown and unexplained time as remainder. Send any expected or observed selection, batch or run over 30 min to Debug with evidence before repetition.
