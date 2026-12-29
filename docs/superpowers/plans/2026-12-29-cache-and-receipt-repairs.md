# Cache and receipt repairs

Base `b88556c0455e0dbf5fa5037af00488c100d5e593`. The findings are in the [old-card audit](../../investigations/2026-12-28-old-cards-b.md) and the CARD-0920 audit at `e2314b16fe`.

- V-1. CARD-0920. The same valid cold marker yields exit 2 and `CacheFullSeedRequired` from both preview and prune. Preview calls the existing full-seed gate before recovery inspection.
- V-2. CARD-0874. The real jq filters admit numeric zero and refuse null, omitted, string and nonzero `runnerSessions` on both the main maintenance and strict status routes. An absent retired temp runner can still report null.
- V-3. CARD-0895. A partial selection, a matching malformed fingerprint, a command row with verified build provenance, and each conflicting textual source coordinate reach their own validator refusal.
- V-4. CARD-2862 part 1. The busy reply orders release before retry. The request identity survives acquire, queue retry and replacement. The malformed-grant fixture prints the response details before assertions.
- R-1. Preserve preview's read-only behavior, the cache seed's exact stage ownership and the existing cross-SHA cold marker and full-seed rules.
- R-2. Check the matched explicit impact rows and the policy, mechanical, platform and layering guards. Verify Bash syntax, TRX membership, evidence-diff and a clean merge-tree.

## Performance budget

The broadest invariant checks are process-limiter census and test policy. Every row is bounded by a named class or method. CP-4 and CP-5 have the broadest project build graph, provisionally six and four minutes respectively. For cache shell calls use isolated roots and the existing limiter. The new receipt cases and the two slot cases start zero external processes. Existing class fixtures use in-process hosts or their own temporary roots. Each final project builds once with analyzers enabled and shares that build with its rows. Costs below are provisional until the first run's TRX and phase receipts. Use the checkpoint default deadlines and the existing test budgets. The Unit lane remains a nightly and rc obligation. Record queue waits separately from execution.

## SourceLanding controls

The controls below stay pending for separately commissioned SourceLanding Mutation. The exact method named by each control selects all of its parameter rows. Diagnostic Code runs can establish a failure without conferring SourceLanding credit.

- PC-1 removes preview's call to the full-seed gate. Use CP-1's method.
- PC-2A makes null or omitted `runnerSessions` acceptable in `c849_prune_idle`. PC-2B does the same in `c849_status_zero`. Both use `RemoteScriptContractTests.C849_Saved_donor_rejects_unsafe_archives_empty_payload_and_busy_counters`.
- PC-3A removes the partial-selection count check, PC-3B removes the fingerprint shape requirement, and PC-3C removes the command row's build-source check. Use `CheckpointSourceExecutionTests.receipt_selection_refuses_when_only_one_requested_row_is_present`, `receipt_source_refuses_matching_but_malformed_fingerprints` and `receipt_command_row_refuses_a_verified_build_binding` respectively.
- PC-3D through PC-3I each bypass one distinct receipt check in this order: `commit`, `source`, `dirty`, `sourceState`, `buildSource`, `sourceMode`. Use `CheckpointSourceExecutionTests.receipt_refuses_each_conflicting_source_coordinate`, with only the corresponding argument row failing.
- PC-4A changes the holder start identity after a busy response. Use `CheckpointSlotContractTests.holder_identity_is_preserved_in_acquire_and_retry`. PC-4B accepts a grant with zero CPUs. Use `CheckpointSlotContractTests.malformed_grant_is_refused`.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | Red | tests/Antiphon.ServerStack.Tests | red-cache | `/*/*/RemoteScriptContractTests/C849_Prune_routes_refuse_cold_marker_with_full_seed_reason` | V-1 | Preview fails and prune passes | 2 | 1 | |
| CP-2 | Final | tests/Antiphon.ServerStack.Tests | cache | `/*/*/RemoteScriptContractTests/(C849_Prune_routes_refuse_cold_marker_with_full_seed_reason*)\|(C849_Saved_donor_rejects_unsafe_archives_empty_payload_and_busy_counters*)\|(C849_Prune_preview_is_read_only_and_bounded*)\|(C912_Cold_marker_has_distinct_validation_and_full_context_refusal*)\|(C875_Seed_removes_only_its_stage_on_exit*)\|(C0995_Deploy_temp_checks_host_absence_before_checkout*)\|(C1105_Deploy_parent_orders_checkout_and_boot_files_before_recycle*)\|(C849_Deploy_ordering_contract_is_pinned*)\|(C849_Deploy_temp_names_saved_import_when_seed_is_missing*)\|(C849_Deploy_temp_observes_inaccessible_docker_mountpoints_with_sudo*)` | V-1, V-2, R-1, R-2 | All named methods | 11 | 5 | |
| CP-3 | Final | tests/Antiphon.Tests.Checkpoints | receipts-slots | `/*/*/(CheckpointSourceExecutionTests*)\|(CheckpointSlotContractTests*)/*` | V-3, V-4 | Both classes | 11 | 4 | |
| CP-4 | Final | tests/Antiphon.Tests | guards | `/*/*/(AdvisoryChangePolicyTests*)\|(C1729LayeringGuardTests*)\|(MechanicalPcContractTests*)\|(NativeLinuxPolicyWitnessTests*)\|(ProcessSpawnLimitTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(TaskPlatformGuidanceTests*)\|(TestClassificationGuardTests*)\|(TestClassificationPolicyTests*)\|(TestLaneCategoryGuardTests*)/*` | R-2 | All named classes | 11 | 6 | |
| CP-5 | Final | tests/Antiphon.Tests.AssemblyCensus | census | `/*/*/CheckpointLaneCensusTests/*` | R-2 | Checkpoint process limiter census | 1 | 4 | |
| CP-6 | Final | tests/Antiphon.Agents.Pty.Tests | pty-limiter | `/*/*/ProcessSpawnLimitTests/*` | R-2 | Pty limiter roster | 1 | 2 | true |
| CP-7 | Final | tests/Antiphon.SessionRunner.Tests | runner-limiter | `/*/*/ProcessSpawnLimitTests/*` | R-2 | Runner limiter roster | 1 | 2 | |
| CP-8 | Final | tests/Antiphon.Tests.Invariants | cleanup | `/*/*/TestFixtureCleanupGuardTests/*` | R-2 | Test fixture cleanup guard | 1 | 2 | |
| CP-9 | Final | CP-4 | platform-roster | `/*/*/WindowsUnitPlatformAdmissionInvariantTests/C1210_Roster_closure_matches_source_gates` | R-2 | Native gate roster closure | 1 | 1 | |
| CP-10 | Final | n/a | bash-syntax | `bash -n scripts/c590-remote.sh` | R-2 | Exit zero | n/a | 1 | |
