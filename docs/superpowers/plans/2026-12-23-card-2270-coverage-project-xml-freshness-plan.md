# CARD-2270 · Read current project XML for each coverage row

Each supported class row must discover its own project membership before deciding whether it can reuse a C# index. A link added between rows must produce the same finding or refusal as a fresh invocation on the final files in the [reproduction](../../investigations/2026-12-23-card-2270-coverage-command-caches-project-xml-so-a-newly-linked-test-between-rows-can-be-omitted.md).

## Ground truth

Checked at investigation commit `77ea3f9e0c35aab5fffe3cda2f544c146a89e96e`. Line numbers below refer to `tools/Antiphon.Checkpoints/Coverage/CoverageCommand.cs` unless another file is named.

| Card assumption | What the code and investigation show |
|---|---|
| Reusing the build might skip the second walk. | `Run` invokes `beforeCheckpoint` for each row (54–56). Rows resolving a project still call `ReadProjectSourcePaths` (79–83, 178–205). Local C# additions and a newly created project are already visible. |
| An existing project's new literal link can be missed. | Yes. The callback at 83 goes through `Read` (22, 110–120). `SecureXml.Parse` at 197 runs again on the first row's text. The same local set and stale link sequence satisfy `ProjectSourceIndex.Select` (162–174). |
| Explicitly naming the other file should expose its method. | This admits the path into `selected` (32–53). The census selects declarations from the **project index** (89–92 and `ClassCensusSelection.cs:30–47,62–67`). Both paths explicit gave 0 during the edit versus 1 with a CP-2 mismatch on replay. |
| A matched link outside the project has the same verdict without scope. | The guard at 93–104 requires the in-root path already selected, e.g. by literal plan scope or `--tests`. With only the local path explicit, the stale invocation returned 0 and replay returned 2 with `INPUT_INVALID`. The surviving local class satisfies the wildcard in both false cleans. |
| The existing witness edits the XML. | `PlanCoverageCensusTests.cs:235–253` adds a local file. Lines 208–212 start with a link already present. Neither edits an existing project. |

## Decisions

- **D-1. Read the project at row discovery.** At the call on line 83 pass a small local `ReadProjectXml(path)` callback. Set `inputPath = Relative(root, path)` then return `ConfinedFileReader.Read(root, path, ConfinedFileReader.SourceLimit)`. The callback receives the canonical path from the existing `Confined(root, project)` call. Keep `SecureXml.Parse`, literal include rules and link confinement in their current owner. Bypass `contents` only here. This adds one bounded read per enumerated project on each later visit. Size and mtime can match after an edit. A digest would read the same bytes and add bookkeeping.
- **D-2. Keep the existing index decision.** Pass the complete current local set and resolved link list to `Select` on every such row. Keep its census inclusion of explicit links, non-census exclusions, set comparison and ordinal sequence comparison. A changed effective input rebuilds the candidates and index before selection. Equal inputs reuse them, even across XML-only formatting changes. Keep the plan, checklist and C# text cache. Clearing it or rebuilding Roslyn state on every row discards the existing optimization.
- **D-3. Preserve failure and scope semantics.** Let read, size, XML and include errors reach the existing invalid-input handler (135–145). An unreadable discovered project cannot contribute an empty list or an earlier answer. Preserve the repository-relative project path for read/parse failures. Apply the existing scope check to matching links outside the project directory. Keep report format, exits, union across rows and path boundaries intact. No retries, new service, cache layer or MSBuild evaluation.

## Slices

### S1 · Commit the failing cases

Change only `tests/Antiphon.Tests/Checkpoints/PlanCoverageCensusTests.cs`. Share the existing two-row fixture constants where useful. Use `Make`, `Add`, a fresh world per case and the internal in-process `Run` overload. The following CP IDs inside the fixture refer to its sample plan. The outer checkpoint IDs below identify the red and green executions.

Keep `selectedClassCensus: true`, the sole roster entry `PolicyExistingTests.Listed`, CP-1 selecting `/*/*/PolicyExistingTests/*` under `tests/Sample` and CP-2 reusing that build with `/*/*/Policy*/*`. Precreate `tests/Other/PolicyAddedTests.cs` with `One.PolicyAddedTests.Unlisted` on line 1. Start existing-project cases with `tests/Sample/Sample.csproj` containing `<Project />`. In `beforeCheckpoint` change only that XML at CP-2. For link cases write a literal `<Compile Include="../Other/PolicyAddedTests.cs" />` inside a project item group. Keep the local class and both source contents fixed.

