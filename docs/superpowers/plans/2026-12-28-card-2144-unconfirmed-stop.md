# CARD-2144 remote stops without confirmation

Code task b934b5ac starts at `2403917eff24fda62a194f5d9e1a57409f315962`. Follow the [December 28 investigation](../../investigations/2026-12-28-card-2144-what-remains.md). The December 9 plan covered a separate, completed local retry.

## Verification

- V-1 closes a generation kill with operator evidence. Only the matching Stopping row ends.
- V-2 lets a launch cancellation age past ten minutes with the runner offline. Protect owned and recent launches. Check one durable generation kill, the seat, workspace and claim, and operator closure.
- V-3 reconnects with a changed store. Empty inventory and a legacy peer cannot release ownership. CP-2 also checks a same-store legacy peer with and without a launch fence. A runner advertising that generation kills stop in-flight launches can confirm absence.
- V-4 replaces a generation one microsecond after a direct or recovered release request. Leave Created, Starting, Running and Stopping unchanged and still audit the release.
- V-5 traces the first desktop kill through resume and the stall detector. Report the interleaving and narrow repair without changing that path.
- R-1 covers adjacent reconciliation, slot, storage, runner and proof callers. R-2 checks the matching impact globs, the derived index, classification, platform, mechanical and layering guards, the analyzer build, evidence-diff and merge-tree. No migration or OS-specific behavior changes.
- The brief supplied no numbered controls. [Candidate controls](../mutations/2026-12-28-card-2144-candidate.md) await SourceLanding Mutation.

## Cost

Use the existing PostgreSQL template, one isolated schema per case, one row per generation and an in-process peer. Use a fake clock for age and the peer response to order the release race. No new child processes or sleeps. Allow ten minutes for a cold project graph, three for a warm project and eight for the main parallel invariant row. The latter checks the open set of compiled discovery and tracked-source policies across the main project's Invariants namespaces. Share the main build across its three filters. Run the real runner class separately after the main project. Set the checkpoint row deadline to 3600 seconds and preserve case deadlines.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | red | tests/Antiphon.Server.PhoneHome.Tests | baseline | `/*/*/PhoneHomeDeferredKillTests/C2144_*` | V-1, V-2, V-3, V-4 | before fix | 13 | 10 |
| CP-2 | green | tests/Antiphon.Server.PhoneHome.Tests | remote | `/*/*/(PhoneHomeDeferredKillTests*)\|(PhoneHomeReconciliationTests*)/*` | V-1, V-2, V-3, V-4, R-1 | pass | 23 | 10 |
| CP-3 | green | tests/Antiphon.Server.RunnerCapacity.Tests | slots | `/*/*/(RunnerSlotServiceUnitTests*)\|(RunnerSlotReconcileJobUnitTests*)\|(RunnerSlotEndpointTests*)/*` | R-1 | pass | 3 | 4 |
| CP-4 | green | tests/Antiphon.Server.Persistence.Tests | storage | `/*/*/(AppDbContextModelTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)\|(Phase9AgentSessionStoreTests*)\|(Phase9OrchestratorStoreTests*)\|(Phase9RunnerSlotStoreTests*)\|(Phase9SessionReconciliationStoreTests*)/*` | R-1, R-2 | pass | 6 | 4 |
| CP-5 | green | tests/Antiphon.Server.Supervision.Tests | proof | `/*/*/ResumeAfterRunnerMoveTests/*` | R-1 | pass | 2 | 5 |
| CP-6 | green | tests/Antiphon.Tests | reconciliation | `/*/*/(SessionReconciliationPolicyTests*)\|(SessionReconciliationServiceTests*)\|(SessionReconciliationExitEvidenceTests*)/*` | R-1 | pass | 3 | 10 |
| CP-7 | green | CP-6 | parallel-invariants | `/*/*.Invariants/*/*` | R-2 | pass | 50 | 8 |
| CP-8 | green | CP-6 | policy | `/*/*/(TestClassificationPolicyTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(DerivedImpactIndexTests*)/*` | R-2 | pass | 4 | 4 |
| CP-9 | green | tests/Antiphon.Tests.Invariants | cleanup | `/*/*/TestFixtureCleanupGuardTests/*` | R-2 | pass | 1 | 3 |
| CP-10 | runner | tests/Antiphon.Tests.Tui | launches | `/*/*/PhoneHomeLaunchConnectionLossTests/*` | R-1 | pass | 1 | 6 |
