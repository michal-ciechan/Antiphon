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
| CP-3 | S5-S6 | tests/Antiphon.Tests -> bin-c2126-r1-s5/ | checkpoint-and-watchdog | /*/*/(RowRunnerTests*)\|(CheckpointValidatorCommandTests*)\|(C1677DiskAlarmTests*)\|(AlertRoutingTests*)/(Attachment_refusal_keeps_the_trx_counts_and_failure_identity*)\|(A_dll_runs_the_validate_verb_with_dotnet_exec*)\|(C2126_partial_sample_cannot_release_the_affected_volume*)\|(Failed_send_leaves_the_configured_sink_digest_pending*) | R5-R6 | all listed, 0 failed | 4 | 12 | true |