| ID | Test and case | Required result |
|---|---|---|
| V-1 | `census_resolves_project_links_at_each_row`, existing project, both files explicit | Exit 1. One `CLASS_CENSUS_MISMATCH` for `One.PolicyAddedTests.Unlisted`, `id=CP-2`, plan line 14 column 3, other file line 1, `selected method absent from checklist`. |
| V-2 | Same method, existing project, only local file explicit and no plan scope for the other file | Exit 2, `INPUT_INVALID`, other file path and `linked source requires explicit scope or tests`. |
| V-3 | `census_rejects_invalid_project_on_later_row`, two cases replacing the project with malformed XML or valid XML padded beyond `SourceLimit` | Both exit 2 with `INPUT_INVALID` on `tests/Sample/Sample.csproj`. Require the size-limit detail for the oversized case. These exercise parse failure and reader refusal without platform-specific locks. |
| R-1 | Existing `census_unions_overlapping_filters_and_partial_declarations` | Keep unchanged input clean (0) and the new local file mismatch (1, CP-2, local path). Keep the already-linked selection checks in `census_tracks_filter_class_namespace_and_project`. |
| R-2 | Third case of `census_resolves_project_links_at_each_row`, both files explicit, first create the project at CP-2 | Same diagnostic as V-1. No existing XML cache entry. |

Use independent TUnit argument cases so one failure cannot hide another. For V-1 and V-2 also check the initially unlinked world is clean. Capture the edit run, then check a fresh public `Run` on final files with identical scope before asserting the captured outcome. Use the specified expectations for both. Keep existing method names and assertion labels for the historical CARD-1005 bindings.

Push the test-only commit. Run outer CP-1. Require the four V cases to expose stale **exit 0** with their controls passing. Fixture, discovery and build errors do not count. Retain the failing receipt.

### S2 · Fix the callback

Change only `tools/Antiphon.Checkpoints/Coverage/CoverageCommand.cs` per D-1 through D-3. Keep the reasons for fresh membership and cached source text clear at the call site. Push and run outer CP-2 on that SHA with unchanged tests. Inspect the diff for the unchanged `Select` reuse branch and one XML read per project per walk. No instrumentation or timing assertion is needed to prove reuse.

## Existing tests affected

The direct class is `[Category("Unit")]` in `tests/Antiphon.Tests.Checkpoints` via its csproj line 36. The main test project excludes this folder. The exact namespace and class match one declaration and 12 baseline TRX results. There are no OR operands or suffix matches. The five new argument cases bring the floor to 17.

