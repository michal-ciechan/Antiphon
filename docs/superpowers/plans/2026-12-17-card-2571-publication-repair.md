# CARD-2571 publication repair for Review a50db59c

Base `2a4ae92ec28e5759b9a22cfb2edb71e83a8ad24c`. Run the groups in order with
`scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-17-card-2571-publication-repair.md --after command --expected-source-sha "$(git rev-parse HEAD)"`.
Replace `command` with `history`, `exhaustion`, then `repair`. Pair a fix and the next independent red witness in one build. Final runs the affected class rows and guards with the new cases included.

## Verification design

- R-8 drives two independent pollers through a committed command, interrupts after acceptance and restarts with matching, missing or changed authors. A marker on another PR cannot suppress the initial command or earn a receipt after a failed send.
- R-9 exercises the GitHub adapter with a previously accepted marker on page eleven. A busy repository needs two PR pages. Ten full PR pages require deferral.
- R-10 covers failed listing and posting-login reads, bounded post failures, durable exhaustion, same-verdict recovery and replay after acceptance, using independent scopes against Postgres. A command-originated summary must also recover on a same-verdict HTTP request.
- CP-9 includes the [previous summary cases](2026-12-17-card-2571-summary-recovery-checkpoints.md), covering V-1 same head, V-2 trusted commands, V-3 author claims, R-1 excluded claims, R-2 publication, R-3 closed runs, R-6 thread ownership, R-7 interrupted HTTP delivery and C282. R-4 and R-5 retain fixture and API guards. No OS branch or separate manual environment. Mutation discovery and all positive controls remain pending.

## Exhausted delivery

On `ReviewPollingCommandClaims`, find a stored fix summary by its repository, PR and `fix-check:` verdict tag. A non-null reply with `AcknowledgedAt IS NULL` and `AckAttempts >= 5` is exhausted. The warning names the repository, PR, delivery ID and count. A listing or identity read failure rolls back the tentative increment. Each automatic pass still selects at most 20 pending rows per queue.

Repeat the manual check for the same run, head and verdicts to retry the original delivery once. The sender verifies PR history under the original claim lock before posting. A verified match earns the receipt, ambiguous ownership leaves it pending and a failed replay leaves automatic sends disabled. Acknowledged rows remain deduplicated. Commands keep the original comment tag and add the verdict tag for this lookup. Pre-tag command replies remain recognizable by their stored heading during ordinary pending recovery.

## Performance budget

Use the shared polling fixture, isolated PRs, scripted HTTP and no new CLI starts. Keep existing deadlines. A cold main build took 744s in Review a50db59c. Allow about 13 minutes plus a minute for a focused method or two for polling. Other estimates follow the previous plan. These are provisional samples for CARD-2571. Retain per-case TRX, build, slot waits and available phase timing under the checkpoint run. Unmeasured phases are unknown.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-18 | command | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2571-20dd-command/` | command | `/*/*/ReviewPollingApiTests/C2571_command_summary_requires_its_own_verified_receipt` | R-8 | duplicate or false receipts before fix | 6 | 14 |
| CP-19 | history | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2571-20dd-history/` | command-repair | `/*/*/ReviewPollingApiTests/C2571_command_summary_requires_its_own_verified_receipt` | R-8 | 0 failed/skipped | 6 | 14 |
| CP-20 | history | CP-19 | history | `/*/*/ReviewPollingApiTests/C2571_summary_never_reposts_beyond_the_github_listing_cap` | R-9 | duplicate before fix | 2 | 1 |
| CP-21 | exhaustion | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2571-20dd-exhaustion/` | history-repair | `/*/*/ReviewPollingApiTests/C2571_summary_never_reposts_beyond_the_github_listing_cap` | R-9 | 0 failed/skipped | 2 | 14 |
| CP-22 | exhaustion | CP-21 | exhaustion | `/*/*/ReviewPollingApiTests/C2571_summary_recovers_after_exhaustion` | R-10 | stranded before fix | 5 | 1 |
| CP-9 | repair | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2571-20dd-main-rw-cp-9/` | polling | `/*/*/ReviewPollingApiTests/*` | V-1, V-2, V-3, R-1, R-2, R-3, R-6 to R-10, C282 | 0 failed/skipped | 96 | 15 |
| CP-14 | repair | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2571-20dd-main-rw-cp-14/` | github | `/*/*/GitHubCodeHostTests/*` | R-9 | 0 failed/skipped | 45 | 1 |
| CP-2 | repair | tests/Antiphon.Tests -> bin-c2571-20dd-main/ | final-guards | `/*/*/(C1729LayeringGuardTests*)|(TestLaneCategoryGuardTests*)|(TestClassificationPolicyTests*)|(TestClassificationGuardTests*)|(SlowTestRegistryMergeTests*)|(SlowTestTripwireTests*)|(NativeLinuxPolicyWitnessTests*)|(MechanicalPcContractTests*)|(TaskPlatformGuidanceTests*)/*` | Final guards | all listed, 0 failed/skipped | 86 | 2 |
| CP-3 | repair | `tests/Antiphon.Tests.Invariants -> bin-c2571-20dd-fixtures/` | fixture-cleanup | `/*/*/TestFixtureCleanupGuardTests/*` | R-4 | all listed, 0 failed/skipped | 1 | 1 |
| CP-4 | repair | `tests/Antiphon.E2E -> bin-c2571-20dd-contract/` | contract | `/*/*/ContractSnapshotTests/*` | R-5 | all listed, 0 failed/skipped | 8 | 4 |
| CP-13 | repair | `tests/Antiphon.Server.Persistence.Tests -> bin-c2571-20dd-store/` | claims-and-model | `/*/*/(AppDbContextModelTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)\|(Phase9ReviewPollingStoreTests*)/*` | R-10, persistence | 0 failed/skipped | 14 | 4 |
