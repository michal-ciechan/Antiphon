# CARD-2831 Let other sessions run during slot cleanup

Code task 9eacfad3 starts at 3c269e1a7a666aa15d115cf62286d2c45671b8e7. Use the existing durable Releasing intent and keep live cleanups distinct from abandoned transitions. Keep admission, shared repository changes and final ledger writes ordered. Let the reserved directory's measurement and deletion run outside the dispatcher gate. Keep the 120 s launch budget and the custody and quarantine rules. External writers in owned trees are unsupported.

## Verification

- V-1 pauses real release cleanup in C2546WorkspaceSlotRecoveryTests. Release the exited session, deny a fresh launch and duplicate cleanup of that directory, and mirror, start, kill and publish in a sibling before resuming. Check both final owners and the published commit.
- V-2 cuts a release before cleanup. In a fresh dispatcher refuse launch in the interrupted directory and require a clean next generation before use.
- R-1 covers the runner pool, holder and quarantine classes, dispatcher ordering and the server slot transport and visibility classes. Inspect the lock order for simultaneous release, stop, retirement, reset and quarantine. Check the Windows-only skips separately.
- R-2 covers every project selected by `impacted-classes --repository-invariants --json`, including the policy, platform, mechanical, layering and cleanup guards. Each project's Invariants namespace owns its full set of repository checks, including shared linked classes. Allow 1–6 minutes per project including builds. Add the remaining policy and index tests explicitly. Regenerate the index with its tool, run evidence-diff, compare with master and finish with one analyzer-enabled runner test project build through build-slot.
- No PCs assigned. Use the checkpoint tool's own build slots, committed HEAD, `--after red` then `--after green` and `--row-timeout 3600s`. Keep generated evidence under .antiphon/checkpoints.

## Cost

Two independent scratch copies of the shared libgit2 template, two leases per case, one small ignored file, a fake clock, a recording runtime and a barrier in place of any timed wait. No setup or teardown commands. Real worktree operations and a local push need the Git contract. Expect tens of Git processes per case including helpers, a few seconds on Linux. At 0.6 s per start and three starts per Git for Windows call, 30 calls would cost about 54 s. Keep the existing process limiter and 60 s floor. Use trace2 to count starts. Reuse one build per project in green.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | red | tests/Antiphon.SessionRunner.Tests | release-red | `/*/*/C2546WorkspaceSlotRecoveryTests/C2831_*` | V-1, V-2 | blocked stop and dirty launch | 2 | 3 |
| CP-2 | green | tests/Antiphon.SessionRunner.Tests | runner | `/*/*/(C2546WorkspaceSlotRecoveryTests*)\|(PhoneHomeCommandDispatcherTests*)\|(C2682WarmRetentionTests*)\|(SlotResetHolderScanTests*)\|(C2616SettledSlotHolderTests*)\|(C2627AbandonedSlotScanTests*)\|(NamedSlotColdResetTests*)\|(C395DirectSlotLaunchGateTests*)/*` | V-1, V-2, R-1 | pass | 65 | 6 |
| CP-3 | green | CP-2 | pool | `/*/*/(C0824RunnerBranchRefsTests*)\|(C0824WindowsSlotHolderTests*)\|(C0824WindowsSlotLongPathTests*)\|(C0824WorkspaceSlotColdResetTests*)\|(C0824WorkspaceSlotCustodyTests*)\|(C0824WorkspaceSlotNativeRehomeTests*)\|(C0824WorkspaceSlotOverflowTests*)\|(C0824WorkspaceSlotProcessScanTests*)\|(C0824WorkspaceSlotRehomeTests*)\|(C0824WorkspaceSlotResetTests*)\|(C2541QuarantineAutoReleaseTests*)/*` | R-1 | pass | 140 | 9 |
| CP-4 | green | tests/Antiphon.Tests | transport | `/*/*/(C0824WorkspaceSlotServerTests*)\|(C0824WorkspaceSlotRoleGateTests*)\|(C0824WorkspaceSlotRoleSettingsTests*)\|(C0824WindowsSlotAdmissionTests*)\|(C0824WindowsSlotCheckoutTests*)\|(C2440WorkspacePoolVisibilityTests*)/*` | R-1 | pass | 50 | 6 |
| CP-5 | green | CP-4 | guards | `/*/*/(TestClassificationPolicyTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(DerivedImpactIndexTests*)/*` | R-2 | pass | 20 | 3 |
| CP-6 | green | tests/Antiphon.Agents.Pty.Tests | CP-invariants-antiphon.agents.pty.tests | `/*/*.Invariants/*/*` | R-2 | pass | 1 | 2 |
| CP-7 | green | tests/Antiphon.E2E | CP-invariants-e2e | `/*/*.Invariants/*/*` | R-2 | pass | 1 | 2 |
| CP-8 | green | tests/Antiphon.GitInProcess.Tests | CP-invariants-antiphon.gitinprocess.tests | `/*/*.Invariants/*/*` | R-2 | pass | 1 | 2 |
| CP-9 | green | tests/Antiphon.MarkdownPdf.Tests | CP-invariants-antiphon.markdownpdf.tests | `/*/*.Invariants/*/*` | R-2 | pass | 1 | 2 |
| CP-10 | green | tests/Antiphon.Messaging.Tests | CP-invariants-messaging | `/*/*.Invariants/*/*` | R-2 | pass | 1 | 2 |
| CP-11 | green | tests/Antiphon.PtyHost.Tests | CP-invariants-antiphon.ptyhost.tests | `/*/*.Invariants/*/*` | R-2 | pass | 1 | 2 |
| CP-12 | green | tests/Antiphon.Resilience.Tests | CP-invariants-antiphon.resilience.tests | `/*/*.Invariants/*/*` | R-2 | pass | 1 | 2 |
| CP-13 | green | tests/Antiphon.Server.DesktopLegacyRelease.Tests | CP-invariants-antiphon.server.desktoplegacyrelease.tests | `/*/*.Invariants/*/*` | R-2 | pass | 1 | 2 |
| CP-14 | green | tests/Antiphon.Server.Git.Tests | CP-invariants-antiphon.server.git.tests | `/*/*.Invariants/*/*` | R-2 | pass | 1 | 2 |
| CP-15 | green | tests/Antiphon.ServerStack.Tests | CP-invariants-antiphon.serverstack.tests | `/*/*.Invariants/*/*` | R-2 | pass | 1 | 2 |
| CP-16 | green | CP-2 | CP-invariants-sessionrunner | `/*/*.Invariants/*/*` | R-2 | pass | 1 | 2 |
| CP-17 | green | tests/Antiphon.Tests.AssemblyCensus | CP-invariants-antiphon.tests.assemblycensus | `/*/*.Invariants/*/*` | R-2 | pass | 1 | 6 |
| CP-18 | green | tests/Antiphon.Tests.Invariants | CP-invariants-antiphon.tests.invariants | `/*/*.Invariants/*/*` | R-2 | pass | 1 | 2 |
| CP-19 | green | tests/Antiphon.Tests.Scripts | CP-invariants-antiphon.tests.scripts | `/*/*.Invariants/*/*` | R-2 | pass | 1 | 2 |
| CP-20 | green | tests/Antiphon.Tests.Tui | CP-invariants-antiphon.tests.tui | `/*/*.Invariants/*/*` | R-2 | pass | 1 | 2 |
| CP-21 | green | CP-4 | CP-invariants-tests | `/*/*.Invariants/*/*` | R-2 | pass | 1 | 6 |
