# CARD-2297 round-three candidate controls

This candidate is unbound. Each recipe is pending SourceLanding Mutation. Use the exact witness method filter and record the failed assertion before restoring the source for the green run. The [pricing plan](../plans/2026-12-06-card-2297-codex-reviewer-pricing-plan.md) retains PC-1 through PC-27.

| ID | Variant and expected failure | Witness method |
|---|---|---|
| PC-28 | In `ReviewCost.Charge`, return the signed amount without rejection. The negative case lowers the run to $0.045760. In the flag variant, zero the amount but suppress the invalid-cost warning. | `C2297CodexReviewerLedgerTests/Invalid_provider_charge_preserves_prior_spend_and_budget_verdict` |
| PC-29 | In `OpenAiChatCompletionModel.ResponseCost`, fall back to the configured price table when the supplied header is unparseable. The NaN and both infinity cases change the prior run total. | `C2297CodexReviewerLedgerTests/Invalid_provider_charge_preserves_prior_spend_and_budget_verdict` |
| PC-30 | In `ReviewCost.Add`, replace capped addition with raw addition. A Prompt node overflows and the run fails to reach the gate. In the warning variant, keep the capped node amount and suppress only the node clamp warning in `ReviewWalk.SetNodeCost`. | `C2297CodexReviewerLedgerTests/Paid_prompt_fallback_caps_the_node_and_preserves_both_calls` |
| PC-31 | Variants are dropping the run warning from `ReviewEvalArtifactReplay.Project`, ignoring the flag in `ReviewEvals.Score`, and omitting the flag on artifact write. The saturated case incorrectly passes its live or replay budget check. | `ReviewEvalsTests/Ceiling_budget_distinguishes_exact_spend_from_capped_spend_in_live_and_replay` |
| PC-32 | Use the executor shutdown token for the completed receipt save in `ReviewReviewSteps.FanOutAsync`. The commit-time cancellation leaves the final receipt out of the release read. | `C2297CodexReviewerLedgerTests/Shutdown_at_receipt_commit_resumes_with_both_charges_once` |
| PC-33 | Remove each cost-header lookup independently from `OneShotOutputHeader.ParseLines`. The corresponding header loses its parsed zero. In the basis variant, omit the recorded basis from the writer. | `ReviewExecutionTraceBuilderTests/Empty_rate_table_attempt_reads_like_the_historical_header_with_an_explicit_basis` |
