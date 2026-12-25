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

## Verification design

### Inspection

At `0c4c4a78b71f30d515a6b49441a6f4f9624fbe6d` the new S1 class and S2 method were absent. The invariant selector returned 11 portable rows and no Windows rows. The fixed classes in the same response explain the decoy below.

| Boundary | Witness |
|---|---|
| Scripts `Program.Main`, `QualificationPreflightCommand.Run`, `CheckpointsCommand.Run`, Nightly `NightlyArgs.Parse`, `ImpactedClassesRun.Execute`, `Merge` and `RepositoryInvariantRows` | V-1/R-1. The Scripts test project references Nightly and Checkpoints directly but only stages the CLI. Inspect the new command registration, usage and forwarding in the diff. Check current checkout, invariant JSON options, no range or broad subset and the command-name argument consumed by `CheckpointsCommand.Run`. |
| `LiveLaneCommissionTests.FakeHost`, `WatchedTestRunTests.Machine`, `QualificationSupervisorTests.Launch_refuses_a_missing_or_foreign_run_id_and_a_live_run_lock`, `QualificationWorld`, `NightlyLockFixture`, `QualificationLaunch.Run` and `LockOwner` | V-1/R-1. Use the small recording and lock fixtures below. Inspect that no launch, lock read or launch-state write is reachable, including from the CLI adapter. |
| All six guard bodies below, `MergeHighRadiusSubsetTests` C2082 cases and filter matcher, `PlanTableImporter.ImportMarkdown`, `WaitCommand.WaitAsync`, `ReportWriter.Markdown` and `MergeInvariantCases.Validate` | V-1 checks the imported selection and handoff. Only real Merge execution can supply compiled UIDs and fresh TRX. |
| `BuildBrief`, `BuildBriefPointer`, `IsLandResolverChild`, `CreateMergeTaskAsync`, both resolver goals and the formatter's runner, read-only, C2583, C2619 and spill tests in `DelegationUnitTests.cs` | V-2/R-2. Check the S2 owner edits against D-1, including documentation-only batches, same-SHA deduplication, fresh proof after a move and the optional full command. |

### Delivery inventory

No new or changed asynchronous delivery. S1 waits on the existing checkpoint runner. S2 changes the synchronous brief text. The recorder substitutes for checkpoint execution. The formatter test covers the body and the pointer. Neither proves session receipt. Transport, queue recovery and complete matching UserPrompt evidence remain with the existing delivery path.

### Proves it works now

**S1 · Unit · CP-1.** Add five single-result methods in `QualificationInvariantPreflightTests`. Drive the production Nightly parser, selection, renderer and execution path with forty lowercase a's as the pin. Supply small selector results at the projection boundary and record the checkpoint function's request and return. Use a private mock filesystem and writers per method. Read the actual plan passed to the recorder and call `PlanTableImporter.ImportMarkdown` once per accepted request. Resolve each row's project through its build. Compare the imported rows and requested options with independent expectations. Ignore argument order and Markdown formatting.

