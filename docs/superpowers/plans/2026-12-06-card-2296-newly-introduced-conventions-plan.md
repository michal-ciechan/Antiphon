# CARD-2296 - Report newly introduced file-convention violations

[GitHub issue #149](https://github.com/michal-ciechan/Antiphon/issues/149) and CARD-2296 cover three slices. S1 addresses pre-existing line-ending and final-newline findings. Review integrity has two failure modes here. Inherited findings obscure the author's changes, while suppressing new violations can hide a real regression.

## S1 design

1. Keep the fix in `ReviewFileConventions.cs`. `CheckAsync` already uses the pinned `ReviewWalk.WholeRange` and its per-step `ConventionReader` cache to read the raw blobs. Head is `(HeadSha, Path)`. Modified, renamed and copied files use `(BaseSha, PreviousPath ?? Path)` for their baseline. Resolve the rule for the destination path using base-pinned configuration and existing inference. Keep the existing no-baseline behavior for additions and unavailable base blobs. This uses zero additional Git or code-host calls.
2. When an end-of-line rule resolves, identify wrong, nonempty terminators introduced relative to the baseline. An inherited terminator kind stays inherited after a content edit or a change in line count. A conforming head produces no line-ending finding, including a corrective CRLF-to-LF conversion under an LF rule. For an actual regression from LF to CRLF, retain the current flip diagnostic and the explicit rule detail in one finding. Keep the raw-flip fallback when there is no resolved end-of-line rule.
3. When a final-newline rule resolves, compare the last-line terminator presence at base and head against the same requested boolean. A violating head with a compliant or absent baseline produces a finding. Keep the existing removed-newline fallback for files with no resolved rule. Handle an empty baseline without indexing a missing last line. Empty heads, binary files and deletions retain their current treatment.
4. Update the evaluator documentation with the new rule. `ReviewSimpleChange` retains the separate raw-diff check from `d90e251fc9`. A corrective rewrite can produce an empty convention result and still fail the raw-diff check alongside an allowed YAML edit.
5. Round 2 qualifies both decoded blobs with the existing head predicate. The string must be present, at most `MaxFileChars` characters, and free of NUL across its entire length. A failing head is skipped. A failing base supplies no inherited conventions, so a readable head is evaluated as an addition. Destination rules still come from pinned base configuration. This adds no host or Git calls. Bounding reads before buffering and reporting unavailable baselines are inherited follow-ups filed separately.

Restart designation is **SERVER on activation**. Master publication alone does not trigger a restart. [Activation policy](../../orchestration-loop.md#standing-operating-rules)

## Performance budget

CP-1 is a portable server Unit class in `Antiphon.Tests`. New step cases use fresh in-memory blobs and a disposed service provider. Each starts zero child processes and uses zero real network calls, database calls, migrations or hosted fixtures. The raw-diff case calls its evaluator in process. Keep the existing category and project. The tests need no policy or retained roster entry. Use the owning tools if either input changes.

Witness SHA `ba715dd3e6eefe72ad3f2ea2764f942390e66f3c`, Linux server2. The isolated row took 636.13 s including MSBuild (385.58 s), test-host wall (8.94 s) and 241.61 s unattributed. Slot wait was 0 s and the one-time checkpoint tool build was 50 s. Test-host wall included 8.24 s startup, 0.24 s case wall and 0.46 s teardown. CP-1's estimate is provisional from one comparable sample, with about 2x observed build-plus-run wall and the slot budget tracked separately. Use the green CP-1 receipt and the next comparable rc receipt to refine the estimate on CARD-2296. TRX and checkpoint receipts retain per-test and phase timing. Harness overhead beyond recorded phases is unattributed. [Performance standards](../../test-performance-standards.md)

## Verification design

### Inspection

- Read `ReviewFileConventionsTests` and `ScriptedCodeHost` in `ReviewEndToEndFakes.cs`. The fixture serves raw strings by SHA and path behind the production router. `CheckAsync`, `ConventionReader.ReadAsync/StandardAsync`, `Evaluate`, `LineEndings` and `FinalNewline` reach V-1/V-2 and R-1/R-2/R-4/R-5.
- Read `ReviewSimpleChangeTests.A_line_ending_rewrite_beside_an_allowed_bump_is_not_simple_and_names_the_line_endings`, the raw gate in `ReviewSimpleChange`, and the convention finding gate in `ReviewIntakeSteps.SimpleChangeAsync`. R-3 exercises the actual raw evaluator independently of the convention gate.
- The fake replaces GitHub blob transport only. Each step test runs the enabled workflow node with distinct pinned SHAs and base-only rule fixtures. It asserts success, typed `ReviewerOutput` and the listed finding oracle. Real GitHub posting and its receipts are outside S1.

### Delivery inventory

None. S1 changes how the synchronous finding list is computed inside the existing task. There is no changed async producer, destination, queue, persistence, recovery or delivery receipt.

### Proves it works now

All methods below are in `ReviewFileConventionsTests` and run in CP-1.

| ID | Behavior and recipe | Method | Expected |
|---|---|---|---|
| V-1 | Added CRLF YAML and a modified LF file rewritten to CRLF under a base LF rule | `Added_crlf_under_an_lf_rule_is_a_finding`, `A_conforming_file_rewritten_to_crlf_is_a_finding_under_an_lf_rule` | Exactly one `file-conventions/line-endings` at head line 1 for each. The rewrite retains its flip title and explicit LF detail. |
| V-2 | Remove a required final newline or add a prohibited final newline, with a conforming base under each matching rule | `Removing_a_required_final_newline_is_a_finding`, `Adding_a_prohibited_final_newline_is_a_finding` | Exactly one `file-conventions/final-newline` at head line 2, with the corresponding title. |
| V-3 | A binary base with incidental CRLF and no final newline is replaced by text violating both explicit rules | `A_binary_base_cannot_hide_wrong_line_endings_or_a_missing_final_newline` | Exactly `file-conventions/line-endings` at line 1 and `file-conventions/final-newline` at line 2. |

### Guards the regression

| ID | Case | Method and decisive assertion |
|---|---|---|
| R-1 | Inherited CRLF and missing or unwanted final newline, with a real tag edit | `Existing_crlf_under_an_lf_rule_is_not_a_finding_after_a_content_edit`, `Existing_missing_final_newline_is_not_a_finding_after_a_content_edit`, `Existing_final_newline_under_a_no_newline_rule_is_not_a_finding_after_a_content_edit`. Each requires empty finding IDs. |
| R-2 | CRLF corrected to LF under the LF rule, with the same YAML content | `Correcting_crlf_to_lf_under_an_lf_rule_has_no_convention_finding` requires empty finding IDs. |
| R-3 | Corrective raw rewrite alongside an allowed tag bump; rule-free fallback cases | `A_corrective_line_ending_rewrite_with_an_allowed_tag_bump_still_requires_normal_review` requires `Simple == false` and the CRLF-to-LF reason. Existing `A_file_that_was_LF_and_became_CRLF_is_always_reported_once` and `A_missing_final_newline_is_reported_by_rule_or_when_the_base_had_one` retain the rule-free flip and EOF diagnostic oracles. |
| R-4 | Rename, with the source blob only at the old path. The second case sets different source and destination rules. | `A_rename_uses_the_previous_path_to_find_the_inherited_violation` requires empty IDs. `A_rename_checks_the_original_blob_against_the_destination_rule` requires exactly one line-ending finding naming the destination rule and path. |
| R-5 | Binary attribute over a matching editorconfig rule, empty head, deleted file | `Binary_attributes_skip_a_file_matching_the_editorconfig_rules` requires zero findings and one skip. `An_empty_head_has_no_finding_even_with_explicit_rules` requires zero findings and one checked file. `A_deleted_file_is_not_read_or_reported` requires zero findings and no read of the deleted path. |
| R-6 | Unterminated one-line baseline acquires a wrong terminator under an LF rule | `A_new_wrong_terminator_is_a_finding_even_without_a_baseline_line_ending_style` requires one line-ending finding even though the raw flip path cannot fire. |
| R-7 | A NUL after an 8 KiB ASCII prefix disqualifies either blob | `A_nul_past_8_kb_disqualifies_the_base_as_text` requires both findings at lines 1 and 2. `A_nul_past_8_kb_in_the_head_skips_the_file_even_with_a_text_base` requires no findings, zero checked and one skipped. |
| R-8 | Binary base replaced by a compliant text head | `A_conforming_text_head_is_checked_after_a_binary_base` requires no findings and one checked file. |
| R-9 | A NUL-free base is above the configured character cap while the head violates both rules | `A_base_over_the_text_size_limit_supplies_no_inherited_conventions` requires both findings at lines 1 and 2. |

For manual output acceptance, compare the full serialized `ReviewerOutput` for the ordinary LF-to-CRLF regression against the pinned-master golden from Review `6f42b3e8`. The fixture checks the 828 bytes, including ID, text, line, order and check status. The expected SHA-256 is `6bd6e497fa9a70b30da999c96e3eacfc653bf605519cd3d23b31e69a6fce0994`.

### Guard inventory

| Guard | Invariant | Control |
|---|---|---|
| G-1 | S1.2 suppresses the inherited wrong terminator (R-1). | PC-1 |
| G-2 | S1.2 admits a new wrong terminator with no baseline style (R-6). | PC-2 |
| G-3 | S1.1-2 checks a new file without a base blob (V-1). | PC-3 |
| G-4 | S1.2 retains the real rewrite diagnostic when an explicit violation appears (V-1). | PC-4 |
| G-5 | S1.2 retains the raw flip without a rule (R-3). | PC-5 |
| G-6 | S1.2 suppresses the corrective flip (R-2). | PC-6 |
| G-7 | S1.3 suppresses an inherited missing newline (R-1). | PC-7 |
| G-8 | S1.3 suppresses an inherited unwanted newline (R-1). | PC-8 |
| G-9 | S1.3 admits removal of a required newline (V-2). | PC-9 |
| G-10 | S1.3 admits introduction of a forbidden newline (V-2). | PC-10 |
| G-11 | S1.1 reads the rename baseline at the previous path (R-4). | PC-11 |
| G-12 | S1.1 applies the rename destination rule (R-4). | PC-12 |
| G-13 | S1.3 honors the binary classification (R-5). | PC-13 |
| G-14 | S1.3 handles an empty but readable head (R-5). | PC-14 |
| G-15 | S1.3 excludes deletions before reading blobs (R-5). | PC-15 |
| G-16 | S1.4 retains the simple-change raw veto independently of convention findings (R-3). | PC-16 |
| G-17 | S1.3 retains final-newline removal detection without a rule (R-3). | PC-17 |
| G-18 | S1.5 requires a text baseline for inherited conventions (V-3). | PC-18 |
| G-19 | S1.5 uses the configured cap when qualifying the baseline (R-9). | PC-19 |
| G-20 | S1.5 scans both blobs for NUL across the full string (R-7). | PC-20A, PC-20B |

### Positive controls

The recipes are bound to the S1 production expressions. `LineEndings`, `FinalNewline` and `CheckAsync` are in `server/Application/Review/ReviewFileConventions.cs`. The two other files are in the same directory. Each control selects its exact method with `/*/Antiphon.Tests.Review/ReviewFileConventionsTests/<method>`. All controls are pending SourceLanding Mutation.

| Control | Defect | Exact red method and oracle |
|---|---|---|
| PC-1 | In `LineEndings`, remove `&& baseTerminators?.Contains(x.l.Terminator) != true` from the `wrong` filter. | `Existing_crlf_under_an_lf_rule_is_not_a_finding_after_a_content_edit` fails `ShouldBeEmpty` with the line-ending check ID. |
| PC-2 | At the start of the resolved rule block in `LineEndings`, return when `before is not null && (ReviewRawText.Style(before) is ReviewLineEndings.None or ReviewLineEndings.Mixed)`. | `A_new_wrong_terminator_is_a_finding_even_without_a_baseline_line_ending_style` fails `ShouldHaveSingleItem`. |
| PC-3 | At the start of the resolved rule block in `LineEndings`, return when `before is null`. | `Added_crlf_under_an_lf_rule_is_a_finding` fails `ShouldHaveSingleItem`. |
| PC-4 | In `LineEndings`, add `&& standard.EndOfLine is null` to the `if (before is not null)` guarding the flip diagnostic. | `A_conforming_file_rewritten_to_crlf_is_a_finding_under_an_lf_rule` fails the flip title equality. |
| PC-5 | In `LineEndings`, add `&& standard.EndOfLine is not null` to the `if (before is not null)` guarding the flip diagnostic. | `A_file_that_was_LF_and_became_CRLF_is_always_reported_once` fails the first `ShouldHaveSingleItem`. |
| PC-6 | In `LineEndings`, remove the `wrong.Count == 0` early return and wrap the explicit detail and line assignment in `if (wrong.Count > 0)`, allowing a compliant head through to the flip diagnostic. | `Correcting_crlf_to_lf_under_an_lf_rule_has_no_convention_finding` fails `ShouldBeEmpty` with the line-ending check ID. |
| PC-7 | In `FinalNewline`, remove `&& baseEnds is not false` from the `Value: true` case guard. | `Existing_missing_final_newline_is_not_a_finding_after_a_content_edit` fails `ShouldBeEmpty` with the final-newline check ID. |
| PC-8 | In `FinalNewline`, remove `&& baseEnds is not true` from the `Value: false` case guard. | `Existing_final_newline_under_a_no_newline_rule_is_not_a_finding_after_a_content_edit` fails `ShouldBeEmpty` with the final-newline check ID. |
| PC-9 | In `FinalNewline`, remove the `case { Value: true }` arm, including its finding and break. | `Removing_a_required_final_newline_is_a_finding` fails `ShouldHaveSingleItem`. |
| PC-10 | In `FinalNewline`, remove the `case { Value: false }` arm, including its finding and break. | `Adding_a_prohibited_final_newline_is_a_finding` fails `ShouldHaveSingleItem`. |
| PC-11 | In `CheckAsync`, replace `file.PreviousPath ?? file.Path` with `file.Path` in `reader.ReadAsync(range.BaseSha, ...)`. | `A_rename_uses_the_previous_path_to_find_the_inherited_violation` fails `ShouldBeEmpty` with the line-ending check ID. |
| PC-12 | In `CheckAsync`, pass `file.PreviousPath ?? file.Path` to `reader.StandardAsync`. | `A_rename_checks_the_original_blob_against_the_destination_rule` fails `ShouldHaveSingleItem`. |
| PC-13 | In `ReviewFileConventionSources.cs`, remove the `if (binary)` early return from `Resolve` so the matching EditorConfig rule is applied. | `Binary_attributes_skip_a_file_matching_the_editorconfig_rules` fails `ShouldBeEmpty`. |
| PC-14 | In `CheckAsync`, add `head.Length == 0` as a second disjunct after `!IsReviewableText(head, settings.MaxFileChars)`. | `An_empty_head_has_no_finding_even_with_explicit_rules` fails the one-checked-file summary assertion. |
| PC-15 | In `CheckAsync`, remove `.Where(f => f.Status != CodeHostFileStatus.Deleted)` from changed-file selection. | `A_deleted_file_is_not_read_or_reported` fails `reads.ShouldNotContain(FilePath)`. |
| PC-16 | In `ReviewSimpleChange.cs`, remove the `if (!rule.AllowFormattingChanges && RawDiffBroken(...) is { } raw)` and its `return raw`. | `A_corrective_line_ending_rewrite_with_an_allowed_tag_bump_still_requires_normal_review` fails `verdict.Simple.ShouldBeFalse()`. |
| PC-17 | In `FinalNewline`, remove the `case null when !ends && baseEnds is true` arm, including its finding and break. | `A_missing_final_newline_is_reported_by_rule_or_when_the_base_had_one` fails the `removed` result's `ShouldHaveSingleItem`. |
| PC-18 | In `CheckAsync`, replace the qualified baseline assignment with `var baseline = before;`. | `ReviewFileConventionsTests.A_binary_base_cannot_hide_wrong_line_endings_or_a_missing_final_newline` fails `ShouldBe` because the expected two findings are absent. |
| PC-19 | In the baseline assignment in `CheckAsync`, replace the `settings.MaxFileChars` argument with `int.MaxValue`. | `ReviewFileConventionsTests.A_base_over_the_text_size_limit_supplies_no_inherited_conventions` fails `ShouldBe` because the expected two findings are absent. |
| PC-20A | In `IsReviewableText`, replace `text.Contains('\0')` with `text.AsSpan(0, Math.Min(8192, text.Length)).Contains('\0')`. | `ReviewFileConventionsTests.A_nul_past_8_kb_disqualifies_the_base_as_text` fails `ShouldBe` because the expected two findings are absent. |
| PC-20B | Apply the same replacement in `IsReviewableText` as PC-20A. | `ReviewFileConventionsTests.A_nul_past_8_kb_in_the_head_skips_the_file_even_with_a_text_base` fails `ShouldBeEmpty` because the head was checked and produced findings. |

The original guard audit recorded 17 guards, 17 mapped, 0 missing, 0 duplicate mappings. The original red-first receipt exercises five pre-fix failure cases in ordinary tests.

### Pre-fix evidence

One leased isolated row ran on the witness commit with production at base `acc6d847bc9fb795b4782db5bb3e72252ea043e4`. Five tests failed their findings assertion. The inherited CRLF, rename and corrective CRLF-to-LF cases had one `file-conventions/line-endings` finding. Both inherited EOF cases had one `file-conventions/final-newline` finding. The remaining 22 passed. The standalone report labels any red exit INVALID for qualification. The row itself records clean source and verified build provenance.

```text
CHECKPOINT CP-1 commit=ba715dd3e6eefe72ad3f2ea2764f942390e66f3c build=ok filter=/*/Antiphon.Tests.Review/ReviewFileConventionsTests/* executed=27 passed=22 failed=5 skipped=0 trx=/work/worktrees/ws-03-d6/.antiphon/card-2296-witness-checkpoints/CP-1-20261206-080228-8a28/run.trx slot=granted waited=0s dirty=0 source=ba715dd3e6eefe72ad3f2ea2764f942390e66f3c sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-1 EXIT CODE: 1
```

### Out of scope

Snapshot/generated exclusions and finding aggregation are separate #149 slices. Real hosting, posting, rule source precedence, inference mechanics, whitespace and indent behavior, and raw-diff implementation are outside the product edit.

### Existing tests affected

`ReviewFileConventionsTests` is the direct class. `ReviewSimpleChangeTests` is the existing raw-diff neighbor, represented by the targeted regression case in CP-1. CARD-1782 migration, public DTO/route, operation-label, remote-script and SQL statement-budget rosters have no affected class.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c2296-r2-green/` | portable-server-review-conventions | `/*/Antiphon.Tests.Review/ReviewFileConventionsTests/*` | V-1 through V-3, R-1 through R-9 | Exactly 32 passed, 0 failed, 0 skipped | 32 | 22 |

### Cost

The original ordinary Code floor was 22 minutes estimated for CP-1, including one isolated build. PC execution cost 0 minutes in that commission. The original total commissioned Code floor was 22 minutes with the build counted once, and the derived total timeout was 54 minutes. TestDesign's historical pre-fix row took 10.60 minutes measured, excluding admission and the one-time checkpoint tool bootstrap. Reusing that original witness saved one isolated red build and row in first-round Code (10.60 minutes measured). Round 2 adds one isolated build for the exact red witness, one fresh main-project build for green and the named main-project guards, and one fixture-cleanup row in the invariant project. Neither the Unit assembly nor the full suite enters this plan.

## Code handoff

Round 1 used the recorded TestDesign witness and passed the original 27 cases on `af3fae61e7bf97cfe9f4b4b06a0031b9c9e8eea7`. Round 2 first runs V-3 on committed witness-only source, then runs the 32-case class after the fix. Use `scripts/antiphon checkpoints row` while plan ownership returns HTTP 422. The named main-project guards can produce the fresh build before CP-1 reuses it, so nested discovery in the plan guard writes its results during the producer row. Commit source before each run, bind receipts to HEAD, and preserve the unedited checkpoint trailers and fresh TRX. Keep CP-1's 22-minute timeout separate from slot admission.

```sh
scripts/antiphon checkpoints row --name CP-1 --project tests/Antiphon.Tests --output-path bin-c2296-r2-green/ \
  --filter '/*/Antiphon.Tests.Review/ReviewFileConventionsTests/*' --min-executed 32 --expect ReviewFileConventionsTests \
  --row-timeout 22m --results-root .antiphon/card-2296-r2-checkpoints --expected-source-sha "$(git rev-parse HEAD)" --no-build
```
