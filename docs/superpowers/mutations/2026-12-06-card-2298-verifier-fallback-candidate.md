# CARD-2298 verifier fallback mutation candidate

These controls are unbound and pending. SourceLanding Mutation binds them to the landed snapshot and records the failed and restored executions. Use the compiling changes and decisive assertions in the linked plan sections. [PC-1 through PC-11](../plans/2026-12-06-card-2298-verifier-malformed-fallback-plan.md#positive-controls) · [PC-12 through PC-19](../plans/2026-12-06-card-2298-verifier-malformed-fallback-plan.md#round-2-positive-controls)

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
| PC-14 | `/*/Antiphon.Tests.Review/ReviewVerifierRecoveryTests/Verify_exhausts_before_the_lease_when_individually_valid_attempts_take_too_long` | 90 s then 220 s |
| PC-15 | `/*/Antiphon.Tests.Review/ReviewVerifierRecoveryTests/Production_chat_schema_failure_contributes_to_the_persisted_run_total` | empty/stop |
| PC-15 | `/*/Antiphon.Tests.Review/ReviewVerifierRecoveryTests/Production_chat_schema_failure_contributes_to_the_persisted_run_total` | truncated/length |
| PC-16 | `/*/Antiphon.Tests.Review/ReviewVerifyUnitsTests/Exhausted_verifier_keeps_scorer_spend_in_order_without_borrowing_identity` | Units exhaustion |
| PC-17 | `/*/Antiphon.Tests.Review/ReviewVerifyUnitsTests/Exhausted_verifier_keeps_scorer_spend_in_order_without_borrowing_identity` | Units exhaustion |
| PC-18 | `/*/Antiphon.Tests.Review/ReviewVerifyUnitsTests/Unsupported_document_major_cannot_drop_a_finding` | 99999999999 |
| PC-19 | `/*/Antiphon.Tests.Review/ReviewVerifyUnitsTests/Unsupported_document_major_cannot_drop_a_finding` | -1 |
