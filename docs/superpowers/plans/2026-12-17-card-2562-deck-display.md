# CARD-2562 PR deck display

Base `b3d00e0befae075473de7a45b0860085225d2313` includes #318 (`59e585fcce`).
Keep the existing prompt, evidence, posting login and stored decks unchanged.
Run S1 on the committed regression tests and S2 after all three independent fixes.

- V-1. Keep the entire trimmed flow label in reviewer and linked decks, including the linked repo prefix and blank-label fallback. Wrap both lines and place the next step below a measured tall node.
- V-2. Keep the source link alongside test method case counts, component detail and browser end-to-end detail.
- V-3. Link the folded Read first hunk to its opening declaration. Restore the hunk start on unfold.
- R-1. Retain the #318 chip, posting account, test grouping, declaration, summary identifier and prompt behavior. Check navigation, drawer and hunk disclosure in the shared renderer.
- R-2. Verify the two matching impact rules (layering and test fixture cleanup) and the Final profile's named guards. No OS branch, migration, model call or manual site interaction. No PC identifiers assigned.

## Performance budget

The two display classes exercise in-memory input and the shared DOM in Vitest. No per-case processes, external calls, sleeps or database setup. Each source group pays once for the Review build and once for the scoped client gates. Budget estimates are provisional from CARD-2569 and CARD-2574. Retain slot, build and test timings separately in ignored `.antiphon/checkpoints/c2562/` and record unavailable phases as unknown.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Server.Review.Tests -> bin-c2562-red/` | labels-red | `/*/Antiphon.Tests.Review/ReviewDeckDisplayTests/*` | V-1, R-1 | 2 clipped labels fail, 5 pass | 7 | 6 |
| CP-2 | S1 | n/a | viewer-red | `scripts/antiphon test-client --typecheck-project client/tsconfig.app.json --lint-path client/src/features/review/deck src/features/review/deck/DeckShell.test.tsx src/features/review/deck/deckDisplay.test.tsx` | V-1, V-2, V-3 | 3 new failures, 8 pass | n/a | 5 |
| CP-3 | S2 | `tests/Antiphon.Server.Review.Tests -> bin-c2562-green/` | labels | `/*/Antiphon.Tests.Review/ReviewDeckDisplayTests/*` | V-1, R-1 | 7 pass | 7 | 6 |
| CP-4 | S2 | n/a | viewer | `scripts/antiphon test-client --typecheck-project client/tsconfig.app.json --lint-path client/src/features/review/deck src/features/review/deck/DeckShell.test.tsx src/features/review/deck/deckDisplay.test.tsx` | V-1, V-2, V-3, R-1 | 11 pass, typecheck and lint clean | n/a | 5 |
| CP-5 | S2 | `tests/Antiphon.Tests.Invariants -> bin-c2562-fixture/` | cleanup | `/*/*/TestFixtureCleanupGuardTests/*` | R-2 | 1 pass | 1 | 2 |
| CP-6 | S2 | `tests/Antiphon.Tests -> bin-c2562-guards/` | guards | `/*/*/(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)\|(TestLaneCategoryGuardTests*)/*` | R-2 | all nine classes pass | 86 | 14 |