| ID | Method | Setup and decisive expectation |
|---|---|---|
| V-1 | `QualificationInvariantPreflightTests.Merge_selects_six_cases` | Select Merge mode. Give the full selector no usable data. Require exactly the two D-2 filter rows with distinct stable IDs, projects and floors 5 and 1. Check the literal OR survives import. Match the inventory below by project using the MTP matcher from the MergeHighRadiusSubsetTests example. Reject an unrelated class in the same namespace and the right class in the wrong project. |
| V-1 | `QualificationInvariantPreflightTests.Full_preserves_selector_rows` | Use the default mode. Supply exit 0, ok=true, mode=merge-subset, a decoy fixed class and top-level filter, three portable rows and no Windows rows. Use one category in one project and two distinct exact methods in another. Compare every original ID, project and filter, positive floors and exactly two builds with the method pair sharing one. No ordinary or fixed rows. |
| V-1 | `QualificationInvariantPreflightTests.Native_rows_need_Windows` | Give the same successful envelope one portable and one Windows-only method with distinct IDs. With Windows selected require both and exit 0. With Linux selected require the native ID named as outstanding, zero native executions and a nonzero incomplete result even with a green portable executor. Drive the real selection logic with both platform values. Use NightlyHost.Production(...).Probe.Platform() for the local value, force the other via the platform input and check the host branch against the actual OS. No native API or skipped case. |
| V-1 | `QualificationInvariantPreflightTests.Invalid_input_never_executes` | Accept a valid one-row input with one call and exit 0. Vary one field for R-1. Check attempts before status on refusals. |
| V-1 | `QualificationInvariantPreflightTests.Pinned_run_ignores_lock_and_returns_status` | Plant a live foreign owner using NightlyLockFixture.PlantJson and matching fake PID/start time at NightlyRunLock.LockPath(QualificationLaunch.DefaultStateRoot) **only in the test filesystem**. Confirm occupation. Use full mode for exits 0 and 4, Merge for 1, 2 and 3. Check distinct paths across calls and stable IDs within each mode. For each invocation check call count (one), path, pin, execution settings and exact exit in that order. See R-1. |

These six methods share the `Antiphon.Tests.Invariants` namespace. Use these names independently of the product filter constants.

| Class | Required methods |
|---|---|
| TestLaneCategoryGuardTests | `every_test_class_is_tagged_unit_xor_integration`, `source_census_reports_the_real_untagged_class_among_fixture_text` |
| DerivedImpactIndexInvariantTests | `committed_index_matches_the_builder`, `merge_process_names_the_regenerate_step`, `solution_build_produces_the_regenerate_driver` |
| TestFixtureCleanupGuardTests | `Git_fixtures_use_read_only_safe_directory_cleanup` |

V-2 · S2 · Unit · CP-2. Add six named `[Arguments]` to `DelegationReportFormatterTests.C2190_merge_brief_requires_final_tree_guards_once`.

Use `NewTask`, `Settings` and the C2619 helper. Set the Antiphon repository and a unique short goal without instruction keywords. Leave SourceLanding unset. Check the resolver predicate before formatting. Normalize line endings. Count occurrences of `qualification-invariant-preflight` in the full brief first. For each positive row require the Antiphon scope, all three class names, `--merge`, `--expected-source-sha`, once on the final committed tree before publication, and a stop on new failure or missing proof. Use independent phrases for these obligations.

| Case | Task shape | Count | R-2 publication contract |
|---|---|---:|---|
| manual | Merge Worktree, no start ref, server2 mirror and assigned branch, Always | 1 | Runner protections and assigned push ref only |
| resolver | Merge Worktree, parent, Target and start ref, desktop, Never | 1 | Resolver publish and Git override lines, in order, never force the target |
| shared | Merge Shared, parent, Auto, no start ref, Never | 1 | Goal's lease and prohibition on pushing the server-owned target |
| readonly | Merge ReadOnly | 0 | Read-only line |
| code | Code with the manual row's writable shape | 0 | Runner protections |
| review | Review Worktree, Never | 0 | Do-not-commit line |

### Guards the regression

R-1 · CP-1. In `QualificationInvariantPreflightTests.Invalid_input_never_executes` reject missing, short or nonhex SHA, repeated switch, selector failure with valid-looking JSON, false or absent success, broken JSON, malformed arrays, blank required fields, non-filter text, duplicate IDs across lanes on Windows and both arrays empty. Require usage refusal or nonzero as appropriate and zero checkpoint calls. Record attempts before parsing, so even an invalid plan reaching the recorder fails.

R-1 · CP-1. In `QualificationInvariantPreflightTests.Pinned_run_ignores_lock_and_returns_status` require a fresh Markdown path under the checkout's `.antiphon/qualification-invariants/`, the same full pin, foreground run, strict source, analyzers and serial execution. Keep lock and launch state untouched, no launcher calls. Never turn test failure, invalid evidence, zero/short roster or admission timeout into success. Inspect passthrough of the runner's run ID, report location, selection, counts and failed/unexecuted IDs. A synthetic printout cannot establish those receipts.

