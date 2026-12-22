# CARD-2190 — Three source scans per Merge and an optional invariant preflight

Run six current cases once on the committed final tree of each Antiphon Merge batch. Give the qualification operator a separate way to run all repository invariants before launch without taking the native lock. Keep the existing checks, selector, checkpoint executor and qualification gates.

## Ground truth

Read CARD-2190 and its single history entry on 2026-12-22. The Antiphon project task list including checks, filtered by `cardIdentifier`, returned only Plan `fd28d3c2-199c-4734-982b-fb0992d7f5b3`. Checked requested master `3a1e9a0d8c3865e0394073df569719f84321fe68`, assigned base `657669571a2068d1655c3398252bc761354d395b` and fetched master `d7fd255eb091031cd6711d29110a145a3fd5f796`. Neither requested entry point has landed.

| Card assumption | What the checkout does |
|---|---|
| The three incidents need prevention. | The tag fix landed in `49a543162ccf3ac7ada28e00339a9c99d5f8dbd2`. The cleanup and helper move landed in `0b71794b64ef43c29b73a2e1460948991fa09bd0`. Debug `064dcd85` attributes the helper failure to the lane census. Leave the fixes and guard bodies alone. |
| A Merge compiles only. | [Standing rule 8](../../orchestration-loop.md#standing-operating-rules) also requires graph and evidence checks and tests for hand-resolved conflicts. It supersedes the older all-invariant selection under [Merge verification is short](../../orchestration-loop.md#merge-verification-is-short-2026-11-18). [BuildBrief](../../../server/Application/Services/DelegationReportFormatter.cs#L181) supplies the goal and publication instructions. Merge has no stage bundle. The two [land resolver goals](../../../server/Application/Services/AgentTaskService.cs#L4537) alone miss manual batches. |
| The guards can run together. | All three use namespace `Antiphon.Tests.Invariants`. Only fixture cleanup lives in the standalone project. [Antiphon.Tests.csproj](../../../tests/Antiphon.Tests/Antiphon.Tests.csproj#L329) builds it as a dependency. Each assembly needs its own TUnit filter. |
| The Debug scripts are needed to reconstruct the set. | [ImpactedClasses.cs](../../../scripts/lib/Antiphon.Nightly/ImpactedClasses.cs#L837) already resolves rc owners, linked files and exclusions. Running `scripts/antiphon impacted-classes --repository-invariants --json` returned 11 portable rows, all `/*/*/*/*[Category=RepositoryInvariant]`, and zero Windows-only rows. It executes no tests. [QualificationLaunch.Preflight](../../../scripts/lib/Antiphon.Nightly/QualificationLaunch.cs#L98) checks Git long paths. Launch checks `run.lock` and starts nightly. |

## Decisions

**D-1. Make the three guards the only new exception to rule 8.** Keep graph, evidence-diff, one final compile and applicable conflict tests. After integration, refreshes and the existing derived-index regeneration, commit any changed index and bind the checks to that final SHA before target publication. Run once even for a conflict-free or documentation-only batch. Deduplicate overlapping conflict or broader cut coverage at the same SHA. A new candidate under CARD-2086 needs fresh proof. Never rerun per subject or per intermediate push. Preserve existing publication authority and inherited-failure handling. No change to automatic server landing, Code or Review selection.

**D-2. Use one command with two selections.** From the candidate checkout run `scripts/antiphon qualification-invariant-preflight --expected-source-sha <full-HEAD>` (Windows `scripts\antiphon.cmd`). Add `--merge` for exactly the following portable rows. This keeps the executable filters in one place, out of prompt copies. These are product selections, outside the Code checkpoints below.

| Merge owner under `tests/` | TUnit filter | Required today |
|---|---|---|
| `Antiphon.Tests` | `/*/Antiphon.Tests.Invariants/(TestLaneCategoryGuardTests*)\|(DerivedImpactIndexInvariantTests*)/*` | 5 passed, split 2 and 3 |
| `Antiphon.Tests.Invariants` | `/*/Antiphon.Tests.Invariants/TestFixtureCleanupGuardTests/*` | 1 passed |

For the default full preflight, call `ImpactedClasses.Run` in process with `RepositoryInvariants` and `Json`. Consume only successful `filters` and `windowsFilters`, preserving IDs, projects and exact filters, including narrowed methods. The envelope also says `mode=merge-subset` and lists fixed classes. Ignore that metadata. Include owed native rows on Windows. Else name any Windows debt and report incomplete with nonzero exit. Refuse malformed, duplicate-ID or empty selection before execution. Avoid a copied list of eleven projects, historical chunk replay, Python and the broad ordinary Merge subset.

**D-3. Reuse checkpoint execution.** Render one fresh ignored Markdown plan under `.antiphon/qualification-invariants/` with filter rows, stable IDs, escaped pipes, positive floors and one shared build label per project. Use the existing `CheckpointsCommand.Run` path for `run --plan <generated-plan> --expected-source-sha <sha> --strict-source --analyzers --serial`. It owns source binding, slots, TRX and foreground waiting. Keep native warm outputs. Count the two incremental project build steps explicitly. Reuse them as the final compile where they cover the required projects. If the batch requires a solution compile, run it once and let these steps reuse its outputs sequentially. A plain solution build supplies no strict checkpoint stamp for `--no-build`.

Preserve the run ID, report path, selection, counts and exit. Report every failed or unexecuted row. Zero execution, missing class, invalid evidence or slot refusal cannot pass. For Merge require the named cases, no skips or extras, and the [strict invariant receipt procedure](../../orchestration-loop.md#rc-cut-receipts) with compiled UIDs and fresh TRX. A new failure or missing proof stops publication. Reproduce only a failing case on pinned master before classifying inherited red. Full preflight is diagnostic and grants no cut or qualification credit. Never call the qualification starter, supervisor or nightly, inspect or alter their lock, update launch state or run automatically on launch.

## Slices

1. **S1 — command.** In `scripts/lib/Antiphon.Scripts/` add `QualificationInvariantPreflightCommand.cs` and register name and usage beside the existing preflight in `Program.cs`. Use `NightlyArgs`, the current checkout and a small `scripts/lib/Antiphon.Nightly/QualificationInvariantPreflight.cs` for selection and plan rendering. Pass the checkpoint call as a function for tests. Keep the existing dependency direction. No new executor, project or public server contract. Add five Unit methods in `tests/Antiphon.Tests.Scripts/Scripts/QualificationInvariantPreflightTests.cs` for the two-row Merge roster, full selector projection, native debt, rejected inputs and propagation of pinned execution and failure. Import the generated text with the real `PlanTableImporter` and use a recording executor with an occupied synthetic lock.
2. **S2 — Merge brief and owners.** In `server/Application/Services/DelegationReportFormatter.cs` add one Antiphon-repository instruction in `BuildBrief` for writable Merge tasks, independent of branch or runner. Name the three guards, the command with `--merge`, final SHA, once-before-publication rule and failure handling. Keep existing goal, push restrictions and spill pointer. Add the six-case method below to `DelegationReportFormatterTests` in `tests/Antiphon.Tests/Application/DelegationUnitTests.cs` for manual Worktree, resolver Worktree, Shared, read-only, Code and Review. Check one instruction or none, and unchanged publication authority.

Update [standing rule 8 and the current short Merge paragraph](../../orchestration-loop.md#merge-verification-is-short-2026-11-18) with the sequence, example and report obligations. Align the conflict-only summaries in `AGENTS.md`, `docs/testing-and-build.md` and `.claude/skills/{antiphon-orchestrator,antiphon-delegate}/SKILL.md` by pointing to that owner. Document the optional full command alongside the existing long-path preflight in `.claude/skills/antiphon-rc-qualification/SKILL.md`. Preserve the historical CARD-1783 table, regeneration wording and cut procedure.

## Existing tests affected

The [CARD-1782 table](../../../tests/impacted-classes.json) matched `layering-guard`, `nightly-live-lane`, `test-fixture-cleanup` and `test-lane-category`. Leave wider coverage to rc. Preserve the pins in `AgentContextContractTests`, `MergeHighRadiusSubsetTests`, `DerivedImpactIndexInvariantTests` and `LandConflictResolverSpawnTests`. No migrations, DTOs/routes, operation labels, remote script functions or statement budgets change.

## Known issues

- Strict project steps can cost more than the scans. Record the incremental cost separately. A brief directs the delegate and provides evidence for the caller. It adds no server-side publication interlock.
- The 68 s Windows copy budget is platform-specific ([EvaluationBudget.cs](../../../tools/Antiphon.LandGraphAudit.Core/EvaluationBudget.cs)). Keep CARD-2498 timings for a loaded reproduction. Use named Git fetches. The mirror's unqualified fetch failure is separate operational work. Neither warrants a timeout or Git repair here.
- Admit the owned plan directory once before writing and use a fresh file. [Outside writes](../../project-context.md#threat-model-operator-decision-2026-11-29) can invalidate the run and are unsupported. No repeat scans, hashes or Git probes.

## Performance budget

Use the [performance standards](../../testing-and-build.md#performance-standards). The following proxies are from retained Dec 14–22 checkpoint reports on 24-core Debian 12. Deduplicate by run, take the first green 1–12 result row charged to each successful build, granted slots, head mode, analyzers off, no skips or reruns. Pair build and row `executedSeconds` excluding admission. Nearest-rank p95s are in seconds.

| Row | Sample and load | Median pair | Build / driver / pair p95 | Paired p95 observation |
|---|---|---:|---|---|
| CP-1 | 13, 9.33–36.10 | 66.5 | 95.2 / 23.7 / 111.4 | `20261219-060632-b36b` CP-2 at `a822398c3b1fff674d06b6c8caa876244d6999b8` |
| CP-2 | 280, 2.06–61.81 | 573.2 | 797.4 / 130.2 / 867.8 | `20261215-200417-f55e` CP-1 at `163b49a32ec1c0cbcc33b232c3c53896b942e878` |

Allow 1/8 min build, 5/20 s host startup and discovery, under 1 s per in-memory case, 2/5 s teardown and remaining driver overhead within 2/10 min respectively. Expect 12 min per pass, 24 min red plus green. Use 4/29 min row and execution caps respectively, about 2× paired p95, with separate 12/6 min admission headroom (combined slot wait p95 360/180 s). The small Scripts sample, Windows and new method times are provisional under CARD-2190. Refine with red, green and three routine samples per OS. No new method timeout.

Scripts → Nightly and server → formatter are separate Unit batches. One build and TUnit host per project per SHA. Use fresh in-memory inputs per case. Zero children per test on either OS, no product timer, network, AppHost, container, readiness, database, seed, migration or clone. Keep exact membership, SHA, host/load, admission, build, filesystem, process, test and teardown timings with TRX and reports in ignored `.antiphon/checkpoints/<run-id>/`. Mark unavailable phases unknown.

For operations, budget provisionally 2–4 min for both Merge test hosts after compilation. The [index test](../../../tests/Antiphon.Tests/Invariants/DerivedImpactIndexInvariantTests.cs#L19) records isolated rebuilds of 28–37 s. For the full set, eleven strict category rows at `48fcd5ec169a81ac6fb1fa2f7075ad08b95087ff` summed to 16.7 min of build and execution on Dec 22 (load 3.26–5.75). The same selection at `f7201d37f7ac3a994164026e3bc4c2aa92e5abd0` summed to 36.9 min on Dec 21 (load 4.59–12.86, `20261221-050301-afaa` through `20261221-060025-5dd0`). These sums across separate project receipts give no end-to-end p95. Debug `064dcd85` estimated 55 min on Windows. The orchestrator should commission Debug for the long full selection with those pins and timings. Any selection, row, batch or run expected or observed above 30 min requires Debug. No broad timing run in Code.

### Checkpoints

Separate TestDesign follows to finalize assertions, controls and costs. Both rows are portable **Any**. The two runner GETs showed eligible Linux and Windows lanes. Leave placement unpinned. No suffix collisions at the base. The new class and method are absent. Commit and push each compiling failing witness before its fix, then repeat its row on the pushed green SHA. Require the intended assertion failure. A build fault or zero tests is inconclusive.

Use `scripts/antiphon checkpoints run --plan <this-plan> --rows <CP-id> --expected-source-sha <full-HEAD> --row-timeout <N> --total-timeout <N> --hard-wall-timeout <W> --total-timeout-override-reason "CARD-2190 single row at twice measured project p95"`. Set N/W in minutes to 4/16 for CP-1 and 29/35 for CP-2. Await the same run on exit 75. Report exit 4 as unrun. Only these directly changed tests run in Code.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S1 | `tests/Antiphon.Tests.Scripts -> bin-c2190-command/` | portable-command | `/*/Antiphon.Tests.Scripts/QualificationInvariantPreflightTests/*` | V-1, R-1 | 5 passed, 0 skipped | 5 | 2 | true |
| CP-2 | S2 | `tests/Antiphon.Tests -> bin-c2190-brief/` | portable-brief | `/*/Antiphon.Tests.Application/DelegationReportFormatterTests/C2190_merge_brief_requires_final_tree_guards_once` | V-2, R-2 | 6 passed, 0 skipped | 6 | 10 | true |
