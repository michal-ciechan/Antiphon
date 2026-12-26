# CARD-2764 — Include runner tmp in the retirement proof

Code task `b01cf598` starts at `919bdc45a0ffb2222b10d544b18ba3452988d62f`. The brief and card supply the requirements. Retain the host proof protocol and the local safety checks of CARD-2759. No change to the main runner's v1 policy. A temporary volume can outlive its work volume.

## Verification

- V-1 removes the linked admin while leaving the modified checkout in tmp. The preview must refuse and name the checkout. A separate dirty repository must also block beside valid tool snapshots.
- V-2 runs real inventory, offline audit and host publication proof for a standalone clone, an unpublished tip, a bare repository and a surviving tmp volume. Check the actual published object and request, or the specific refusal. No deletion.
- V-3 checks a clean, no-remote fixture against a different author, dirt, a misleading ancestor and a symlink. Reuse the assembled script and the local proof. Manually compare the allowlist with the read-only host census and measure discovery on 100,000 ordinary files.
- R-1 covers adjacent retirement callers and the parallel invariant row, including policy, mechanical, platform and layering guards. R-2 covers the affected classes and method rows selected by impacted-classes. Record the final filters after index generation. No PC or mutation execution assigned.

## Cost

Use Linux, real Git, existing owned roots, the class deadline and ProcessSpawnLimit. The fixture cases use the assembled audit directly to avoid a Docker adapter and coordinator per refusal. Use full preview for loss of a worktree, the host proof and tmp-only mounts. Expect one seed, at most one extra Git clone per vector and seconds to tens of seconds per preview. Record actual outcomes and cost. Discovery should have a constant process count for ordinary files. All main project green rows share a build.

CP-6 reached its 36 minute deadline on the first Final attempt. Its journal had 56 completions but no TRX. The recovery replaces that row with CP-6a through CP-6c. The two receipt groups partition all 28 methods by measured cost. CP-5 and CP-9 retry their original filters. CP-11 and CP-12 were never started after owner reads failed. All deadlines and test assertions remain intact.

