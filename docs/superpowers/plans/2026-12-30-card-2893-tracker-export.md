# CARD-2893 GitHub issue creation

Base `8664a49c23e7130746303f47baae7f581daf6d09`. The invariant is one GitHub issue per card across interrupted and overlapping explicit syncs. Use GitHub's existing card GUID marker. All GitHub traffic in verification goes to an in-process fake.

## Verification design

- V-1 covers a failed link save followed by a capped list or a 502 on page 2. Verify one remote issue before and after the failed listing, one suppression notice, and relinking on the next complete run. CP-1 is the pre-fix witness.
- V-2 covers fresh exports on an incomplete run and recovery on the next complete run.
- V-3 covers a pending create, recovery of a marked closed issue, and fail-closed behavior while the marker is missing or lookup fails.
- V-4 covers two board-button requests and a global sync overlapping a board-button request on the same board.
- V-5 covers a failed attempt save and two contexts competing to save the same claim.
- R-1 covers YAML activation, existing orphan markers, linked-issue state and comments, and the read-only tick.
- R-2 covers the named policy and contract guards, layering, the persistence model and the derived impact index.

Review amendment: the claim is released 15 minutes after the attempt when the recovery listing finds no marker, and the page limit of that listing no longer blocks the board (GitHub lists the newest issues first). Without this a refused POST, or a stop before it, held the card for ever.

The claim is an audit row with the card GUID as its primary key. The audit retention pass clears old full content and preserves the row. The export commits its claim before the remote POST. A later complete run uses the active issue list and, when an eligible card still has a claim and lacks a link, one bounded all-states listing for the board. A missing marker leaves the card held for 15 minutes. Existing board-level serialization handles the two sync endpoints.

The red scope is one named method with two arguments. Final uses the exact filters below. No class has unbounded impact. Build estimates include native incremental output reuse and exclude slot admission. Use one analyzer-enabled build of the TrackerSync project at the end.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Environment |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S1 | `tests/Antiphon.Server.TrackerSync.Tests` | pre-fix | `/*/*/TrackerBidirectionalSyncTests/An_incomplete_list_does_not_create_a_second_issue_after_a_lost_link_save` | V-1 | 2 assertion failures on duplicate issue | 2 | 8 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-2 | S2 | `tests/Antiphon.Server.TrackerSync.Tests` | tracker-sync | `/*/*/(TrackerBidirectionalSyncTests*)\|(TrackerSyncEndpointTests*)\|(IssueTrackerAdapterTests*)\|(ExternalTrackerSyncIdentifierTests*)\|(ExternalTrackerSyncImportanceProvenanceTests*)\|(ExternalTrackerSyncLandingColumnTests*)\|(ExternalTrackerSyncUnitTests*)\|(WorkflowTrackerActivationTests*)/*` | V-1, V-2, V-3, V-4, V-5, R-1 | named classes, 0 failed | 8 | 5 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-3 | S2 | `tests/Antiphon.Tests` | callers-and-guards | `/*/*/(GitHubReviewPickupAdmissionTests*)\|(CardVerificationPolicyTests*)\|(CardTaskSettlementTests*)\|(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(TestLaneCategoryGuardTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)/*` | R-1, R-2 | named classes, 0 failed | 12 | 7 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-4 | S2 | `tests/Antiphon.Server.Orchestrator.Tests` | tracker-tick | `/*/*/(OrchestratorTrackerCadenceTests*)\|(OrchestratorServiceIntegrationTests*)/*` | R-1 | named classes, 0 failed | 2 | 5 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-5 | S2 | `tests/Antiphon.Server.Persistence.Tests` | tracker-store-and-model | `/*/*/(Phase9TrackerBidirectionalSyncStoreTests*)\|(AppDbContextModelTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)/*` | V-5, R-2 | named classes, 0 failed | 3 | 4 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-6 | S2 | `tests/Antiphon.Server.StackContracts.Tests` | tracker-import | `/*/*/WorktreeDefaultCallerTests/TrackerImportDoesNotLaunch` | R-1 | named method, 0 failed | 1 | 3 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-7 | S2 | `tests/Antiphon.Tests.Invariants` | impact-index-and-cleanup | `/*/*/(DerivedImpactIndexInvariantTests*)\|(TestFixtureCleanupGuardTests*)/*` | R-2 | named classes, 0 failed | 4 | 3 | TUNIT_DISABLE_JSON_REPORT=true |
