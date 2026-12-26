# CARD-2764 — Include runner tmp in the retirement proof

Code task `b01cf598` starts at `919bdc45a0ffb2222b10d544b18ba3452988d62f`. The brief and card supply the requirements. Retain the host proof protocol and the local safety checks of CARD-2759. No change to the main runner's v1 policy. A temporary volume can outlive its work volume.

## Verification

- V-1 removes the linked admin while leaving the modified checkout in tmp. The preview must refuse and name the checkout. A separate dirty repository must also block beside valid tool snapshots.
- V-2 runs real inventory, offline audit and host publication proof for a standalone clone, an unpublished tip, a bare repository and a surviving tmp volume. Check the actual published object and request, or the specific refusal. No deletion.
- V-3 checks a clean, no-remote fixture against a different author, dirt, a misleading ancestor and a symlink. Reuse the assembled script and the local proof. Manually compare the allowlist with the read-only host census and measure discovery on 100,000 ordinary files.
- R-1 covers adjacent retirement callers and the parallel invariant row, including policy, mechanical, platform and layering guards. R-2 covers the affected classes and method rows selected by impacted-classes. Record the final filters after index generation. No PC or mutation execution assigned.

## Cost

Use Linux, real Git, existing owned roots, the class deadline and ProcessSpawnLimit. The fixture cases use the assembled audit directly to avoid a Docker adapter and coordinator per refusal. Use full preview for loss of a worktree, the host proof and tmp-only mounts. Expect one seed, at most one extra Git clone per vector and seconds to tens of seconds per preview. Record actual outcomes and cost. Discovery should have a constant process count for ordinary files. All main project green rows share a build.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | red | tests/Antiphon.Tests | tmp-red | `/*/*/VolumeRetirementContentTests/(Tmp_*)\|(Claude_bash_edit_diff_snapshots_are_disposable_tool_scratch*)` | V-1, V-2, V-3 | missed tmp proof | 11 | 5 |
| CP-1b | proof-red | tests/Antiphon.Tests | tmp-proof-red | `/*/*/VolumeRetirementContentTests/Tmp_repository_needs_its_own_publication_proof*` | V-2 | absent request or object proof | 4 | 4 |
| CP-2 | green | tests/Antiphon.Tests | tmp-content | `/*/*/VolumeRetirementContentTests/*` | V-1, V-2, V-3 | pass | 80 | 14 |
| CP-3 | green | CP-2 | parallel-invariants | `/*/*.Invariants/*/*` | R-1, R-2 | pass | 50 | 8 |
| CP-4 | green | CP-2 | tmp-wrapper | `/*/*/VolumeRetirementWrapperTests/*` | V-2, R-1 | pass | 8 | 7 |
| CP-5 | green | CP-2 | tmp-proof | `/*/*/(VolumeRetirementHostProofTests*)\|(VolumeRetirementPublicationTests*)/*` | R-1 | pass | 25 | 10 |
| CP-6 | green | CP-2 | tmp-receipts | `/*/*/(VolumeRetirementReceiptTests*)\|(VolumeRetirementApplyGateTests*)\|(VolumeRetirementCloseExemptionTests*)/*` | R-1 | pass | 20 | 12 |
| CP-7 | green | CP-2 | guards | `/*/*/(TestClassificationPolicyTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(TestFixtureCleanupAnalyzerTests*)\|(ProcessSpawnLimitTests*)/*` | R-1, R-2 | pass | 25 | 3 |
| CP-8 | green | CP-2 | remote | `/*/*/RemoteScriptContractTests/(C0995_Deploy_temp_checks_host_absence_before_checkout*)\|(C1105_Deploy_parent_orders_checkout_and_boot_files_before_recycle*)\|(C849_Deploy_ordering_contract_is_pinned*)\|(C849_Deploy_temp_names_saved_import_when_seed_is_missing*)\|(C849_Deploy_temp_observes_inaccessible_docker_mountpoints_with_sudo*)` | R-2 | pass | 5 | 2 |
| CP-9 | green | tests/Antiphon.Tests.Invariants | cleanup | `/*/*/(TestFixtureCleanupGuardTests*)\|(DockerStackDocumentationTests*)/*` | R-2 | pass | 2 | 3 |
| CP-10 | green | tests/Antiphon.SessionRunner.Tests | runner-limit | `/*/*/ProcessSpawnLimitTests/*` | R-2 | pass | 1 | 2 |
| CP-11 | green | tests/Antiphon.Agents.Pty.Tests | pty-limit | `/*/*/ProcessSpawnLimitTests/*` | R-2 | pass | 1 | 2 |
| CP-12 | green | tests/Antiphon.Tests.AssemblyCensus | census | `/*/*/CheckpointLaneCensusTests/*` | R-2 | pass | 1 | 6 |
