# CARD-2555 round 1 integrity repairs

This Final repair starts at e4fc58d64061836a4015677a2672d0385c3d10b2. Retain the
[original plan](2026-12-16-card-2555-review-pause.md) and Review cab3f146's historical
results. The repair reuses its verification design and adds two failure sequences.

- V-1 keeps the original reason and rendering cases. D1 sends an embedded NUL and
  injects a PostgreSQL constraint failure on a valid Resume decision. Check the HTTP
  result, original override, run reason, decisions, enabled event outbox, announcement
  and the next push.
- V-2 keeps both queue roles, cancellation, refusal, badges and refresh.
- V-3 keeps the comparison and fallback cases. D2 holds the second behind edit at
  the host while a person asks for a round. Check the final edit, cleared state and
  the next episode's single active notice.
- R-1 covers the entire polling class including pause expiry, commands, Sync,
  completed checks, manual rounds and cap order.
- R-2 covers the run banner, menu, gate and wording.
- R-3 covers the original guard batch, full classification policy sweep, fixture
  cleanup and contract snapshots.

S1 groups the separate D1 and D2 red commits. S2 groups their separate fixes.
CP-1 ran on 296bc2ff0f696aa519d41a6c8dde15e89e8c8e7f using bin-c2555-repair-red/.
All three failed on the expected assertions. Rerun CP-1 on the fixed tip with
the same filter and a fresh output shared by the S2 rows.
Original CP-1, CP-7 and CP-13 retain their exact method filters in CP-3 to CP-5.
The identical polling selections CP-3 and CP-8 now share CP-2. Original command
rows CP-2, CP-4, CP-5 and CP-6 were the same client selection across earlier UI
slices. Run that selection once at the repaired tip in CP-6. CP-7 to CP-11 cover
original CP-9 to CP-12 and the Review policy supplement. No separate manual
acceptance, migration or OS branch. Mutation owns control discovery.

At 173adeb93ec9e08214ea347d5428ed551b798a27 the D1 checks reached the final
status assertion. With the outbox enabled the exact status includes a write
marker. Check it against the stored event. CP-2 also returned reversed skipped
PRs for equal fake timestamps. Isolated CP-5 and the original CP-13 diagnostic
at the task base both passed. Keep all three exact order assertions and advance
the fake clock between refusals. Rerun CP-1 through CP-8 on a fresh build to
obtain a clean receipt after the failed report, then finish CP-9 through CP-11.

## Round 2 follow-up

Review 1a88b9ec closed D1 at 0cc1296c5b20cd9cb5f18d6a4a28b0fcfeb54963.
For D2, V-3 also runs the delayed edit through timer polling of an unenrolled
tracked PR. CP-1 at 442fc90d106740d9be2837d7a42ff40f3646bf54 used
bin-c2555-repair-final/. Three cases passed and only the new case failed.
The host still showed the active notice after round 2 cleared the stored ID.
Use a fresh output for the fixed source. CP-1 and CP-2 each gain one case.
Repeat CP-1 through CP-4 for the repair and use CP-7, CP-8 and CP-10 for the
Final guard and fixture checks. CP-2 includes the cap order case.

## Integration with GitHub #322

The new subject starts at da4604707f7feecac3cd17a4602bfdfdb3cf1997. Use the
existing PR lock for Sync, manual rounds and executor notice edits. Take the
whole repository before unenrolled polling looks up the latest runs and hold
it through the edits. CP-1 failed all three initial cases at 7886efb7c3 and
only the unenrolled case at 6925c8a2bb. Keep both host barriers and all
assertions from the reviewed chain.

CP-2 now includes the #322 status event integration case. CP-12 covers R-1
with the nine worker cases, including same-PR ordering, independent PRs and
poll exclusion. Reuse the CP-9 build. The two pre-fix CP-1 groups took 9m08s
and 9m58s, including the builds. Retain the original budgets and the 46m25s
serial Review result from c973486c for performance follow-up.

## Performance budget

Review cab3f146 took 47m07s with four polling builds. Share one polling build
per source group and separate the smaller project rows. Estimates are provisional
from that Review, with timings retained under .antiphon/checkpoints/ for CARD-2555.
Use the existing shared host and PostgreSQL fixture with isolated PRs, no new
process starts per case, fake host barriers and the existing step deadline.
Record slot waits separately from build and test times. Missing phase data stays
unknown. No timeout changes.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S2 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2555-reconcile-rw-cp-1/` | integrity | `/*/Antiphon.Tests.Review/ReviewPollingApiTests/C2555_repair_*` | V-1, V-3 | Both resume failures preserve the pause and both delayed edits precede catch-up | 4 | 12 |
| CP-2 | S2 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2555-reconcile-rw-cp-2/` | polling | `/*/Antiphon.Tests.Review/ReviewPollingApiTests/*` | V-1, V-3, R-1 | 0 failed | 68 | 15 |
| CP-3 | S2 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2555-reconcile-rw-cp-3/` | resume | `/*/Antiphon.Tests.Review/ReviewPollingApiTests/C2555_resume*` | V-1 | 0 failed | 3 | 1 |
| CP-4 | S2 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2555-reconcile-rw-cp-4/` | notice | `/*/Antiphon.Tests.Review/ReviewPollingApiTests/C2555_notice*` | V-3 | 0 failed | 1 | 1 |
| CP-5 | S2 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2555-reconcile-rw-cp-5/` | cap-order | `/*/Antiphon.Tests.Review/ReviewPollingApiTests/A_reached_daily_budget_publishes_one_cap_event_lists_the_skipped_prs_and_resets_the_next_day` | R-1 | 0 failed | 1 | 2 |
| CP-6 | S2 | n/a | client | `scripts/antiphon test-client --typecheck-project client/tsconfig.app.json --lint-path client/src/features/review/run src/features/review/run/RunPause.test.tsx` | V-1, V-2, R-2 | 13 passed, lint and typecheck clean | n/a | 6 |
| CP-7 | S2 | tests/Antiphon.Tests -> bin-c2555-reconcile/ | guards | `/*/*/(TestClassificationGuardTests*)|(SlowTestRegistryMergeTests*)|(SlowTestTripwireTests*)|(NativeLinuxPolicyWitnessTests*)|(MechanicalPcContractTests*)|(TaskPlatformGuidanceTests*)|(C1729LayeringGuardTests*)|(TestLaneCategoryGuardTests*)/*` | R-3 | 0 failed | 41 | 2 |
| CP-8 | S2 | tests/Antiphon.Tests -> bin-c2555-reconcile/ | policy | `/*/*/TestClassificationPolicyTests/*` | R-3 | 0 failed | 45 | 2 |
| CP-9 | S2 | `tests/Antiphon.Server.Review.Tests -> bin-c2555-repair-wording/` | wording | `/*/Antiphon.Tests.Review/ReviewBehindNoticeTests/*` | R-2 | 0 failed | 1 | 5 |
| CP-10 | S2 | `tests/Antiphon.Tests.Invariants -> bin-c2555-repair-fixture/` | fixture | `/*/Antiphon.Tests.Invariants/TestFixtureCleanupGuardTests/*` | R-3 | 0 failed | 1 | 2 |
| CP-11 | S2 | `tests/Antiphon.E2E -> bin-c2555-repair-contracts/` | contracts | `/*/Antiphon.E2E/ContractSnapshotTests/*` | R-3 | 0 failed | 8 | 7 |
| CP-12 | S2 | CP-9 | workers | `/*/Antiphon.Tests.Review/ReviewRefreshWorkersTests/*` | R-1 | 0 failed | 9 | 1 |
