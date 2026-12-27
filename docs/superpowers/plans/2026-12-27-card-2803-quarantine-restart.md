# CARD-2803 Recover interrupted quarantine removal on the same volume

Code task 23abf828 starts at faa0283402ca184daa57c5c022acfff0b7b8c0f8. The card and brief supply the acceptance cases. Keep the existing ledger format, current-mount guards, native disposition, publication check and deadlines. Only the recorded registration comparison spans restarts. Outside writes to runner-owned paths are unsupported.

## Verification and cost

- V-1 exercises the Linux slot pool with an interrupted worktree unlink, ctime drift and another mount number. Automatic and Pushed release must remove the original registration. Preserve a replacement at the same name and a new unpublished reflog commit. Include the old proof format and a device number change.
- V-2 uses 17 and 128 empty nested repositories, one private commit among 100, and 129 repositories. Check published cleanup, history coverage, private bytes and the upper bound.
- V-3 runs state-init over test directories, tracing the ownership calls for an already owned tree, a group mismatch, disappearing paths, persistent errors and dangling links.
- R-1 covers the direct ledger, reset, quarantine and startup contracts. R-2 covers policy, mechanical, platform, layering, fixture cleanup, impact index and the parallel repository invariants. Regenerate the index and check the land graph with their tools. Build with analyzers at the end. No PCs assigned.

Reuse the slot template, in-process Git fixture creation, fake clock and existing process limiters. Each Linux registration case uses a real local origin and a single interruption. Expect tens of Git starts per recovery and two per nested bare repository plus worktree status and index checks. Expect seconds per case within the 60 s Git floor. The shell uses the existing temporary tree and chown shim. Use one green build per project and the checkpoint runner's host slots. The invariant row covers checks distributed across the main project's Invariants namespaces.

The first Final attempt at b2ca12d96b retained the changed common directory but its invalid target prevented origin refresh. CP-3 retries with a valid alternate repository of equal path length. CP-4 hit 3600 s without TRX (20261227-185729-2d01). Its three classes include 226 remote-script methods with 188 limited methods. CP-8 through CP-19 partition the entire selection by prefix and class on one build. Each remote-script method belongs to exactly one partition. Preserve CP-4 as the failed attempt.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | red | tests/Antiphon.SessionRunner.Tests | runner-red | `/*/*/C2541QuarantineAutoReleaseTests/C2803_*` | V-1, V-2 | stale proof and nested limit | 9 | 3 |
| CP-2 | red | tests/Antiphon.ServerStack.Tests | init-red | `/*/*/RemoteScriptContractTests/C2803_*` | V-3 | chown on matching ownership | 1 | 3 |
| CP-3 | green | tests/Antiphon.SessionRunner.Tests | slots | `/*/*/(C2541QuarantineAutoReleaseTests*)\|(C0824WorkspaceSlotCustodyTests*)\|(C0824WorkspaceSlotRehomeTests*)\|(C0824WorkspaceSlotResetTests*)\|(C2546WorkspaceSlotRecoveryTests*)/*` | V-1, V-2, R-1 | pass | 140 | 10 |
| CP-4 | first | tests/Antiphon.ServerStack.Tests | state-init | `/*/*/(RemoteScriptContractTests*)\|(CodexRunnerImageContractTests*)\|(DindRunnerContractTests*)/*` | V-3, R-1 | pass | 200 | 9 |
| CP-5 | green | tests/Antiphon.Tests | parallel-invariants | `/*/*.Invariants/*/*` | R-2 | pass | 50 | 8 |
| CP-6 | green | CP-5 | guards | `/*/*/(TestClassificationPolicyTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(DerivedImpactIndexTests*)\|(TestFixtureCleanupAnalyzerTests*)\|(C1960QuarantineReleaseRouteTests*)/*` | R-1, R-2 | pass | 20 | 4 |
| CP-7 | green | tests/Antiphon.Tests.Invariants | cleanup | `/*/*/TestFixtureCleanupGuardTests/*` | R-2 | pass | 1 | 3 |
| CP-8 | split | tests/Antiphon.ServerStack.Tests | init | `/*/*/RemoteScriptContractTests/(C1168*)\|(C1331*)\|(C2803*)` | V-3, R-1 | pass | 6 | 2 |
| CP-9 | split | CP-8 | images | `/*/*/(CodexRunnerImageContractTests*)\|(DindRunnerContractTests*)/*` | R-1 | pass | 10 | 3 |
| CP-10 | split | CP-8 | cleanup | `/*/*/RemoteScriptContractTests/(C1192_Cleanup*)\|(C1192_Daemon*)\|(C1192_Acquisition*)\|(C1192_Finalization*)` | R-1 | pass | 11 | 9 |
| CP-11 | split | CP-8 | ownership | `/*/*/RemoteScriptContractTests/(C1208_F*)\|(C1208_L*)\|(C1208_U*)\|(C1208_A*)\|(C1208_W*)` | R-1 | pass | 12 | 9 |
| CP-12 | split | CP-8 | removal | `/*/*/RemoteScriptContractTests/(C1008*)\|(C1338*)\|(C1316*)\|(C1374*)\|(C1361*)\|(C1087*)\|(C1697*)` | R-1 | pass | 22 | 9 |
| CP-13 | split | CP-8 | audit | `/*/*/RemoteScriptContractTests/(C1105_Git*)\|(C1335*)` | R-1 | pass | 9 | 9 |
| CP-14 | split | CP-8 | fixture | `/*/*/RemoteScriptContractTests/(C1192_Fixt*)\|(C1192_E*)\|(C1192_W*)\|(C1192_P*)\|(C1192_T*)\|(C1192_S*)\|(C1192_Fo*)\|(C1192_H*)\|(C1192_R*)\|(C1192_L*)\|(C1192_N*)\|(C1192_V*)\|(C1192_Ap*)` | R-1 | pass | 20 | 9 |
| CP-15 | split | CP-8 | identity | `/*/*/RemoteScriptContractTests/(C1208_R*)\|(C1208_O*)\|(C1208_D*)\|(C1208_I*)\|(C1208_C*)\|(C1208_M*)` | R-1 | pass | 13 | 9 |
| CP-16 | split | CP-8 | recycle | `/*/*/RemoteScriptContractTests/(C1105_J*)\|(C1105_V*)\|(C1105_R*)\|(C1105_D*)\|(C1105_Ge*)\|(C1105_M*)\|(C1105_C*)` | R-1 | pass | 20 | 9 |
| CP-17 | split | CP-8 | build | `/*/*/RemoteScriptContractTests/(C849*)\|(C1514*)\|(C1333*)\|(C0746*)\|(C0995*)` | R-1 | pass | 33 | 9 |
| CP-18 | split | CP-8 | cache | `/*/*/RemoteScriptContractTests/(C9*)\|(C106*)\|(C118*)\|(C1191*)\|(C1193*)\|(C1194*)\|(C1195*)\|(C1197*)\|(C1207*)` | R-1 | pass | 50 | 9 |
| CP-19 | split | CP-8 | script | `/*/*/RemoteScriptContractTests/(N*)\|(T*)\|(Cu*)\|(L*)\|(S*)\|(Ch*)\|(H*)\|(R*)\|(E*)\|(D*)\|(P*)` | R-1 | pass | 30 | 7 |
