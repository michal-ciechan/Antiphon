# CARD-2437 Codex Astra 6.3 launchable: checkpoints

Code task: `dcda96e9`. Base: `c9089224cf46eb96d91ed902000a761e8b54ff66` (master).
Branch: `feat/card-task-dcda96e9`. Investigation: CARD-2437 Investigate `77117c54`, commit
`a99e8ec20c5bbd7d1d038d0706f8ca84339e824d` (`docs/investigations/2026-12-13-card-2437-astra-6-3-cli.md`).
No timeout change, no assertion loosened. Restart: none (the rollout is a separate dispatched step).

## What changed

- `gpt-6.3-astra` is an explicit delegatable Codex alias (`ModelAlias.Gpt63Astra`, `Normalize`
  folds `GPT-6.3-Astra`). The ladder does not move: Frontier `gpt-6.2-astra`, High/Medium
  `gpt-6.2-sol`, Low `gpt-5.6-luna`. No matrix cell, pin or hold is touched.
- Floor 0.177.3 (`CodexCliVersion.Gpt63AstraCatalogFloor`, `LaunchCatalogFloor`), reported by
  `CodexModelLadder.MinimumCliVersion` and enforced at cold launch by
  `CodexCliVersionProbe.RequireSupportedModel` (409 `codex_cli_model_unsupported` for a fresh,
  fingerprint-matched older launcher; unknown evidence still fails open).
- Codex profile lists `gpt-6.3-astra` after `gpt-6.2-astra`.
- The runner image pins codex-cli 0.177.4 (SHA-512 equal to npm `dist.integrity`, re-verified
  against the downloaded tarball). `verify-codex-image.sh` literals follow; `PACKAGE_FILES`
  remeasured at 45.
- The real boot canary on 0.177.4 found the 0.177 ruled composer: the ready gate stayed Unknown.
  `CodexStartupScreen.IsComposerRuleRow` / `HasComposerTopRule`: step over exactly one full-width
  rule under the composer and require one over it, in both the ready gate and pointer evidence.

## Performance budget

One build per test project (Antiphon.Tests, Antiphon.Agents.Codex.Tests, Antiphon.Tests.Tui,
Antiphon.Tests.Invariants). CP-2..CP-7 reuse CP-1. No repeat block after green. No Unit lane.
Cost floor is the sum of `EstimatedMinutes` (88).

## Unlisted runs

Red witnesses ran before the fix, native default output, `-p:UseAppHost=false`,
`ANTIPHON_LINUX_COMPILER_POLICY=0`, each through `scripts/antiphon build-slot`:
Antiphon.Tests at `48a8df0eb5ac5c6a63d58c1e577c054f648ce246` (11 failed / 146),
Antiphon.Agents.Codex.Tests and Antiphon.Tests.Tui at `f1246f45e8d2f6fa6d840fdd90895d8a85583e65`
(6 failed / 70, 1 failed / 5). The boot canary ran on the red build (ready gate Unknown, the
measured `v0177-idle` capture) and on `8ee8b662c1747988b3b6dbefa4b1b8d3f2ac07ef` (green for
`gpt-6.2-sol` and `gpt-6.3-astra`, the measured `v0177-astra-*` captures). The Codex contract
suite (`Codex*ContractTests`) ran once through the build slot: its real rows are Windows-only
(`RealCliStubGate`), so on Linux only the fake rows execute; the real rows are owed on Windows.

`git fetch origin master` and `git merge-tree --write-tree origin/master HEAD` run after the rows.

## Verification design

- V-1: alias, floor, profile, image pin: `CodexGpt63AstraTests`, `CodexGpt62LadderTests`,
  `ModelAliasTests`, `CodexRunnerImageContractTests`, and the readers of the touched verifier and
  Dockerfile (`VerifyCodexImageCommandTests`, `GrokRunnerImageContractTests`,
  `JqRunnerImageContractTests`, `JqRunnerImageContractInvariantTests`), plus
  `ModelLevelAliasDisplayTests`, `DispatchModelAliasUnitTests`.
- V-2: explicit `--model gpt-6.3-astra` is accepted, recorded and launched without moving the
  ladder, and is 422 for another kind (`CodexDelegateDispatchTests`); alias-adjacent integration
  classes `ModelAvailabilityTests`, `ModelAvailabilityCreateTests`, `CodexCliObservationTests`,
  `RunnerCodexCliEvidenceTests`, `CodexStartupDeliveryTests`.
- V-3: impacted-classes table rows for this diff: `pty-host-fixture` (`Card1277PtyHostFixtureTests`;
  its Windows filter stays owed), `live-gate-inventory` (two `LiveLaneInventoryInvariantTests`
  methods), `test-lane-category` and the guard batch, `test-fixture-cleanup`
  (`TestFixtureCleanupGuardTests`), `codex-real-cli-boot` (V-5).
