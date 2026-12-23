# CARD-2645 Reduce Windows rc reads of earlier build outputs

Plan and verification design, 2026-12-20. Source and line references use fetched `origin/master` at `29a6b276d2831617f65cad9f3c0d7537245c3a6b`. The defect is present.

**Reuse the digest the run already verified for a sealed producer file when setting the next build's baseline.** Keep that file in the ledger. Read its current bytes at admission and after release. This saves one of three full content reads per eligible file per later build and preserves detection of a later build overwriting an earlier output.

## Ground truth

| Card premise | Evidence and consequence |
|---|---|
| Strict Windows cut spent 112.9 minutes across 15 sequential producer spans. | CARD-2645 and Investigate `cf5b74d9` identify run `20261220-141729-8842`, SHA `30fe756015923cd935f474a19a2e76cfd18cff8f`. MSBuild reported 51.1 minutes. The remaining 61.8 minutes include graph, slot, source, cache and sealing. The 227.8 GB process read-transfer counter includes other work. Neither number measures recoverable time or physical disk reads. |
| Earlier binaries interfered with source checks. | Five stalled reads in three producers named older `bin-cut-1ed-*` paths. Three more named tracked paths. Four refusals cost 32.5 minutes and prevented eight rows from starting. A refusal establishes missing proof. No content change or specific stall phase was established. |
| Strict source inventory knows which outputs belong to this run. | [RunScheduler.cs](../../../tools/Antiphon.Checkpoints/Execution/RunScheduler.cs) lines 469–486 pass only the current build arguments to [ProcessDriver.cs](../../../tools/Antiphon.Checkpoints/Execution/ProcessDriver.cs) lines 30–33. [BuildConfinement.cs](../../../tools/Antiphon.Checkpoints/BuildConfinement.cs) lines 119–148, 235–262 and 469–499 combine ordinary and ignored paths except untracked `.antiphon/`. Write roots cover this layout and this project's closure, including its current bin and obj. A different producer's ignored bin enters the non-output ledger. |
| Windows checks the same bytes three times. | Capture calls the content reader before the lease. Scheduler lines 558, 597, 656–663 admit before launch, re-admit on cold fallback and verify after release. Confinement lines 169–220 hash every readable entry at strict admission and full verification. [Portable stat](../../../src/Antiphon.HostCleanup/Checkpoints/CheckpointNativeIo.cs) lines 612–638 lacks inode and change time, so even default admission hashes on Windows. The source mode and `build.admissionHash` are separate controls. |
| Excluding a root from the ledger would suffice. | Confinement lines 486–499 and 853–873 stamp uncovered files again **inside** the slot. Suppressing both paths would lose detection when producer B changes A. Keep the covered set and every comparison. |
| A usable earlier baseline already exists. | Scheduler lines 534–552 create a fresh output. Lines 674–707 require [binding.Write](../../../tools/Antiphon.Checkpoints/Evidence/SourceRunGuard.cs) lines 135–146 and [CheckForReceipt](../../../src/Antiphon.HostCleanup/Checkpoints/OwnedOutputLedger.cs) lines 53–90 before publishing success. The latter compares the seal with memory and current contents. [SafeWrite.cs](../../../src/Antiphon.HostCleanup/Checkpoints/SafeWrite.cs) lines 124–129 and 165–174 already hold length and SHA-256. The directory discovery at scheduler lines 727–730 also runs for failures and grants no such proof. |

The named investigation branch was absent on origin. The investigator's stored `scripts/antiphon delegate status cf5b74d9` report says the full Markdown remained uncommitted on the desktop. This plan uses that report, the complete card and the source above. It does not claim independent inspection of the desktop logs.

## Decisions