R-2 · CP-2. In `DelegationReportFormatterTests.C2190_merge_brief_requires_final_tree_guards_once` retain marker and goal, enforce the contract column and exclude conflicting grants. Only resolver gets either resolver line. No generic commit line on resolver or shared. For a spilled body check the pointer still names the file and carries no second instruction. No dispatch needed.

### Guard inventory

| Guard | Decision protected | Control |
|---|---|---|
| G-1 | D-2 Merge selects only the two owners and six cases, with floors | PC-1 |
| G-2 | D-2 full mode preserves only the selector's actual rows | PC-2 |
| G-3 | D-2 native work is included or explicitly outstanding | PC-3 |
| G-4 | D-2 only a complete valid pin is admitted | PC-4 |
| G-5 | D-2 selector must succeed | PC-5 |
| G-6 | D-2 malformed rows cannot become runnable plans | PC-6 |
| G-7 | D-2 row identity is unique across lanes | PC-7 |
| G-8 | D-2 empty selection cannot pass | PC-8 |
| G-9 | D-3 admit the output directory once before writing a fresh plan | PC-9 |
| G-10 | D-3 run binds the supplied candidate SHA | PC-10 |
| G-11 | D-3 one foreground strict run with analyzers and serial execution | PC-11 |
| G-12 | D-3 diagnostic preflight is independent of qualification state | PC-12 |
| G-13 | D-3 checkpoint failures retain their exit | PC-13 |
| G-14 | D-1/S2 exactly one instruction for writable Merge only | PC-14 |
| G-15 | D-1/D-3 brief requires final-tree proof before publication | PC-15 |
| G-16 | D-1/S2 no expansion of publication authority | PC-16 |

### Positive controls

16 guards, 16 mapped, 0 missing and 0 duplicate PC mappings. One variant per guard. Use the labels in the last column on the corresponding assertions. All are **higher-tier-required** (`binding-missing`), **binding required after Code**. Bind the unique compiling edit in the S1 Nightly helper or S2 formatter, preimages, bytes, filters, argument identities and oracle at confirmed operation O and landed L under the [mechanical contract](../../mechanical-pc-contract.md). No test edits. Keep other inputs valid, especially the green recorder in refusal cases.