The 22:22Z host census showed four regular HEAD entries under the Claude edit-display cache and no .git entries. V-3 adds four lone cache HEAD files to the assembled preview and keeps controls for the wrong parent and adjacent objects and refs. Reuse the existing fixture and native Linux method. Budget two additional refusal previews and no new repository setup. CP-13 and CP-14 cover this follow-up.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | red | tests/Antiphon.Tests | tmp-red | `/*/*/VolumeRetirementContentTests/(Tmp_*)\|(Claude_bash_edit_diff_snapshots_are_disposable_tool_scratch*)` | V-1, V-2, V-3 | missed tmp proof | 11 | 5 |
| CP-1b | proof-red | tests/Antiphon.Tests | tmp-proof-red | `/*/*/VolumeRetirementContentTests/Tmp_repository_needs_its_own_publication_proof*` | V-2 | absent request or object proof | 4 | 4 |
| CP-2 | green | tests/Antiphon.Tests | tmp-content | `/*/*/VolumeRetirementContentTests/*` | V-1, V-2, V-3 | pass | 80 | 14 |
| CP-3 | green | CP-2 | parallel-invariants | `/*/*.Invariants/*/*` | R-1, R-2 | pass | 50 | 8 |
| CP-4 | green | CP-2 | tmp-wrapper | `/*/*/VolumeRetirementWrapperTests/*` | V-2, R-1 | pass | 8 | 7 |
| CP-5 | green | CP-2 | tmp-proof | `/*/*/(VolumeRetirementHostProofTests*)\|(VolumeRetirementPublicationTests*)/*` | R-1 | pass | 25 | 10 |
| CP-6 | first | tests/Antiphon.Tests | tmp-receipts | `/*/*/(VolumeRetirementReceiptTests*)\|(VolumeRetirementApplyGateTests*)\|(VolumeRetirementCloseExemptionTests*)/*` | R-1 | pass | 20 | 12 |
| CP-7 | green | CP-2 | guards | `/*/*/(TestClassificationPolicyTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(TestFixtureCleanupAnalyzerTests*)\|(ProcessSpawnLimitTests*)/*` | R-1, R-2 | pass | 25 | 3 |
| CP-8 | green | CP-2 | remote | `/*/*/RemoteScriptContractTests/(C0995_Deploy_temp_checks_host_absence_before_checkout*)\|(C1105_Deploy_parent_orders_checkout_and_boot_files_before_recycle*)\|(C849_Deploy_ordering_contract_is_pinned*)\|(C849_Deploy_temp_names_saved_import_when_seed_is_missing*)\|(C849_Deploy_temp_observes_inaccessible_docker_mountpoints_with_sudo*)` | R-2 | pass | 5 | 2 |
| CP-9 | green | tests/Antiphon.Tests.Invariants | cleanup | `/*/*/(TestFixtureCleanupGuardTests*)\|(DockerStackDocumentationTests*)/*` | R-2 | pass | 2 | 3 |
| CP-10 | green | tests/Antiphon.SessionRunner.Tests | runner-limit | `/*/*/ProcessSpawnLimitTests/*` | R-2 | pass | 1 | 2 |
| CP-11 | green | tests/Antiphon.Agents.Pty.Tests | pty-limit | `/*/*/ProcessSpawnLimitTests/*` | R-2 | pass | 1 | 2 |
| CP-12 | green | tests/Antiphon.Tests.AssemblyCensus | census | `/*/*/CheckpointLaneCensusTests/*` | R-2 | pass | 1 | 6 |
| CP-6a | green | CP-2 | apply-close | `/*/*/(VolumeRetirementApplyGateTests*)\|(VolumeRetirementCloseExemptionTests*)/*` | R-1 | pass | 30 | 8 |
| CP-6b | green | CP-2 | receipts-b | `/*/*/VolumeRetirementReceiptTests/(Proof_directory_custody_matches_the_applying_account*)\|(Volume_incarnation_and_operation_are_bound*)\|(Legacy_receipts_are_history_only*)\|(Manual_attestation_is_exact_and_cannot_waive_findings*)\|(Manual_attestation_public_entry_preserves_all_guards*)\|(Journal_intents_and_partial_resume_are_exact*)\|(Lock_order_excludes_supported_writers*)\|(Ready_publication_requires_file_and_directory_durability*)\|(Large_ready_rendering_precedes_the_unchanged_final_fence*)\|(Sigkill_apply_resumes_through_public_entry*)\|(Sigkill_legacy_apply_resumes_from_its_bound_admission*)` | R-1 | pass | 13 | 10 |
| CP-6c | green | CP-2 | receipts-c | `/*/*/VolumeRetirementReceiptTests/(Preview_receipt_is_required_and_consumed*)\|(Receipt_shape_custody_and_digest_are_strict*)\|(Freshness_and_policy_version_are_rechecked*)\|(Changed_content_and_remote_proof_refuse*)\|(Every_delete_rechecks_full_live_guards*)\|(Late_ready_fence_refusal_invalidates_apply_admission*)\|(Failed_refused_persist_refuses_active_lifecycle_apply*)\|(One_repository_measured_control_fits_the_host_fence*)\|(Control_observation_older_than_the_host_fence_refuses*)\|(Resume_refuses_an_unconsumed_ready_receipt*)\|(Resume_refuses_a_preview_lifecycle_even_with_a_consumed_receipt*)\|(Resume_refuses_a_live_apply_owner*)\|(Resume_refuses_a_different_operation_lifecycle*)\|(Missing_lifecycle_has_a_distinct_refusal*)\|(C2614_Refused_gate_preserves_intents*)` | R-1 | pass | 15 | 10 |
| CP-13 | census-red | tests/Antiphon.Tests | cache-red | `/*/*/VolumeRetirementContentTests/Claude_bash_edit_diff_snapshots_are_disposable_tool_scratch` | V-3 | lone HEAD wrongly refused | 1 | 3 |
| CP-14 | census-green | tests/Antiphon.Tests | cache-green | `/*/*/VolumeRetirementContentTests/(Claude_bash_edit_diff_snapshots_are_disposable_tool_scratch*)\|(Evidence_names_and_filesystem_shapes_fail_closed*)` | V-3, R-1 | pass | 2 | 4 |