**D-1. Use only the same invocation's successful producer seals.** During the existing producer receipt check, retain the exact full paths and typed file digests for entries whose in-memory creation records actually matched. Expose them to the scheduler only after the whole check succeeds. Keep the public receipt call and all refusal paths intact. Use the native path comparer, canonical absolute keys and the actual directory separator. No prefix search, guessed bin name, disk import, new tree walk or extra content read. Never populate from a disk-only comparison, a directory, an incomplete record, an additional host file, a failed producer or a previous run.

The single producer lane at scheduler lines 198–220 owns one local dictionary for the life of `RunAsync`. Merge the successful producer's entries there only on the successful publication path. Rows may overlap a build and never update this dictionary. Retain digests, never payloads. Indexing is linear in sealed entries with one exact lookup per candidate. Do not scan every previous root for each file. No global cache, new service, serialized state, evidence schema or cleanup authority.

**D-2. Replace only the initial payload read.** Carry the read-only lookup and the existing strict-admission decision on the pre-slot request. Preserve the distinction between ignored and ordinary entries when enumerating them. Only an ignored regular file outside the current write roots, with an exact eligible entry and a guaranteed live admission hash, can reuse the baseline. That guarantee is `strict || !recorded.HasIdentityAndChangeTime`. Keep the ordinary stat and the normal stamp on every miss. This leaves Linux default stat admission alone for files with a complete stat. No new OS switch.

On a hit use the existing `Stamp(full, digest)` formatting and exception handling at confinement lines 523–554. Supply the verified length and digest after [ReceiptFile.Verify](../../../src/Antiphon.HostCleanup/Checkpoints/ReceiptFile.cs) lines 28–44 performs the usual bounded handle admission without streaming the payload. An unsafe or inaccessible handle still refuses. Keep the real live reader in `Ledger.Stamp`. Never wrap that delegate with the lookup. Keep the same ledger keys, stats, tracked membership, error classification and first-deadline stop. No lookup for HEAD mode or a standalone row.

**D-3. Treat the verified producer bytes as authoritative.** A sealed build entry is immutable under the run's ownership contract. The test host can add files, which [RowRunner.cs](../../../tools/Antiphon.Checkpoints/Execution/RowRunner.cs) lines 350–361 and 478–479 already handle. It cannot bless a replacement of a sealed entry. A different value already present at the next capture must now fail live admission instead of becoming the new baseline. Keep strict admission, cold re-admission, settlement and after-release verification intact. A slot wait and an executing MSBuild target are separate opportunities for changes. Metadata alone cannot establish content equality. A blanket ignored-path exemption, moving earlier bins into evidence, relaxing deadlines or accepting unreadable entries would lose proof.

This uses the existing [ownership boundary](../../architecture-principles.md) once. Without passing the receipt result through the driver, confinement would have to infer ownership from disk or repeat the digest. Leave the reader, output adoption, replay, cleanup, scheduling, build slots and receipt validation rules with their current owners.

## Known issues and limits

