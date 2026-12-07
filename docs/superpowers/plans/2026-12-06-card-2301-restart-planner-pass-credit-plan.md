# CARD-2301 · Fail closed when restart pass evidence is stale

## Problem and evidence

Base `b09cefd43ffaed55325d73d0939612022d99884c`. Investigate `5e35e87c` recorded the mixed evidence in commit `4fc7337904b97b3a76568bf50dd828be6bdd60c7` on `feat/card-task-5e35e87c`. The stopped-run plan pins `antiphon/g-one` to `cd46a99ef55361b3300c7d8ad4fd62f0342e483f`. The root TRX reports `Fixture.ReaderTests.Read` passed at `00:42:39.472Z`. The same test ID fails five minutes later in `.watch-qual-verdicts/9b71223166e443f29ab85bfd8e54b7b0/antiphon-g-one.trx`. With complete empty impact and no prior carry, the planner printed `failed=0 unrun=0 impacted-passed=0 skipped-passed=1 carried=0` and scheduled zero chunks. The record establishes the defect in the planner's acceptance of retained evidence. The rc23 input and attribution remain unverified.

One medium slice (M). The timestamp comparison is small. Binding pass credit to the run pin and test identities across both planner inputs, while preserving legitimate inherited carry, needs a separate TestDesign handoff. A false rerun costs minutes per chunk and can accumulate across unproven historical evidence. A false pass can cost a release by hiding a failure from its Impact restart. That is a release-integrity blocker.

## Ground truth

