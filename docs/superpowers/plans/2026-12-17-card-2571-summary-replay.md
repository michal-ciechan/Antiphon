# CARD-2571 summary replay after Review 0e7adf46

Base `2761b0ceefe3fd11aa4abb131e3724af05cb132b`. Run
`scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-17-card-2571-summary-replay.md --after red --expected-source-sha "$(git rev-parse HEAD)"`
on the group of four separate test commits before any production change. CP-25 (`--after queues`) isolates
the queue witnesses after separating summary reads from the thread sync login read. Use `--after repair` after the four fixes.
CP-24 repeats the red selection. CP-9 includes every earlier polling regression, including CP-18 through CP-22 from
[the publication repair](2026-12-17-card-2571-publication-repair.md).

## Verification design

V-1 same-head checks, V-2 trusted commands, V-3 author claims, R-1 claim filters, R-2 publication and resolution,
R-3 closed runs, R-6 ambiguous thread markers, R-7 interrupted HTTP sends, R-8 command recovery, R-9 listing caps,
R-10 post budgets and C282 remain in CP-9. R-4 and R-5 cover fixture cleanup and API contracts.

- R-11 checks exact stored command content, verdict and command tags, a single audit suffix and pre-tag commands.
  A verified author quoting an unrelated marker cannot earn a receipt or authorize a resend.
- R-12 loses the fifth post response and moves the accepted comment across an offset boundary in the GitHub adapter.
  Overlap or deletion must defer both posting and acknowledgement. Stable recovery must confirm the original.
- R-13 puts 20 older unresolvable summaries before a healthy delivery in each queue. Six failed reconciliation
  reads stop automatic selection without spending a post. A later pass must reach the healthy delivery.
- R-14 covers explicit checks after decisive verdicts, blocked reads and legacy commands. Preserve original content
  and check host acceptance under the delivery lock. Ambiguous associations and other heads must stay pending.

No new OS branch, startup path or separate manual environment. All positive controls and discovery stay pending for Mutation.

## Interface placement

Master's #321 added an incremental PR refresh at the same insertion points as the new delivery read.
Group the delivery method and audited forwarding method with write evidence instead. The signatures,
implementations and mandatory complete-history contract stay unchanged. CP-26 and CP-27 add the remaining
pre-land impact classes for the two declaration moves. The 54 capped readers belong to rc qualification.
On this final commit run the repair rows in two groups (`--rows CP-9,CP-14,CP-2,CP-26`
and `--rows CP-3,CP-4,CP-13,CP-8,CP-27`). CP-9 contains all 19 focused CP-24 cases already proven
separately on the behavioral fix. The extra cases share the existing builds and class fixtures. Budget
another eight minutes provisionally for the application readers and two for review readers.

## Recovery

This supersedes the exhausted delivery instructions in the earlier publication plan. Check the delivery's
`ReviewPollingCommandClaims` row for its stored reply, null acknowledgement and five or more send attempts.
For reconciliation failures, a separate row on the same repository and PR has the delivery ID prefixed by
`fix-read:`, a null reply, the last read failure time in `ClaimedAt` and the failure count in `AckAttempts`.
Six failures suspend automatic delivery. A receipt on the original delivery settles it.

Repeat the authorized fix check on the same open run and head, via HTTP or a trusted PR command. When there
is no new summary, it selects one pending delivery, preferring the requested verdict if available. It uses
the same claim lock and checks host acceptance before posting the original reply. For a pre-tag command,
only a unique remaining command and verdict key across the whole PR establish the association. Ambiguous
legacy associations stay pending. Conflicting markers or incomplete history cannot authorize a post or receipt.

## Performance budget

