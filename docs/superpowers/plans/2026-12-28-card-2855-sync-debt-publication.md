# CARD-2855 settlement sync debt publication verification

The [attention investigation](../../investigations/2026-12-28-attention-list.md#3-when-each-kind-may-end) sets the settlement rule. Use the existing timed debt sweep and its revision fence. Store publication as Superseded with a distinct reason. The desktop confirmation fields retain their meaning.

- V-1. A clean desktop's held debt ends for an exact ancestor of origin/master. An unpublished or unreadable source stays Held.
- V-2. A rewrite counts only with a confirmed landing of the same original source to origin/master. Desktop-only files and commits keep the debt visible.
- V-3. Run the CARD-2833 scale probe before and after on the identical seed. Compare HTTP and service timings, SQL count and feed shape. Verify the request still reads only stored debt state.
- R-1. Run the full affected settlement-recovery class and the debt attention projection. Existing pending, exhausted, release and abandonment behavior stays covered.
- R-2. Run the named guard batch and matching impacted-classes selections, evidence-diff and merge-tree. Build the changed projects once with analyzers enabled.
- V-4. Read the live attention and task evidence to count conclusively eligible rows where the API can establish both publication and desktop safety.

The [mutation candidate](../mutations/2026-12-28-card-2855-sync-debt-candidate.md) lists PC-1 through PC-8 and their arguments. All controls await SourceLanding Mutation.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Environment |
|---|---|---|---|---|---|---|---|---|---|
| CP-1 | red | tests/Antiphon.Tests | recovery | `/*/*/SettlementSyncRecoveryTests/C2855_MasterPublicationEndsOnlyTheDebtWithoutLocalResidue` | V-1, V-2 | Three intended assertion failures | 10 | 5 | |
| CP-2 | red, green | tests/Antiphon.Server.TeamHome.Tests | scale | `/*/*/AttentionScaleProbeTests/Time_card_linked_Reviews_over_HTTP` | V-3 | Full CARD-2833 seed | 1 | 5 | `ANTIPHON_ATTENTION_SCALE=1` |
| CP-3 | green | tests/Antiphon.Tests | recovery | `/*/*/SettlementSyncRecoveryTests/*` | V-1, V-2, R-1 | Pass | 10 | 8 | |
| CP-4 | green | tests/Antiphon.Server.Attention.Tests | attention | `/*/*/SettlementSyncDebtAttentionTests/*` | R-1 | Pass | 1 | 3 | |
| CP-5 | green | tests/Antiphon.Tests | guards | `/*/*/(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(TestLaneCategoryGuardTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)/*` | R-2 | Pass | 9 | 5 | |
| CP-6 | green | tests/Antiphon.Tests | adjacent | `/*/*/(C2531HeldSyncDebtTests*)\|(SettlementSyncRecoveryUnitTests*)\|(SettlementSyncDebtLandingTests*)\|(DispatcherSweepLifetimeRegistrationTests*)/*` | R-1 | Pass | 4 | 5 | |
| CP-7 | green | tests/Antiphon.Server.Persistence.Tests | model | `/*/*/(AppDbContextModelTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)/*` | R-2, persistence-model-checks | Pass | 2 | 4 | |
| CP-8 | green | tests/Antiphon.Tests.Invariants | fixture | `/*/*/TestFixtureCleanupGuardTests/*` | R-2, test-fixture-cleanup | Pass | 1 | 1 | |