The [CARD-1782 lookup](../../testing-and-build.md#impacted-classes-card-1782) for the two slice paths derives `PlanCoverageCensusTests` and `PlanCoverageBindingInvariantTests`. Its checkpoint-tool, process/custody, fixture and lane guards remain rc coverage, including native rows. No migration, public DTO/route, operation label, remote script function or statement budget changes. Leave historical plans, project files and the selection catalog alone.

## Known issues

The row boundary is a new membership query. The supported example is the owner's synchronous fixture callback between rows. There is no atomic snapshot across files. C# content changes at an already cached path and outside writers racing a walk remain outside this fix. Directory builds still enumerate the projects currently present and can have none. A named missing project still fails path selection. Under [CARD-2590](../../project-context.md#threat-model-operator-decision-2026-11-29) outside writes to owned paths are unsupported. Drop extra stat, hash, Git and post-read rechecks for that race.

## Activation

`tools/Antiphon.Checkpoints/Program.cs:121–122` dispatches coverage in the local tool. Every Windows or Linux checkout that runs coverage needs the fixed tool built from the updated source. The [launcher](../../testing-and-build.md#the-cli-entry-cached-launcher) refreshes its own `bin-launcher/antiphon-checkpoints/` product on the next `scripts/antiphon checkpoints` invocation. Direct DLL callers must rebuild their own copy. No AppHost, server or session-runner restart, image rollout or fleet-wide action.

## Performance budget

Apply [performance standards](../../testing-and-build.md#performance-standards). One portable Checkpoints Unit batch, one build and one TUnit host per pushed SHA. `Antiphon.Tests.Checkpoints` consumes the tool through `Antiphon.Tests.Support.Core`. The tool references HostCleanup, Checkpoints.Driver and Checkpoints.GitOperations. No graph change. Broader downstream contracts, invariants, scripts, host cleanup and main tests stay with rc.

- **Exact baseline.** Windows x64, 8 logical CPUs, 6 dotnet processes observed before launch, slot cap 4, CPU utilization unknown. Leased head-mode Debug row `CP-2270-base-20261223-130543-c43a` at the commit above, analyzers off. One sample, 12/12 passed. Slot wait 0 s, MSBuild 103.85 s, host 4.87 s (startup 2.20, test window 2.30, teardown 0.37), other wall time 32.80 s unattributed. Receipt wall 141.52 s, invocation 178.32 s including a separate 36 s tool bootstrap. TRX range 0.65–1.88 s per case, old two-row case 1.06 s. These are observations across different tests, insufficient for a per-case or row p95.
- **Measured proxy.** [CARD-2645 measurements](2026-12-20-card-2645-strict-source-output-reads-plan.md#performance-budget) cover 12 scheduled build/row pairs for this project on Debian 12, 24 cores, load 8.01–24.71, 2–46 results including reds. Paired median 82.2 s and nearest-rank p95 207.4 s (run `20261215-103250-7953` CP-5, `9a68e1e8840c2c560f55f4b42ace092c9e7e3287`). Separate build/row p95s 100.2/130.2 s, combined admission p95 210 s. These maxima are provisional for this filter and Windows.
- **Budgets.** Estimate 1–2 s for each new case including roughly 0.2 s preparation and 0.2 s cleanup. Budget Linux/Windows respectively per row, batch and run at 90/150 s before admission. Allow 60/105 s build, 5/5 s startup, 7/7 s parallel test window including fixture I/O, 1/1 s host teardown, 17/32 s other work. Allow launcher bootstrap separately. Across both SHAs expect 180/300 s before waits.
- **Setup and bounds.** Reuse assembly setup and one `CheckpointTestBase` temp root per case. No DB, migrations, snapshots, container, readiness, application host or HTTP. Zero child starts in case setup, body and cleanup on both OSes. Use local file operations and the callback, no sleeps, product clock changes, new limiter or per-test timeouts. Retain the confined reader's 1 MiB source cap, 3 s stall and 31 s overall bound. The single oversized case needs only one byte beyond the cap.
- **Deadlines.** Use 4 min for the shared build/row override, 7 min charged execution and 14 min hard wall per invocation. These approximate twice the proxy build/row and paired p95s plus twice admission p95 as queue headroom. The wall caps the default 45 min slot allowance. Supply the override reason below for the lower total. Under CARD-2270/CARD-1404 keep both receipts and the next three comparable ordinary observations per OS, then recalibrate near twice measured p95. Route any selection, batch or run over 30 min to Debug with evidence.
- **Recording.** Keep TRX, logs, reports and state under ignored `.antiphon/checkpoints/<run-id>/`. Use fresh ignored `ANTIPHON_TEST_TIMING_ROOT` and `ANTIPHON_TEST_PHASE_ROOT` directories. Join run, SHA, OS, host/load, group, category and exact argument results. Separate admission, build, CLI, preparation, file I/O, body, cleanup and wall time. Keep missing spans unknown and the remainder separate.

### Cost

The ordinary floor is 4 min on Linux or 6 min on Windows, plus authoring, bootstrap and admission. Separate commits require fresh build provenance. Keep native incremental outputs. No extra builds, wide suites or mutation cycles. TestDesign should finalize the verification section and cost against these witnesses and re-import the table.

### Checkpoints

Both rows use the portable **Any** lane. Checked `GET /api/runner-defaults` and `GET /api/session-runners`. Both OS families can run these cases. Leave placement unpinned. Run only the named row at its own committed HEAD, substituting CP-1 then CP-2 for CP-n.

```sh
scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-23-card-2270-coverage-project-xml-freshness-plan.md --rows CP-n --expected-source-sha "$(git rev-parse HEAD)" --row-timeout 4m --total-timeout 7m --hard-wall-timeout 14m --total-timeout-override-reason "CARD-2270 one row at twice measured project pair p95" --max-wait 570s
```

On exit 75 continue `scripts/antiphon checkpoints wait --run <run-id>` to terminal. Exit 4 means unrun. Check fresh TRX identities, counts and failures. Keep unedited CHECKPOINT lines, tested SHAs, clean source and verified build provenance in the report. Code and Review run `scripts/antiphon evidence-diff --base <task-base>`.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | EstimatedMinutesWindows |
|---|---|---|---|---|---|---|---:|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests.Checkpoints -> bin-c2270-red/` | census-red | `/*/Antiphon.Tests.Checkpoints/PlanCoverageCensusTests/*` | V-1, V-2, V-3, R-1, R-2 | 4 specified failures, 13 passed, 0 skipped | 17 | 2 | 3 |
| CP-2 | S2 | `tests/Antiphon.Tests.Checkpoints -> bin-c2270-green/` | census-green | `/*/Antiphon.Tests.Checkpoints/PlanCoverageCensusTests/*` | V-1, V-2, V-3, R-1, R-2 | 17 passed, 0 failed, 0 skipped | 17 | 2 | 3 |
