# CARD-2126 round-one retention repair

Reviewed source `10acf593b84321761aa15ae84f86b30c26ac9910`. Round one review `2921d4a1`.

## Verification design

All destructive test cases use private fixture directories. CP-1 qualifies the options binder,
the scheduled request mode and the runner disposition on the same fixture. Run its pre-fix case
first, then rerun it after changing the shipped configuration.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S1 | tests/Antiphon.Tests -> bin-c2126-r1-s1/ | shipped-sweep | /*/*/C1677TempSweepServerTests/Shipped_temp_sweep_previews_then_explicit_execute_removes_only_eligible_files | R1 | all listed, 0 failed | 1 | 12 | true |
| CP-2 | S2-S3 | tests/Antiphon.SessionRunner.Tests -> bin-c2126-r1-s2/ | runner-custody | /*/*/C2126EvidenceRetentionTests/(Registered_file_replacement_is_kept_even_with_matching_size_and_mtime*)\|(Registered_temp_directory_with_a_nested_git_repository_is_kept*)\|(Adjacent_evidence_parent_is_outside_scope*)\|(Unreadable_process_table_entry_keeps_the_candidate*) | R2-R3 | all listed, 0 failed | 5 | 6 | true |
| CP-3 | S4-S6 | tests/Antiphon.Tests -> bin-c2126-r1-s5/ | checkpoint-and-watchdog | /*/*/(C1677TempSweepServerTests*)\|(CheckpointEvidenceContentTests*)\|(RowRunnerTests*)\|(CheckpointValidatorCommandTests*)\|(C1677DiskAlarmTests*)\|(AlertRoutingTests*)/(Attachment_refusal_keeps_the_trx_counts_and_failure_identity*)\|(A_dll_runs_the_validate_verb_with_dotnet_exec*)\|(C2126_partial_sample_cannot_release_the_affected_volume*)\|(Failed_send_leaves_the_configured_sink_digest_pending*)\|(Oversized_receipt_writes_a_compact_pair_with_outcome_and_refusal*)\|(Owner_http_outage_stops_the_whole_batch_after_the_first_disposition*) | R4-R6 | all listed, 0 failed | 6 | 12 | true |
| CP-4 | S1-S3,S7 | tests/Antiphon.SessionRunner.Tests -> bin-c2126-r1-runner/ | runner-and-native-policy | /*/*/(C2126EvidenceRetentionTests*)\|(C1677TempSweepTests*)\|(C0824WorkspaceSlotResetTests*)\|(NativeLinuxPolicyWitnessTests*)/(Evidence_retention_checks_each_safety_boundary*)\|(Diagnostic_disposition_requires_dead_pid_and_fifo_type*)\|(Registered_file_replacement_is_kept_even_with_matching_size_and_mtime*)\|(Registered_temp_directory_with_a_nested_git_repository_is_kept*)\|(Adjacent_evidence_parent_is_outside_scope*)\|(Unreadable_process_table_entry_keeps_the_candidate*)\|(Late_mount_boundary_keeps_the_entire_registered_tree*)\|(Expired_process_scan_keeps_the_registered_candidate*)\|(C1961_WarmReleaseClearsNestedKeepNamesUnderRejectedIgnoredParents*)\|(Unregistered_random_and_process_names_aggregate_by_prefix*)\|(Markers_do_not_expand_policy_exclusions*)\|(Policy_rows_require_pinned_attribute*) | R2-R3, R7, original runner witnesses | all listed, 0 failed | 21 | 8 | true |
