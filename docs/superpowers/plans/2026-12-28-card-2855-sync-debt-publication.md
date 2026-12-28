# CARD-2855 settlement sync debt publication verification

The [attention investigation](../../investigations/2026-12-28-attention-list.md#3-when-each-kind-may-end) sets the settlement rule. Use the existing timed debt sweep and its revision fence. Store publication as Superseded with a distinct reason. The desktop confirmation fields retain their meaning.

- V-1. A clean desktop's held debt ends for an exact ancestor of origin/master. An unpublished or unreadable source stays Held.
- V-2. A rewrite counts only with a confirmed landing of the same original source to origin/master. Desktop-only files and commits keep the debt visible.
- V-3. Run the CARD-2833 scale probe before and after on the identical seed. Compare HTTP and service timings, SQL count and feed shape. Verify the request still reads only stored debt state.
- R-1. Run the full affected settlement-recovery class and the debt attention projection. Existing pending, exhausted, release and abandonment behavior stays covered.
- R-2. Run the named guard batch and matching impacted-classes selections, evidence-diff and merge-tree. Build the changed projects once with analyzers enabled.
- V-4. Read the live attention and task evidence to count conclusively eligible rows where the API can establish both publication and desktop safety.

The [mutation candidate](../mutations/2026-12-28-card-2855-sync-debt-candidate.md) lists PC-1 through PC-12 and their arguments. All controls await SourceLanding Mutation.

## R11 Code cost

The ten publication arguments share the existing Git tree template and PostgreSQL seed. Each case clones an isolated checkout and database schema. The fixture commits the source and constructs the rewrite in process. Warm cases issue three to six explicit Git commands for origin setup and before/after status, plus up to two production checkout status and index commands on a candidate. The head and common-directory reads use the existing in-process Git readers where their inputs are supported. Transport helpers for the explicit push/fetch and Git for Windows launcher children add to those command counts. At the standards estimate of 0.6 seconds per child, eight Git commands through a three-process launcher alone would cost about 14 seconds on Windows. Cleanup runs in process. The new red selection took 21.3 seconds of test wall time on the loaded Linux runner.

No case waits for a deadline. The existing fake clock fixes the due time, and the Git-only limiter admits independent repositories and schemas. The sweep selects at most 32 due rows in one SQL statement. It shares commit lookups and walks the difference from the recorded origin/master tracking tip once per repository. A complete receipt can settle a matching source and checkout HEAD without that walk. The walk stops after 4,096 unpublished commits, and status runs only for candidate checkouts. The HTTP feed keeps its existing database projection and starts no Git processes. The scale probe deliberately keeps its large seed, with the baseline spending 323.9 seconds in the test including setup.

CP-3, CP-5 and CP-6 share one verified build. The remaining checkpoints use the owning projects. The selection names the recovery, adjacent API and publication cases, affected model and projection classes, named guards and the scale method. No whole-assembly run or platform-selected product branch is required.

## Round 1 repair and R11 cost

D-1 restores the normal Pending fast-forward even for published sources. Only a successful hourly Held restamp can pass its new revision to publication. Rotate up to three rows per hour from the due batch. Allow two seconds per checkout for Git and eight seconds for the publication phase, including the shared ancestry walk and writes. Cancellation is cooperative. A synchronous filesystem or native call may overrun it. The dispatcher's outer sweep deadline remains in force.

D-2 requires proof for both HEAD and the task branch. An existing folder without a readable task tip stays Held. Read stash names once per repository. A stash on this branch or an unrecognizable stash record keeps the debt visible. An unrelated branch's stash allows a clean published checkout to clear.

The four extra CP-1 arguments share the original template and schema setup. Two create the local commit and switch HEAD in process. Two add one real Git stash each to check Git's branch label, about 1.8 seconds of launcher cost each on slow Windows before any helpers. The slow case uses the template's two existing folders and two rows. Its fake clock advances at the first status callback without sleeping or starting that child. The limit case uses four rows and one checkout, the smallest overflow. Each CP-9 case reaches one real clean status and up to one index command, about 3.6 seconds of launcher cost on Windows with in-process common-directory reads. No additional setup or teardown process is needed. The existing Git limiter admits independent clones and schemas. The tests check persisted state and deadlines. CP-1 and CP-9 share a build, and CP-3 covers both on green. CP-10 shares CP-3 for the impacted recovery callers. CP-11 uses the parking project. The repair red rows took 15.2 seconds of test wall time for CP-9 and about 1.0 to 1.2 seconds per extra CP-1 argument on Linux.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Environment |
|---|---|---|---|---|---|---|---|---|---|
| CP-1 | red | tests/Antiphon.Tests | recovery | `/*/*/SettlementSyncRecoveryTests/C2855_MasterPublicationEndsOnlyTheDebtWithoutLocalResidue` | V-1, V-2 | Pending, detached, switched and task stash fail on review tip | 14 | 5 | |
| CP-2 | red, green | tests/Antiphon.Server.TeamHome.Tests | scale | `/*/*/AttentionScaleProbeTests/Time_card_linked_Reviews_over_HTTP` | V-3 | Full CARD-2833 seed | 1 | 5 | `ANTIPHON_ATTENTION_SCALE=1` |
| CP-3 | green | tests/Antiphon.Tests | recovery | `/*/*/SettlementSyncRecoveryTests/*` | V-1, V-2, R-1 | Pass | 10 | 8 | |
| CP-4 | green | tests/Antiphon.Server.Attention.Tests | attention | `/*/*/SettlementSyncDebtAttentionTests/*` | R-1 | Pass | 1 | 3 | |
| CP-5 | green | CP-3 | guards | `/*/*/(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(TestLaneCategoryGuardTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)\|(RunnerBranchContractDocumentationTests*)/*` | R-2 | Pass | 10 | 5 | |
| CP-6 | green | CP-3 | adjacent | `/*/*/(C2531HeldSyncDebtTests*)\|(SettlementSyncRecoveryUnitTests*)\|(SettlementSyncDebtLandingTests*)\|(DispatcherSweepLifetimeRegistrationTests*)\|(C2531CheckoutDebtEpisodeTests*)/*` | R-1 | Pass | 5 | 5 | |
| CP-7 | green | tests/Antiphon.Server.Persistence.Tests | model | `/*/*/(AppDbContextModelTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)\|(Phase9SettlementAndMirrorStoreTests*)/*` | R-2, persistence-model-checks | Pass | 3 | 4 | |
| CP-8 | green | tests/Antiphon.Tests.Invariants | fixture | `/*/*/TestFixtureCleanupGuardTests/*` | R-2, test-fixture-cleanup | Pass | 1 | 1 | |
| CP-9 | red | CP-1 | recovery | `/*/*/SettlementSyncRecoveryTests/(C2855_SlowCheckoutCannotBlockItsNeighbour*)\|(C2855_PacesTheWholeBatchButLimitsPublicationWork*)` | D-1 | Three failures on review tip | 3 | 2 | |
| CP-10 | green | CP-3 | recovery | `/*/*/(C0824RefOnlyDebtTests*)\|(C2682PendingSlotReleaseTests*)/*` | R-2 | Pass | 2 | 4 | |
| CP-11 | green | tests/Antiphon.Server.TaskParking.Tests | recovery | `/*/*/BlockedTaskSyncRecoveryTests/*` | R-2 | Pass | 1 | 3 | |
