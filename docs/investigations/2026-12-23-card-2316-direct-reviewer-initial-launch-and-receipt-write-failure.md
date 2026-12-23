# CARD-2316 — Direct reviewer initial launch and receipt write failure

**Recommend closure.** Both reported CLI failures are fixed on `origin/master` at
`ba296189a7474b67865caabbe439722dfc591226`. On 2026-12-23 the configured
`GET /api/version` returned `1.0.0+ba296189a7474b67865caabbe439722dfc591226`.
The fix runs in the server. Closure needs no restart or runner rollout.

## Why the card still looked open

Antiphon board history shows only this dispatch on CARD-2316 (revision 1, no terminal
reason). CARD-2309 revision 5 records Code task `e1de8624`. Its stored report identifies
group C as CARD-2316. Final Review `af0d0c66` was clean at
`c076dc891f6ed9eb284bc7f2e5a416d7fa432a78`. Operation
`97aec1d9-17ff-4b27-8da2-4973d20b22a2` confirmed publication at
`80fb1a7ea50725e9aff11c440528bcd7b5274c21` on December 20. Both that commit and
CARD-2638's closing commit `30db3be0240d9db3b19135821de2e7ee241597b6` are ancestors
of the tested tip (`git merge-base --is-ancestor`, both exit 0).

## Failure and recovery

Paths below are relative to `server/Application/Review/` unless qualified.
The pre-fix lines refer to `ecfe8aefcd5b3eb0890e915f4c3c3fdbd3261dd6`.

1. **Lost launch acknowledgement.** The CLI started work at `CliReviewAgentRunner.cs:133-143`
   before the walk stored its returned handle at `Execution/ReviewReviewSteps.cs:549,648-654,753`.
   A rollback left nothing to poll or stop. Review `af0d0c66` reproduced a null reservation.
   The walk now commits the handle under the run lock before launch
   (`Execution/ReviewReviewSteps.cs:580-603`, `Execution/ReviewWalk.cs:222-234`).
   A repeat request polls the same call (`CliReviewAgentRunner.cs:136-144,162-165`).
2. **Lost completion receipt.** Polling marked a completed call `Taken` before commit.
   The executor failed the node on rollback, then `StopAsync` skipped the taken call
   (`ReviewWorkflowExecutor.cs:500`, `CliReviewAgentRunner.cs:203,221`). Review measured
   $0.000000 on the retired item for a $0.031 call. Refresh and close now recover
   usage only for open items, excluding committed completions
   (`ReviewService.cs:1086,1112-1113,1147-1149,1574-1575,1603`).
   Stop returns usage once, including a saved answer matching the run after restart
   (`CliReviewAgentRunner.cs:247-259,298-322`). The service books both totals in one
   transaction (`ReviewService.cs:1183-1197`, `server/Infrastructure/Data/ReviewServiceStore.cs:87-94,120-135`).
3. **Refresh overlap.** Code `e1de8624` measured a −$0.00125 run discrepancy when the next
   walk overwrote the stop increment. CARD-2638 fixed this by adding only the walk's
   pending cost to the stored total under the lock (`Execution/ReviewWalk.cs:230-233,258-267`,
   `server/Infrastructure/Data/ReviewWalkStore.cs:52-65`).

## Current evidence

Three TUnit runs through `scripts/antiphon build-slot` on the December 23 master
tip reported by the API. All 12 passed with zero failures, skips or retries.

| UTC | Project | Selection | Passed |
| --- | --- | --- | --- |
| 15:50:31 | Antiphon.Server.ReviewWeb.Tests | `ReviewEndToEndApiTests` with `C2316_*` and `C279_*` | 4/4 |
| 15:51:27 | Antiphon.Server.Persistence.Tests | `Phase9ReviewWalkStoreTests/C2638_*` | 2/2 |
| 15:52:25 | Antiphon.Server.Review.Tests | `C2316_*` in ReviewSupersededUsageTests, ReviewAgentAnswerRecoveryTests and ApiReviewAgentRunnerTests | 6/6 |

The first rollback produced this executor message in the TUnit transcript.

> [15:50:09 WRN] Review run 38647bfc-11d2-41f4-b1d8-15091a84de5b failed at review: c2316 reviewer commit outcome unknown

The first test saw the committed handle at launch, one fake CLI call and one stop.
In the second, close recovered $0.031 and 2,000 input tokens for the retired item.
Each group launched once. The run total increased by the sum of the recovered charges
(`tests/Antiphon.Server.ReviewWeb.Tests/Review/ReviewEndToEndApiTests.ReviewerReceipts.cs:45-87,135-159,294-313`).
Both tests use close. Separate PostgreSQL tests forced the stale walk to save after
the stop and verified exact totals of $0.01125 and $0.03125 with $0 and $0.020 of
new spend (`tests/Antiphon.Server.Persistence.Tests/Infrastructure/Phase9ReviewWalkStoreTests.cs:23-75`).

## Limits

The injected commit rolls back after EF accepted the changes. The [joint plan](../superpowers/plans/2026-12-19-card-2309-card-2316-paid-attempt-durability-plan.md#verification-design-testdesign-task-2c035070)
at line 491 records that after a plain write failure, the next save already wrote the tracked receipt.
These tests do not combine rollback with push in one run, or cover a second failure
while recording the stop (`ReviewService.cs:1202-1205`). Review also noted a distinct
race if Refresh stops a reservation before the CLI registers it
(`CliReviewAgentRunner.cs:162-165,298-319`). That ordering was not reproduced here.

Review recorded PC-20 through PC-30 pending. Board searches including archived cards
found no companion by the Code task's stable key or either card's standard verification
title. The orchestrator should reconcile that obligation separately at closure.
