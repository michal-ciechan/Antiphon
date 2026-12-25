# CARD-2571 fix-check reply recovery

Task `714e74e0` starts at `efec8dff89250caa321951f2250c8eca3d07f269`.
The first twelve commits carry the reviewed fix-check work. The two CP-1 cases at
`9f34070c6b015376257875981f30279b39648e23` each observed two writes with the same marker.
Run the table on the repair with `scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-16-card-2571-reply-recovery-checkpoints.md --expected-source-sha "$(git rev-parse HEAD)"`.
Use a fresh output name on a later run when retained outputs exist.

## Verification design

- V-1 checks same-head verification without another round. V-2 checks command trust and deduplication. V-3 checks author claims on push.
- R-1 covers excluded and wrapped claims. R-2 covers retained dispositions, deduplication, interrupted publication and resolution. R-3 checks refusal on closed runs.
- R-4 and R-5 cover fixture cleanup and API contract snapshots. CP-2 combines the layering and category checks with the Final policy, mechanical and platform checks.
- R-6 interrupts a fixed reply after host acceptance. With either a missing author (`ghost`) or a changed posting account, expect one host write, two durable attempts, no acknowledgement, no resolution and failed sync on both event and finding. Verified authors still recover in CP-9. CP-9 also covers C282 at the merge gate and all CARD-2571 polling cases.
- The production adapter and store already expose the sentinel and a transaction that rolls back an uncommitted receipt. No migration, OS branch, startup change or manual environment is required. Mutation discovery and all controls remain pending.

CP-1, CP-9, CP-14 and CP-2 share the polling project build. The two recovery cases use the existing shared host and independent PRs. Estimates are provisional for this checkout, based on the first build and the previous repair runs. Retain the runner's build, slot, test and phase timing with the TRX. No full assembly or Unit lane is selected.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | repair | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2571-714e-main-rw-cp-1/` | reply-ownership | `/*/*/ReviewPollingApiTests/C2571_an_ambiguous_reply_marker_prevents_reposting_and_acknowledgement` | R-6 | all listed, 0 failed/skipped | 2 | 8 |
| CP-9 | repair | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2571-714e-main-rw-cp-9/` | polling | `/*/*/ReviewPollingApiTests/*` | V-1, V-2, V-3, R-1, R-2, R-3, R-6, C282 | all listed, 0 failed/skipped | 79 | 4 |
| CP-14 | repair | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2571-714e-main-rw-cp-14/` | reply-and-host | `/*/*/(ReviewReplyIntentsTests*)|(GitHubCodeHostTests*)/*` | R-1, R-2 | all listed, 0 failed/skipped | 66 | 1 |
| CP-2 | repair | tests/Antiphon.Tests -> bin-c2571-714e-main/ | final-guards | `/*/*/(C1729LayeringGuardTests*)|(TestLaneCategoryGuardTests*)|(TestClassificationPolicyTests*)|(TestClassificationGuardTests*)|(SlowTestRegistryMergeTests*)|(SlowTestTripwireTests*)|(NativeLinuxPolicyWitnessTests*)|(MechanicalPcContractTests*)|(TaskPlatformGuidanceTests*)/*` | Final guards | all listed, 0 failed/skipped | 86 | 2 |
| CP-8 | repair | `tests/Antiphon.Server.Review.Tests -> bin-c2571-714e-review/` | verify-and-sync | `/*/*/(ReviewFixVerifierTests*)\|(ReviewFindingSyncUnitTests*)/*` | V-3, R-1, R-2 | all listed, 0 failed/skipped | 36 | 3 |
| CP-13 | repair | `tests/Antiphon.Server.Persistence.Tests -> bin-c2571-714e-store/` | stores-and-model | `/*/*/(AppDbContextModelTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)\|(Phase9ReviewFindingSyncStoreTests*)\|(Phase9ReviewPollingStoreTests*)\|(Phase9ReviewServiceStoreTests*)\|(ReviewTriggerStoreTests*)/*` | V-1, R-2, persistence | all listed, 0 failed/skipped | 30 | 4 |
| CP-3 | repair | `tests/Antiphon.Tests.Invariants -> bin-c2571-714e-fixtures/` | fixture-cleanup | `/*/*/TestFixtureCleanupGuardTests/*` | R-4 | all listed, 0 failed/skipped | 1 | 1 |
| CP-4 | repair | `tests/Antiphon.E2E -> bin-c2571-714e-contract/` | contract | `/*/*/ContractSnapshotTests/*` | R-5 | all listed, 0 failed/skipped | 8 | 4 |
