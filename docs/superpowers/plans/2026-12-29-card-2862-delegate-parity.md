# CARD-2862 delegate parity and diagnostics

Task baseline `020c5cfd2506b2084599cdb2fa234e592fd132cc`. This follow-up addresses notes 1, 2 and 4 of Review `cabb47d5` on the [landed plan](2026-12-29-card-2862-2864-follow-ups.md). Its CP-1 through CP-12 are historical. Restart the runner to activate the A2A logging change. Checkpoint and CLI changes take effect on the next invocation.

- V-1. Build and test hosts receive none of the delegate binding. The checkpoint tool retains its own binding and command rows can carry it. Exercise the prepared child on both shell branches and check that the three cleanup cases refuse with their intended status inside a delegate.
- V-2. An unwritable diagnostic sink leaves the wrapped child's nonzero exit, scrubbed environment and lease release observable. The healthy sink still emits one names-only diagnostic.
- V-3. A2A logs exception type, message and stack with prompt text removed, saves the safe Failed sentence, and accepts a subsequent turn. Exercise routing and invalid CWD through the production endpoint using fake launchers.
- V-4. Inspect fresh TRX from CP-7 and CP-8 once with the real delegate binding on the checkpoint invocation and once with all binding keys removed from that invocation. Compare the case/outcome multisets, including skips. Require the three cleanup cases to pass.
- R-1. Run the closed Final rows and matching impact classes, including the policy and layering guards. Inspect the diagnostic's existing consumers and run evidence-diff and merge-tree. On Linux run the CLI with stderr closed and with stderr redirected to `/dev/full`. The wrapper must return the child exit in both cases under a build slot.

The only full assemblies are Checkpoints and Checkpoints.Contracts, explicitly required for environment parity. Review `cabb47d5` observed 942 and 289 cases respectively, including skips. Costlier classes include `C1307CliCancellationTests`, `CheckpointSourceExecutionTests`, `CheckpointCrossShaParityTests`, `CheckpointColdBuildTests`, `CheckpointRepeatBuildIsolationTests`, and `CheckpointLargeStampTests`. The fixtures use real CLI and shell launches, owned temporary Git repositories, native deletion and process cleanup, real compiler and repeat-isolation tests, and large-file reads. The checkpoint estimates are provisional against the named-class predecessor. Run the two assemblies sequentially. Replay CP-7 and CP-8 with the same filters and analyzer properties via `checkpoints row --no-build --analyzers --expected-source-sha <head>` after removing the task/session IDs, API origin, task token, worktree binding and disk hold from the invocation. The broad Unit lane remains with nightly and rc.

## Native Windows

The process driver prepares environment before its native owner selects Windows or Linux. The Windows receipt owes CP-6 through CP-8, including the actual wrapped child and checkpoint Windows process owners, and the exact class selections identified in the landed plan for CP-4, CP-5 and CP-6. CP-2 exercises both command shapes without requiring a Windows process. The A2A log path is portable.

## Positive controls

SourceLanding Mutation owns the [landed candidates](../mutations/2026-12-29-card-2862-2864-candidates.md) and the [follow-up candidates](../mutations/2026-12-29-card-2862-delegate-parity-candidates.md).

- PC-4. Leave the task and session IDs in the test-host environment. Run `/*/*/ProcessDriverTests/C0825_checkpoint_children_strip_inherited_runner_configuration` and require the binding assertion to fail.
- PC-5. Let the diagnostic failure escape. Run `/*/*/BuildSlotScriptTests/C2862_failed_diagnostic_preserves_the_child_exit` and require the full, disposed and closed-descriptor variants to go red on the exit contract.
- PC-6. Log just the exception type. Run `/*/*/GrokA2AEndpointTests/An_exception_stores_failed_and_allows_the_next_turn` and require the message assertion to fail.
- PC-7. Skip the prompt redaction for the diagnostic. Run the same A2A method and require the routing case to fail its prompt-absence assertion.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | Red | tests/Antiphon.Tests.Checkpoints | driver-red | `/*/*/ProcessDriverTests/C0825_checkpoint_children_strip_inherited_runner_configuration` | V-1 | Leaked binding IDs | 1 | 4 | |
| CP-2 | Red | tests/Antiphon.Tests.Checkpoints | cleanup-red | `/*/*/OutputCleanupTests/(run_refuses_tracked_latest_before_writing*)\|(referenced_project_tracked_output_is_refused_before_the_build*)\|(preflight_git_failure_exits_2_without_writing*)` | V-1 | Intended refusal replaced by exit 10 | 3 | 4 | |
| CP-3 | Red | tests/Antiphon.Tests.Scripts | slot-red | `/*/*/BuildSlotScriptTests/C2862_failed_diagnostic_preserves_the_child_exit` | V-2 | Diagnostic write throws | 2 | 4 | |
| CP-4 | Red | tests/Antiphon.SessionRunner.Tests | turn-red | `/*/*/GrokA2AEndpointTests/An_exception_stores_failed_and_allows_the_next_turn` | V-3 | Message and stack missing | 4 | 4 | |
| CP-5 | Final | tests/Antiphon.Tests | guards | `/*/*/(AdvisoryChangePolicyTests*)\|(C1729LayeringGuardTests*)\|(HostCleanupCheckpointReceiptTests*)\|(MechanicalPcContractTests*)\|(NativeLinuxPolicyWitnessTests*)\|(ProcessSpawnLimitTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(TaskPlatformGuidanceTests*)\|(TestClassificationGuardTests*)\|(TestClassificationPolicyTests*)\|(TestLaneCategoryGuardTests*)/*` | R-1 | Guard classes | 12 | 6 | |
| CP-6 | Final | tests/Antiphon.Tests.Scripts | slot | `/*/*/(BuildSlotScriptTests*)\|(CheckpointLauncherTests*)\|(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)/*` | V-2, R-1 | Script and diagnostic callers | 4 | 4 | |
| CP-7 | FinalParity | tests/Antiphon.Tests.Checkpoints | driver | `/*/*/*/*` | V-1, V-4 | Delegate parity | 900 | 15 | true |
| CP-8 | FinalParity | tests/Antiphon.Tests.Checkpoints.Contracts | contracts | `/*/*/*/*` | V-1, V-4 | Delegate parity | 250 | 15 | true |
| CP-9 | Final | tests/Antiphon.SessionRunner.Tests | turn | `/*/*/(GrokA2AEndpointTests*)\|(ClaudeA2AEndpointTests*)\|(ProcessSpawnLimitTests*)/*` | V-3, R-1 | Runner callers | 3 | 4 | |
| CP-10 | Final | tests/Antiphon.Agents.Codex.Tests | codex | `/*/*/CodexA2AEndpointTests/*` | V-3, R-1 | Codex callers | 1 | 4 | |
| CP-11 | Final | tests/Antiphon.Tests.Invariants | cleanup-guard | `/*/*/TestFixtureCleanupGuardTests/*` | R-1 | Fixture cleanup guard | 1 | 4 | |
| CP-12 | Final | tests/Antiphon.Tests.AssemblyCensus | limiter-census | `/*/*/CheckpointLaneCensusTests/*` | R-1 | Process limiter census | 1 | 15 | |
| CP-13 | Final | tests/Antiphon.Agents.Pty.Tests | pty-limiter | `/*/*/ProcessSpawnLimitTests/*` | R-1 | Process limiter guard | 1 | 4 | true |
