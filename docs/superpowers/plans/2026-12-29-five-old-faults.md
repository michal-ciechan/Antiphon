# Five old faults

Base `c20824aaa2c215ca6d79f02d431a95eedb8ae78b`. Findings are in the [first investigation](../../investigations/2026-12-28-old-cards-a.md) and [second investigation](../../investigations/2026-12-28-old-cards-b.md).

## Verification design

- V-1. CARD-0875. The Linux Bash seed cleans its exact owned stage after a post-copy refusal, TERM, HUP or an abrupt shell error. The test drives the production seed and EXIT handler with a private host directory, real filesystem operations and modeled Docker and donor transport.
- R-1. A failed copy still removes its owned stage. A same-prefix sibling and retained recovery remain intact. An accepted saved donor retains its published recovery and marker. The volume writer continues to own cleanup in the isolated fixture.
- V-2. CARD-0792. The Git service integration class joins the existing Git-only limiter and its assembly roster.
- R-2. The Git service exercises its existing real-CLI contracts in private repositories.
- V-3. CARD-0828. Late settlement cancels the driver, which publishes the cancellation receipt before reporting cancellation. Execution and its slot release are joined.
- R-3. Uncertainty alone lets the running row finish and leaves pending work unverified.
- V-4. CARD-0818. The first append gate opens when either gated callback path leaves its wait or assertions. An injected early cancellation proves release before writer disposal.
- R-4. On the successful path both callback variants retain exactly-once lines without overlapping writes.
- V-5. CARD-0850. The summary counts selected builds. A command-only run with an unused build reports zero and a mixed report with one selected build reports one.
- R-5. Structured receipts preserve unused-build metadata and existing output retention.
- R-6. Run the requested policy, mechanical, platform and layering guards and the matching explicit impact rows. Run `bash -n scripts/c590-remote.sh` as the shell syntax check. Inspect fresh TRX membership and report platform skips separately.

The scope is bounded by the methods and classes below. The broadest invariant is that checkpoint processes and outputs have one owner. The explicit impact roster covers its named contract classes, with roughly 10 minutes estimated for that project and four minutes for the assembly-census project graph. No unbounded test class selection is needed. Analyzers are on for the final grouped build. Each project is built once per group and uses native outputs.

