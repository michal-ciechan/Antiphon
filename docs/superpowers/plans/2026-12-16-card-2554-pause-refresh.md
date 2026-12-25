# CARD-2554 pause on Sync and completed checks

Keep GitHub #297's single approval context and existing paused filter. Apply the tracked PR decision
when refresh discovers a moved head, moved base or failed run. Use the run-page announcement for
a PR pause and the existing claim for its reply.

## Verification design

- V-1 exercises Sync and a completed check on two successive pushes with pause or updates off.
  Require one notice, pending approval descriptions for both heads and normal progress after resume.
- V-2 covers D-1 for both refreshes and both policies. The original wait must remain parked and the
  BaseMoved decision must record UpdateRun. A paused failure must stay failed on Sync.
- V-3 covers a single claimed reply through polling and Kafka, inert reasons, actor and instructions,
  D-2 at 500 and 501 characters and PR-command pause and resume on an already behind head.
- V-4 covers positive, negative, negated, combined and invalid paused filters and the reference table.
- R-1 preserves same-head checks, saved approvals, the human hold, debounce, manual rounds and expiry.
  Give the two PRs in the completed-check control separate heads and wait for their persisted gates.
- R-2 covers the previous review's eight guards and fixture cleanup.

Use the existing shared fixtures and scripted hosts. Set Review__Auth__KeyRingPath to a private
temporary directory for the Linux cookie test. Retain TRX durations and checkpoint timings.
Provisional estimates use the previous CARD-2554 runs and include the first build per project.
S1 captures failures before the fix. S2 repeats the API selection and verifies the existing query,
Kafka mapping and guards. No migration or native branch changes.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2554-api-red/` | api-red | `/*/Antiphon.Tests.Review/(ReviewPollingApiTests*)|(ReviewTriggerPolicyApiTests*)|(ReviewBotRoundLimitGateHoldTests*)/*` | V-1, V-2, V-3, R-1 | Failures on disallowed updates and commands | 72 | 15 |
| CP-2 | S2 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2554-api-rw-cp-2/` | api | `/*/Antiphon.Tests.Review/(ReviewPollingApiTests*)|(ReviewTriggerPolicyApiTests*)|(ReviewBotRoundLimitGateHoldTests*)/*` | V-1, V-2, V-3, R-1 | 0 failed | 72 | 15 |
| CP-3 | S2 | tests/Antiphon.Tests -> bin-c2554-api/ | guards | `/*/*/(TestClassificationGuardTests*)|(SlowTestRegistryMergeTests*)|(SlowTestTripwireTests*)|(NativeLinuxPolicyWitnessTests*)|(MechanicalPcContractTests*)|(TaskPlatformGuidanceTests*)|(C1729LayeringGuardTests*)|(TestLaneCategoryGuardTests*)/*` | R-2 | 0 failed | 41 | 2 |
| CP-4 | S2 | `tests/Antiphon.Server.Review.Tests -> bin-c2554-query/` | query-kafka | `/*/Antiphon.Tests.Review/(ReviewRunQueryTests*)\|(ReviewPauseWordingTests*)\|(ReviewKafkaTriggerTests*)/*` | V-3, V-4 | 0 failed | 93 | 6 |
| CP-5 | S2 | `tests/Antiphon.Tests.Invariants -> bin-c2554-fixture/` | fixture | `/*/Antiphon.Tests.Invariants/TestFixtureCleanupGuardTests/*` | R-2 | 0 failed | 1 | 2 |
