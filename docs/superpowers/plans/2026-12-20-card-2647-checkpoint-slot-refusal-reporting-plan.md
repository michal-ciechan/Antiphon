# CARD-2647 — Report a failed checkpoint build after a slot grant

A dependent row whose producer was granted a slot and then refused an unreadable source must say
`build-failed`, retain `slot=granted` and `slot-reason=refused: unreadable`, and stay red with
exit 2. Reserve `slot-refused` for a refused lease. This is a diagnostic correction only.

## Ground truth

Checked the full Antiphon card and fetched `origin/master` at
`a23e3a78cd6bb811f6beefdcd0aa8e60b9066821`. The defect is present. Paths below are relative
to `tools/Antiphon.Checkpoints/` unless specified. The Windows evidence is reported by
CARD-2647, CARD-2645 and Investigate task `cf5b74d9` for run `20261220-141729-8842` at
`30fe756015923cd935f474a19a2e76cfd18cff8f`. The investigator's stored report says the
Markdown was left uncommitted. The named remote ref was absent. I used those records
and the code. I could not inspect the original desktop files from this worktree.

| Card premise or inference | What the code and evidence establish |
|---|---|
| Eight rows say `slot-refused`. | Four producers (Messaging, Resilience, Server.Git and Tests.Checkpoints.Contracts) each had `slot=granted`, wait 0, admission exit 2 and `refused: unreadable`. Three logs had MSBuild elapsed times. The eight dependent rows never started. `Execution/RunScheduler.cs:153–189,976–977` copies one failed producer's outcome to each dependent. Only runnable rows acquire their own slot at 760–776. |
| A nonzero admission code means a slot failed. | `RunScheduler.cs:472–486` can fail ledger capture before acquisition. Lines 498–515 record the actual lease. Lines 558–568 can refuse strict admission after grant, before launch. Lines 663–707 can refuse the driver result, the ledger after release or a receipt. All can set the same code. `BuildConfinement.cs:77–89,409–431` retains the refusal line and distinguishes unreadable bytes from a detected change. A grant alone cannot identify the read phase. |
| The broker or Markdown renderer assigns the wrong state. | **Root cause** at `Execution/RunScheduler.cs:157–162` is the catch-all `slot-refused` for admissions left after terminal, source and timeout checks. Lines 163–189 persist that state while formatting a line with the correct slot and reason. `CheckpointApp.cs:948–976` copies state into JSON. `Report/ReportWriter.cs:26–35` emits the line and timing in Markdown without a separate row-state field. |
| Changing only the label preserves all counts. | `CheckpointApp.cs:873–896,963–966` supplies zero counts for two named slot states. Relabeling alone would turn a known zero into null in JSON. Plain compiler failure and admitted timeout have separate semantics. |

## Decisions

- **D-1.** In the failed-producer loop keep the precedence below. Use a small switch on the
  recorded slot outcome for the remaining admissions. `Slots/BuildSlotClient.cs:155–175,264–267,405–406`
  distinguishes timeout and refusal from success and fallback. Matching only `granted` would
  still blame the broker before acquisition. Parsing the English diagnostic or inferring a grant
  from elapsed time would make the result depend on wording or host speed.
- **D-2.** Reuse `build-failed`. The exact diagnostic already travels with the row. This state
  already sets the placeholder build to failed and counts as red in status
  (`RunScheduler.cs:993–1002`, `Program.cs:324–327`). A new state would require more consumers.
  `source_unknown` is a source observation verdict owned by `Evidence/SourceRunGuard.cs:30–44`.
  Ledger refusal does not establish that verdict.
- **D-3.** Keep the nonzero admission code and all existing propagation. Clearing it would lose
  slot, reason and wait. In `CheckpointApp.cs` share one small no-TRX count rule between
  `ToReportRow` and fallback line formatting. Keep the two slot states and include a
  `build-failed` placeholder carrying a non-null `SlotReason`. Only the admission branch copies
  that reason here. Preserve actual TRX counts first and the existing unknown counts for a
  plain failure with no reason, deadlines and missing evidence. No fabricated TRX or schema change.

| First matching condition in the failed-producer loop | Dependent state |
|---|---|
| Existing terminal reason other than `slot-admission-deadline-exceeded` | That reason |
| No admission error | `build-failed` as today |
| Existing `source_changed` or `source_unknown` admission reason | That reason |
| Slot `timeout` or `refused` | `slot-timeout` or `slot-refused` respectively |
| Any other admission failure, including an empty slot before acquisition | `build-failed` with original details |

## One slice S1

