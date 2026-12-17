# CARD-2590 slice B repair after Review c5071fb7

The original task-2f29b055 plan covers CP-1 through CP-5. Review used CP-6 through CP-14. This repair covers the two Git contract classes directly affected by the three findings. V-2 requires one hardened root query per removal, with the outer index unable to authorize deletion of an inner checkout. R-1 requires refusal before mutation, retention of a staged file and its repository during preview and removal, and successful fixture teardown. Master’s differential class exercises the tracked index cache, the shared test model and exact matching of missing ancestors. Check the corresponding corrupt-index refusal and the journal fixture before adapting their contracts. Repeat the original CP-3 and CP-4 on the final SHA for V-1, V-2, V-3 and R-1 because the lookup is shared with writes and scheduled cleanup.

## Performance budget

Each row uses a separate build and one combined filter. Allow three minutes for build and a minute for the tests as provisional Linux estimates. Record the two samples, slot waits, phase times and test durations in the checkpoint reports and TRX. Unobserved phases are unknown. No new timeout or shared service. Each destructive case needs a fresh, independently owned tree. Exercise both Git directory and Git file layouts.

The OS checker rejects interpolated strings elsewhere in the upstream test file. The direct witness therefore lives in a partial class, exercises the native tracked index and checks one outer lookup. CP-21 and CP-22 cover this witness and the matching master fixture census. CP-23 through CP-25 repeat CP-19, CP-3 and CP-4 with fresh outputs for the same final source. Keep the contracts builds in separate runs to prevent automatic coalescing.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-15 | S1 | `tests/Antiphon.Tests.Checkpoints.Contracts -> bin-c2590-repair-red/` | git-red | `/*/*/(CheckpointAdmissionGitContractTests*)\|(SafeDeleteTrackedPathDifferentialTests*)/*` | V-2 R-1 | nested repositories admitted, stale query count and spelling fixture teardown fail | 15 | 4 |
| CP-16 | S2 | `tests/Antiphon.Tests.Checkpoints.Contracts -> bin-c2590-repair-green/` | git-green | `/*/*/(CheckpointAdmissionGitContractTests*)\|(SafeDeleteTrackedPathDifferentialTests*)/*` | V-2 R-1 | all listed, 0 failed | 18 | 4 |
| CP-17 | S3 | `tests/Antiphon.Tests.Checkpoints.Contracts -> bin-c2590-index-red/` | index-red | `/*/*/OutputCleanupContractTests/corrupted_git_metadata_refuses_cleanup_and_keeps_the_file` | R-1 | old refusal name conflicts with the tracked index reader | 1 | 3 |
| CP-18 | S3 | `tests/Antiphon.Tests -> bin-c2590-journal-red/` | journal-red | `/*/*/HostCleanupCheckpointCustodyTests/Append_to_a_missing_file_checks_once_before_its_temporary` | V-1 | check the old absolute fixture listing against the exact ancestor query | 1 | 6 |
| CP-19 | S2 | `tests/Antiphon.Tests.Checkpoints.Contracts -> bin-c2590-index-green/` | index-green | `/*/*/OutputCleanupContractTests/corrupted_git_metadata_refuses_cleanup_and_keeps_the_file` | R-1 | one refusal and no deletion | 1 | 3 |
| CP-20 | S4 | `tests/Antiphon.Tests.Invariants -> bin-c2590-fixture-red/` | fixture-red | `/*/*/TestFixtureCleanupGuardTests/Git_fixtures_use_read_only_safe_directory_cleanup` | R-1 | check the two tracked-folder stimuli before taking the matching master entry | 1 | 2 |
| CP-21 | S5 | `tests/Antiphon.Tests.Invariants -> bin-c2590-fixture-tip/` | fixture-tip | `/*/*/TestFixtureCleanupGuardTests/Git_fixtures_use_read_only_safe_directory_cleanup` | R-1 | zero fixture teardown violations | 1 | 2 |
| CP-22 | S5 | `tests/Antiphon.Tests.Checkpoints.Contracts -> bin-c2590-native-tip/` | native-git | `/*/*/(CheckpointAdmissionGitContractTests*)\|(SafeDeleteTrackedPathDifferentialTests*)/*` | V-2 R-1 | all listed including four native ledger cases, 0 failed | 18 | 4 |
| CP-23 | S6 | `tests/Antiphon.Tests.Checkpoints.Contracts -> bin-c2590-index-tip/` | index-tip | `/*/*/OutputCleanupContractTests/corrupted_git_metadata_refuses_cleanup_and_keeps_the_file` | R-1 | one refusal and no deletion | 1 | 3 |
| CP-24 | S6 | `tests/Antiphon.Tests -> bin-c2590-custody-tip/` | custody-tip | `/*/*/(HostCleanupCheckpointCustodyTests*)\|(HostCleanupCheckpointReceiptTests*)\|(CheckpointPerEntryRefusalReasonTests*)/*` | V-1 V-2 V-3 R-1 | all listed, 0 failed | 29 | 6 |
| CP-25 | S6 | `tests/Antiphon.Tests.Checkpoints -> bin-c2590-outputs-tip/` | outputs-tip | `/*/*/OutputCleanupTests/*` | V-2 R-1 | all listed, 0 failed | 46 | 3 |
