# CARD-2908 unbound controls

Pending for Linux SourceLanding Mutation in tests/Antiphon.SessionRunner.Tests.
Run each variant on the bound pack with the exact method filter. Require the indicated assertion failure, restore and verify the same selection green.

| Variant | Production change | Exact method | Required red |
|---|---|---|---|
| PC-1a | Charge all regular bytes in the metadata inventory. | `/*/*/C2682WarmRetentionTests/C2908_Quarantine_exempts_only_exact_ignored_output` | Proven large output stays quarantined. |
| PC-1b | Treat every ignored directory as a build root. | `/*/*/C2682WarmRetentionTests/C2908_Quarantine_exempts_only_exact_ignored_output` | The ignored ancestor no longer holds its unproven file. |
| PC-2a | Require an already completed worktree receipt before recovery. | `/*/*/C2541QuarantineAutoReleaseTests/C2908_Restart_requires_intent_and_proven_absence` | The pre-receipt cut strands the registration. |
| PC-2b | Skip the no-follow worktree absence refusal. | `/*/*/C2541QuarantineAutoReleaseTests/C2908_Absent_tree_still_requires_registration_and_publication` | A live directory loses its locked registration. |
| PC-2c | Ignore the preservation failure during recovery. | `/*/*/C2541QuarantineAutoReleaseTests/C2908_Absent_tree_still_requires_registration_and_publication` | A private reflog no longer holds the registration. |
| PC-2d | Ignore the registration inventory mismatch during recovery. | `/*/*/C2541QuarantineAutoReleaseTests/C2908_Absent_tree_still_requires_registration_and_publication` | A changed owner stamp no longer holds the registration. |
| PC-3a | Keep all output within the pool share. | `/*/*/C2682WarmRetentionTests/C2908_Over_estimate_under_pool_share_trims_only_test_output` | The test build stays warm. |
| PC-3b | Trim at equality with twice the configured estimate. | `/*/*/C2682WarmRetentionTests/C2908_Test_trim_uses_the_configured_estimate` | The boundary case loses its warm output. |
| PC-3c | Select all eligible roots on the estimate path. | `/*/*/C2682WarmRetentionTests/C2908_Over_estimate_under_pool_share_trims_only_test_output` | Non-test build output disappears. |
| PC-3d | Ignore nested repository custody during the trim. | `/*/*/C2682WarmRetentionTests/C2908_Test_trim_keeps_unpublished_work` | The private nested commit loses custody. |