1. **S1-red.** Change only `tests/Antiphon.Tests/Checkpoints/CheckpointConfinementLedgerTests.cs`
   and `tests/Antiphon.Tests/Checkpoints/CheckpointWarmBuildTests.cs` as specified below. Commit
   and push the witnesses, run CP-1 and inspect the failures before editing production.
2. **S1-green.** Apply D-1 through D-3 in `tools/Antiphon.Checkpoints/Execution/RunScheduler.cs`
   and `tools/Antiphon.Checkpoints/CheckpointApp.cs`. Commit and push, then run CP-2 on that SHA.
   Keep the same assertions. The scheduler owns the state and the report projects it. No new seam,
   service restart or change to the standalone row path.

## Performance budget

Apply [performance standards](../../testing-and-build.md#performance-standards) and
[R10–R11](../../test-performance-standards.md#r10-cheap-seams). One portable Checkpoints Unit
batch per SHA. `tests/Antiphon.Tests.Checkpoints` links the test sources and references
`Antiphon.Tests.Support.Core` which references the tool. Its direct dependencies are HostCleanup,
Checkpoints.Driver and Checkpoints.GitOperations. No graph change. Other downstream suites and
native contracts stay with rc. The main `Antiphon.Tests.csproj:314–316` excludes these classes.

- Measured proxy from retained Dec 17 and 19 `report.json` files, one observation per run and row.
  Debian 12, 24 cores, one-minute load 8.01–24.50, head mode, analyzers off, same test project,
  granted green rows with verified builds, 1–50 executed, no skips or reruns. Nine samples.
  Producer plus row `executedSeconds` median 82.2 s, nearest-rank p95 123.1 s (90.9 + 32.2 s,
  `20261217-154452-7c79` CP-4, `6ded86365d15d89a7cf3b172682a34204dc497e1`).
  Combined slot waits p95 210 s (`20261217-175542-9f4d` CP-25,
  `96b7701f6e83b45283ebfd9a2dd62067b2aeaff4`). Provisional for these exact methods and Windows.
- Expect about 90 s per row/run before queues, 60 s build, 8 s startup/discovery, 16 s test
  window, 6 s driver/finalization. Per-case planning allowance about 1 s (0.2 setup, 0.6 body,
  0.2 teardown), up to 3 s for warm-cache retries on Windows. No container, readiness, app host,
  database, migration, seed or clone. No new per-test timeout. Retain existing watchdogs.
- Use 4 minutes execution and 11 minutes hard wall per single-row invocation, about twice the
  proxy p95 for execution plus 7 minutes queue headroom. The importer derives 15 minutes
  per row. The runner derives `max(30, 2 × 4 + 10) = 30` minutes for one selected row
  (also 30 for the 8-minute table). The command records why it overrides
  those defaults. Under CARD-2647/CARD-1404 keep both receipts and the next three comparable
  green observations per platform, then recalibrate near twice measured p95. Send any row,
  batch or run expected or observed over 30 minutes to Debug with its evidence.
- Retain TRX, state, reports and logs in ignored `.antiphon/checkpoints/<run-id>/` and give
  `ANTIPHON_TEST_TIMING_ROOT` a fresh ignored directory per run. Join by run, SHA, OS, host/load,
  group and method/variant. Separate slot waits, build, process, fixture, local file I/O, body,
  cleanup and wall time. Use existing cancellation and fixture bounds. Record missing spans as
  unknown and unattributed time separately.

## Verification design

### Inspection

Read the scheduler and reporting paths above, `Report/ReportValidator.cs:37–75`,
`CheckpointConfinementLedgerTests.cs:461–483,531–559,578–600,618–626,653–706` (V-1/V-2),
`CheckpointWarmBuildTests.cs:286–404,708–759,764–787,837–868,968–1016` (V-3/R-1),
`CheckpointSlotExecutorTests.cs:185–276` and `CheckpointAdmissionContractTests.cs:17–135`
(broker and timeout comparisons). The old unreadable test accepts any non-green row.
The warm fixture explicitly expects two incorrect states at lines 712–713.

### Delivery inventory

No new or changed async delivery. Exercise the existing scheduler through `CheckpointApp.ExecuteAsync`
and read the completed run's files by run ID, build ID and each dependent ID. The slot client,
driver and source observation are fixtures. Ledger decisions, serialization and report validation
are real. The outer checkpoint's TRX is distinct from the deliberately absent inner TRX.

### Proves it works now

- **V-1.** Strengthen `CheckpointConfinementLedgerTests.scheduler_reports_an_unreadable_ledger_entry_as_unreadable`.
  Keep `BeginRepo`, `LedgerDriver` and `StalledStamp` on `node_modules/pkg/f0005.js`. The build
  callback enables the stalled stamp so verification after release sees it. Let `RunScheduledAsync`
  optionally add a second distinct row using `bin-c1241` for this case. Count one grant, release,
  and ledger-backed build. Expose the fake driver's `Count(CheckpointFixtures.IsRun)` through
  `LedgerDriver` and require zero. Keep the exact UNREADABLE path and absence of
  TAMPERED in the log. Assert both IDs in state and report against the oracle below.
- **V-2.** Add `CheckpointConfinementLedgerTests.C2647_unreadable_before_launch_reports_failed_build`
  with two argument cases using the same helper and one dependent. In `admission`, turn on the
  stalled stamp in the grant callback and use `admissionHash: "strict"` so the real admission
  reads the file even when its stat matches. In `capture`, start with that stamp enabled so the
  first stalled read ends capture (`BuildConfinement.cs:138–145,458–461`). Prove one grant and
  release versus no acquisition respectively, one capture outside the lease and no build or
  test calls in either case. Keep other fixture users unchanged.
- **V-3.** In `CheckpointWarmBuildTests.unlaunched_build_preserves_partition` assert the dependent
  state for the granted `output-exists`, `ledger-refused` and `graph-refused` cases is
  `build-failed`. In `unqualified_build_keeps_invalid_seal` change only the two wrong state
  expectations (`post-build-ledger`, `receipt-refused`) to `build-failed`. Keep cause-specific
  checks, driver counts, seal, reopening and retry assertions intact.

**V-1/V-2 oracle.** Use the existing strict ledger path (missing source mode defaults to strict,
`Evidence/SourceSnapshot.cs:30–34`). Supply `ControlledTimeProvider` to `Runtime.TimeProvider`
for the unreadable cases so the grant has a deterministic zero wait.
Check reachability before the decisive state assertion. In `state.json` require producer
`failed`, `admissionExitCode=2` and `slotReason="refused: unreadable"`. Assert every dependent
is **`build-failed`** in both `state.json` and `report.json`, exit 2, same reason and wait,
zero executed and wall seconds. Granted cases retain `granted` on producer and rows. Capture
has an empty slot in state and a null row slot in JSON. Require the four JSON test counts
to be zero and no row TRX. For each granted row check its own Markdown CHECKPOINT line for
`build=failed`, zero counts, `trx=n/a`, `slot=granted waited=0s` and the exact refusal reason.
Require exit 2 from the run, verdict RED, unknown build provenance and
`ReportValidator.Validate(report, Sha) == "report_failed"`.

### Guards the regression

- **R-1.** In the same warm pre-launch method pin the scripted lease rejection to
  `slot-refused`, exit 2, and the controlled admission deadline to `slot-timeout`, exit 4 with
  `slot-admission-deadline-exceeded`. Keep canceled wait, ended owner and source-refusal outcomes.
  In the post-launch method keep ordinary failure, build deadline and source drift at
  `build-failed`/2, `build-deadline-exceeded`/5 and `source_changed`/2.
- **R-2.** V-1/V-2 pin refusal, no dependent launch, counts, wait and evidence ineligibility.
  CP-1 must fail at the exact state comparison with actual `slot-refused` for the three
  unreadable cases and the five V-3 cases. The other eight results must pass. A build,
  setup, missing-file, discovery, timeout, skipped or unrelated failure gives no red credit.

### Guard inventory

| Guard | Protected behavior | Control |
|---|---|---|
| G-1 | D-1 non-broker failures reach every dependent as build failures | PC-1 |
| G-2 | D-1 retains distinct broker refusal and timeout states | PC-2 |
| G-3 | D-3 preserves known zero counters with no TRX | PC-3 |
| G-4 | D-3 preserves exit 2 on an unqualified producer's dependents | PC-4 |

### Positive controls

All four pending for post-land SourceLanding Mutation. Bind the edits to the landed code.
Run each compiling change red, restore, run green using only `/*/*/Class/ExactMethod` from
the named witness. No Code or Review mutations. Never change strict proof.

| PC | Diagnostic defect | Exact witness and expected red |
|---|---|---|
| PC-1 | Return `slot-refused` for the admission switch's default | V-1 method, actual dependent state `slot-refused` |
| PC-2 | Route both broker cases to `build-failed` | `CheckpointWarmBuildTests.unlaunched_build_preserves_partition`, both named R-1 broker state checks fail |
| PC-3 | Omit the `build-failed` case from the zero-count rule | V-1 method, JSON `Executed` is null instead of 0 |
| PC-4 | For granted invalid admissions change only `receipt.ExitCode` to 4 after creating the placeholder | V-2 method, `admission` report row exit is 4 instead of 2 |

### Out of scope

No changes to strict capture, admission, hashing, source eligibility, sealing, validation,
retry policy, lease handling, budgets or Windows rc execution. CARD-2645 owns scan cost.
Do not infer a file change or promise to fix the read failures. Under [CARD-2590](../../project-context.md#threat-model-operator-decision-2026-11-29)
outside writers to owned paths are unsupported. Add no rechecks. Signed-in read isolation
findings are notes.

### Existing tests affected

Only the two direct classes above change. No migrations, public DTOs/routes, operation
labels, remote script functions or statement budgets. The four-path
[CARD-1782 lookup](../../testing-and-build.md#impacted-classes-card-1782) returned 25 classes
across nine kinds, including `CheckpointReceiptSafetyTests`, `CheckpointTerminalReceiptTests`
and `HostCleanupCheckpointReceiptTests` on the `checkpoint-tool` row of
[the table](../../../tests/impacted-classes.json). Leave wider process, platform and fixture
contracts to rc per [standing rule 8](../../orchestration-loop.md#standing-operating-rules-operator-2026-10-22-card-1469).

### Cost

Two builds, each shared by four methods in one test host. Separate commits require fresh
outputs. No duplicated project build within either SHA. Ordinary floor **8 minutes**,
expected about 3 minutes plus admission for both rows. Four pending controls × two phases
× 4 minutes = **32 minutes** across eight independent method runs. Guards 4, mapped 4,
missing 0, duplicate maps 0.

R11 estimates for Linux and Windows are zero setup/body/teardown children per ledger case.
Reuse the small existing 32-file fixture and simulate one failed read without waiting.
Warm cases use libgit2, scripted graph, driver and fake clock, with zero new processes.
Budget the existing whole-class allowance of four Git calls across that selection if fallback
is used (up to 12 Windows starts at 0.6 s each). Keep the existing `CheckpointGitSpawnLimit`
width two for warm cases and separate temporary roots, cache seals and clocks. No new
polls, CLI contract or repeated scans. A second dependent shares the producer and its result.

### Checkpoints

Closed portable **Any** lane for both rows. Checked `GET /api/runner-defaults` and
`GET /api/session-runners`. The Windows
incident exercises common code with no OS branch change. Leave placement unpinned. Run
CP-1 on pushed S1-red and CP-2 on pushed S1-green, substituting its ID for `CP-n`.
The four method prefixes select 1 + 2 + 8 + 5 results. At base only the three existing
methods and two exact classes match their prefixes. The new prefix is unused.

```sh
scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-20-card-2647-checkpoint-slot-refusal-reporting-plan.md --rows CP-n --expected-source-sha "$(git rev-parse HEAD)" --row-timeout 4m --total-timeout 4m --hard-wall-timeout 11m --total-timeout-override-reason "CARD-2647 one row at twice comparable p95" --max-wait 570s
```

Use default head mode for the outer run. On exit 75 continue `scripts/antiphon checkpoints wait --run <id> --expected-source-sha <same-full-SHA>` to terminal. Outer exit 4 means unrun.
Verify exact executed identities and counts in each fresh TRX. Retain unedited CHECKPOINT
lines with actual SHA, slot, wait and verified clean build provenance in the task report.
Keep generated evidence ignored. Run `scripts/antiphon evidence-diff --base <full-Code-base>`.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1-red | `tests/Antiphon.Tests.Checkpoints -> bin-c2647-red/` | producer-red | `/*/Antiphon.Tests.Checkpoints/(CheckpointConfinementLedgerTests*)\|(CheckpointWarmBuildTests*)/(scheduler_reports_an_unreadable_ledger_entry_as_unreadable*)\|(C2647_unreadable_before_launch_reports_failed_build*)\|(unlaunched_build_preserves_partition*)\|(unqualified_build_keeps_invalid_seal*)` | V-1, V-2, V-3, R-1, R-2 | 8 named state failures, 8 passed, 0 skipped | 16 | 4 |
| CP-2 | S1-green | `tests/Antiphon.Tests.Checkpoints -> bin-c2647-green/` | producer-green | `/*/Antiphon.Tests.Checkpoints/(CheckpointConfinementLedgerTests*)\|(CheckpointWarmBuildTests*)/(scheduler_reports_an_unreadable_ledger_entry_as_unreadable*)\|(C2647_unreadable_before_launch_reports_failed_build*)\|(unlaunched_build_preserves_partition*)\|(unqualified_build_keeps_invalid_seal*)` | V-1, V-2, V-3, R-1, R-2 | 16 passed, 0 failed, 0 skipped | 16 | 4 |
