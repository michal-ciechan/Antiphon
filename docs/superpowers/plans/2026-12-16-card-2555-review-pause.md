# CARD-2555 review pause actions and behind notice

At efec8dff89 both queue row types already have inline controls, and the run banner already
uses the stored comparison. Keep CARD-2554's gate, claims, status and refresh semantics.
Use the existing decision reason and the existing count for the reviewed and current heads.
No migration or platform-specific behavior.

## Verification design

- V-1 submits a trimmed optional reason from the run page. The API records it in the Resume
  decision and renders it with the existing inert formatter only on the PR. Exercise omitted,
  hostile, 500 and 501 character reasons and verify refusal leaves the pause intact.
- V-2 opens the same dialogs from the author and reviewer queue menus. Verify request targets,
  reasons, refresh, badges, refusal, cancellation and ineligible rows.
- V-3 reads the PR notice after successive pushes. Require singular and plural counts from the last
  review, the short SHA fallback, one notice, the refusal and the caught-up edit.
- R-1 preserves the pause expiry, manual round, command, Sync and completed-check behavior.
- R-2 preserves the existing banner, queue actions, gate and SHA fallback behavior.
- R-3 checks the affected interface, layering, policy and fixture contracts under the Final profile.

Use the shared polling fixture, isolated PR numbers, fake host and MSW. Retain checkpoint timings,
TRX and Vitest logs for this card. Estimates are provisional from CARD-2554 and client gate timings.
No changes to timeouts. Run each red group before the matching change. Final contract rows run once.
No separate manual acceptance or positive controls specified. Mutation owns control discovery.

CP-3 also exposed reversed skipped PRs in the unrelated cap test. CP-13 isolates that method
using the S5 build. Enable checkpoint baseline comparison against efec8dff89250caa321951f2250c8eca3d07f269
for S5 and the S6 API group to classify any persistent failure. Keep the exact order assertions.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2555-resume-red/` | resume-red | `/*/Antiphon.Tests.Review/ReviewPollingApiTests/C2555_resume*` | V-1 | Supplied reasons discarded and 501 accepted | 3 | 12 |
| CP-2 | S1 | n/a | form-red | `scripts/antiphon test-client --typecheck-project client/tsconfig.app.json --lint-path client/src/features/review/run src/features/review/run/RunPause.test.tsx` | V-1 | Missing Resume dialog | n/a | 6 |
| CP-3 | S2 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2555-resume/` | resume | `/*/Antiphon.Tests.Review/ReviewPollingApiTests/*` | V-1, R-1 | 0 failed | 50 | 15 |
| CP-4 | S2 | n/a | form | `scripts/antiphon test-client --typecheck-project client/tsconfig.app.json --lint-path client/src/features/review/run src/features/review/run/RunPause.test.tsx` | V-1, R-2 | 0 failed | n/a | 6 |
| CP-5 | S3 | n/a | menu-red | `scripts/antiphon test-client --typecheck-project client/tsconfig.app.json --lint-path client/src/features/review/run src/features/review/run/RunPause.test.tsx` | V-2 | Missing queue menu | n/a | 6 |
| CP-6 | S4 | n/a | menu | `scripts/antiphon test-client --typecheck-project client/tsconfig.app.json --lint-path client/src/features/review/run src/features/review/run/RunPause.test.tsx` | V-2, R-2 | 0 failed | n/a | 6 |
| CP-7 | S5 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2555-notice-red/` | notice-red | `/*/Antiphon.Tests.Review/ReviewPollingApiTests/C2555_notice*` | V-3 | Missing comparison count | 1 | 12 |
| CP-8 | S6 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2555-notice-rw-cp-8/` | notice | `/*/Antiphon.Tests.Review/ReviewPollingApiTests/*` | V-1, V-3, R-1 | 0 failed | 51 | 15 |
| CP-9 | S6 | tests/Antiphon.Tests -> bin-c2555-notice/ | guards | `/*/*/(TestClassificationGuardTests*)|(SlowTestRegistryMergeTests*)|(SlowTestTripwireTests*)|(NativeLinuxPolicyWitnessTests*)|(MechanicalPcContractTests*)|(TaskPlatformGuidanceTests*)|(C1729LayeringGuardTests*)|(TestLaneCategoryGuardTests*)/*` | R-3 | 0 failed | 41 | 2 |
| CP-10 | S6 | `tests/Antiphon.Server.Review.Tests -> bin-c2555-wording/` | wording | `/*/Antiphon.Tests.Review/ReviewBehindNoticeTests/*` | R-2 | 0 failed | 1 | 5 |
| CP-11 | S6 | `tests/Antiphon.Tests.Invariants -> bin-c2555-fixture/` | fixture | `/*/Antiphon.Tests.Invariants/TestFixtureCleanupGuardTests/*` | R-3 | 0 failed | 1 | 2 |
| CP-12 | S6 | `tests/Antiphon.E2E -> bin-c2555-contracts/` | contracts | `/*/Antiphon.E2E/ContractSnapshotTests/*` | R-3 | 0 failed | 3 | 7 |
| CP-13 | S5 | CP-7 | cap-order | `/*/Antiphon.Tests.Review/ReviewPollingApiTests/A_reached_daily_budget_publishes_one_cap_event_lists_the_skipped_prs_and_resets_the_next_day` | R-1 | Verify CP-3 ordering | 1 | 2 |
