# CARD-2869 private staging for PostgreSQL snapshots

Use the Windows user profile as the base for the single snapshot default. Preserve the
existing Linux resolution, explicit override and admission checks. Let the Windows
PowerShell child of the Windmill job take the snapshot command's default. The existing
failure post covers `staging-parent`.

## Verification design

- V-1 shows that the old writable parent is refused with exit 3 before any Docker
  call and that the Windows default publishes through the profile staging root,
  removes its run directory and preserves the file in the old root.
- V-2 shows that an explicit safe Windows path wins and that the real Linux
  platform retains the per-user local data path and current temporary fallback.
- V-3 shows that the scheduled child receives plain, execute, OneDrive and target
  options with staging omitted, and that exit 3 `staging-parent` reaches the sender
  with the selected source. Read the checked-in registration pair and launcher for
  the source of the schedule and its release path.
- V-4 is the native Windows follow-up owed on the reviewed source. Run
  `/*/*/PostgresSnapshotTests/Default_staging_uses_the_real_platform_and_folder_resolver`
  and `/*/*/PostgresSnapshotTests/Windows_private_directory_is_created_with_a_protected_caller_only_dacl`
  in `tests/Antiphon.Desktop.Tests`. Budget one shared analyzer build and under a minute
  for both methods. Confirm the first scheduled receipt after release separately.
- R-1 covers the named impact classes for the nightly library.
- R-2 covers the bounded classification, mechanical contract, platform guidance
  and layering guards requested in the Final brief.
- R-3 covers whole-task evidence-diff and a clean merge-tree against fetched master.

The new cases start no native children. The backup run and alert use in-process
recorders, an isolated temporary tree, a short synthetic ACL and the existing
fake clock. No database, broker, shell or full test lane is needed. The named
guard classes cover repository classification, mechanical contracts and dependency
boundaries. Their repository scans and the nightly fixture classes retain their
existing input scope.

PC-1 restores the Windows LocalApplicationData staging default. The exact method
`Windows_default_bypasses_the_writable_local_app_data_parent` must report exit 3
where it expects 0. PC-2 adds the fixed staging argument back to the scheduled
child. `A_passing_child_posts_its_size_cloud_state_and_source` must fail its
child-arguments assertion. PC-3 ignores the explicit path in plain mode.
`Explicit_safe_staging_wins_on_Windows` must fail the staging-placement assertion.
SourceLanding Mutation owns each red/restore/green cycle.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---|---|
| CP-1 | S1 | tests/Antiphon.Desktop.Tests | red-default | `/*/*/PostgresSnapshotTests/Windows_default_bypasses_the_writable_local_app_data_parent` | V-1 | Windows_default_bypasses_the_writable_local_app_data_parent | 1 | 5 |
| CP-2 | S1 | CP-1 | red-job | `/*/*/PostgresSnapshotJobTests/A_passing_child_posts_its_size_cloud_state_and_source` | V-3 | A_passing_child_posts_its_size_cloud_state_and_source | 1 | 1 |
| CP-3 | S2 | tests/Antiphon.Desktop.Tests | snapshot | `/*/*/(PostgresSnapshotTests*)\|(PostgresSnapshotJobTests*)/*` | V-1, V-2, V-3 | PostgresSnapshotTests, PostgresSnapshotJobTests | 2 | 6 |
| CP-4 | S2 | tests/Antiphon.Tests.Scripts | nightly-impact | `/*/*/(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)/*` | R-1 | LiveLaneRunnerTests, NightlyCoreGoldenTests | 2 | 6 |
| CP-5 | S2 | tests/Antiphon.Tests | guards | `/*/*/(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(TestLaneCategoryGuardTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)/*` | R-2 | TestClassificationPolicyTests, TestClassificationGuardTests, SlowTestRegistryMergeTests, SlowTestTripwireTests, NativeLinuxPolicyWitnessTests, TestLaneCategoryGuardTests, MechanicalPcContractTests, TaskPlatformGuidanceTests, C1729LayeringGuardTests | 9 | 8 |
