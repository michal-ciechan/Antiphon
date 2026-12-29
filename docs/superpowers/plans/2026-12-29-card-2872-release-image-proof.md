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

Use S1 for the failing launch cases, S2 with analyzers for green. S3 selects
CP-7 for the Git limiter change and CP-6 for its regenerated index. Keep the
Docker Desktop build on the release pin as a separate operator witness. No
full lane, database, service, sleep or production runner. The fixture owns
its files and uses the existing process limiter for Git. Use tiny committed
inputs and in-process Docker observations. No OS-specific product branches.

For the round 1 repair use CP-1 for the new red cases and CP-2 through
CP-7 together for Final, sharing the Release build. CP-8 covers the shared
Dockerfile parser. V-2 includes interruption in the second build, pull and
base digests. V-3 includes per-Dockerfile lists and the four December 29
pins. Compare the historical pins read-only using the built projection.
Exercise SIGINT and SIGTERM with a local Docker stand-in through the CLI.
The historical roster under docs is an input wherever COPY includes it.

For the round 2 repair, CP-9 and CP-10 exercise probe interruption and a bare
ignore negation. CP-7 reruns both methods with the affected release class. CP-6
covers the index and CP-3 covers the matched nightly launcher row.
The same Docker stand-in models an image removal conflict while its container
is alive. Each new case uses one private Git fixture and two Git calls, without
real Docker or an additional test project. The separate release-pin witness
requires built images before either release run starts.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---|---|
| CP-1 | S1 | tests/Antiphon.Tests.Release | launch-red | `/*/*/ReleaseImageProofTests/*` | V-1 | Refuses_before_start_and_preserves_previous_run | 2 | 4 |
| CP-2 | S2 | tests/Antiphon.Tests.Release | proof | `/*/*/(ReleaseImageProofTests*)\|(ReleaseCutTests*)\|(C2607ImpactReleaseTests*)\|(ReleaseGateRunTests*)\|(ReleaseGateFollowupTests*)\|(ReleaseSelectionHopSeedTests*)/*` | V-1, V-2, V-3, R-1 | ReleaseImageProofTests, ReleaseCutTests, C2607ImpactReleaseTests, ReleaseGateRunTests, ReleaseGateFollowupTests, ReleaseSelectionHopSeedTests | 16 | 6 |
| CP-3 | S2 | tests/Antiphon.Tests.Scripts | nightly-impact | `/*/*/(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)/*` | R-2 | LiveLaneRunnerTests, NightlyCoreGoldenTests | 2 | 5 |
| CP-4 | S2 | tests/Antiphon.Tests | guards | `/*/*/(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(TestLaneCategoryGuardTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)/*` | R-3 | TestClassificationPolicyTests, TestClassificationGuardTests, SlowTestRegistryMergeTests, SlowTestTripwireTests, NativeLinuxPolicyWitnessTests, TestLaneCategoryGuardTests, MechanicalPcContractTests, TaskPlatformGuidanceTests, C1729LayeringGuardTests | 9 | 8 |
| CP-5 | S2 | CP-2 | shadow-hop | `/*/*/ChangeAwareReleaseTests/C1313_ParameterHopsInProcess` | R-1 | C1313_ParameterHopsInProcess | 1 | 2 |
| CP-6 | S2 | tests/Antiphon.Tests.Invariants | index | `/*/*/(TestFixtureCleanupGuardTests*)\|(DerivedImpactIndexInvariantTests*)/*` | R-2 | TestFixtureCleanupGuardTests, DerivedImpactIndexInvariantTests | 4 | 5 |
| CP-7 | S3 | tests/Antiphon.Tests.Release | git-lane | `/*/*/ReleaseImageProofTests/*` | V-1, V-2, V-3 | Refuses_before_start_and_preserves_previous_run, Builds_only_archived_inputs_and_checks_both_apphosts_in_one_disconnected_container, Reuses_a_different_pin_only_for_an_identical_build_tree, Rejects_tampering_and_incomplete_resealed_evidence, Failed_proof_removes_only_its_tags_and_cannot_launch | 11 | 3 |
| CP-8 | S2 | tests/Antiphon.ServerStack.Tests | docker-inputs | `/*/*/(ServerDockerInputsTests*)/*` | R-2 | ServerDockerInputsTests | 1 | 4 |
| CP-9 | R2-red | tests/Antiphon.Tests.Release | probe-red | `/*/*/ReleaseImageProofTests/Interrupted_probe_removes_its_container_before_its_images` | V-2 | Interrupted_probe_removes_its_container_before_its_images | 1 | 4 |
| CP-10 | R2-red | CP-9 | ignore-red | `/*/*/ReleaseImageProofTests/Bare_ignore_negation_refuses_before_building` | V-3 | Bare_ignore_negation_refuses_before_building | 1 | 2 |
