# CARD-2889 unbound candidates

Use the [receipt plan](../plans/2026-12-29-card-2889-claude-paste.md).
For each variant require the specified assertion failure, restore the change
and run the same method green in the bound SourceLanding pack.

| ID | Change | Exact method and expected failure |
|---|---|---|
| PC-1a | Keep the queued attachment frame | TranscriptNormalizerTests/C2889_Claude_2_1_354_records_the_same_refinement_at_enqueue_remove_and_delivery returns tagged text |
| PC-1b | Accept different closing IDs | TranscriptNormalizerTests/C2889_Claude_preserves_literal_tags_and_surrounding_text loses the literal with ID 6769 |
| PC-2 | Omit frame removal in RememberPrompt | CandidateProbeRetentionTests/C2889_Claude_adoption_matches_the_input_log_against_the_body has no C4 match |
| PC-3 | Leave the frame on stored Claude candidates | SessionMessageQueueDeliveryVerificationTests/C2889_A_parked_refinement_with_its_own_stored_receipt_is_never_typed_again fails the late-confirmed ID assertion |
| PC-4 | Count equal-length changes as cuts | SessionMessageQueueDeliveryVerificationTests/C2889_A_different_receipt_parks_without_claiming_added_text_was_cut_off reports Truncated for changed |
| PC-5 | Apply the Claude rule to every provider | SessionMessageQueueDeliveryVerificationTests/C2889_Another_providers_user_text_is_not_a_Claude_receipt promotes the foreign prompt |