| PC | Variant and how the defect is reached | Detecting filter | Only acceptable red |
|---|---|---|---|
| PC-1 | Omission. Render just the lane class in the main row. Keep the build and floor so import succeeds. | `/*/*/QualificationInvariantPreflightTests/Merge_selects_six_cases` | `merge-filter` Main filter comparison loses the derived-index operand. |
| PC-2 | Widening. Replace narrow portable filters with the repository category. The two same-project methods have distinct IDs. | `/*/*/QualificationInvariantPreflightTests/Full_preserves_selector_rows` | `full-rows` Imported tuple comparison gets category in place of both exact methods. |
| PC-3 | Silent debt. On Linux return portable success despite outstanding Windows work. Check status first on that branch. | `/*/*/QualificationInvariantPreflightTests/Native_rows_need_Windows` | `native-debt` Linux incomplete check gets exit 0. Windows still passes. |
| PC-4 | Abbreviation. Accept 39 hex digits alongside 40. Supply 39 with a valid row. | `/*/*/QualificationInvariantPreflightTests/Invalid_input_never_executes` | `short-pin` A 39-digit SHA triggers one call, expected none. |
| PC-5 | Stale success. Ignore selector exit 1 when the envelope still has true success and one good row. | `/*/*/QualificationInvariantPreflightTests/Invalid_input_never_executes` | `selector-exit` Selector failure triggers one call, expected none. |
| PC-6 | Malformed. Substitute the category for a blank filter in an otherwise valid row before validation. | `/*/*/QualificationInvariantPreflightTests/Invalid_input_never_executes` | `blank-filter` A blank filter triggers one call, expected none. |
| PC-7 | Collision. Keep the first row on duplicate ID. Windows admits both lanes so the second would collide. | `/*/*/QualificationInvariantPreflightTests/Invalid_input_never_executes` | `duplicate-id` The duplicate triggers one call, expected none. |
| PC-8 | Empty. Return success for two empty arrays after validating the envelope. | `/*/*/QualificationInvariantPreflightTests/Invalid_input_never_executes` | `empty-selection` Empty selection has zero attempts but exit 0, expected nonzero. |
| PC-9 | Wrong directory. Change the output leaf to `qualification-other` inside the private mock checkout. Keep a valid filename and plan. | `/*/*/QualificationInvariantPreflightTests/Pinned_run_ignores_lock_and_returns_status` | `plan-parent` Recorded parent ends in qualification-other, expected qualification-invariants. |
| PC-10 | Repin. Forward forty b's after accepting forty a's. The recorder performs no Git check. | `/*/*/QualificationInvariantPreflightTests/Pinned_run_ignores_lock_and_returns_status` | `source-pin` Requested SHA is b × 40, expected a × 40. |
| PC-11 | Downgrade. Omit strict source from the request while keeping its pin and other settings. | `/*/*/QualificationInvariantPreflightTests/Pinned_run_ignores_lock_and_returns_status` | `strict-run` Strict flag false, expected true. |
| PC-12 | Busy. Return 3 before dispatch if the test filesystem contains the default run lock. Use the full mode first, with exit 0 queued. | `/*/*/QualificationInvariantPreflightTests/Pinned_run_ignores_lock_and_returns_status` | `occupied-lock` Call count 0 with a live owner, expected 1. |
| PC-13 | Swallowed timeout. Map only checkpoint exit 4 to 0 after the call, without Windows debt. | `/*/*/QualificationInvariantPreflightTests/Pinned_run_ignores_lock_and_returns_status` | `slot-exit` Slot result 0, expected 4. |
| PC-14 | Wrong workspace. For Merge exclude Shared in place of ReadOnly. Keep role and publication branches intact. | `/*/*/DelegationReportFormatterTests/C2190_merge_brief_requires_final_tree_guards_once` | `instruction-count` Instruction count shared 0 vs 1 and readonly 1 vs 0. |
| PC-15 | Missing proof. Delete just the missing-proof stop clause, retaining the invocation and new-failure rule. | `/*/*/DelegationReportFormatterTests/C2190_merge_brief_requires_final_tree_guards_once` | `proof-required` Missing-proof stop absent on manual, resolver and shared. |
| PC-16 | Leaked grant. Append the resolver Git override to the Shared Merge paragraph too. Its normal restriction remains. | `/*/*/DelegationReportFormatterTests/C2190_merge_brief_requires_final_tree_guards_once` | `override-scope` Shared override count 1, expected 0. |