| Card premise | What the base code does | Plan consequence |
|---|---|---|
| The latest result should supply restart evidence. | The exporter link-checks the tree, then `ChunkRow` reads just the root `<suite>-<chunk>.trx`. The root-only orphan scan serves a separate membership fallback. The create-only root projection described in the investigation came from a topic commit. Current master gives the test host a root output path directly. | Compare candidate paths using recorded result times. Preserve the orphan scan's bounded membership recovery. [StoppedSeedFiles.cs](../../../scripts/lib/Antiphon.Nightly/StoppedSeedFiles.cs#L371) · [NightlyChunkRunner.cs](../../../scripts/lib/Antiphon.Nightly/NightlyChunkRunner.cs#L474) |
| Pinning a stopped run proves the SHA of every result under it. | Owner, summary and plan establish the stopped run's pin. `--seed` validates the envelope's content hash and source SHA. A TRX contains test IDs, definitions, results and times. Neither the basename nor that envelope associates historical TRX bytes with a run attempt. The executed projection records run/attempt/suite/chunk, relative TRX path and digest. | Require an execution record tied to the validated plan for fresh pass credit. An unbound result can withhold credit. [StoppedSeedFiles.cs](../../../scripts/lib/Antiphon.Nightly/StoppedSeedFiles.cs#L83) · [TestPhaseManifests.cs](../../../scripts/lib/Antiphon.Nightly/TestPhaseManifests.cs#L490) · [TestPhaseJournal.cs](../../../scripts/lib/Antiphon.Nightly/TestPhaseJournal.cs#L414) |
| A closed TRX with no failure proves all planned tests passed. | `completed` admits terminal skips and checks a row-count floor. The plan records discovery UIDs. MTP TRX IDs can differ, including for cases with the same class and method. The Incremental receipt already supports a digest-bound diagnostic UID mapping. | Use exact planned membership and all-Passed outcomes for restart credit. Keep the meaning of `completed` for stopped-history ordering. [StoppedSeedFiles.cs](../../../scripts/lib/Antiphon.Nightly/StoppedSeedFiles.cs#L519) · [TestPhaseManifests.cs](../../../scripts/lib/Antiphon.Nightly/TestPhaseManifests.cs#L301) · [RcChunkReceipt.cs](../../../scripts/lib/Antiphon.Nightly/RcChunkReceipt.cs#L279) |
| A chunk absent from the recut can inherit a proven older pass. | `Classify` takes failure rows first, trusts `completed` for new credit, and then tries `CarryMatch` on any incomplete row, including a started chunk. `ReadCarry` binds the carry file to `oldSha`, while each row retains its own `passedSha`. Impact subtracts runnable classes from skipped classes. | Preserve inheritance on a chunk with no observed execution. Use an explicit rerun row when evidence exists and is inconclusive, so inheritance and class-based matching cannot hide it. [QualificationRestart.cs](../../../scripts/lib/Antiphon.Nightly/QualificationRestart.cs#L114) · [RcImpactSelection.cs](../../../scripts/lib/Antiphon.Nightly/RcImpactSelection.cs#L237) |
| A result counter is needed for ambiguous evidence. | `QualificationRestart.Write` emits the same COUNTS line on stdout and in `restart-summary.txt`. The focused tests assert those counters. No tracked parser of that line or tracked `restart-watch.json` writer or field declaration was found. | Reuse `unrun` for ambiguity and `failed` for the latest identifiable failure. Keep the line's fields and order so out-of-tree consumers can continue reading it. [QualificationRestart.cs](../../../scripts/lib/Antiphon.Nightly/QualificationRestart.cs#L215) · [QualificationRestartTests.cs](../../../tests/Antiphon.Tests.Scripts/Scripts/QualificationRestartTests.cs#L26) |

The watcher search covered `watch-qual` (`WatchQual.cs`, immediate TRX paths and supervisor heartbeat), `watch-master` (`WatchMaster.cs`, Git refs), `watch-tasks` (`WatchTasks.cs`, task status), and the supervisor/observer (`QualificationSupervisor.cs`, run state and physical TRX counts). The watcher's seen-path state and supervisor's progress fields are independent of planner COUNTS. The other tracked writer of a file named `restart-summary.txt` is the unrelated Docker-in-Docker harness. The rc skill documents the watcher inputs, and the restart runbook documents the planner's COUNTS output. [RC qualification skill](../../../.claude/skills/antiphon-rc-qualification/SKILL.md#numbered-operating-procedure) · [Restart planner contract](../../testing-and-build.md#restart-planner-continuous-rc-run)

## Decisions

- **D-1. Resolve evidence in the stopped-seed exporter.** Put path discovery, time comparison and credit proof beside `SeedExport.ChunkRow` in `StoppedSeedFiles.cs`. Export the selected failure rows and one optional, content-hashed chunk field, `restartEvidence`, with values `passed`, `unobserved` or `unverified`. Keep `completed`, `started` and `lastRunAtUtc` as observation fields for failed-first history. In `QualificationRestart.Classify`, consume the exported decision after checking failures. Treat an absent or unknown value as `unverified`. This makes a newly exported seed and direct directory input agree and allows old seeds to load for ordering while withholding restart credit until re-export. Parsing TRX in the planner would duplicate the exporter and leave `--seed` without the source files it needs.
- **D-2. Order candidate attempts by explicit UTC TRX times.** Index the existing link-checked evidence walk once by planned result leaf. Admit the exact root `<suite>-<chunk>.trx` and the exact leaf at `.watch-qual-verdicts/<32-hex launch nonce>/<suite>-<chunk>.trx`; the nested name identifies a candidate result, with provenance checked separately. An unexpected location for that exact leaf or a relevant path recorded in the executed projection that cannot be matched is ambiguity for that chunk. Unrelated leaves do not supply result candidates. Require parseable `Times.start` and `Times.finish` with an explicit offset, normalized to UTC, and `start <= finish`. The later attempt must start after the preceding finish and finish later. Ties, overlap, missing or malformed times, open or unreadable TRX, or a newer launch in chunk timing without a corresponding terminal result withhold credit. Use the existing sidecar as launch evidence, including any explicit identity and path it supplies. Bypass neither links nor input digest checks, and invalidate credit if a deciding input changes during export. File mtime, enumeration order and root preference cannot resolve a tie. Use only the winner's failures. The retained root-pass/nested-fail fixture needs no positive receipt to count its later identifiable failure under `failed`. An unbound positive cannot overrule a failure to earn credit.
- **D-3. Prove a fresh pass at the stopped pin.** Require the latest eligible TRX to match the exact relative path and digest in the existing executed evidence for the same run, attempt, suite and chunk, cross-checked against the validated plan and its source SHA. Use the retained `groups-executed.json` projection in the bound run/timing root and its existing publication checks when present. An explicit foreign SHA, conflicting ownership, a missing or stale projection, a missing expected path or digest disagreement yields `unverified`. Match the nonempty planned UID roster one for one and require every case's outcome to be `Passed` in a closed terminal report. Reuse the existing TRX identities when IDs match directly. For MTP-assigned IDs, use the existing digest-bound execution diagnostic mapping where supplied by a receipt, including its TRX cross-check. A count, simple class name, method name or executed-projection pass flag cannot substitute for the UID proof. The executed projection is published before the native verdict and its pass flags alone are insufficient. Historical and ordinary Full/Impact evidence can lack the digest-bound UID mapping. Those chunks rerun if their raw IDs cannot independently prove membership. A producer upgrade is a separate change. [NightlyChunkRunner.cs](../../../scripts/lib/Antiphon.Nightly/NightlyChunkRunner.cs#L597) · [RcChunkReceipt.cs](../../../scripts/lib/Antiphon.Nightly/RcChunkReceipt.cs#L279)
- **D-4. Preserve inherited pass semantics.** For `unobserved` only, keep the existing `--carry` pin check, suite/class coverage, ID preference and Impact decision. Preserve the original `passedSha` on an unimpacted inherited entry and the existing `carried` count. A verified fresh pass still receives `oldSha` before Impact and the output carry file still binds to `newSha`. A started chunk with conflicting, incomplete, foreign or otherwise unproven evidence goes to `unrun` unless an identifiable latest failure already put it in `failed`. This closes the incomplete-row fallthrough while preserving the documented inheritance of skipped work. Keep the five COUNTS fields and the existing failed/unrun/impacted ordering. Continuing Impact qualification uses the restart carry contract. Release admission and tag backing are independently governed. [Restart planner contract](../../testing-and-build.md#restart-planner-continuous-rc-run) · [Release gates](../../release-gates.md#tag-and-promotion-backing-card-1820-s5-decision-d-5) · [RC qualification skill](../../../.claude/skills/antiphon-rc-qualification/SKILL.md)
- **D-5. Apply the new rule at plan time.** Restart designation **NONE**. The planner runs when an operator prepares a recut from stopped evidence. An in-flight qualification keeps its current selection. Re-export a legacy seed from the stopped logs if they are retained, and regenerate any pre-fix restart plan before using that plan for a new launch. Keep duration estimates separate from credit. The existing duration fallback can remain approximate.

## Implementation slice

| Slice | Files | Test first |
|---|---|---|
| S1 red | [QualificationRestartTests.cs](../../../tests/Antiphon.Tests.Scripts/Scripts/QualificationRestartTests.cs). Recreate the retained mixed fixture in the existing temporary test world. | Commit and push the exact V-1 witness. It must reach a successful planner exit and fail because the chunk is skipped. |
| S1 green | [StoppedSeedFiles.cs](../../../scripts/lib/Antiphon.Nightly/StoppedSeedFiles.cs) owns result resolution and writes the proof. [QualificationRestart.cs](../../../scripts/lib/Antiphon.Nightly/QualificationRestart.cs) consumes it. Extend [QualificationRestartTests.cs](../../../tests/Antiphon.Tests.Scripts/Scripts/QualificationRestartTests.cs) and document proof, rerun and legacy seed behavior in the [restart runbook](../../testing-and-build.md#restart-planner-continuous-rc-run). | Add the four new direct methods besides V-1. Extend the existing chained-carry method. Adapt the positive fixture inputs to carry production-shaped executed evidence. Keep one narrow green checkpoint for this class. |

### Existing tests affected

The seven existing methods in `QualificationRestartTests` run with the five new methods. `RcStoppedRunSeedTests` covers the existing completed/skipped distinction, torn and changed inputs, and failed-first ordering. `NightlyCoreGoldenTests` covers historical fixtures. Keep those contracts and their rc coverage. The CARD-1782 [impacted-classes table](../../../tests/impacted-classes.json#L660) matches the source via `nightly-live-lane`, which names `LiveLaneRunnerTests` and `NightlyCoreGoldenTests`. Those are wider rc coverage under the 2026-11-30 scope. No migration, public DTO or route, operation label, remote script function or statement budget changes. The optional seed field is internal to the planner/exporter interchange.

## Performance budget

Apply the [performance standards](../../testing-and-build.md#performance-standards). The exact selection is the Integration class `Antiphon.Tests.Scripts.QualificationRestartTests` in the scripts batch. The project references the Nightly library directly and reaches the exporter and planner in process. Both are compiled by the checkpoint's project build. The wider project graph, native Windows qualification and downstream coverage belong to the rc gate.

Use one build and one test host per invocation. The new methods reuse the planner's existing injected `NightlyGit` seam for ref resolution and ancestry, with private temporary log and output roots per case. Existing ancestry tests keep real Git in their private repositories. The current class starts at most 128 Git children across its seven methods (14 per repository setup and up to 30 for planner resolution). Target zero additional child starts. Apply the repository's git-only limiter to this class and retain its history-static serialization. There is no AppHost, runner, database, migration, container, snapshot or network fixture. Timestamp differences come from recorded fixture data and add no wait.

| Phase | Provisional budget and measurement |
|---|---|
| Admission and build-slot wait | Keep separate from execution. Use the supported bounded slot wait and capture the broker wait and outcome. Exit 4 leaves the row unrun. |
| Cold restore/build and checkpoint setup | Allow about 7 minutes within CP-1 pending a directly comparable run. Preserve build wall time and separate restore and source/output verification when available. |
| Host startup, cases and teardown | Allow up to 60 seconds in aggregate. Target less than 5 seconds per existing case and less than 1 second per new case. Record host startup/teardown, per-test TRX durations, local file preparation/read/cleanup and Git setup/queries separately. Unknown spans stay unknown and unattributed time is remainder. |
| Batch and task verification | One exact red method plus one class checkpoint. CP-1 allows 8 minutes including cold build, with a provisional 16-minute row deadline via `--row-timeout 16` and the tool's derived total deadline. The red build uses native incremental output through the build-slot gate. Keep tool bootstrap and admission wait in separate totals. Expected execution and builds are under 30 minutes. |

There is no same-class p95 sample in the supplied record. These values are planning estimates. Under CARD-1404, retain the scheduled red and green timings and up to five comparable routine observations from subsequent rc runs for the same exact roster. Record source SHA, runner platform/load, exact filter and membership, build/slot state and phase timings in ignored checkpoint reports/TRX and the task report. TestDesign should use comparable retained timings if available and set execution deadlines near 2x measured p95. Keep the 16-minute row allowance provisional until those measurements exist. This slice introduces no per-test timeout. If a selection exceeds 30 minutes, send its phase timings to Debug under the performance standard.

## Verification design

This is the draft roster for a separate TestDesign stage. Confirm the checkpoint estimate and bind the exact production evidence fields before Code. Verification uses one red and one class green under the standing test policy.

### Inspection

- Use the retained mixed fixture from Investigate `5e35e87c` and the reconstruction in commit `80dcd9e6a1247d0f1120d0973a00e4abf4bb21d1`. Copy its input shape into the test builder. Keep its two finish times five minutes apart. Source fixtures remain generated inside the test.
- Inspect retained planned/executed evidence from a normal qualification if available. Confirm where the exact TRX path, digest and plan/attempt bind, whether planned UIDs match raw TRX IDs, and which retained receipts have a digest-bound diagnostic. Record the expected scope of extra reruns on older evidence. Use existing retained evidence for this inspection.
- Confirm each candidate and proof file is read through the exporter's link and stability checks. Check that the planner's only current-pin pass path consumes the export decision, and that only the unobserved state can reach inherited carry. For competing results compare full TRX class and method identities and case IDs with the expected roster. Use simple class names only for the existing carry and Impact lookup.

### Witnesses and regression guards

| ID | Method in `QualificationRestartTests` | Expected result |
|---|---|---|
| V-1 / R-1 | `C2301_Later_nested_failure_overrides_stale_root_pass` | With empty complete impact and no carry, both the stopped-directory path and a replay of the exported seed succeed. `antiphon/g-one` is runnable with reason `failed`, the latest failure names `Read`, and that identity is absent from skip and carry. COUNTS has `failed>=1` and zero skipped or carried passes. Baseline red must fail at the runnable/failed assertion, with no build, parsing or fixture failure. |
| V-2 / R-2 | `C2301_Foreign_execution_cannot_earn_current_pin_credit` | Copy a valid passing TRX and its executed record from a separately pinned fixture into the current run evidence. Keep the current plan/owner intact. The current recut selects it as `unrun` with no skip or carry entry. A positive fresh pass arm uses a matching run/attempt and digest. |
| R-3 | `C2301_Ambiguous_or_missing_terminal_evidence_runs_despite_prior_carry` | In separate fixture roots exercise tied times, unparseable times, an unexpected path, and a newer start with no terminal TRX. Give each a valid matching older carry. Each arm succeeds with `why=unrun`, increments `unrun`, and emits no skip or carry for that chunk. Include an older valid `--seed` whose `completed=true` lacks the proof field. |
| R-4 | `C2301_Pass_credit_requires_exact_passing_cases` | With matching path/digest and equal row count, a different test ID in the same class is unrun. An explicit skipped case also earns zero pass credit. Exercises exact membership and actual Passed state through the planner output. |
| V-3 / R-5 | `C2301_Later_bound_pass_supersedes_an_earlier_failure` | With strictly ordered times, a matching latest path and digest at the current stopped pin, and an exact all-passing roster, an empty complete impact produces one skip at `oldSha`, matching carry output and zero failure rows for that identity. |
| V-4 / R-6 | `C6EA_A_chained_restart_keeps_previously_passed_unimpacted_chunks_excluded` | Keep the existing chained fixture's omitted chunk at its original `passedSha`, with `carried=1`. A later impact hit makes that chunk runnable. Keep the other freshly proven chunks at the current stopped pin and exercise the same inherited result through the exported seed. |

**Positive controls.** PC inventory is empty under the dispatch's 2026-11-30 testing policy. V-1 supplies the committed red-before/green-after proof with original production source on the red run.

### Cost and scope

Use the portable scripts Integration lane. Both placement GETs succeeded and the effective default is an eligible Linux runner. Let dispatch resolve the host through live defaults. Omit `--runner` and `--platform` for this OS-independent slice. The ordinary green floor is one 8-minute estimated row. The exact red method filter is `/*/Antiphon.Tests.Scripts/QualificationRestartTests/C2301_Later_nested_failure_overrides_stale_root_pass`. Capture the expected failure through the build-slot gate at the committed red SHA. Run CP-1 through the checkpoint tool at committed green HEAD using `--expected-source-sha` and wait for the final result. Check the fresh TRX for the actual method roster. Broad rc reruns, live restart, watcher rewrites, new evidence producer formats and tag/promotion changes are outside this slice.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests.Scripts -> bin-c2301-r3-checked/` | scripts-restart-planner | `/*/Antiphon.Tests.Scripts/QualificationRestartTests/*` | V-1 through V-13, R-1 through R-15 | 25 passed, 0 failed/skipped | 25 | 8 |
| CP-2 | S1 | `tests/Antiphon.Tests -> bin-c2301-r3-checked-integration/` | restart-history | `/*/Antiphon.Tests.Scripts/(RcStoppedRunSeedTests*)\|(NightlyCoreGoldenTests*)\|(LiveLaneRunnerTests*)/*` | Stopped history, golden fixtures, live-lane contract | 68 passed, 0 failed/skipped | 68 | 8 |
| CP-3 | S1 | CP-2 | terminal-publication | `/*/Antiphon.Tests.Scripts.Nightly/NightlyChunkRunnerTests/(A_native_chunk_launches_its_host_under_owned_custody_and_records_a_complete_row*)\|(An_unjoined_owned_child_ends_the_chunk_after_its_observation*)\|(Group4CompletedHang*)` | Runner journal terminal verdict publication | 3 passed, 0 failed/skipped | 3 | 1 |

The Round 3 rows supersede the Round 2 checkpoint manifest. CP-2 builds once and CP-3 reuses its source-verified output. The first red row runs the seven seal cases under `C2301_Round3_*` against the committed pre-fix implementation with the directory-visit observation seam. The custody-only red row runs the two cases of `C2301_Round3_Process_observation_alone_blocks_inherited_credit` at the committed test-only tip. Total estimated ordinary time is 17 minutes with a separate slot wait. The selections are bounded to four named classes and three exact custody cases, including the `nightly-live-lane` impact row.

### Round 3 verification

| ID | Oracle |
|---|---|
| V-9 / R-11 | `C2301_Round3_Publication_after_final_directory_visit_refuses_the_export` publishes a closed failed TRX after the last enumeration of its directory. The planner refuses without a seed or selection. A fresh direct plan and replay schedule the chunk. |
| V-10 / R-12 | `C2301_Round3_Publication_after_seed_creation_vetoes_replay` first proves the fresh skip. It adds a failed TRX after seed creation and requires replay to rerun the affected chunk. An unaffected second pass retains its own skip. |
| V-11 / R-13 | `C2301_Round3_Unproven_quiescence_withholds_all_fresh_credit` independently leaves a real run lock held, records the current test host as the live launch driver, makes the projection recent, or leaves both terminal-state records in the tests phase. Direct planning and replay owe the chunk, with the reason recorded in the seed. |
| V-12 / R-14 | `C2301_Round3_Quiescent_inventory_seals_and_replays_the_pass` requires a sealed generation with an inventory digest, the exact pass pin, and matching direct and replay COUNTS. V-2 covers raw IDs and V-5 covers the diagnostic identity path. V-4 retains inherited carry. |
| V-13 / R-15 | `C2301_Round3_Process_observation_alone_blocks_inherited_credit` publishes either the active marker or the child custody record through its production writer. There is no TRX, timing record, receipt or journal row for either recut chunk. With matching older carry, the observed chunk runs as unrun in direct planning and replay. The genuinely unobserved chunk retains its original pass SHA. |

For this round, a fresh terminal PASS earns credit only when the originating process scope and boot match, the supervisor has joined the launch driver, the same run and pin have terminal state, the run lock is absent, the supervisor and recorded children are gone, and native owner evidence accounts for each journaled terminal chunk. The exporter's clock, read after inventory, must be at least 30 seconds past the newest evidence write. A supervised inventory mismatch refuses publication. An ordering-only export with older evidence retains its history and withholds fresh credit. Replay rechecks the source inventory and drops credit for changed chunks, or all chunks when a shared proof changes or the inventory is unavailable.

For Mutation, PC-30 now requires an inventory refusal before retrying the changed proof. The remaining PC-1 through PC-31 variants retain their recorded intake or carry targets. Round 3 ordinary witnesses and receipts do not discharge any PC.

### Round 2 verification

| ID | Round 2 oracle |
|---|---|
| V-5 / R-7 | `C2301_Round2_Completed_but_hung_vetoes_both_case_identity_paths` requires an unrun row and empty skip/carry for the raw-ID and diagnostic cases, with independent journal, timing and sealed-receipt veto arms. |
| V-6 / R-8 | `C2301_Round2_Journal_tail_prevents_inheriting_an_older_pass` restores the real projection and state files from before the second append. Direct planning and seed replay both mark the executed chunk unrun even with valid older carry. |
| V-7 / R-9 | `C2301_Round2_A_failed_retry_cannot_be_ordered_before_pass_by_its_clock` schedules the chunk despite the failed retry's earlier UTC timestamp. V-3 proves the distinct case where a higher attempt of the same run can supersede a bound older failure. |
| V-8 / R-10 | `C2301_Round2_A_new_candidate_during_export_vetoes_seed_and_replay` puts a nested failed TRX on disk after the exporter has enumerated candidates. Round 3 requires the first export to refuse before publication, then a fresh direct plan and standalone replay schedule the chunk. |

For Round 2, restart credit comes only from a bound terminal PASS in the runner journal. The timestamp precedence in the original D-2 and R-5 design describes the first-round implementation and historical evidence. The affected integration classes and the runner producer witnesses are bounded by CP-2 and CP-3. All PC-1 through PC-31 bindings remain pending for SourceLanding Mutation, including discovery of controls superseded by the terminal rule.

## TestDesign verification binding

The TestDesign binding below completes the draft witnesses and replaces its empty positive-control inventory. The existing CP-1 table is the only ordinary Code checkpoint. Keep its exact class filter and minimum of 12. The output row uses `--row-timeout 16m` with the direct row driver. A bare numeric duration on that driver means seconds.

### Inspection

| Read | Boundary and evidence |
|---|---|
| `QualificationRestart.Run`, `Classify`, `CarryMatch`, `Write`, `RcImpactSelection.SelectChunks` and the complete `QualificationRestartTests` class | Stopped-directory export and standalone seed replay share one classification path. Use the emitted run, skip, carry and COUNTS artifacts for V-1 through V-4 and R-1 through R-6. Existing tests exercise the Impact consumer's class remapping and prior-failure precedence. |
| `StoppedSeedFiles.SeedExport.Run`, `ChunkRow`, `ReadInput`, `ReadContent` and the `SeedWorld` fixture with `RcStoppedRunSeedTests.ChunkUnfinishedTolerance`, `SkipRowsCountAsCompleted` and `LinkCacheRefusesReplacement` | Run/plan pin, recursive link checks, per-input hashes, chunk-scoped drift and hashed seed payload for R-1 through R-4. The old exporter keys the planned result by `suite/chunk` and reads only its root TRX, and deduplicates failures by suite, chunk, class and method. Failure reporting is separate from per-case pass proof. |
| `TestPhaseManifests.FreshChunk`, `TestPhaseJournal.ExecutedChunk`, `ProjectedDocument`, `WriteGenerationMetadata`, `PublicationQuality`, `TestPhasePublication.Open`, `TestPhaseManifests.WriteExecuted` and `CompleteProjection` | The retained producer-shaped Full projection has `runId`, `attempt`, `suite` and rows with `chunk`, relative forward-slash `trx`, `trxDigest` and result IDs. The SHA is `source` in the bound generation metadata, referenced by the current pointer's `metadataDigest`. The validated planned file carries `sourceDigest`, run/attempt/suite and `plannedTestIds`. Compare the generation source with the plan pin when present. The flat projection carries no SHA. V-2 and R-2 use the real in-process publisher and check publication quality before running the planner. |
| The retained mixed fixture, the retained Full-shaped projection and Incremental receipt in the CARD-2301 review evidence, `NightlyChunkRunner` and `RcChunkReceipt.ReadObservedTrx` | The mixed TRXs have explicit start/finish and `UnitTestResult.testId` joined to `UnitTest@id` and its TestMethod class/name. The retained positive TRXs use the same IDs as their synthetic planned roster. Native MTP IDs can differ. The checked retained Incremental row has a TRX digest but no execution-diagnostic fields. Receipt v2 can supply `executionDiagnostic` and `executionDiagnosticDigest`, and `ReadObservedTrx` checks both byte digests and the passing class/method multiset before using diagnostic UIDs. Bind that optional branch to actual on-disk receipt intake after Code. Older executions with neither exact raw UIDs nor the digest-bound mapping rerun. No production frequency is inferred from synthetic samples. |

Current-master comparison covered `StoppedSeedFiles.cs`, `QualificationRestart.cs` and the original `QualificationRestartTests.cs`. Their base bodies match the Plan pin. The test branch uses its assigned master ancestor and has test and design changes only.

### Delivery inventory

No new or changed asynchronous delivery path. The test fixture creates on-disk evidence with the synchronous executed-manifest publisher. The exporter persists a hashed stopped-run seed, the synchronous planner reads it and writes selection, skip and carry keyed by suite/chunk and source pin, and the existing Impact test reads the selection in process. Standalone replay reopens the durable seed after the initial planner call. These checks observe the recipient's classification artifacts and the existing Impact test observes retained chunks. They require no transport substitute, real queue or UserPrompt transcript. Git ref resolution and ancestry are the only substituted dependency in the new methods.

### Proves it works now

All methods in this section and the following two tables belong to `Antiphon.Tests.Scripts.QualificationRestartTests`. V-1 uses no executed pass receipt or carry, matching the original reproduction. The remaining positive inputs use the production publication format with an isolated sibling timing directory.

| ID | Behaviour and layer | Method | Decisive result |
|---|---|---|---|
| V-1 | Stopped exporter → restart planner and standalone seed replay | `C2301_Later_nested_failure_overrides_stale_root_pass` | Root pass and nonce-directory failure five minutes later for the same ID. Both planner calls succeed. Both select exactly `antiphon/g-one=failed` with empty skip/carry and `failed=1`. The seed's failure names `Read`. |
| V-2 | Executed publication → exporter → restart planner | `C2301_Foreign_execution_cannot_earn_current_pin_credit` | The matching single-TRX arm skips at the old pin and emits carry bound to the new pin. The foreign SHA arm has matching run, attempt, path and bytes but foreign journal source. It reruns as unrun. COUNTS on stdout and disk has the existing five fields in order. |
| V-3 | Terminal evidence precedence through the planner | `C2301_Later_bound_pass_supersedes_an_earlier_failure` | The bound exact-case nested pass is newer than the root failure. Selection has one skip, carry preserves the stopped pin and the seed has zero failed identities. |
| V-4 | Inherited carry through file, direct planner and standalone replay | `C6EA_A_chained_restart_keeps_previously_passed_unimpacted_chunks_excluded` | The recut omits `g-cold`. Direct and replay keep its original passed SHA with `carried=1`, and later Impact selects it as impacted and removes its carry. |

### Guards the regression

| ID | Recipe and variant reachability | Decisive assertion |
|---|---|---|
| R-1 | V-1 invokes both real planner entry points before checking their artifacts. | Ordered runnable tuples contain the later failure, skip/carry are empty, and both COUNTS sinks agree. |
| R-2 | V-2 keeps plan/owner pinned at B. Separate worlds vary just the executed source SHA, run, attempt, suite, chunk, TRX digest, current projection digest or projection presence. The production publisher emits the journal, current pointer and state. The matching world reaches the same planner and skips. | `AssertReaderUnrun` enumerates each variant's `antiphon/g-one=unrun` and asserts empty skip/carry plus the unrun COUNTS line. |
| R-3 | `C2301_Ambiguous_or_missing_terminal_evidence_runs_despite_prior_carry` supplies a genuine older matching carry with the current run's SHA as carry pin. Bound root pass cases vary equal/overlapping intervals, malformed/no-offset time, unexpected location, a missing projection path, a later launch, open XML and in-read TRX drift. Replays strip or substitute the proof field in a freshly exported completed seed and rehash the envelope. Each variant uses a separate result directory and reaches the aggregate assertion after exit 0. | Each variant explicitly reruns as unrun despite matching older carry, with no skip/carry entry and no pass counts. The matching terminal seed used for replay earns the fresh skip before alteration. |
| R-4 | `C2301_Pass_credit_requires_exact_passing_cases` publishes matching path and digest for a report with a different ID on the same method and an MTP `NotExecuted` row in a separate run. The passing projection flags are deliberately present. | Each case reruns as unrun with zero pass credit. Denying all reports would break the matching arm in V-2. |
| R-5 | V-3 publishes genuine path/digest and exact UID proof for the later terminal pass. | The run list and failure rows are empty. Skip and carry contain only the current stopped pass. |
| R-6 | V-4 produces the carry with a prior planner call. Both planner inputs classify a recut that never observed execution for that chunk. | Both preserve the output carry pin and inherited `passedSha`; an impact hit includes the chunk and drops its carry. |

### Guard inventory and positive controls

Run every control after landing with its single exact method filter `/*/Antiphon.Tests.Scripts/QualificationRestartTests/<method>`. The **Method** column uses the aliases below. Mutate one guard at a time, record the named assertion red, restore and record the same method green. Code binds the production line and the pending on-disk variants before Review. Review checks reachability and binding before land. TestDesign and Code use original baseline red and ordinary checkpoints only.

| Method | Exact test method |
|---|---|
| Mixed | `C2301_Later_nested_failure_overrides_stale_root_pass` |
| Ownership | `C2301_Foreign_execution_cannot_earn_current_pin_credit` |
| Ambiguity | `C2301_Ambiguous_or_missing_terminal_evidence_runs_despite_prior_carry` |
| Cases | `C2301_Pass_credit_requires_exact_passing_cases` |
| Latest pass | `C2301_Later_bound_pass_supersedes_an_earlier_failure` |
| Carry | `C6EA_A_chained_restart_keeps_previously_passed_unimpacted_chunks_excluded` |

| Guard | Plan ref and invariant | Control | Compiling defect | Method and exact red oracle |
|---|---|---|---|---|
| G-1 | D-2 candidate discovery includes the nonce directory | PC-1 | Index only the exact root TRX | Mixed, missing the runnable failed tuple |
| G-2 | D-2 deciding failure rows come from the selected attempt | PC-2 | Append preceding failure rows after resolving the latest bound pass | Latest pass, expected empty run list |
| G-3 | D-2 equal times are ambiguous | PC-3 | Settle equal terminal times using the root candidate | Ambiguity, `tied-times` lacks the unrun tuple |
| G-4 | D-2 overlapping attempts are ambiguous | PC-4 | Admit an overlap and settle on a projected pass | Ambiguity, `overlap` lacks the unrun tuple |
| G-5 | D-2 malformed times block pass credit | PC-5 | Drop the candidate with unparseable time from the comparison | Ambiguity, `invalid-time` lacks the unrun tuple |
| G-6 | D-2 explicit offsets are required | PC-6 | Discard start values that lack an offset without withholding the remaining bound pass | Ambiguity, `no-offset` lacks the unrun tuple. Bind the mutation to the acceptance branch with the no-offset candidate eligible for credit, as described below. |
| G-7 | D-2 unexpected path for a known leaf withholds credit | PC-7 | Ignore the known leaf at an unrecognized path | Ambiguity, `unexpected-path` lacks the unrun tuple |
| G-8 | D-2 relevant projected path must exist and match its candidate | PC-8 | Ignore path equality while still requiring the same digest | Ambiguity, `missing-expected-path` lacks the unrun tuple. Bind the exact path-only defect with the same bytes at both paths. |
| G-9 | D-2 newer launch without terminal output withholds credit | PC-9 | Ignore a newer matching timing start | Ambiguity, `later-launch` lacks the unrun tuple |
| G-10 | D-2 observed open candidate withholds credit | PC-10 | Filter open candidates out before comparison | Ambiguity, `open-trx` lacks the unrun tuple |
| G-11 | D-2 deciding bytes remain stable through export | PC-11 | Keep the pass conclusion despite the read-barrier change | Ambiguity, `changed-trx` lacks the unrun tuple |
| G-12 | D-2 candidate/proof reads retain link rejection | PC-12 | Bypass link rejection on a decided input while keeping the other checks | Ambiguity, pending `linked-trx` arm expects exit 1 with `evidence-link` and absent selection. |
| G-13 | D-3 execution source matches stopped pin | PC-13 | Treat a foreign generation SHA as the validated plan SHA | Ownership, `foreign-sha` lacks the unrun tuple |
| G-14 | D-3 execution belongs to the same run | PC-14 | Ignore the projected run mismatch | Ownership, `wrong-run` lacks the unrun tuple |
| G-15 | D-3 execution belongs to the same attempt | PC-15 | Ignore the projected attempt mismatch | Ownership, `wrong-attempt` lacks the unrun tuple |
| G-16 | D-3 execution belongs to the same suite | PC-16 | Select a projected row across suites | Ownership, `wrong-suite` lacks the unrun tuple |
| G-17 | D-3 execution belongs to the same chunk | PC-17 | Select a projected row across chunks | Ownership, `wrong-chunk` lacks the unrun tuple |
| G-18 | D-3 executed digest matches selected TRX bytes | PC-18 | Accept a digest mismatch on the selected TRX | Ownership, `digest-mismatch` lacks the unrun tuple |
| G-19 | D-3 projection is current and publication-valid | PC-19 | Ignore the projection digest disagreement with publication state | Ownership, `stale-publication` lacks the unrun tuple |
| G-20 | D-3 fresh pass needs executed proof | PC-20 | Allow a terminal exact-ID pass with no projection | Ownership, `missing-projection` lacks the unrun tuple |
| G-21 | D-3 credit requires exact, nonempty planned roster | PC-21 | Replace case-set matching with count and class/method equality | Cases, `wrong-case-same-method` lacks the unrun tuple |
| G-22 | D-3 terminal outcomes must actually be Passed | PC-22 | Treat the tied executed pass flag as sufficient when the terminal case is NotExecuted | Cases, `skipped-case` lacks the unrun tuple |
| G-23 | D-3 alternative UID mapping must be digest-bound | PC-23 | Accept a mismatched diagnostic digest with valid TRX digest | Cases, pending `diagnostic-digest-mismatch` lacks the unrun tuple |
| G-24 | D-3 receipt mapping must cross-check TRX identities and outcomes | PC-24 | Accept the mapping despite a different fully qualified method multiset | Cases, pending `diagnostic-method-mismatch` lacks the unrun tuple |
| G-25 | D-1 absent or unknown serialized proof is unverified | PC-25 | Default legacy and unknown seed evidence to `completed` for pass credit | Ambiguity, `legacy-seed` and `unknown-seed` lose the unrun tuple |
| G-26 | D-4 only an unobserved chunk can reuse inherited carry | PC-26 | Allow the unverified branch to call `CarryMatch` | Ambiguity, matching older carry causes an empty run list for `later-launch` or another unverified variant |
| G-27 | D-4 inherited carry retains its proven source pin | PC-27 | Stamp the current stopped pin on inherited carry | Carry, `g-cold` gets B instead of A in the carry map |
| G-28 | D-4 an impact hit brings an inherited chunk back | PC-28 | Apply the inherited skip before testing Impact | Carry, the impacted run list is missing `g-cold` |
| G-29 | D-2 a terminal time interval must have start at or before finish | PC-29 | Accept a reversed interval after parsing both endpoints | Ambiguity, pending `reversed-time` lacks the unrun tuple |
| G-30 | D-2 projection proof remains stable through export | PC-30 | Keep the positive proof after bound projection bytes change during export | Ownership, pending `changed-proof` lacks the unrun tuple |
| G-31 | D-3 journal source is taken from pointer-bound generation metadata | PC-31 | Trust the generation metadata's source without matching `metadataDigest` | Ownership, pending `metadata-digest-mismatch` lacks the unrun tuple |

Pending control bindings for Code and Review:

- PC-6 requires a path/digest-bound passing result whose start and finish are offsetless. Preserve the older pass as an independent candidate or remove it. The case must rerun as unrun when the candidate is refused and accidentally skip if the parser assumes local/UTC time. Exercise an explicit nonzero-offset positive through the same parser. Current `no-offset` proves an invalid alternate withholds an otherwise bound root pass.
- PC-8 requires a projection published for a later attempt path and an exact byte copy at an alternate eligible path. Remove the published path and leave only that byte copy so bypassing just path equality can go red while the digest check stays in force. Current `missing-expected-path` tests the ambiguity without isolating path from digest.
- PC-12 uses a linked candidate or proof at a production path in a Linux fixture and targets the actual walk or caller link-check implementation. Keep ordinary platform witnesses portable. The existing stopped-seed link test guards the shared reader, and the exact method here owns the new intake boundary.
- PC-29 publishes a single digest-bound terminal pass with a valid UTC start after its finish. PC-30 installs the exporter read barrier on the projection instead of on the TRX and changes the bytes after the reading boundary. PC-31 publishes the journal under a foreign source, rewrites only the metadata SHA to the current pin and retains the original current pointer and digest.
- PC-23 and PC-24 require the real receipt intake to accept a positive arm with different raw TRX IDs, exact planned diagnostic UIDs, equal full method multiset and both matching digests. In isolated negative arms publish either a mismatching diagnostic digest or a different full class/method with valid digests. Require the positive skip first and each negative unrun. Read `RcChunkReceipt.ReadObservedTrx` and the receipt producer during binding.
- Bind PC-4 to a defect that settles an overlap as a pass without masking failure at input setup. If the bound fixture needs a later projected candidate, publish a passing nested result for the overlap arm and retain the earlier root report. These pending items stay explicit in Review until bound. None is credited as executed here.

Inventory totals are 31 guards and 31 unique controls with 0 missing mappings and 0 duplicate maps. All 31 controls are scheduled for post-land execution.

#### Code binding for Review

The methods and red oracles above remain the control selectors. The exporter code in `StoppedSeedFiles.cs` provides the following production anchors, and `QualificationRestart.Classify` provides the carry anchors. Review checks the compiling control edits and the red oracles against the committed source. SourceLanding Mutation owns execution.

The R-3 finish-only failure fixture keeps the case in failed-first history while direct restart and seed replay both classify it as unrun. Exported failure rows can carry `historyOnly: true` when their interval cannot establish the latest restart result. Older seed failures retain their existing failed classification.

| Controls | Production anchor and fixture |
|---|---|
| PC-1 through PC-5, PC-7, PC-9 through PC-12, PC-29 | `IsCandidatePath`, `ChunkRow`, `ValidInterval`, `ExplicitUtc`, `TimingMatches`, `ReadTrxObservation` and `ReadInput`. `bound-overlap` projects the later nested pass for PC-4. `reversed-time` projects the only result for PC-29. `linked-trx` replaces a published nonce-directory result with a real link on Linux and reaches `HistoryLinkCache.Evaluate` for PC-12. |
| PC-6 | `ExplicitUtc` requires `ZonedTimestamp`. `bound-no-offset` has a single bound pass with both offsets absent. `nonzero-offset` passes with different explicit offsets on its start and finish. |
| PC-8, PC-13 through PC-20, PC-31 | `ProjectionMatches` checks row ownership and the winner's relative path and digest. `path-only-mismatch` deletes the projected nested file and leaves its exact bytes at the eligible root path for PC-8. `ReadExecutionProof` checks current publication and metadata digests. `metadata-digest-mismatch` changes only journal metadata's source so it looks current while the pointer still commits to the foreign metadata for PC-31. |
| PC-21 through PC-24 | `ExactRoster` checks UIDs and the receipt join. `ChunkRow` checks Passed outcomes. `diagnostic-matching` demonstrates the native ID mismatch with a sealed Incremental inventory. The negative arms bind either the wrong diagnostic digest or the wrong namespace with the same simple class and method. |
| PC-25 through PC-28 | `QualificationRestart.Classify` interprets verified seed states, limits `CarryMatch` to unobserved chunks, retains the inherited pass SHA and applies Impact. |
| PC-30 | `SeedExport.Run` rechecks the deciding inputs before writing the seed. `changed-proof` changes the previously read executed projection during the later TRX read so the final recheck is decisive. |

### Out of scope

- Live rc, watcher and supervisor behavior, restart or rollout, native MTP compatibility beyond the bound receipt fixtures, and a producer upgrade remain in their existing rc scopes.
- No route, public DTO, migration, operation label, remote script function or statement budget changes. This slice adds tests and the verification design; Code owns the production change and runbook.

### Existing tests affected

`QualificationRestartTests` is the changed class and sole ordinary run. `RcStoppedRunSeedTests` and `NightlyCoreGoldenTests` retain failed-first, stopped-history and golden coverage. The CARD-1782 `nightly-live-lane` row names `LiveLaneRunnerTests` and `NightlyCoreGoldenTests`; their full coverage remains in rc. No additional migration, API/DTO, route, operation label, remote script or statement-budget classes apply.

### Checkpoint binding

Use the plan's original CP-1 `### Checkpoints` row. It imports one isolated build of `tests/Antiphon.Tests.Scripts` with `bin-c2301-restart/`, exact filter `/*/Antiphon.Tests.Scripts/QualificationRestartTests/*` and `--min-executed 12`. Require all 12 named results passing and zero failures or skips. Bind the row to the committed green HEAD. If the plan driver refuses the current assignment with HTTP 422, preserve the refusal and use the identical direct row through its built-in slot gate with fresh results output. Separate admission time from execution. The derived total budget is 30 minutes (`max(30, 2*8+10)`); use the provisional 16-minute row bound with a comparable measured p95 still pending. Record the row and compare it with the bounded follow-up observations in the Performance budget.

### Baseline receipts

The current production bodies were tested at committed test-only tip `9580d36eecb21b041047da815ebd708152beb79c`, with the first mixed-only witness separately committed and proven at `a8a27be1b2faca67a117847b40f5fc87ecfbc4cb`. Every deciding planner invocation completed with exit 0. All receipts used the Linux build-slot gate with zero broker wait and clean, verified HEAD provenance.

| Direct row | Match within QualificationRestartTests | Executed / pass / fail / skip | Classification and decisive result |
|---|---|---:|---|
| C2301-Mixed and C2301-MixedFinal | Mixed | each 1 / 0 / 1 / 0 | Red. Runnable failed tuple absent. Master printed `failed=0 unrun=0 impacted-passed=0 skipped-passed=1 carried=0`. |
| C2301-Foreign | Ownership | 1 / 0 / 1 / 0 | Red. The single matching TRX positive arm passed its assertions. All eight unproved arms returned empty run lists. |
| C2301-Ambiguity | Ambiguity | 1 / 0 / 1 / 0 | Red. The genuine older carry and positive terminal seed were created successfully. All eleven unverified variants returned empty run lists. |
| C2301-Cases | Cases | 1 / 0 / 1 / 0 | Red. Both the different case ID and the explicit skip returned empty run lists. |
| C2301-LatestPass | Latest pass | 1 / 0 / 1 / 0 | Red. The result ran as failed on the older root result. |
| C2301-Compatibility | `C6EA_*` | 7 / 7 / 0 / 0 | Green. Includes original carry pin, replay, Impact, and ancestry. |

Red rows used one method each, `--min-executed 1` and that method in `--expect`. The compatibility row used `--min-executed 7 --expect QualificationRestartTests`. The mixed-only row built in `bin-c2301-red/`. Final test-source rows used `bin-c2301-baseline-v2/` with one build on C2301-Foreign and verified `--no-build` on the other five rows. A first C2301-Foreign attempt used the draft's bare numeric timeout and was stopped during build with exit 5, zero execution and unknown build provenance. The replacement used fresh output and `16m`. This first attempt supplies timing history only. Stored receipts include the unedited checkpoint lines and TRX. CP-1 green remains for Code.

### Cost

- **Code ordinary floor is 8 minutes estimated.** CP-1 includes one isolated build and the exact 12-test class. The timed TestDesign rows are evidence for the budget, while the full green class p95 is still unmeasured. The 30-minute total allowance is separate from the provisional 16-minute row deadline and admission wait. No build or selection reached 30 minutes.
- **TestDesign baseline was 6.48 minutes measured** across the eight direct-row attempts, including the timed-out build, with zero broker wait. Launcher bootstrap was separately observed at 28 seconds for the checkpoint tool, with the initial CLI bootstrap unattributed. The successful builds reported 116.82 and 85.48 seconds, including restore. Reported host durations range from 1.20 to 20.22 seconds. Test bodies ranged from 0.06 to 19.27 seconds in TRX. The two larger production-publisher matrices exceeded the draft's one-second per-method target. Their TRX times include file publication and planner work. Setup, individual filesystem operations and teardown were not separately timed and remain unattributed. The new methods start no Git children.
- **Five baseline builds were avoided.** The exact rows reused the final bound output, saving about 7.1 minutes at the observed 85.48-second build cost. The ordinary green row still requires a fresh build.
- **Mutation floor is 77.5 minutes estimated.** The roster is PC-1 through PC-31 with the exact method filters above. Allow 0.75 minutes for an incremental build and 0.50 minutes for a method run and evidence per colour, or 2.50 minutes per break/red/restore/green control. Add 5 minutes estimated for Mutation setup and reporting. Budget independent runs below 30 minutes and apply the performance standard to any longer execution group.
- **Code plus Mutation execution and setup totals 90.5 minutes estimated** (8 ordinary including build, 77.5 control cycles including builds, 5 Mutation setup). TestDesign historical evidence is separate. Retain up to five comparable routine class observations under CARD-1404 and use those to refine the provisional budget.
