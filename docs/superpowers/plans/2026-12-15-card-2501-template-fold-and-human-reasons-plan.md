# CARD-2501: coverage fold and human.reasons for authored Publish and approval templates

GitHub #278 point 5. Most of the card's slots landed on master in 12a78ba197 (`verdict`, `verdict.emoji`, `counts.*`, `runUrl`,
`fixCheck`, `carried`, `cost.footer`, `cost.details`). Its commit message names what it left out. This plan covers that remainder:

1. **`{{human.reasons}}`**, a section slot for Publish and approval templates. On approval it lists the reasons this iteration's
   needs-human question recorded (`ApprovalVerdict.Reasons` from `walk.LatestOf("NeedsHumanApproval")`), one literal list entry each,
   with check links as `{{gate.reasons}}` has them. It is empty when nothing was recorded. On Publish it is accepted, so one template
   text works for both kinds, and it is always empty. The card says the human verdict never shows on Publish, because the question runs
   after Publish.
2. **The coverage slot inside a `<details>` fold.** A Publish or approval template (not a gate template) may wrap its coverage slot
   (`findings`/`defaultBody`) in one block. The block opens with a line that is exactly `<details><summary>LINE</summary>` and closes
   with a line that is exactly `</details>`. LINE may hold authored text, inline formatting tags (`a b code em i kbd s span strong sub
   sup`, each closed on the line) and inline slots, which are always server-written. Both lines must be one-line top-level HTML blocks.
   No other details or summary tag may appear between them. With both lines blanked, the coverage slot must pass the existing
   visible-paragraph rule. The fold is only looked for when the existing rule refuses the template. So every template the old rule
   accepts renders byte for byte as before.
3. **Well-formed output.** Inside the fold, each slot value goes through the CARD-2487 repair. If its details tags are unbalanced (a
   model-written `</details>` in a fix-check citation, a carried detail, an advice title or the rationale), the value is made inert with
   `ReviewCompactSummary.Inert`. A balanced server block (the cost details, a finding's folded detail) is kept as it is. If the value
   opens a fence it never closes (`ReviewCompactSummary.UnclosedFence`), a closing fence is appended. The render-time probe reads the
   template with the fold's two lines and their slots blanked, the same view the parse used.

Invariant: a template with no coverage fold, and the default bodies, are unchanged byte for byte. No policy field, hash or setting
changes.

Not covered (the card's later comment): a per-layer or per-person `summaryLayout`.

### Checkpoints

One isolated build per After group. Pipes in the filter are escaped. Each class operand is a unique prefix: the eight classes were
grepped across `tests/`, and `ReviewCompactSummaryTests` does not prefix `ReviewCompactSummaryWiringTests`. No new method has
`[Arguments]`. Failed tests count as executed.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S1 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2501-s1/` | s1-red | `/*/Antiphon.Tests.Review/(ReviewSummaryTemplateFoldTests*)|(ReviewCompactSummaryWiringTests*)/*` | V-1, V-2, V-3, V-4, V-5 | 9 executed; 6 failed (both fold renders, the refusal test's accepted inline-tag case, both human.reasons slot tests, the BotApprove wiring test); 3 passed | 9 | 14 | false |
| CP-2 | S2 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2501-s2-rw-cp-2/` | s2-green | `/*/Antiphon.Tests.Review/(ReviewSummaryTemplateFoldTests*)|(ReviewCompactSummaryWiringTests*)/*` | V-1, V-2, V-3, V-4, V-5 | 9 executed, 0 failed | 9 | 14 | false |
| CP-3 | S2 | tests/Antiphon.Tests -> bin-c2501-s2/ | s2-green | `/*/Antiphon.Tests.Review/(ReviewPublishSummaryTests*)|(ReviewGateSummaryTests*)|(ReviewCostSummaryTests*)|(ReviewCompactSummaryTests*)|(ReviewSummaryDetailsTests*)|(ReviewWorkflowValidatorTests*)/*` | R-1 | 0 failed | 70 | 5 | false |

- V-1: a Publish fold parses and renders. The summary line is server-written and the model-written `</details>` and open fence stay
  inside (`Publish_coverage_folds_into_a_details_block_and_model_text_cannot_end_it_early`).
- V-2: an approval fold parses and renders with the balanced cost block kept, and a gate template refuses it
  (`Approval_coverage_folds_into_a_details_block_with_the_cost_details_nested`).
- V-3: every malformed fold is refused, and inline tags around inline slots are accepted
  (`A_fold_is_refused_unless_its_summary_line_is_server_written_and_it_wraps_the_coverage_alone`).
- V-4: off and unset are byte for byte. A template without a coverage fold copies the same text as written
  (`A_template_without_a_coverage_fold_renders_its_sections_as_written`).
- V-5: `human.reasons` is empty on Publish even with a recorded needs-human verdict, lists the reasons on approval, and is empty when
  none were recorded. The real BotApprove step reads the verdict (the two `Human_reasons_*` tests and
  `Bot_approve_places_the_recorded_human_reasons_in_an_authored_approval_body`).
- R-1: the adjacent template classes stay green. The `TryRender` refactor (values, then assembly, then the probe) must not change
  any existing body.

Code runs, per slice:

`dotnet run --project tools/Antiphon.Checkpoints -- run --plan docs/superpowers/plans/2026-12-15-card-2501-template-fold-and-human-reasons-plan.md --after S<n> --expected-source-sha <slice sha>`

Then `wait` until the exit is not 75. No `--runner` and no `--platform`.

### Cost

All rows run in process: string rendering, Markdig parsing and a scripted code host, with no database and no child process. Body
time is a few seconds. `EstimatedMinutes` 14 is the cold-build allowance sibling review-engine plans use (CARD-2452: cold
`Antiphon.Tests` build p90 784 s). CP-3 reuses CP-2's build. The derived row timeouts are 42, 42 and 15 minutes.

### Pending for Mutation (PCs)

- PC-1: in `ReviewSummaryTemplate.FoldSafe`, return the value unchanged. V-1 and V-2 must go red.
- PC-2: in `FoldSafe`, drop the fence closure. V-1 must go red.
- PC-3: in `FoldSafe`, always inert the value. V-2 must go red, because the cost block is broken.
- PC-4: in `InlineSummary`, accept any tag. V-3 must go red.
- PC-5: in `CoverageFold`, drop the one-line HTML-block check. V-3 (no blank line after the opening) must go red.
- PC-6: allow a fold for the Gate kind. V-2 must go red.
- PC-7: in `TryParse`, try the fold before the old rule. V-4 must go red, or the change must be shown to be equivalent.
- PC-8: in `ReviewDecideSteps.BotApproveAsync`, drop the `humanReasons` argument. V-5's wiring test must go red.
- PC-9: in `ReviewSummaryRenderer`, render `human.reasons` from `LatestOf("NeedsHumanApproval")`. V-5's Publish test must go red.
