# CARD-2298 verifier fallback mutation candidate

These controls are unbound and pending. SourceLanding Mutation binds them to the landed snapshot and records the failed and restored executions. Use the compiling changes and decisive assertions in the linked plan sections. [PC-1 through PC-11](../plans/2026-12-06-card-2298-verifier-malformed-fallback-plan.md#positive-controls) · [PC-12 through PC-19](../plans/2026-12-06-card-2298-verifier-malformed-fallback-plan.md#round-2-positive-controls) · [PC-20 through PC-28](../plans/2026-12-06-card-2298-verifier-malformed-fallback-plan.md#round-3-positive-controls)

| Control | Exact treenode filter | Required variant |
|---|---|---|
| PC-1 | `/*/Antiphon.Tests.Review/ReviewVerifyUnitsTests/Malformed_verifier_response_falls_back_with_both_calls_accounted` | bare prose |
| PC-2 | `/*/Antiphon.Tests.Review/ReviewVerifyUnitsTests/Malformed_verifier_response_falls_back_with_both_calls_accounted` | wrong response identity |
| PC-3 | `/*/Antiphon.Tests.Review/ReviewVerifyUnitsTests/Malformed_verifier_response_falls_back_with_both_calls_accounted` | overwritten refusal |
| PC-4 | `/*/Antiphon.Tests.Review/ReviewVerifyUnitsTests/Readable_verifier_response_preserves_verdict_and_single_call` | facts survive truncated tail |
| PC-5 | `/*/Antiphon.Tests.Review/ReviewVerifyUnitsTests/Readable_verifier_response_preserves_verdict_and_single_call` | effective refusal |
| PC-6 | `/*/Antiphon.Tests.Review/ReviewVerifyUnitsTests/Malformed_verifier_chain_exhaustion_reports_failure_and_keeps_spend` | continue |
| PC-7 | `/*/Antiphon.Tests.Review/ReviewVerifyUnitsTests/Malformed_verifier_chain_exhaustion_reports_failure_and_keeps_spend` | stop |
| PC-8 | `/*/Antiphon.Tests.Review/ReviewVerifyUnitsTests/Malformed_verifier_chain_exhaustion_reports_failure_and_keeps_spend` | stop |
| PC-9 | `/*/Antiphon.Tests.Review/ReviewVerifyUnitsTests/Malformed_verifier_response_falls_back_with_both_calls_accounted` | bare prose |
| PC-10 | `/*/Antiphon.Tests.Review/ReviewVerifyUnitsTests/Malformed_verifier_chain_exhaustion_reports_failure_and_keeps_spend` | continue |
| PC-11 | `/*/Antiphon.Tests.Review/ReviewVerifyUnitsTests/Verifier_completion_request_and_cache_key_match_baseline` | cheap |
| PC-12 | `/*/Antiphon.Tests.Review/ReviewVerifierRecoveryTests/Shutdown_during_fallback_preserves_paid_attempt_exactly_once_on_resume` | shutdown and resume |
| PC-13 | `/*/Antiphon.Tests.Review/ReviewVerifierRecoveryTests/Shutdown_during_fallback_preserves_paid_attempt_exactly_once_on_resume` | shutdown and resume |
| PC-14 | `/*/Antiphon.Tests.Review/ReviewVerifierRecoveryTests/Verify_exhausts_before_the_lease_when_individually_valid_attempts_take_too_long` | 90 s primary, 180 s fallback timeout, 220 s late reply |
| PC-15 | `/*/Antiphon.Tests.Review/ReviewVerifierRecoveryTests/Production_chat_schema_failure_contributes_to_the_persisted_run_total` | empty/stop |
| PC-15 | `/*/Antiphon.Tests.Review/ReviewVerifierRecoveryTests/Production_chat_schema_failure_contributes_to_the_persisted_run_total` | truncated/length |
| PC-16 | `/*/Antiphon.Tests.Review/ReviewVerifyUnitsTests/Exhausted_verifier_keeps_scorer_spend_in_order_without_borrowing_identity` | Units exhaustion |
| PC-17 | `/*/Antiphon.Tests.Review/ReviewVerifyUnitsTests/Exhausted_verifier_keeps_scorer_spend_in_order_without_borrowing_identity` | Units exhaustion |
| PC-18 | `/*/Antiphon.Tests.Review/ReviewVerifyUnitsTests/Unsupported_document_major_cannot_drop_a_finding` | 99999999999 |
| PC-19 | `/*/Antiphon.Tests.Review/ReviewVerifyUnitsTests/Unsupported_document_major_cannot_drop_a_finding` | -1 |
| PC-20 | `/*/Antiphon.Tests.Review/ReviewVerifierRecoveryTests/Verify_does_not_start_a_fallback_that_cannot_fit_the_lease` | 300 s lease and 60 s lease |
| PC-21 | `/*/Antiphon.Tests.Review/ReviewVerifierRecoveryTests/Production_chat_schema_failure_contributes_to_the_persisted_run_total` | array and scalar |
| PC-22 | `/*/Antiphon.Tests.Review/CompletionModelTests/Scorer_http_failure_preserves_reported_billing_once_through_fallback` | array, scalar, empty object and known parsed usage |
| PC-23 | `/*/Antiphon.Tests.Review/CompletionModelTests/Scorer_http_failure_preserves_reported_billing_once_through_fallback` | array, scalar, empty object, known parsed usage and malformed scorer answer |
| PC-24 | `/*/Antiphon.Tests.Review/ReviewVerifierRecoveryTests/Production_chat_schema_failure_contributes_to_the_persisted_run_total` | content filter, refusal and safety finish, and message refusal |
| PC-25 | `/*/Antiphon.Tests.Review/ReviewVerifyUnitsTests/Explicit_malformed_abf_declaration_cannot_be_repaired_as_headerless` | space, tab, BOM, case, later line and malformed version token |
| PC-26 | `/*/Antiphon.Tests.Review/ReviewVerifierRecoveryTests/Seat_fallback_reaches_one_durable_recipient_after_enqueue_failure_and_queue_restart` | failed insert and zero-row production resume |
| PC-27 | `/*/Antiphon.Tests.Review/ReviewVerifyUnitsTests/Explicit_malformed_abf_declaration_cannot_be_repaired_as_headerless` | omitted header |
| PC-28 | `/*/Antiphon.Tests.Review/CompletionModelTests/Scorer_http_failure_preserves_reported_billing_once_through_fallback` | malformed scorer answer with reported usage |
