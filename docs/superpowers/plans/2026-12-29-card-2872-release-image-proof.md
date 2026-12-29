# CARD-2872 release image admission

Validate the candidate receipt once in the common RC run core before writing Started.
Both the supervisor and release-cut use that core. Keep existing continuations,
master, previews and the later Linux pack credit decision independent.

- V-1 exercises missing and malformed proof against new Full and Impact runs and
  checks that the previous run file and child launches stay untouched.
- V-2 builds the four targets through a Docker stand-in from a Git archive, checks
  tool versions and offline apphosts in one isolated container, records identities,
  timings, sizes and results, and verifies cleanup and failures.
- V-3 checks digest, completeness, exact and equivalent pins, changed build inputs
  and red proof at admission. Use one manifest for the archive and comparison.
- R-1 covers release-cut, Impact credit and the existing RC hop chain.
- R-2 covers nightly-live-lane, test-fixture-cleanup and the regenerated index. R-3 covers Final's policy,
  mechanical contract, placement guidance and layering guards.
- R-4 checks the task history with evidence-diff and merge-tree against fetched master.

Use S1 for the failing launch cases, S2 with analyzers for green. Keep the
Docker Desktop build on the release pin as a separate operator witness. No
full lane, database, service, sleep or production runner. The fixture owns
its files and uses the existing process limiter for Git. Use tiny committed
inputs and in-process Docker observations. No OS-specific product branches.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---|---|
| CP-1 | S1 | tests/Antiphon.Tests.Release | launch-red | `/*/*/ReleaseImageProofTests/*` | V-1 | Refuses_before_start_and_preserves_previous_run | 2 | 4 |
| CP-2 | S2 | tests/Antiphon.Tests.Release | proof | `/*/*/(ReleaseImageProofTests*)\|(ReleaseCutTests*)\|(C2607ImpactReleaseTests*)\|(ReleaseGateRunTests*)\|(ReleaseGateFollowupTests*)\|(ReleaseSelectionHopSeedTests*)/*` | V-1, V-2, V-3, R-1 | ReleaseImageProofTests, ReleaseCutTests, C2607ImpactReleaseTests, ReleaseGateRunTests, ReleaseGateFollowupTests, ReleaseSelectionHopSeedTests | 16 | 6 |
| CP-3 | S2 | tests/Antiphon.Tests.Scripts | nightly-impact | `/*/*/(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)/*` | R-2 | LiveLaneRunnerTests, NightlyCoreGoldenTests | 2 | 5 |
| CP-4 | S2 | tests/Antiphon.Tests | guards | `/*/*/(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(TestLaneCategoryGuardTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)/*` | R-3 | TestClassificationPolicyTests, TestClassificationGuardTests, SlowTestRegistryMergeTests, SlowTestTripwireTests, NativeLinuxPolicyWitnessTests, TestLaneCategoryGuardTests, MechanicalPcContractTests, TaskPlatformGuidanceTests, C1729LayeringGuardTests | 9 | 8 |
| CP-5 | S2 | CP-2 | shadow-hop | `/*/*/ChangeAwareReleaseTests/C1313_ParameterHopsInProcess` | R-1 | C1313_ParameterHopsInProcess | 1 | 2 |
| CP-6 | S2 | tests/Antiphon.Tests.Invariants | index | `/*/*/(TestFixtureCleanupGuardTests*)\|(DerivedImpactIndexInvariantTests*)/*` | R-2 | TestFixtureCleanupGuardTests, DerivedImpactIndexInvariantTests | 4 | 5 |