Code runs ordinary V/R. Review judges it and the pending controls. Post-land SourceLanding Mutation runs all 16 and checks for omissions. Use the [method-only driver](../../testing-and-build.md#mutation-stage-positive-control-execution-card-0451) on the corresponding CP project. For PC-14–16 use the literal method above with the trailing `*` for its six argument cases. Use Min 1 for Scripts and Min 6 for the formatter. Each cycle needs baseline green, break, named red, exact restore and fresh green, with verified rebuilds, separate external attempts and TRX. Require exits 0/1/0, no skips, one result for PC-1–13 and six for PC-14–16. Mutant failed/passed counts are 1/0, then respectively 2/4, 3/3 and 1/5. All companion cases stay green. Build, discovery or fixture failure earns no credit. Use local inherited children only. Never commit or push from the snapshot.

### Out of scope

Leave graph, index regeneration, conflict tests, pinned-master attribution and [strict receipt validation](../../orchestration-loop.md#rc-cut-receipts) with Merge. There, compare compiled discovery to the six names before crediting the two rows. Validate each ID, project, exact filter and expanded UIDs at the final SHA against fresh TRX. Missing, extra, skipped, failed or unexecuted cases and invalid reports cannot earn proof. Keep the inherited-red rule. No automatic landing interlock, qualification launch, full-run credit, Git repair or evaluation deadline change. Outside writes to owned paths are unsupported. Repeat probes, hashes or scans for that race add complexity.

### Existing tests affected

Only the new S1 class and S2 method run. The CARD-1782 lookup on the planned paths confirmed the four kinds above, naming `C1729LayeringGuardTests`, `LiveLaneRunnerTests`, `NightlyCoreGoldenTests`, `TestFixtureCleanupGuardTests` and `TestLaneCategoryGuardTests`. Preserve the four existing pins listed above, including the CARD-1783 table and regeneration sentence, and leave broader derived matches to rc. No migrations, public DTOs/routes, operation labels, remote script functions or statement budgets change.

### Cost

The TestDesign import on server2 held a slot for 61 s, including 60 s to bootstrap the tool. Queue time was 0 s. Account for that setup separately on a cold checkout. Use the Performance budget samples above. Round twice the paired p95 up to whole minutes (222.8 s → 4, 1735.6 s → 29). These are planning allowances. Expected build plus driver remains 2/10 min. Windows, new methods and forced Mutation builds are provisional under CARD-2190. Refine with red, green and the next three routine samples per OS.

| Scope | Expected minutes | Budget floor in minutes, excluding admission |
|---|---:|---:|
| Ordinary V/R, two separate rows | 12 | 4 + 29 = 33 |
| Code red plus green | 24 | 66 |
| Mutation PC-1–13, three phases per method | 78 | 13 × 3 × 4 = 156 |
| Mutation PC-14–16, three phases per method | 90 | 3 × 3 × 29 = 261 |
| All Mutation cycles | 168 | 139 baseline + 278 red and restored green = 417 |

Ordinary plus PC floor **450 min**, **483 min** including Code red. Reserve another 20 min for binding, discovery and reporting. These totals sum independent runs. Escalate any selection, batch or run expected or observed over 30 min to Debug with the timing fields above. The orchestrator should commission Debug for the historical 36.9-minute full selection.

[R10 and R11](../../test-performance-standards.md#r10-cheap-seams) apply to both Unit groups.

1. **Starts and setup (1–4).** Each of the eleven results starts 0/0/0 children in setup/body/teardown on Linux and Windows, including launchers. Windows adds 0 × 0.6 s. Use direct in-memory state, at most three rows per envelope, one changed field per refusal, one synthetic owner and one task per argument. No history replay. Scripts assembly hooks isolate environment. Main's shared-store warmup stays cold for the formatter.
2. **Time and seams (5–6).** Return from the recording function is the completion signal. No sleep, poll, deadline assertion, network, native lock or CLI contract run. The parser, importer, matcher and formatter are real. No new seam or budget gap beyond provisional timing.
3. **Scaling and concurrency (7–10).** Share imported rows and index builds by ID. One pass over rows and a fixed roster avoid a nested project scan. Doubling input roughly doubles work. Independent cases can overlap with private files, tasks and writers. No process limiter. Keep builds serial.
4. **Builds and scope (11–12).** Two distinct projects, at most two cold builds, one build and host per row per SHA. Reuse warm intermediates. All five Scripts methods share one build, saving four extra 2-minute runs per pass versus method-by-method Code runs. One formatter method covers all six cases. Leave downstream consumers to rc.

### Review 91eb57f3 repair (S3, D-1)

The API goal lacks the formatted Merge checks. Refuse a failed local spill before queue insertion for the same writable Merge tasks that receive those checks. Leave inline delivery, runner spills, other roles and existing publication authority unchanged.

**CP-3 · Integration · V-3/R-3.** Exercise the real brief producer through `EnsureDispatchBriefAsync` for an idle and a busy resolver. Obstruct the local spill directory with a file. R-3 requires an IO refusal with zero queued rows, submissions or prompts. Red expects both cases to fail because the API pointer was accepted. V-3 reopens the queue after removing the obstruction for the same task, attempt, session and generation. Require one delivered pointer, one complete matching recipient UserPrompt, the same row recognized as Received and the full spill with a single scan instruction and the resolver restrictions.

This repair adds only CP-3 to the original S1/S2 history. Use the CP-2 command with `--rows CP-3` on the red and fixed commits. Budget each pass at the same project's provisional 29 min execution and 6 min admission, expected 10 min. Share assembly Postgres, clone per case, use the existing in-process adapter and the class limiter. No per-case child processes or sleeps. Keep all 16 controls pending for SourceLanding Mutation.

### Checkpoints

Closed list, portable **Any**. Min is the executed-result floor (`--min-executed`). Commit and push each compiling red slice before its fix. Run only its row on that SHA and repeat it on the pushed fix. Neither filter had a competing declaration at inspection.

- **CP-1 red** — expose only the missing callable surface with no selection or dispatch. Require 5 executed, 5 failed. Expect the first three methods to see no rows where they require 2, 3 and 2 (Windows first). The valid input and occupied lock each give 0 calls where 1 is required. No artificial assertion failure. Green requires all five methods including their rejection subcases.
- **CP-2 red** — against unchanged `BuildBrief` require 6 executed, 3 failed on count 0 instead of 1 for manual, resolver and shared, 3 passed. Green requires all six. In both rows expect exit 1 then 0, no skips, extras or retries.

Run the applicable line only, using the assigned worktree and native outputs. The `m` suffix matters. Default total `max(30, 2*sum+10)` gives 76 min for the union and 30/68 separately. The CLI supplies `totalTimeoutOverrideReason` for each single-row cap. The explicit row timeouts replace the importer's provisional 15/87 min row defaults (CP-2 import advisory) with measured bounds. Hard wall adds 12/6 min for admission.

```sh
plan=docs/superpowers/plans/2026-12-22-card-2190-merge-invariant-preflight-plan.md
sha=$(git rev-parse HEAD)
  # S1
scripts/antiphon checkpoints run --plan "$plan" --rows CP-1 --expected-source-sha "$sha" --row-timeout 4m --total-timeout 4m --hard-wall-timeout 16m --total-timeout-override-reason "CARD-2190 one row at twice project p95" --max-wait 570s
  # S2
scripts/antiphon checkpoints run --plan "$plan" --rows CP-2 --expected-source-sha "$sha" --row-timeout 29m --total-timeout 29m --hard-wall-timeout 35m --total-timeout-override-reason "CARD-2190 one row at twice project p95" --max-wait 570s
```

On exit 75 repeat `scripts/antiphon checkpoints wait --run <id> --expected-source-sha "$sha" --max-wait 570s` to terminal. Exit 4 is unrun. Keep the unedited CHECKPOINT lines, clean head-mode SHA, verified build, timings above and fresh `rows/<CP>/run.trx` per run under ignored `.antiphon/checkpoints/<run-id>/`. Check individual identities, including all argument rows. Build errors, wrong failures, timeout or zero results are inconclusive. Code and Review run evidence-diff against the recorded Code base.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S1 | `tests/Antiphon.Tests.Scripts -> bin-c2190-command/` | portable-command | `/*/Antiphon.Tests.Scripts/QualificationInvariantPreflightTests/*` | V-1, R-1 | 5 passed, 0 failed, 0 skipped | 5 | 4 | true |
| CP-2 | S2 | `tests/Antiphon.Tests -> bin-c2190-brief/` | portable-brief | `/*/Antiphon.Tests.Application/DelegationReportFormatterTests/C2190_merge_brief_requires_final_tree_guards_once*` | V-2, R-2 | 6 passed, 0 failed, 0 skipped | 6 | 29 | true |
| CP-3 | S3 | `tests/Antiphon.Tests -> bin-c2190-spill/` | portable-spill | `/*/Antiphon.Tests.Application/DelegationDispatchRecoveryBoundaryTests/C2190_Merge_spill_failure_refuses_goal_only_dispatch_then_recovers*` | V-3, R-3 | 2 passed, 0 failed, 0 skipped | 2 | 29 | true |