PC-1 removes the exit cleanup. Run V-1’s five argument variants as one method-scoped cycle. PC-2 removes the Git limiter annotation. PC-3 lets the late-settlement driver acknowledge cancellation through a separate signal while omitting the receipt observed by the assertion. The driver can still settle, exposing the missing receipt without stranding teardown. PC-4 removes the append-gate finally. PC-5 counts all build records. All controls await separately commissioned SourceLanding Mutation.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | Red | tests/Antiphon.ServerStack.Tests | red-cache | `/*/*/RemoteScriptContractTests/C875_Seed_removes_only_its_stage_on_exit` | V-1, R-1 | Three defects and one passing copy-error control on the red-first fixture | 4 | 5 | |
| CP-2 | Red | tests/Antiphon.Server.Git.Tests | red-git | `/*/*/ServerGitProcessSpawnLimitTests/Git_only_classes_carry_the_git_lane_limiter` | V-2 | Missing attribute | 1 | 2 | |
| CP-3 | Red | tests/Antiphon.Tests | red-report | `/*/*/ReportWriterTests/unused_builds_do_not_count_toward_the_summary` | V-5 | Counts an unused build | 1 | 3 | |
| CP-4 | GateRed | tests/Antiphon.Tests.Checkpoints | red-append | `/*/*/CheckpointExecutorLogTests/cancelled_entry_wait_opens_the_append_gate` | V-4 | Closed gate after cancellation | 1 | 2 | |
| CP-5 | Final | tests/Antiphon.ServerStack.Tests | cache | `/*/*/RemoteScriptContractTests/(C875_Seed_removes_only_its_stage_on_exit*)\|(C849_Seed_refuses_invalid_donors_and_partial_payloads*)\|(C849_Saved_donor_archive_is_checked_and_imported_without_a_container*)\|(C0995_Deploy_temp_checks_host_absence_before_checkout*)\|(C1105_Deploy_parent_orders_checkout_and_boot_files_before_recycle*)\|(C849_Deploy_ordering_contract_is_pinned*)\|(C849_Deploy_temp_names_saved_import_when_seed_is_missing*)\|(C849_Deploy_temp_observes_inaccessible_docker_mountpoints_with_sudo*)` | V-1, R-1, R-6 | All named methods | 12 | 4 | |
| CP-6 | Final | tests/Antiphon.Server.Git.Tests | git | `/*/*/(GitServiceTests*)\|(ServerGitProcessSpawnLimitTests*)/*` | V-2, R-2 | Both classes | 2 | 2 | |
| CP-7 | Final | tests/Antiphon.Tests.Checkpoints | checkpoint | `/*/*/(CheckpointTaskOwnershipTests*)\|(CheckpointExecutorLogTests*)\|(ReportWriterTests*)\|(CheckpointReceiptSafetyTests*)/*` | V-3–5, R-3–6 | All named classes | 4 | 4 | |
| CP-8 | Final | tests/Antiphon.Tests.Scripts | cache-volume | `/*/*/CacheSeedNpmOwnershipTests/*` | R-1 | Native UID ownership | 3 | 3 | |
| CP-9 | Final | tests/Antiphon.Tests | guards | `/*/*/(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(TestLaneCategoryGuardTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)\|(HostCleanupCheckpointReceiptTests*)\|(ProcessSpawnLimitTests*)/*` | R-6 | All named classes | 11 | 6 | |
| CP-10 | Final | CP-9 | platform-roster | `/*/*/WindowsUnitPlatformAdmissionInvariantTests/C1210_Roster_closure_matches_source_gates` | R-6 | Roster closure | 1 | 1 | |
| CP-11 | Final | tests/Antiphon.Tests.AssemblyCensus | census | `/*/*/CheckpointLaneCensusTests/*` | R-6 | Census | 1 | 4 | |
| CP-12 | Final | tests/Antiphon.Tests.Checkpoints.Contracts | process-contracts | `/*/*/(C1981LeaseTempDriverTests*)\|(CheckpointBoundedReaderTests*)\|(CheckpointFixtureGitEnvironmentTests*)\|(CheckpointFixtureProcessTests*)\|(CheckpointLargeStampTests*)\|(CheckpointRecoveryFixtureTests*)\|(CheckpointRecoveryLinuxTests*)\|(CheckpointRepeatHostTests*)\|(CheckpointShadowCustodyTests*)\|(CheckpointSourceGitBoundsTests*)\|(CheckpointStatePublicationTests*)\|(CheckpointStepDeadlineProcessContractTests*)\|(CheckpointTempLifecycleTests*)\|(CheckpointTerminalReceiptTests*)\|(DetachedLauncherTests*)\|(HeldPipeProcessContractTests*)\|(RerunFilterHostTests*)\|(SafeDeleteProcessBoundaryTests*)\|(TempRootSweepAnchoredDeleteTests*)/*` | R-6 | All named classes subject to explicit platform skips | 19 | 10 | |
| CP-13 | Final | tests/Antiphon.Tests.Invariants | cleanup | `/*/*/TestFixtureCleanupGuardTests/*` | R-6 | Fixture custody guard | 1 | 2 | |
| CP-14 | Final | tests/Antiphon.Agents.Pty.Tests | pty-limiter | `/*/*/ProcessSpawnLimitTests/*` | R-6 | Pty limiter roster | 1 | 2 | true |
| CP-15 | Final | tests/Antiphon.SessionRunner.Tests | runner-limiter | `/*/*/ProcessSpawnLimitTests/*` | R-6 | Runner limiter roster | 1 | 2 | |
| CP-16 | Windows | tests/Antiphon.Tests.Checkpoints.Contracts | contracts-windows | `/*/*/(CheckpointFixtureGitEnvironmentTests*)\|(CheckpointLargeStampTests*)\|(CheckpointRecoveryFixtureTests*)\|(CheckpointRecoveryWindowsTests*)\|(CheckpointRepeatHostTests*)\|(CheckpointShadowCustodyTests*)\|(CheckpointStatePublicationTests*)\|(CheckpointStepDeadlineProcessContractTests*)\|(CheckpointTempLifecycleTests*)\|(CheckpointWindowsAnchoredDeleteTests*)\|(CheckpointWindowsAnchoredPathDeleteWitnessTests*)\|(RerunFilterHostTests*)\|(TimeoutProcessContractTests*)/*` | R-6 | Native Windows impact rows | 13 | 10 | |
| CP-17 | Final | n/a | bash-syntax | `bash -n scripts/c590-remote.sh` | R-6 | Exit zero | n/a | 1 | |
