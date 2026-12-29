# Six old-card repairs

The task starts at `3f8e2d247116923caee6fef984eaa6f1473f641b`. The dispositions and historical costs are in [the investigation](../../investigations/2026-12-28-old-cards-e.md).

## Verification design

| ID | Acceptance |
|---|---|
| V-1 | Selecting a DelegationSettings.cs change schedules C443 in its owning project. Run the class and retain its Windows backend obligation. |
| V-2 | Ordinary and Merge selection place independent and split test classes in their compiling projects, including each linked owner of the shared witness. Disk and pinned inputs agree. |
| V-3 | A fresh carried completion with a parent-only prompt stays open. An aged one settles unverified. Aged carried completions with destination receipts still confirm. |
| V-4 | A pending land note or its attempted row holds the seat. An expired note and its linked sent row cease to hold it. |
| V-5 | A nested selector fixture with a gitdir file or symlink reaches the full audit, prevents Ready without publication proof and removes nothing. |
| V-6 | The handoff docs describe the ordinary and handoff ordering, the overdue and historical-gap conditions and the predecessor 403. Verify against the current admission and endpoint implementations. |
| V-7 | The child POST with the original request digest and a foreign binding returns 409 handoff_child_mismatch. |
| R-1 | Run the named policy, platform, layering and mechanical contract guards. |
| R-2 | Run the impact-table rows whose globs match the task range. Keep Windows filters pending until native receipts exist. |

Manual acceptance includes the V-6 source comparison, diff-scoped selector output, evidence-diff at the task base and merge-tree against fetched master. No full assembly is required. Build each project in its native output and reuse it for rows sharing source and properties. The C443 class and fixture preview invoke real Git. The new receipt, seat and handoff cases reuse isolated schemas. The preview uses only private fixture paths. SourceLanding positive controls stay pending. Each row below binds a future method-scoped red, restore and green cycle.

| PC | Defect to reintroduce | Test method and result expected on red |
|---|---|---|
| PC-1 | Drop the DelegationSettings glob | `C1858_DelegationSettings_selects_the_worktree_lock_outcomes` loses the C443 row. |
| PC-2 | Restrict the physical project scan to catalog remainders | `C1847_split_tests_and_shared_sources_select_their_compiling_projects` loses the standalone project owners in ordinary and Merge selections. |
| PC-3 | Drop linked owners in ordinary selection | The ordinary argument of `C1847_split_tests_and_shared_sources_select_their_compiling_projects` loses the shared witness owners. |
| PC-4 | Let a parent prompt suppress expiry for a carried row | The aged parent-only argument of `C0747_Carried_completion_confirms_on_the_session_it_was_typed_to` stays open. The aged destination-receipt control confirms. |
| PC-5 | Count an expired land note as pending | The unlinked argument of `Expired_note_and_its_sent_row_stop_holding_the_seat` retains the hold. |
| PC-6 | Count the expired note’s attempted queue row as pending | The sent argument of `Expired_note_and_its_sent_row_stop_holding_the_seat` retains the hold. |
| PC-7 | Admit an indirect Git directory to the selector fixture exception | Both arguments of `Selector_fixture_with_indirect_git_directory_requires_publication_proof` must reject the disposable classifier, with separate gitfile and symlink results. |
| PC-8 | Recover a child whose role differs from the action | `C1840_ChildPostRejectsMismatchedBinding` gets a success response instead of the 409. |

### Cost

The planned Linux row costs are scheduling estimates. They include a warm native build when a project first appears and exclude broker admission. Historical investigation timings were 269 seconds for a Linux Antiphon.Tests build and two focused runs of 11 cases. The ServerStack row bounds the expensive shell work to the two new variants and eight adjacent selector cases. The main integration selector is bounded to the named C443, land and handoff classes. The policy sweep reads files and assembly metadata. There is no unbounded class selection.

Windows execution is owed for the C443 modern and inbox backends and the impact table's Windows-only `AgentTaskLandDeliveryE2ETests` row. The nested Git directory cases are Linux-only. The project owner change runs through the CLI, which rebuilds its launcher from source. The server and runner have no activation step in this Code task.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---|---|
| CP-1 | all | tests/Antiphon.Tests | integration | `/*/*/(AgentTaskWorktreeLockOutcomeTests*)\|(C0747LandReceiptReplayTests*)\|(PipelineHandoffPilotTests*)\|(AgentTaskLandNotificationRecoveryTests*)\|(PreDispatchFailureDeliveryTests*)\|(ReceiptScanDestinationIntegrationTests*)/*` | V-1, V-3, V-7, R-2 | all listed, 0 failed | 6 | 10 | true |
| CP-2 | all | CP-1 | policy | `/*/*/(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(TestLaneCategoryGuardTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)/*` | R-1, R-2 | all listed, 0 failed | 9 | 4 | true |
| CP-3 | all | tests/Antiphon.Tests.Scripts | selector | `/*/*/(ImpactedClassesSelectorTests*)\|(ImpactedClassesCensusTests*)\|(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)/*` | V-1, V-2, R-2 | all listed, 0 failed | 4 | 5 | true |
| CP-4 | all | tests/Antiphon.Server.Persistence.Tests | persistence | `/*/*/(Phase9TerminalRunnerSeatReleaseStoreTests*)\|(AppDbContextModelTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)/*` | V-4, R-2 | all listed, 0 failed | 3 | 4 | true |
| CP-5 | all | tests/Antiphon.ServerStack.Tests | nested-git | `/*/*/VolumeRetirementContentTests/(Selector_fixture_with_indirect_git_directory_requires_publication_proof*)\|(Selector_fixture_requires_ignored_scratch_no_remote_and_safe_parent*)` | V-5, R-2 | all listed, 0 failed | 10 | 4 | true |
| CP-6 | all | tests/Antiphon.Server.LandDelivery.Tests | land-delivery | `/*/*/(AgentTaskLandHeldNotificationTests*)\|(AgentTaskLandNotificationParkFollowUpTests*)\|(AgentTaskLandNotificationPersistenceTests*)\|(AgentTaskLandNotificationReconcileLoadTests*)\|(AgentTaskLandNotificationRescanTests*)\|(AgentTaskLandReceiptTests*)\|(AgentTaskLandReceiptWatermarkSafetyTests*)\|(AgentTaskLandReceiptWatermarkTests*)/*` | V-3, R-2 | all listed, 0 failed | 8 | 6 | true |
| CP-7 | all | tests/Antiphon.Server.ReceiptScan.Tests | receipt-scan | `/*/*/(LandNotificationDestinationUnitTests*)\|(LandReceiptScanCacheTests*)/*` | V-3, R-2 | all listed, 0 failed | 2 | 4 | true |
| CP-8 | all | tests/Antiphon.Server.Expectations.Tests | expectations | `/*/*/ExpectationDebtTests/*` | V-3, R-2 | all listed, 0 failed | 1 | 4 | true |
| CP-9 | all | tests/Antiphon.E2E | delivery-probe | `/*/*/LandDeliveryFixtureProbeTests/*` | R-2 | all listed, 0 failed | 1 | 6 | true |
| CP-10 | all | tests/Antiphon.Tests.Invariants | source-guards | `/*/*/(TestFixtureCleanupGuardTests*)\|(DerivedImpactIndexInvariantTests*)/*` | R-1, R-2 | all listed, 0 failed | 2 | 4 | true |
