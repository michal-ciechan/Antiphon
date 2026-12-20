# CARD-2648 — Keep rc cut retries accountable for every required receipt

**Give each project its own strict report at the cut. When a strict report fails, name the green rows it cannot certify.** Retain independently validated reports at the same pin. A retry can discharge only the rows its own evidence covers.

## Root cause

Still present on `origin/master` at `29a6b276d2831617f65cad9f3c0d7537245c3a6b` on 2026-12-20. Cut task `1edd605f` combined projects in one strict run and was allowed one retry of failed rows only. The coordinator selected by **test outcome**, while [the cut gate](../../orchestration-loop.md#merge-process) requires **validated receipts**. [ReportValidator.cs:48–66](../../../tools/Antiphon.Checkpoints/Report/ReportValidator.cs#L48) rejects the failed report before it looks at selected IDs. [ReportWriter.cs:61–77](../../../tools/Antiphon.Checkpoints/Report/ReportWriter.cs#L61) prints counts and the verdict without telling the caller which green results lack proof.

CARD-2648 and the settled investigation `cf5b74d9` identify strict run `20261220-141729-8842` at `30fe756015923cd935f474a19a2e76cfd18cff8f` on Windows. It took 143m45s and exited 2. Of 34 rows, 14 passed, two failed and 18 never ran. The 20-row retry omitted all 14 passes, including seven required invariant rows. The original returned `CHECKPOINT SOURCE INVALID reason=report_failed sourceMode=strict`. The investigator recorded no commit or push. The named investigation ref was absent on fetch. These observations come from the card and task reports, without direct access to the desktop files.

## Ground truth

| Assumption to check | Evidence at the inspected tip |
|---|---|
| A project-scoped row already has a project-scoped receipt. | [docs/orchestration-loop.md:885–887,905](../../orchestration-loop.md#L885) specifies rows and shared builds. [CheckpointApp.cs:629–656,898–933](../../../tools/Antiphon.Checkpoints/CheckpointApp.cs#L629) creates a run directory per invocation and one verdict covering the selected rows. The failed-only instruction was in the cut brief. No checked-in cut retry generator was found in scripts, tools, bundles or the rc procedure. |
| Selecting a green invariant with `--rows` rescues it. | [ReceiptQualification.cs:65–75](../../../tools/Antiphon.Checkpoints/Report/ReceiptQualification.cs#L65) checks the host and calls the report validator before [MergeInvariantCases.cs:18–73](../../../tools/Antiphon.Checkpoints/Report/MergeInvariantCases.cs#L18) checks explicit strict modes, build binding, project, filter and exact TRX identities. A green retry missing that ID gives `selected_rows_missing`. A successful check of one selected row says nothing about other inventory entries. |
| A merged summary or a standalone replay can substitute. | [Program.cs:465–491](../../../tools/Antiphon.Checkpoints/Program.cs#L465) groups by manifest hash. [ReportMerger.cs:11–36,69–72](../../../tools/Antiphon.Checkpoints/Report/ReportMerger.cs#L11) requires compatible inputs and takes the latest builds. [RowCommand.cs:600–635](../../../tools/Antiphon.Checkpoints/Execution/RowCommand.cs#L600) emits no matching build record for the invariant check. Neither repairs this pair of manifests. |
| New scheduling or a second validation pass is needed. | [Program.cs:634–660](../../../tools/Antiphon.Checkpoints/Program.cs#L634) already selects IDs. [RunScheduler.cs:89–97](../../../tools/Antiphon.Checkpoints/Execution/RunScheduler.cs#L89) marks unneeded builds unused. [WaitCommand.cs:107–130](../../../tools/Antiphon.Checkpoints/Commands/WaitCommand.cs#L107) already prints the published Markdown. |

## Decisions

**D-1. Bound the effect of a failure by project.** In the rc cut instructions in `docs/orchestration-loop.md`, keep the original selector output, discovery inventory, exact filters, minimums and platform obligations at the full pin. For each execution lane group by project, sharing its build across that project's rows. Use the existing scheduled runner once per nonempty group, in order in one worktree. This protects independent projects without a build per method. A failing sibling in the same report still invalidates every receipt from that report. Separate invocations can add startup cost and lose overlap. Measure that cost at the next ordinary cut.

- Run `scripts/antiphon checkpoints run --plan <cut-plan> --rows <exact-comma-separated-ids> --expected-source-sha <pin> --strict-source --analyzers`. Preserve full build settings. [AnalyzerPolicy.cs:25–38](../../../tools/Antiphon.Checkpoints/Execution/AnalyzerPolicy.cs#L25) otherwise defaults off for an invariant-only selection. Never pass an empty selection, which means all rows. Use fresh isolated output names for a retry and retain the original run. Wait for terminal completion.
- For each original required ID record the project, lane, run ID, report path and validation result. Use the existing per-invariant `checkpoints validate --evidence <report.json> --expected-source-sha <pin> --rows <id> --required-invariant-cases <discovery-rows.json>` and add `--require-windows-host` for `windowsFilters`. Retain ordinary gate counts, checks and any missing UIDs. Match obligations against the original selection, even when a retry manifest is smaller. A different pin starts a new proof.

**D-2. State the retry boundary before spending the retry.** Future briefs should explicitly allow one recovery of outstanding required proof per failed group, including previously green rows lacking an admissible receipt. Subtract only obligations already satisfied by independent valid evidence. Keep failed and unexecuted work separate from green results needing proof in the handoff. Preserve IDs, lane, build settings, filters, floors and discovery on recovery. Never retry a validated project, repeat the entire wave by default, or loop on a failed recovery.

For a brief restricted to failed rows, obey that restriction. Surface uncovered IDs and the reason to the caller before retrying. A successful retry of the 20 rows in this incident would still leave the seven invariant obligations open absent separate proof. Account for the other seven passes against their own gates as well. Obtain authority for any additional receipt run. If authority, budget or evidence is missing, keep the cut blocked and the rc ref unpushed. No retrospective credit, edited receipts or change to downstream Windows Impact qualification.

**D-3. Report the gap where the coordinator sees it.** In `ReportWriter.Markdown`, beside the existing summary, add one human-readable line for an explicitly strict report with a nonzero exit and at least one green row. For example, `This failed strict report supplies no valid receipts. A retry of failed rows alone leaves these green rows uncovered [CP-invariants-a, CP-merge-subset-b].` List the current report's green IDs in report order, including native and ordinary rows. Use the rows' state and exit, never parse CHECKPOINT text or scan prior attempts. The original selector determines which receipts are required. No prefix catalogue or automatic retry.

Use `Source.SourceMode` directly because [SourceSnapshot.cs:26–34](../../../tools/Antiphon.Checkpoints/Evidence/SourceSnapshot.cs#L26) defaults a missing mode to strict for legacy readers. Leave head, legacy, successful and no-green summaries alone. Preserve the verdict, reason, counts, CHECKPOINT lines, exit and JSON schema. The existing writer hashes the rendered Markdown normally. No new proof producer, validator change, file access, custody recheck or public contract. The [threat model](../../project-context.md#threat-model-operator-decision-2026-11-29) treats false credit as an integrity failure and signed-in read isolation as a note.

## One slice S1

1. **S1-red** adds the two tests below to `tests/Antiphon.Tests/Checkpoints/ReportWriterTests.cs`. Commit and push just the tests, then run CP-1 at that SHA.
2. **S1-green** implements D-3 in `tools/Antiphon.Checkpoints/Report/ReportWriter.cs`, adds D-1 and D-2 to the cut paragraph in `docs/orchestration-loop.md` and links there from the `report_failed` guidance in `docs/testing-and-build.md:951–956`. Commit and push, then run CP-2 unchanged at the new SHA. Keep the checkout fixed during each run.

## Performance budget

Apply the [performance standards](../../testing-and-build.md#performance-standards). Both rows are Unit in the tooling and git-operations batch. `Antiphon.Tests.Checkpoints` links this test file and references `Antiphon.Tests.Support.Core`, which links `CheckpointReportFixture` and references the checkpoint tool. The tool references HostCleanup, Driver and GitOperations. Wider consumers including Scripts, Invariants, HostCleanup tests and the checkpoint contract suite stay with rc.

- **Measured proxy.** Deduplicated retained checkpoint reports dated Dec 14–20, 2026. Eight green head-mode rows with successful granted builds and tests in this project, analyzers off, 14–46 results, no skips, Debian 12, 24 cores, load 8.01–24.71. Nearest-rank p95 of build plus driver was 207.4 s (`20261215-103250-7953` CP-5, `9a68e1e8840c2c560f55f4b42ace092c9e7e3287`, load 24.71). Build and driver p95s were 77.9 and 130.2 s. Combined admission p95 was 210 s (`20261217-175542-9f4d` CP-25, `96b7701f6e83b45283ebfd9a2dd62067b2aeaff4`, load 16.46). Small sample, no exact class or Windows p95. The historical cut is separate evidence under `cf5b74d9` and CARD-2645 through CARD-2648.
- **Per revision.** Expect roughly 90 s execution, 3 min for both runs before queueing. Allow about 70 s for one build, 6 s host startup/discovery, under 1 s per in-memory case including setup, 1 s teardown and the balance for driver and publication. One host per SHA, separate tiny models per case. Zero child starts per case on either OS, no external calls, sleeps, product deadlines, container, readiness, app startup, database, migration, clone or restore fixture. No limiter or clock seam needed. One linear pass over IDs suffices.
- **Limits.** Use 7 min row/build and execution caps per invocation, about twice paired p95, plus 7 min admission headroom in a 14 min hard wall. Override the runner's longer derived defaults for this one-row selection. No new per-test timeout. Retain membership, SHA, host/load, slot wait, build, startup, bodies, teardown, finalization, unedited lines, TRX and report pair in ignored `.antiphon/checkpoints/<run-id>/`. Use a fresh ignored `ANTIPHON_TEST_TIMING_ROOT` per invocation. Mark missing spans unknown. Under CARD-2648/CARD-1404 use these two observations and the next three comparable routine samples per OS to refine limits near 2× measured p95. Send any selection, batch, row or run expected or observed above 30 min to Debug with timings.

## Verification design

### Inspection

The writer, wait path, selection, validator chain and fixtures above were inspected at the base. Use existing `ReportWriter.Markdown` and `ReportValidator.Validate` in process. [CheckpointReportFixture.CountReport](../../../tests/Antiphon.Tests/TestHelpers/CheckpointReportFixture.cs#L11) supplies clean matching source and counts. Set explicit mode on report and row, keep the ID and mode token on the line consistent via `CheckpointLine.Format`, and use a matching verified build. Assert the control passes ordinary report validation before introducing the failure. This only controls the report-level check. Existing [C2082 coverage](../../../tests/Antiphon.Tests/Scripts/MergeHighRadiusSubsetTests.cs#L93) exercises the separate compiled UID and TRX check.

### Delivery inventory

No new asynchronous delivery. The existing writer publishes the report pair under the run ID. The existing waiter prints that Markdown. Review the cut guidance against the 34-row example, including a mixed project and an independently validated project. The CLI warning carries no authority to advance a gate.

### Proves it works now

| ID | New single-result method in ReportWriterTests | Decisive assertion |
|---|---|---|
| V-1 | `C2648_MixedStrictReportNamesUnprovedGreenRows` | Use a passing portable invariant and an ordinary passing row, a failed sibling and a never-run row. Set the report to RED, exit 2. Selecting just the green invariant returns `report_failed`. A separate green retry fixture containing only the recovered failed ID gives `selected_rows_missing` for that invariant. Require exactly one gap line with the two original green IDs in order, no failed or unexecuted ID, and the warning that failed-only retry leaves missing proof. |
| V-2 | `C2648_FinalFailureInvalidatesGreenWindowsRow` | Start with a single green `CP-invariants-windows-…` row. Record an owner-ended report after completion, RED exit 7, with no red sibling. Require the gap line with exactly that ID, unchanged green counts and owner reason. Selecting the row still yields `report_failed`. |

Both methods compile against the base. Both must fail first at the absent gap line on CP-1. A build, discovery, fixture, slot, validation precondition or wrong-count failure proves nothing.

### Guards the regression

- **R-1** in V-1 checks the refusal before and after rendering, byte-identical serialized model across rendering, intact row lines and final verdict. A failed strict report with no green row emits no gap line.
- **R-2** in V-2 checks no warning on the successful strict control or on equivalent failed head and absent-mode reports. Keep the six existing writer tests unchanged for layout, counts, unlisted work, output and JSON coverage. Check the negative controls before the new positive assertions.

### Guard inventory

G-1 covers the exact green list in D-3, G-2 the terminal verdict even with all rows green, and G-3 the explicit strict-mode boundary. The existing validator remains the only authority for credit. D-1 and D-2 are operator instructions, checked by the walkthrough above.

### Positive controls

Three guards, three mappings, zero missing or duplicate mappings. All PCs are **pending** for separately commissioned post-land Mutation. Bind to the landed formatter. For each compiling edit run only the named exact method, require the stated assertion failure, restore and run the same method green. Never edit the validator.

| Guard | PC | Edit and expected failure | Exact filter |
|---|---|---|---|
| G-1 Complete and accurate green IDs | PC-1 | Include every row in the warning. V-1 detects extra failed and unexecuted IDs. | `/*/*/ReportWriterTests/C2648_MixedStrictReportNamesUnprovedGreenRows` |
| G-2 Report outcome controls the warning | PC-2 | Require a red sibling. V-2 loses the native ID after owner failure. | `/*/*/ReportWriterTests/C2648_FinalFailureInvalidatesGreenWindowsRow` |
| G-3 Explicit strict scope | PC-3 | Use effective Mode in place of SourceMode. R-2 detects the spurious legacy warning. | `/*/*/ReportWriterTests/C2648_FinalFailureInvalidatesGreenWindowsRow` |

### Out of scope

No live cut, native qualification, release action, change to selectors, build reuse, report merging, validation, slot limits, source reads or custody. CARD-2645 through CARD-2647 cover separate costs and diagnostics. No OS branch changes. Only real native evidence discharges the existing Windows obligations.

### Existing tests affected

The [CARD-1782 table](../../../tests/impacted-classes.json) lookup over the four S1 paths returned 61 classes across six portable filters and one Windows filter. These include `CheckpointReceiptSafetyTests`, `CheckpointTerminalReceiptTests` and `HostCleanupCheckpointReceiptTests`. Leave this wider scope to rc. Preserve `MergeHighRadiusSubsetTests.AssertDocs` and the validator regressions in `CheckpointSourceExecutionTests`. No migrations, public DTOs or routes, operation labels, remote script functions or statement budgets change.

### Cost

Ordinary Code floor 14 min, two 7 min budgets on different commits. The eight results share one isolated build per commit. Pending Mutation floor 42 min across six independent single-method runs at 7 min each, about 9 min expected execution before admission. No measured saving claimed for the cut. The benefit is retaining unrelated valid project receipts when a later project fails.

### Checkpoints

Closed list on the portable **Any** lane. `GET /api/runner-defaults` and `GET /api/session-runners` returned 200, defaults revision 2, Linux and Windows eligible. Leave host placement unpinned. The card records a Windows incident. Use `--platform Any` only to clear inherited Windows placement for this portable work. The exact class occurs once with six unparameterized tests at the base, no C2648 method or suffix collision. [The linked project](../../../tests/Antiphon.Tests.Checkpoints/Antiphon.Tests.Checkpoints.csproj#L36) owns all eight results after S1-red. Check their names in each fresh TRX.

For each pushed HEAD substitute its single CP ID below. Default head proof applies to Code. Wait on exit 75 with `scripts/antiphon checkpoints wait <run-id> --expected-source-sha <same-sha>` until terminal. Exit 4 means unrun. Retain CP-1 as red evidence. Validate CP-2 with `scripts/antiphon checkpoints validate --evidence <report.json> --expected-source-sha <green-sha> --rows CP-2`. Run `scripts/antiphon evidence-diff --base <pre-S1-sha>` after the change.

```sh
scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-20-card-2648-rc-cut-retry-receipts-plan.md --rows CP-n --expected-source-sha "$(git rev-parse HEAD)" --row-timeout 7m --total-timeout 7m --hard-wall-timeout 14m --total-timeout-override-reason "CARD-2648 single row at twice measured project proxy p95"
```

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1-red | `tests/Antiphon.Tests.Checkpoints -> bin-c2648-red/` | cut-receipts-red | `/*/Antiphon.Tests.Checkpoints/ReportWriterTests/*` | V-1, V-2, R-1, R-2 | 8 executed, 2 named failures, 6 passed, 0 skipped | 8 | 7 |
| CP-2 | S1-green | `tests/Antiphon.Tests.Checkpoints -> bin-c2648-green/` | cut-receipts-green | `/*/Antiphon.Tests.Checkpoints/ReportWriterTests/*` | V-1, V-2, R-1, R-2 | 8 executed and passed, 0 failed or skipped | 8 | 7 |
