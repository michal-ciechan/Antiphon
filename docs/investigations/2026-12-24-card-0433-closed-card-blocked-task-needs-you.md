# CARD-0433: closed card's Blocked task in Home "Needs you" — already satisfied by CARD-0738

Investigate task 3bbd4ad9, 2026-12-24, tree `b1b0d2d947` (= `origin/master` at the time).

## Verdict

**Already satisfied. Close CARD-0433 as superseded by CARD-0738.** The card's first option
("when a card closes, settle its still-open bound tasks, including Blocked ones") is the rule
CARD-0738 implemented and landed on master on 2026-09-26 (`1d326c9180`..`4bb48ff4c2`).
The reported instance has since resolved, and production shows no current case.

## Evidence

1. **Close settles a Blocked bound task.** `CardService.MoveAsync` calls
   `CardTaskSettlement.SettleClosedCardAsync` after any move into a terminal column
   (`server/Application/Services/CardService.cs:544-556`). Archive does the same (`:1017-1029`),
   and so does a tracker close (`server/Application/Services/ExternalTrackerSyncService.cs:145`).
   `HasStartedAsync` returns false for Blocked (`server/Application/Services/CardTaskSettlement.cs:219-223`),
   so a Blocked task is canceled with the reason `Card CARD-nnnn closed (Done): <reason>`
   (`:86-89`, `:250-256`).
2. **Test witness.** `CardTaskSettlementTests.closing_a_card_cancels_its_blocked_task_with_the_close_reason`
   (`tests/Antiphon.Tests/Application/CardTaskSettlementTests.cs:22`) moves a card with a Blocked
   bound task to Done and asserts the task is `Canceled`, the reason is recorded, and the session
   is stopped. That is the CARD-0347 shape.
3. **Backfill path.** `POST /api/agent-tasks/closed-card-sweep` lists open tasks on cards that are
   already closed (preview by default) and cancels unstarted ones with `apply: true`
   (`server/Api/Endpoints/AgentTaskEndpoints.cs:155-160`, `CardTaskSettlement.SweepAsync`).
4. **The rule is documented.** `docs/agent-card-lifecycle.md:75` and `docs/ops-http.md:203,220`.
5. **The reported instance resolved.** `GET /api/agent-tasks/c420add0-de11-4815-86f8-0daafc93c59b`
   (2026-12-24): status `Succeeded`, completed 2026-09-09T19:50:35Z, after a CLI reply. Its
   events: Blocked 2026-09-04T10:03:17Z, Replied and Completed 2026-09-09T19:50Z.
6. **No live case.** A dry-run `POST /api/agent-tasks/closed-card-sweep {"apply":false}` against
   `$ANTIPHON_API` at 2026-12-24T01:28:03Z returned `rows: []`. No open non-specialist task
   (Queued, Dispatched, Working or Blocked) is bound to a Done, Canceled or archived card, so
   neither Home nor `/api/attention` can show a stale Blocked item for a closed card today.

## Still true in code, by design

- `HomeTaskService.ClassifyCard` still checks a Blocked open bound task before Done/Canceled
  (`server/Application/Services/HomeTaskService.cs:269-283`), and the `/api/attention` Blocked arm
  does not filter on card status (`server/Application/Services/AttentionService.cs:398-500`).
  After CARD-0738, the only Blocked tasks on a closed card are:
  - a task that had **started** at close time and blocked later. CARD-0738 deliberately leaves
    such a task running with a Warning event and a `CardClosedWhileWorking` row, and a human
    cancels it or reopens the card;
  - work bound after a published close. `CardService.CompletePublishedAsync` (`:1113`) does
    not call the settlement, because "Mutation/PCs remain pending" by design.
  In both cases the question is live and needs an answer, so Home showing it as Needs you is
  correct, not stale.

## Remaining uncertainties

- The two residual paths above were found by reading the code. They were not reproduced, and no
  row exists today to reconstruct one from.
- The sweep preview reads the DB behind `$ANTIPHON_API`, which is the server this runner reports to.

## Restart / rollout

None. Nothing needs to change. The running server (`GET /api/version` = `ba296189a7`, 2026-12-23)
contains CARD-0738 (`6b14d006ca` and `aad364e6b5` are ancestors of it).

## Not done, noted

- Optional UX follow-up (a new card, not CARD-0433): mark a Home Needs-you item whose card is
  Done/Canceled with "card closed", so a later-blocked started task reads as such.