Use the shared polling host with separate PRs, fresh request scopes, scripted HTTP and real PostgreSQL. No CLI launches
per case or timeout changes. Prior Review measured 22m40s for the combined group. Estimates are provisional for
CARD-2571, based on the previous plan's 744s cold main build and a minute for the focused selection. Run the
additional projects separately if needed. Keep build and slot timings, TRX and available phases in the checkpoint
directory. Unmeasured phases are unknown.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-25 | queues | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2571-2405-queues/` | queue-red | `/*/*/ReviewPollingApiTests/C2571_failed_reads_cannot_starve_the_next_summary` | R-13 separate thread sync reads | healthy claim stranded before fix | 2 | 14 |
| CP-23 | red | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2571-2405-red/` | blockers | `/*/*/ReviewPollingApiTests/(C2571_quoted_command_tags_cannot_acknowledge_a_summary*)|(C2571_exhausted_replay_defers_on_a_moving_github_listing*)|(C2571_failed_reads_cannot_starve_the_next_summary*)|(C2571_explicit_check_replays_the_original_exhausted_delivery*)` | R-11 to R-14 | four defects before repair | 19 | 14 |
| CP-24 | repair | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2571-2405-tip-green-rw-cp-24/` | blockers | `/*/*/ReviewPollingApiTests/(C2571_quoted_command_tags_cannot_acknowledge_a_summary*)|(C2571_exhausted_replay_defers_on_a_moving_github_listing*)|(C2571_failed_reads_cannot_starve_the_next_summary*)|(C2571_explicit_check_replays_the_original_exhausted_delivery*)` | R-11 to R-14 | 0 failed/skipped | 19 | 14 |
| CP-9 | repair | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2571-2405-tip-green-rw-cp-9/` | polling | `/*/*/ReviewPollingApiTests/*` | V-1, V-2, V-3, R-1, R-2, R-3, R-6 to R-14, C282 | 0 failed/skipped | 115 | 3 |
| CP-14 | repair | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2571-2405-tip-green-rw-cp-14/` | github | `/*/*/GitHubCodeHostTests/*` | R-9 | 0 failed/skipped | 45 | 1 |
| CP-2 | repair | tests/Antiphon.Tests -> bin-c2571-2405-tip-green/ | final-guards | `/*/*/(C1729LayeringGuardTests*)|(TestLaneCategoryGuardTests*)|(TestClassificationPolicyTests*)|(TestClassificationGuardTests*)|(SlowTestRegistryMergeTests*)|(SlowTestTripwireTests*)|(NativeLinuxPolicyWitnessTests*)|(MechanicalPcContractTests*)|(TaskPlatformGuidanceTests*)/*` | Final guards | all listed, 0 failed/skipped | 86 | 2 |
| CP-3 | repair | `tests/Antiphon.Tests.Invariants -> bin-c2571-2405-tip-fixtures/` | fixture-cleanup | `/*/*/TestFixtureCleanupGuardTests/*` | R-4 | all listed, 0 failed/skipped | 1 | 1 |
| CP-4 | repair | `tests/Antiphon.E2E -> bin-c2571-2405-tip-contract/` | contract | `/*/*/ContractSnapshotTests/*` | R-5 | all listed, 0 failed/skipped | 8 | 4 |
| CP-13 | repair | `tests/Antiphon.Server.Persistence.Tests -> bin-c2571-2405-tip-store/` | claims-and-model | `/*/*/(AppDbContextModelTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)\|(Phase9ReviewPollingStoreTests*)/*` | R-10, persistence | 0 failed/skipped | 14 | 4 |
| CP-8 | repair | `tests/Antiphon.Server.Review.Tests -> bin-c2571-2405-tip-review/` | adapter-impact | `/*/*/(GitHubThreadResolutionTests*)\|(ReviewChecksWaitTests*)\|(ReviewConversationRepliesTests*)/*` | related host calls | 0 failed/skipped | 3 | 3 |
| CP-26 | repair | tests/Antiphon.Tests -> bin-c2571-2405-tip-green/ | host-readers | `/*/*/(ChangeUnitTests*)|(ReviewBotRoundLimitGateHoldTests*)|(ReviewCodeHostAuditTests*)|(ReviewConversationReplySyncTests*)|(ReviewEndToEndApiTests*)|(ReviewExecutorApiTests*)|(ReviewTriggerPolicyApiTests*)/*` | ICodeHost readers | 0 failed/skipped | 7 | 8 |
| CP-27 | repair | CP-8 | review-readers | `/*/*/(ReviewDeltaReviewedHeadTests*)\|(ReviewDependencyGraphTests*)\|(ReviewDiffSourceTests*)\|(ReviewFileConventionsTests*)\|(ReviewFixVerifierTests*)\|(ReviewIntakeResolverTests*)\|(ReviewLayerBundleTests*)\|(ReviewLayerDriftTests*)\|(ReviewPackageSourcesTests*)\|(ReviewShippedChangesTests*)\|(ReviewSizeTests*)\|(ReviewThreadRulesTests*)\|(ReviewThreadVerdictTests*)/*` | ICodeHost readers | 0 failed/skipped | 13 | 2 |
