# Five old card repairs

The [investigation](../../investigations/2026-12-28-old-cards-c.md) identifies the five scoped repairs. The task baseline is `ace62fd4d8a0f60692a042edc8688d02d42351cf`.

## Verification design

- V-1 (CARD-0941). Empty volumes use cold Seed. Populated volumes with valid markers proceed through normal deploy-temp, and full Seed, Reset and Prune require separately confirmed maintenance.
- V-2 (CARD-0910). A matching prebuilt image label is reported as an observation with unverified build context in stdout and the receipt. A mismatched image still refuses before probes.
- V-3 (CARD-0916). The image probe selects the repository SDK and restores, builds and runs ordinary net9.0 and net10.0 apphosts with cleared sources and empty caches. The shell fixture checks that SDK defaults select packs, pressure-tests both framework restores, and retains the existing cache and failure boundaries.
- V-4 (CARD-0968). An unrelated orchestrator bundle edit can no longer invalidate the repeat documentation check. The relevant orchestration guidance, repeat cap, and Code bundle size remain guarded.
- V-5 (CARD-0982). The marker reader gives process exit and both redirected streams one 30-second deadline. A stand-in exercises timeout cleanup on Linux, and T-20 exercises normal jq discovery, marker capture and admission decisions.
- R-1. Run the batched classification policy, mechanical contract, platform guidance and layering guards.
- R-2. Inspect the committed diff and checkpoint provenance, check shell syntax and OS witness inventory, run evidence-diff from the full baseline, and require a clean merge-tree against fetched master.
- R-3. Run the fixture cleanup and nightly live-lane rows selected by the changed C# paths.

Native Windows work owed for V-5 is `/*/*/Server2RollingDriverTests/T20_cold_marker_survives_parent_image_cleanup` with WSL absent, with no distro, with no jq, and with jq. Leave `ANTIPHON_REQUIRE_JQ` absent for the first three states and set it to `1` for the last. The portable timeout case accompanies the native pass. The image shell contract is run with process and filesystem doubles on Linux. Real Docker image qualification is separate.

The documentation tests enforce repository invariants through bounded reads of named files. The policy row enumerates classifications and layer references across the repository, so its cost is driven by tree size. The image contract starts Bash and its fixture tools to exercise the actual probe; the image command seam itself starts no Docker, Git or .NET processes. The rolling stand-in starts one child. Only the named classes are selected. The full Unit lane remains nightly/rc work.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Environment |
|---|---|---|---|---|---|---|---|---|---|
| CP-1 | red | tests/Antiphon.Tests.Invariants | rollout-red | `/*/*/DockerStackDocumentationTests/Routine_rollout_reuses_valid_markers_on_populated_caches` | V-1 | One assertion failure | 1 | 3 | |
| CP-2 | red | CP-1 | repeat-red | `/*/*/CheckpointRepeatDocumentationTests/repeat_budget_reaches_code_briefs_without_bundle_growth` | V-4 | One assertion failure | 1 | 1 | |
| CP-3 | red | tests/Antiphon.ServerStack.Tests | label-red | `/*/*/VerifyCodexImageCommandTests/Skip_build_checks_the_existing_image_without_building` | V-2 | One assertion failure | 1 | 7 | |
| CP-4 | red | CP-3 | offline-red | `/*/*/CodexRunnerImageContractTests/C913_Net9_probe_rejects_warm_caches_and_missing_packs` | V-3 | One assertion failure | 1 | 1 | |
| CP-5 | red | tests/Antiphon.Tests.Scripts | rolling-red | `/*/*/Server2RollingDriverTests/Marker_process_deadline_includes_redirected_output` | V-5 | One assertion failure | 1 | 5 | |
| CP-6 | final | tests/Antiphon.Tests.Invariants | docs-and-packs | `/*/*/(DockerStackDocumentationTests*)\|(CheckpointRepeatDocumentationTests*)\|(SeedSmokeTargetingPackContractTests*)\|(ShellFixtureLineEndingContractTests*)\|(TestFixtureCleanupGuardTests*)/*` | V-1, V-3, V-4, R-3 | All named classes pass | 5 | 3 | |
| CP-7 | final | tests/Antiphon.ServerStack.Tests | image | `/*/*/(VerifyCodexImageCommandTests*)\|(CodexRunnerImageContractTests*)/*` | V-2, V-3 | Both named classes pass | 2 | 7 | |
| CP-8 | final | tests/Antiphon.Tests.Scripts | rolling | `/*/*/Server2RollingDriverTests/*` | V-5 | Full class passes with jq | 2 | 5 | ANTIPHON_REQUIRE_JQ=1 |
| CP-9 | final | tests/Antiphon.Tests | guards | `/*/*/(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)/*` | R-1 | All named classes pass | 7 | 10 | |
| CP-10 | final | CP-8 | impacted-nightly | `/*/*/(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)/*` | R-3 | Both named classes pass | 2 | 5 | |

## Mutation handoff

The Code reds establish the ordinary regression witnesses. The five variants below stay pending for method-scoped SourceLanding Mutation. Bind them at the landed source.

| Variant | Compiling change | Exact method | Expected failure |
|---|---|---|---|
| PC-1a | Restore the rollout paragraph's referral to legacy Seed for populated caches. | `/*/*/DockerStackDocumentationTests/Routine_rollout_reuses_valid_markers_on_populated_caches` | Valid-marker reuse guidance missing |
| PC-2a | Restore the `source=` summary field for `--skip-build`. | `/*/*/VerifyCodexImageCommandTests/Skip_build_checks_the_existing_image_without_building` | Label-only provenance absent |
| PC-3a | Put an explicit targeting-pack override on the net9 project. | `/*/*/CodexRunnerImageContractTests/C913_Net9_probe_rejects_warm_caches_and_missing_packs` | Ordinary restore bypasses SDK defaults |
| PC-4a | Remove the repeat handoff guidance pinned in the orchestrator bundle. | `/*/*/CheckpointRepeatDocumentationTests/repeat_budget_reaches_code_briefs_without_bundle_growth` | Handoff guidance absent |
| PC-5a | Reintroduce sequential synchronous pipe reads before the wait in the marker helper. | `/*/*/Server2RollingDriverTests/Marker_process_deadline_includes_redirected_output` | The stand-in completes after the deadline and returns an exit result |
