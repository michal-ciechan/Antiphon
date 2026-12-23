# CARD-2508: compact review summary raw HTML block and code-span hazards - checkpoints

Code task 67ea97fd. The card carries three advisories from the CARD-2487 round 2 Review (compact summary, landed at 33c45ad63). No separate plan was written; this file is the closed checkpoint list and the record of what the fix does.

## Change

- A-4 (`ReviewCompactSummary.Inert`, compact only): a model-written `<details` or `</details` keeps its `<` and gets a zero-width space after it, instead of `&lt;`. It is still not a tag, and a fence or a code span that quotes it now reads as written instead of showing `&lt;details`.
- A-3 (`ReviewCompactSummary.UnclosedFence`, compact only): the fence scan is a small CommonMark block scan (`BlockScan`). A fence line inside a raw HTML block is HTML, so it neither opens nor closes a fence. Types 1 to 5 end on the line that holds their end marker; types 6 and 7 end at a blank line; type 7 (a lone complete tag) cannot interrupt a paragraph; an ATX heading or thematic break leaves no paragraph open. The renderer now scans the lines as shown (after `Inert` and `Unhide`), so an inert `<details>` line is not read as an HTML block.
- A-5 (`ReviewCompactSummary.Unhide`, both shapes, non-literal bodies only): a body line, outside a fence and outside an open HTML block, that opens an HTML block of types 1 to 5 (`<pre`, `<script`, `<style`, `<textarea`, `<!--`, `<?`, `<!X`, `<![CDATA[`) whose end marker no later body line holds gets a zero-width space after its `<`. It is then text, so it cannot be raw HTML to the end of the list item. A block the body closes, and code, keep the text as written. Literal-mode bodies (`Literal`) already encode `<` as an entity and are not touched.

Review D-1 repair (Debug 23032153): the renderer runs `Unhide` on the lines as shown (after `Display`, so compact `Inert` first), and inside a raw HTML block of any type (the line that opens it included) a type 1 to 5 start anywhere in the line whose end marker the rest of the body never holds gets the same zero-width space.

Not changed: containers inside a body (block quotes, nested lists) are not modelled; the lines are one finding's body inside its list item. Template slots (item 5 of the original card) stay with CARD-2501.

### Checkpoints

One isolated build and one exact filter per row. CP-2, CP-3 and CP-4 reuse CP-1: same project, same After group. `Min` is the TUnit executed count.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S1 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2508-tests-rw-cp-1/` | compact | `/*/*/ReviewCompactSummaryTests/*` | V-1, V-2, V-3, V-4, R-1 | 0 failed | 14 | 12 | false |
| CP-2 | S1 | tests/Antiphon.Tests -> bin-c2508-tests/ | renderer-adjacent | `/*/*/(ReviewSummaryDetailsTests*)|(ReviewCompactSummaryWiringTests*)/*` | R-2 | 0 failed | 9 | 2 | false |
| CP-3 | S1 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2508-tests-rw-cp-3/` | e2e-summary | `/*/*/ReviewEndToEndApiTests/(A_compact_round_summary*)|(A_major_outside_the_diff*)|(A_major_in_a_file*)|(An_in_diff_minor*)|(With_worth_demoted*)|(C267_a_major*)` | R-2 | 0 failed | 6 | 5 | false |
| CP-4 | S1 | tests/Antiphon.Tests -> bin-c2508-tests/ | lane-category | `/*/*/TestLaneCategoryGuardTests/*` | R-3 | 0 failed | 2 | 2 | false |
| CP-5 | GR | `tests/Antiphon.Tests.Invariants -> bin-c2508-inv/` | fixture-cleanup | `/*/*/TestFixtureCleanupGuardTests/*` | R-3 | 1 inherited failure, below | 1 | 4 | false |

- V-1 (A-4): `Compact_an_inert_details_tag_inside_a_fence_or_a_code_span_reads_as_written`; the D-1 witnesses `Compact_model_written_details_tags_and_an_unclosed_fence_cannot_end_the_block_early_and_off_is_unchanged` and `Compact_approval_advice_titles_and_rationale_cannot_end_the_block_early_and_off_is_unchanged` now assert `<` + U+200B and no `&lt;`.
- V-2 (A-3): `Compact_a_fence_line_inside_a_raw_html_block_gets_no_closing_fence` (rendered body, an inert `<details>` line before an unclosed fence still gets its closing fence, and six direct `UnclosedFence` cases).
- V-3 (A-5): `An_unclosed_comment_pre_or_textarea_opening_a_body_line_cannot_hide_the_rest_in_either_shape` (default and compact shapes).
- V-4 (Review 7884a97b D-1): `An_unclosed_comment_after_a_details_line_or_inside_an_html_block_cannot_hide_the_rest_in_either_shape` (compact: an inert `<details>` line then `<!--`; both shapes: `<div>` then `<!--`, a real `<details>` then `<!--`, `<!--` inside a closed `<pre>`, `<div><!--` on one line, and a closed comment inside `<div>` that stays).
- R-1: the rest of `ReviewCompactSummaryTests` (the off byte-for-byte invariant, the line, verdict and cost rows) stays green.
- R-2: the default-shape details renderer (`ReviewSummaryDetailsTests`), the compact wiring, and the end-to-end summary-details and compact methods stay green.
- R-3: the `tests/impacted-classes.json` rows whose globs match this diff (`scripts/antiphon impacted-classes --range 4dd223ee14..HEAD`): `test-lane-category`, `test-fixture-cleanup`. CP-5 is alone in group GR because it carries an inherited red, and a red row makes the tool refuse to validate the whole run.

Inherited red in CP-5: `Git_fixtures_use_read_only_safe_directory_cleanup` reports `tests/Antiphon.Agents.Codex.Tests/CodexContractTarget.cs:250 (root)`, a file this branch does not touch. The same class at base 4dd223ee141a75d88c7e7c282275e51ed0ac9411 (detached worktree, build-slot run) gave the same 1 of 1 failure. Master fixes it in 60a6fc69fc (CARD-2500), which is not in this branch; the land rebase picks it up.

Code runs `dotnet run --project tools/Antiphon.Checkpoints -- run --plan docs/superpowers/plans/2026-12-15-card-2508-compact-summary-html-hazards-checkpoints.md --after S1 --expected-source-sha <HEAD>`, then the same with `--after GR`.

Red before the fix: commit 04cf7ff6574f4dd16ad8403bb31211eb75e24cd8 (tests only). V-4 red before the D-1 repair: commit ba53d6593696e35d773206cbeeb9d6bbeb2ac0eb (test only). The inert-first case added to V-2 after the fix is green by design at the fix and is the PC-5 witness.

Mutation (pending, method-scoped):
- PC-1: make `Inert` replace with `&lt;` again; V-1 goes red.
- PC-2: make `BlockScan.Next` ignore the open HTML block (drop the `html is not null` branch); V-2 goes red.
- PC-3: make `Unhide` return its input; V-3 goes red in both shapes.
- PC-4: drop the `!shown.Skip(i).Any(end)` closure check in `Unhide`; V-3's closed-block assertion goes red.
- PC-5: pass the raw `lines` instead of `shown` to `UnclosedFence` in the renderer; V-2's inert-first `<details>` then fence case goes red (the raw line reads as a type 6 block, so no closing fence is added).
- PC-7: in the renderer pass the raw lines to `Unhide` (Display after it), or drop the `scan.Html` in-block pass in `Unhide`; V-4 goes red (compact `<details>` case, and the `<div>` case in both shapes).
- PC-6: drop the `!paragraph` guard on type 7; the `Text.`/`<span>` case of V-2 goes red.