- V-4: runner refusal and readers: `CodexLaunchRefusalTests` (0.170.0 refuses
  `gpt-6.3-astra`, 0.177.3 accepts, 6.2 slugs untouched), `CodexV0177StartupTests` (measured
  0.177.4 grids), and the existing readiness/composer classes on the same build.
- V-5: real codex-cli 0.177.4 boot pointer canary, `gpt-6.2-sol` and `gpt-6.3-astra`.
- V-6: `AgentTuiProfilePolicyTests` curated Codex list.
- V-7: documentation and invariant readers of the touched docs and verifier.
- R-1: `scripts/antiphon evidence-diff --base c9089224cf46eb96d91ed902000a761e8b54ff66` exits 0.
- R-2: merge-tree against `origin/master` reports no conflicts.

## Positive controls pending for Mutation

None run here; every PC stays pending for method-scoped SourceLanding Mutation.

- PC-1: `CodexCliVersion.LaunchCatalogFloor` returns null for `gpt-6.3-astra` →
  `CodexLaunchRefusalTests/Verified_0_170_cli_refuses_gpt_6_3_astra_before_launch` and
  `/Gpt_6_3_astra_floor_is_exact_and_leaves_the_6_2_slugs_alone` red.
- PC-2: `Gpt63AstraCatalogFloor` set to 0.177.1 (help-center floor) →
  `CodexGpt63AstraTests/Gpt_6_3_astra_floor_is_the_first_cli_that_bundles_it` red.
- PC-3: drop `(AgentKind.Codex, Gpt63Astra)` from `DelegatableAliases` →
  `CodexDelegateDispatchTests/explicit_gpt_6_3_astra_is_accepted_recorded_and_launched_without_moving_the_ladder`
  and `CodexGpt63AstraTests/Gpt_6_3_astra_is_an_explicit_delegatable_alias_and_the_ladder_does_not_move` red.
- PC-4: remove the `IsAstra63` fold → the `GPT-6.3-Astra` case of the same two methods red.
- PC-5: point `CodexModelLadder` Frontier at `gpt-6.3-astra` → the ladder-unchanged assertions red.
- PC-6: drop `HasComposerTopRule` from `TryReadBottomComposer` →
  `CodexV0177StartupTests/Codex_0177_ruled_layout_fails_closed` red.
- PC-7: step over any number of rules (loop instead of one) →
  `CodexV0177StartupTests/Codex_0177_ruled_layout_fails_closed` (two stacked rules) red.
- PC-8: remove the rule step from `CodexPointerComposerEvidence.TryReadComposer` →
  `CodexV0177StartupTests/Codex_0177_measured_gpt_6_3_astra_boot_pointer_screens` red.
- PC-9: drop the top-rule check from pointer evidence →
  `CodexV0177StartupTests/Codex_0177_pointer_between_the_rules_is_whole_composer_evidence` red.
- PC-10: `IsComposerRuleRow` accepts any row containing `─` →
  `Codex_0177_ruled_layout_fails_closed` (rule row with text) red.
- PC-11: `CODEX_VERSION` back to 0.170.0 in the Dockerfile →
  `CodexRunnerImageContractTests/Pin_integrity_and_install_are_in_runtime_base` and
  `CodexGpt63AstraTests/Runner_image_and_docs_carry_a_cli_that_clears_the_gpt_6_3_astra_floor` red.
- PC-12: `PACKAGE_FILES` or a verifier version literal stale →
  `CodexRunnerImageContractTests/In_image_verifier_pins_the_same_cli_and_the_measured_package_layout` red.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial | Environment |
