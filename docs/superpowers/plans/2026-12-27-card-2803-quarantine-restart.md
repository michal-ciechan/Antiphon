# CARD-2803 Recover interrupted quarantine removal on the same volume

Code task 23abf828 starts at faa0283402ca184daa57c5c022acfff0b7b8c0f8. The card and brief supply the acceptance cases. Keep the existing ledger format, current-mount guards, native disposition, publication check and deadlines. Only the recorded registration comparison spans restarts. Outside writes to runner-owned paths are unsupported.

## Verification and cost

- V-1 exercises the Linux slot pool with an interrupted worktree unlink, ctime drift and another mount number. Automatic and Pushed release must remove the original registration. Preserve a replacement at the same name and a new unpublished reflog commit. Include the old proof format and a device number change.
- V-2 uses 17 and 128 empty nested repositories, one private commit among 100, and 129 repositories. Check published cleanup, history coverage, private bytes and the upper bound.
- V-3 runs state-init over test directories, tracing the ownership calls for an already owned tree, a group mismatch, disappearing paths, persistent errors and dangling links.
- R-1 covers the direct ledger, reset, quarantine and startup contracts. R-2 covers policy, mechanical, platform, layering, fixture cleanup, impact index and the parallel repository invariants. Regenerate the index and check the land graph with their tools. Build with analyzers at the end. No PCs assigned.

Reuse the slot template, in-process Git fixture creation, fake clock and existing process limiters. Each Linux registration case uses a real local origin and a single interruption. Expect tens of Git starts per recovery and two per nested bare repository plus worktree status and index checks. Expect seconds per case within the 60 s Git floor. The shell uses the existing temporary tree and chown shim. Use one green build per project and the checkpoint runner's host slots. The invariant row covers checks distributed across the main project's Invariants namespaces.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | red | tests/Antiphon.SessionRunner.Tests | runner-red | `/*/*/C2541QuarantineAutoReleaseTests/C2803_*` | V-1, V-2 | stale proof and nested limit | 9 | 3 |
| CP-2 | red | tests/Antiphon.ServerStack.Tests | init-red | `/*/*/RemoteScriptContractTests/C2803_*` | V-3 | chown on matching ownership | 1 | 3 |
| CP-3 | green | tests/Antiphon.SessionRunner.Tests | slots | `/*/*/(C2541QuarantineAutoReleaseTests*)\|(C0824WorkspaceSlotCustodyTests*)\|(C0824WorkspaceSlotRehomeTests*)\|(C0824WorkspaceSlotResetTests*)\|(C2546WorkspaceSlotRecoveryTests*)/*` | V-1, V-2, R-1 | pass | 140 | 10 |
| CP-4 | green | tests/Antiphon.ServerStack.Tests | state-init | `/*/*/(RemoteScriptContractTests*)\|(CodexRunnerImageContractTests*)\|(DindRunnerContractTests*)/*` | V-3, R-1 | pass | 200 | 9 |
| CP-5 | green | tests/Antiphon.Tests | parallel-invariants | `/*/*.Invariants/*/*` | R-2 | pass | 50 | 8 |
| CP-6 | green | CP-5 | guards | `/*/*/(TestClassificationPolicyTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(DerivedImpactIndexTests*)\|(TestFixtureCleanupAnalyzerTests*)\|(C1960QuarantineReleaseRouteTests*)/*` | R-1, R-2 | pass | 20 | 4 |
| CP-7 | green | tests/Antiphon.Tests.Invariants | cleanup | `/*/*/TestFixtureCleanupGuardTests/*` | R-2 | pass | 1 | 3 |