Under [CARD-2590](../../project-context.md#threat-model-operator-decision-2026-11-29), an outside writer to an owned location is unsupported. No new race checks. A transient rewrite of a sealed file restored before live admission is outside this immutable-output contract. Tracked and pre-existing user files retain their original capture. Signed-in read-side isolation findings are notes.

Two live passes remain, so equal-sized outputs still incur quadratic total work across producers. For 15 successful builds with equally sized, fully eligible earlier payloads and one admission each, 105 earlier/later pairs would cost 210 payload passes instead of 315. Actual time savings are unknown. A live read can still stall. The next normal Windows cut should compare producer count, retained output bytes, stalled paths and phase times against run 8842. Keep tracked stalls, reader deadlines (CARD-1599), Linux scheduling (CARD-1601), copy locks, slot reporting and retry qualification (CARD-2646 through CARD-2648) separate. No cut, restart or deployment in this task.

## Slices

One slice **S1** with two pushed commits. Wait for each row to finish before editing again.

1. **S1-red** adds the two methods and local fixture adaptations below to `tests/Antiphon.Tests/Checkpoints/CheckpointConfinementLedgerTests.cs`. Make the existing `CreateHardLink` helper in the adjacent `CheckpointCleanSourceFixture.cs` internal to the test assembly for the handle refusal case. Keep production unchanged. Push and run CP-1 on that HEAD.
2. **S1-green** gives `src/Antiphon.HostCleanup/Checkpoints/OwnedOutputLedger.cs` an internal producer overload of `CheckForReceipt` returning the D-1 entries on success. Decode only the matched in-memory length and 64-hex digest, falling back to normal capture for an unusable record. In `tools/Antiphon.Checkpoints/Execution/RunScheduler.cs` collect them and pass them to capture. Use internal init-only data in `tools/Antiphon.Checkpoints.Driver/IDriver.cs`. Forward it through `tools/Antiphon.Checkpoints/Execution/ProcessDriver.cs` to the capture loop in `tools/Antiphon.Checkpoints/BuildConfinement.cs`. Retain the existing public entry point with empty defaults. Mirror that forwarding only in the test driver's capture call. Keep every assertion unchanged. Document the baseline source and remaining live checks in the [strict inventory table](../../testing-and-build.md#checkpoint-runner-tool-card-0723). Push and run CP-2 on the new HEAD.

## Performance budget

Apply the [performance standards](../../testing-and-build.md#performance-standards). Both rows select the same nine Unit results in the checkpoint tooling batch. The linked class belongs to `tests/Antiphon.Tests.Checkpoints` via its project line 36. Support.Core references Checkpoints, which references Driver, HostCleanup and GitOperations. Driver references HostCleanup. No graph change. Wider consumers including checkpoint contracts, host cleanup, scripts and the main test project remain with rc.

* **Provisional proxy measured 20 Dec.** From retained scheduled reports dated 15–19 Dec, deduplicate by run ID, select successful head-mode builds of this exact project with one associated executed row. Include test reds. Debian 12, 24 cores, one-minute loads 8.01–24.71, 12 pairs, 2–46 results each. Nearest-rank p95 for build and row `executedSeconds` was 100.2 s and 130.2 s respectively. Their paired sum had median 82.2 s and p95 207.4 s. Combined `waitedSeconds` had p95 210 s. With 12 samples these percentiles are maxima. No exact-method or Windows p95 is available.
* Build p95 came from `20261217-092852-9d63` CP-5 at `ba2d3f15d5898bda213f314edaf8419f50fef214`. Row and pair p95 came from `20261215-103250-7953` CP-5 at `9a68e1e8840c2c560f55f4b42ace092c9e7e3287`. Wait p95 came from `20261217-175542-9f4d` CP-25 at `96b7701f6e83b45283ebfd9a2dd62067b2aeaff4`.
* Allow about 60 s build, 8 s host and discovery, 2 s fixture preparation, 12 s bodies, 3 s teardown and 5 s other work per row. Expect 1–2 s per new case and under 1 s per existing case, about 90 s per batch and 180 s across both runs before waits. Provisional Windows allowance doubles these phase estimates. One isolated build and one test host per SHA. Reuse the assembly setup. Each case owns its small temporary tree, in-memory Git, fake slots and scripted children. Zero actual child starts per test in setup, product and teardown on either OS, including launchers. No process limiter needed. No Docker, readiness, AppHost, database, migrations, snapshots, HTTP or external CLI. Inject refusal at the named phase, with no sleeps or wall-time assertions.
* Use a 4 min shared build/row override and 7 min execution limit per single-row run, near twice the respective p95s. Allow 7 more minutes for admission via a 14 min hard wall. The single-row reason below overrides the importer defaults. No new case timeout or product deadline. Under CARD-2645 and CARD-1404 collect both receipts and the next three comparable qualification samples per OS to recalibrate. Any selection or run over 30 minutes goes to Debug with the evidence.
* Retain reports, logs, TRX and per-test timing under ignored `.antiphon/checkpoints/<run-id>/` and a fresh ignored `ANTIPHON_TEST_TIMING_ROOT` for each invocation. Join SHA, host, load, OS, group, member, case and duration. Separate acquisition, build, host, fixture, local file operations, test and teardown. Keep missing spans unknown and unmatched wall time explicit.

## Verification design

### Inspection

Read the scheduler, real driver, capture/admission/verification loops, in-slot coverage, seal and receipt paths above. In the selected test class use the patterns at lines 531–559 and 580–706 for the repo, injected stamps, slots and scheduler. Use [ScriptedBuildProcessFactory](../../../tests/Antiphon.Tests/Checkpoints/ScriptedBuildProcessFactory.cs) and [InMemoryCheckpointGit](../../../tests/Antiphon.Tests/Checkpoints/InMemoryCheckpointGit.cs) for deterministic effects. Never invoke a real build inside a test.

### Delivery inventory

No new asynchronous delivery, queue, recovery or persisted state. A single scheduler passes an in-memory observation to its next producer. Check the launched children, build IDs, build logs and resulting row receipts.

### Proves it works now

Use a tiny repository with two distinct projects A and B, different isolated bins and one row each. Distinct projects defeat scheduler aliasing at lines 940–956. Select serial execution inside the fixture for deterministic A completion. Use explicit strict source, fixed clean source observations, fake host/Git snapshots, no ambient task owner, retained outputs and passing synthetic TRX matching the two filters. A writes a few bytes to `A/bin-cut-a/native/probe.dll` through the scripted child, with observed exit, real seal and successful receipt. Require A's success first. Put a pre-existing ignored sibling in `A/bin-cut-a-old/`, a tracked marker, ordinary notes and an ignored package file in the checkout. Keep a pre-existing B obj file for in-slot coverage. Use actual full paths on the host.

| ID | Method in CheckpointConfinementLedgerTests | Decisive witness |
|---|---|---|
| V-1 | `C2645_Sealed_output_reuses_only_capture` | Four argument results below. Use the existing confined driver pattern with a recording live stamp delegating to real Stamp. Delimit B capture by entry/return of CaptureLedger, then use the lease and build callbacks for admission and post-release. Distinguish the three phases even though two are outside the lease. Count only confinement payload reads of the exact file. Require its original stamp in B's ledger and its absence from the in-slot untracked baseline. |
| V-2 | `C2645_Producer_digest_survives_until_admission` | One result using the actual ProcessDriver with scripted process factory, graph and in-memory Git. At the first OtherPaths read for B after A's completed receipt, replace the sealed payload with same-length different bytes and restore mtime. Use the Git fake's BeforeRead with a one-shot flag, require the injection occurred. With strict admission B must refuse tampered, log the exact path, leave the new bytes intact, never launch B or its test and issue no verified B receipt. Base captures the replacement as expected and launches B. |

For V-1 delegate execution to the scripted ProcessDriver with the same Git model. Its existing `StandaloneStamp` can count in-slot capture. Use the test driver's real ledger capture with its injected stamp, forwarding only the new request data on green. Every argument must first prove the expected build outcome and then assert zero B pre-slot payload reads for A. **On base each observes one**. Keep metadata checks and producer/row custody reads out of this counter.

| Variant | Required observation in B |
|---|---|
| strict | Strict admission, unchanged A. Both producers and rows succeed. One live read at admission and one after release. |
| portable | Default admission with `LedgerStat.Portable` for the probe. Same outcome and live counts. Give a second sealed file a synthetic complete, aged, constant stat using the existing stat seam. Require an actual capture read for that file, a stat hit at default admission and a live after-release read. |
| stalled | Return the existing stalled stamp for the probe only at B admission. One admission read, no B launch, no post-build read. Separately give a second sealed file a hard link outside the checkout after A's row and before B capture. Require its unreadable stamp with multiple links in B's captured ledger before admission, with no admission hash for that entry. Require exit 2 and both unreadable paths with their different reasons, no tampered line or restore advice. |
| changed | B's scripted build overwrites A after admission. Require one admission and one after-release read, exit 2, tampered and the exact path, no verified B receipt or B test. |

### Guards the regression

| ID | Method | Required observation |
|---|---|---|
| R-1 | `C2645_Sealed_output_reuses_only_capture` | In the unchanged variants use portable stats for the sibling, tracked file, notes and package. Require real capture, admission and after-release reads. Add an unrecorded ignored file beneath A after A's row and before B capture. It receives the same three reads. In the strict variant schedule one more invocation for a fresh bin over the retained A output with the same context. A must now receive normal capture. |
| R-2 | `ignored_tree_outside_write_roots_is_stamped_before_the_slot_not_inside_it` | Ignored and ordinary entries covered once, uncovered obj still stamped inside. |
| R-3 | `changed_file_under_an_output_root_is_still_refused_inside_the_slot` | Changed obj is tampered at settlement. |
| R-4 | `non_output_file_changed_before_slot_release_is_refused` | Tracked, ordinary and ignored changes all reported. |
| R-5 | `tampered_entry_beside_an_unreadable_entry_is_still_refused_tampered` | A real change retains precedence and the separate unreadable diagnosis. |

### Guard inventory

G-1 covers redundant capture, G-2 exact same-run membership, G-3 immutable producer baseline, G-4 live admission, G-5 after-release integrity, G-6 write-root settlement, G-7 refusal classification, G-8 handle safety and G-9 eligibility under stat admission. The table maps each once.

### Positive controls

All **pending** for separately commissioned post-land SourceLanding Mutation. Bind each compiling change to the landed source. Break one guard, require the stated method-level assertion red, restore and require the same method green. No mutations in Code or Review.

| PC | Guard | Compiling change | Detecting filter | Expected red |
|---|---|---|---|---|
| PC-1 | G-1 | Ignore the verified lookup at capture | `/*/*/CheckpointConfinementLedgerTests/C2645_Sealed_output_reuses_only_capture` | One pre-slot payload read |
| PC-2 | G-2 | Give an unrecorded sibling under the sealed root the probe's baseline | `/*/*/CheckpointConfinementLedgerTests/C2645_Sealed_output_reuses_only_capture` | Unrecorded file loses its live capture or B refuses unchanged inputs |
| PC-3 | G-3 | Drop the lookup in the real driver only | `/*/*/CheckpointConfinementLedgerTests/C2645_Producer_digest_survives_until_admission` | B launches with replacement bytes |
| PC-4 | G-4 | Use the baseline as the current stamp at admission for the probe | `/*/*/CheckpointConfinementLedgerTests/C2645_Sealed_output_reuses_only_capture` | Stalled case launches B |
| PC-5 | G-5 | Use the recorded probe value at verification | `/*/*/CheckpointConfinementLedgerTests/C2645_Sealed_output_reuses_only_capture` | B's write goes undetected |
| PC-6 | G-6 | Omit the obj victim from settlement comparison | `/*/*/CheckpointConfinementLedgerTests/changed_file_under_an_output_root_is_still_refused_inside_the_slot` | Missing tampered path |
| PC-7 | G-7 | Prefer unreadable when both changed and unreadable entries exist | `/*/*/CheckpointConfinementLedgerTests/tampered_entry_beside_an_unreadable_entry_is_still_refused_tampered` | Wrong mixed verdict |
| PC-8 | G-8 | Return the saved digest without the handle admission | `/*/*/CheckpointConfinementLedgerTests/C2645_Sealed_output_reuses_only_capture` | The linked file lacks the pre-slot unreadable stamp |
| PC-9 | G-9 | Allow reuse even for default admission with a complete stat | `/*/*/CheckpointConfinementLedgerTests/C2645_Sealed_output_reuses_only_capture` | The second portable-case file loses its capture read |

### Out of scope

No change to strict proof coverage, receipt schemas, test selection policy, output deletion, external configuration, host placement or test retry policy. No rc reproduction in Code.

### Existing tests affected

[CARD-1782](../../testing-and-build.md#impacted-classes-card-1782) path lookup includes the selected class, CheckpointLargeStampTests, CheckpointOwnedOutputTests, CheckpointReceiptSafetyTests, CheckpointTerminalReceiptTests, HostCleanupCheckpointReceiptTests, OutputCleanupTests and CheckpointManifestDocumentationTests. The full impact set including Windows contracts belongs to rc. No migrations, public DTOs or routes, operation labels, remote script functions or statement budgets change.

### Cost

Code floor 14 minutes, two 7-minute rows, about 6 minutes expected execution on Windows. Distinct commits require distinct builds. Grouping six methods saves five test-host starts per revision compared with method-by-method runs. Pending Mutation floor 9 controls × 2 phases × 7 minutes = 126 minutes across independent method runs. Guards 9, mapped 9, missing 0, duplicate PC maps 0.

### Checkpoints

Closed list. Windows lane for both rows to exercise native handle verification and Windows path handling on the affected platform. Runner defaults and catalogue checked at planning time. Use the card's Windows placement without a host pin. The outer task uses default head mode, the fixture exercises strict mode. Run the command once per pushed HEAD, substituting the row ID. Wait through exit 75 with `scripts/antiphon checkpoints wait <run-id>`. Exit 4 means unrun. No unleased retry. Preserve the unedited CHECKPOINT lines, slot/wait fields and fresh TRX. Check exact names, argument counts, clean source and verified build provenance. Code runs `scripts/antiphon evidence-diff --base <task-base> --head <pushed-head>`.

```sh
scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-20-card-2645-strict-source-output-reads-plan.md --rows CP-n --expected-source-sha "$(git rev-parse HEAD)" --row-timeout 4m --total-timeout 7m --hard-wall-timeout 14m --total-timeout-override-reason "CARD-2645 one row per SHA at twice comparable paired p95"
```

The four existing method prefixes each match one method at the base. Neither new prefix exists there. Recheck the six names after adding the methods. CP-1 requires five specific assertion failures and four passing controls. A build, discovery, fixture, timeout or zero-test failure is invalid evidence. CP-2 repeats that roster.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1-red | `tests/Antiphon.Tests.Checkpoints -> bin-c2645-red/` | strict-read-red | `/*/Antiphon.Tests.Checkpoints/CheckpointConfinementLedgerTests/(C2645_Sealed_output_reuses_only_capture*)\|(C2645_Producer_digest_survives_until_admission*)\|(ignored_tree_outside_write_roots_is_stamped_before_the_slot_not_inside_it*)\|(changed_file_under_an_output_root_is_still_refused_inside_the_slot*)\|(non_output_file_changed_before_slot_release_is_refused*)\|(tampered_entry_beside_an_unreadable_entry_is_still_refused_tampered*)` | V-1, V-2, R-1 to R-5 | 9 executed, 5 expected failures, 4 passed, 0 skipped | 9 | 7 |
| CP-2 | S1-green | `tests/Antiphon.Tests.Checkpoints -> bin-c2645-green/` | strict-read-green | `/*/Antiphon.Tests.Checkpoints/CheckpointConfinementLedgerTests/(C2645_Sealed_output_reuses_only_capture*)\|(C2645_Producer_digest_survives_until_admission*)\|(ignored_tree_outside_write_roots_is_stamped_before_the_slot_not_inside_it*)\|(changed_file_under_an_output_root_is_still_refused_inside_the_slot*)\|(non_output_file_changed_before_slot_release_is_refused*)\|(tampered_entry_beside_an_unreadable_entry_is_still_refused_tampered*)` | V-1, V-2, R-1 to R-5 | 9 executed, 9 passed, 0 failed, 0 skipped | 9 | 7 |