|---|---|---|---|---|---|---|---:|---:|---|---|
| CP-1 | all | `tests/Antiphon.Tests -> bin-c2437-tests/` | c2437-alias-unit | `/*/*/(CodexGpt63AstraTests*)\|(CodexGpt62LadderTests*)\|(ModelAliasTests*)\|(CodexRunnerImageContractTests*)\|(VerifyCodexImageCommandTests*)\|(GrokRunnerImageContractTests*)\|(JqRunnerImageContractTests*)\|(JqRunnerImageContractInvariantTests*)\|(ModelLevelAliasDisplayTests*)\|(DispatchModelAliasUnitTests*)/*` | V-1 | all listed, 0 failed | 100 | 20 | true | ANTIPHON_LINUX_COMPILER_POLICY=0 |
| CP-2 | all | CP-1 | c2437-alias-integration | `/*/*/(CodexDelegateDispatchTests*)\|(CodexCliObservationTests*)\|(RunnerCodexCliEvidenceTests*)\|(CodexStartupDeliveryTests*)/*` | V-2 | Combined with CP-2-quotas, all listed, 0 failed | 2 | 10 | true | ANTIPHON_LINUX_COMPILER_POLICY=0 |
| CP-2-quotas | all | `tests/Antiphon.Server.Quotas.Tests -> bin-quotas-cp-2/` | c2437-alias-integration-quotas | `/*/*/(ModelAvailabilityTests*)\|(ModelAvailabilityCreateTests*)/*` | V-2 | Run all selected quota cases. Apply the combined expectation in CP-2. | 28 | 10 | true | ANTIPHON_LINUX_COMPILER_POLICY=0 |
| CP-3 | all | CP-1 | c2437-impact-pty-fixture | `/*/*/Card1277PtyHostFixtureTests/*` | V-3 | all listed, 0 failed | 1 | 4 | true | ANTIPHON_LINUX_COMPILER_POLICY=0 |
| CP-4 | all | CP-1 | c2437-impact-live-gate | `/*/*/LiveLaneInventoryInvariantTests/(EveryLiveGateHasDisposition*)\|(ExplicitGatesAreNeverFullRequired*)` | V-3 | all listed, 0 failed | 2 | 3 | true | ANTIPHON_LINUX_COMPILER_POLICY=0 |
| CP-5 | all | CP-1 | c2437-guards | `/*/*/(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)\|(TestLaneCategoryGuardTests*)/*` | V-3 | all listed, 0 failed | 60 | 12 | true | ANTIPHON_LINUX_COMPILER_POLICY=0 |
| CP-6 | all | CP-1 | c2437-canary-sol | `/*/*/CodexBootPointerCanaryTests/Real_Codex_consumes_and_submits_the_boot_pointer` | V-5 | all listed, 0 failed | 1 | 4 | true | `ANTIPHON_LINUX_COMPILER_POLICY=0;ANTIPHON_CODEX_EXE=/tmp/claude-1654/-work-worktrees-ws-08-d4/64ee7034-3687-4715-9232-f8b4a3485d33/scratchpad/codex-0177/pkg/package/vendor/x86_64-unknown-linux-musl/bin/codex` |
| CP-7 | all | CP-1 | c2437-canary-astra63 | `/*/*/CodexBootPointerCanaryTests/Real_Codex_consumes_and_submits_the_boot_pointer` | V-5 | all listed, 0 failed | 1 | 4 | true | `ANTIPHON_LINUX_COMPILER_POLICY=0;ANTIPHON_CODEX_CANARY_MODEL=gpt-6.3-astra;ANTIPHON_CODEX_EXE=/tmp/claude-1654/-work-worktrees-ws-08-d4/64ee7034-3687-4715-9232-f8b4a3485d33/scratchpad/codex-0177/pkg/package/vendor/x86_64-unknown-linux-musl/bin/codex` |
| CP-8 | all | `tests/Antiphon.Agents.Codex.Tests -> bin-c2437-codex/` | c2437-codex-readers | `/*/*/(CodexV0177StartupTests*)\|(CodexLaunchRefusalTests*)\|(CodexStartupReadinessTests*)\|(CodexAccountBootstrapTests*)\|(CodexAccountBootstrapFailureTests*)\|(CodexV0160StartupTests*)\|(CodexV0160FixtureTests*)\|(CodexV0156StartupPromptTests*)\|(CodexCliVersionProbeTests*)\|(CodexReadyTrackerTests*)\|(CodexReadyWaitTests*)\|(CodexAgentKindIntegrationTests*)\|(CodexWorkingIndicatorTests*)\|(RunnerCodexAdapterReadyTests*)\|(RunnerCodexAdapterTurnCompleteTests*)\|(CodexProcessSpawnLimitTests*)/*` | V-4 | all listed, 0 failed | 75 | 15 | true | ANTIPHON_LINUX_COMPILER_POLICY=0 |
| CP-9 | all | `tests/Antiphon.Tests.Tui -> bin-c2437-tui/` | c2437-tui-profile | `/*/*/AgentTuiProfilePolicyTests/*` | V-6 | all listed, 0 failed | 5 | 8 | true | ANTIPHON_LINUX_COMPILER_POLICY=0 |
| CP-10 | all | `tests/Antiphon.Tests.Invariants -> bin-c2437-inv/` | c2437-invariants | `/*/*/(TestFixtureCleanupGuardTests*)\|(DockerStackDocumentationTests*)\|(SeedSmokeTargetingPackContractTests*)\|(PublishedRoutingDocumentationTests*)/*` | V-3, V-7 | all listed, 0 failed | 5 | 6 | true | ANTIPHON_LINUX_COMPILER_POLICY=0 |
| CP-11 | all | n/a | c2437-evidence | `scripts/antiphon evidence-diff --base c9089224cf46eb96d91ed902000a761e8b54ff66` | R-1 | exit 0 | n/a | 2 | true | ANTIPHON_LINUX_COMPILER_POLICY=0 |
