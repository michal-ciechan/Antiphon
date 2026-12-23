# CARD-2402 Detect and accept Claude's Bypass Permissions dialog

Plan date: 2026-12-10. Planning base `4170e7165a64ec1c6509231a3ff36ecd42f94fd1`, which is `origin/master` at this check. Investigation `029a851df47b755e621d47988c3829e4205bc158` on `feat/card-task-be064ef5` (`docs/investigations/2026-12-10-card-2402-claude-bypass-permissions-dialog.md`). No production code in this dispatch.

Verification design is closed below (task 11fde33b). The proposed table is the input roster and is not imported. Code runs the `### Checkpoints` table under `## Verification design`.

Card platform is Any. `GET /api/runner-defaults` and `GET /api/session-runners` from this runner mirror both refused the connection on `127.0.0.1:17202`. Unit rows therefore stay unpinned: omit `--runner`, and omit `--platform`. The headed canary and the key measurement run on the desktop, because that is where Claude 2.1.341 and the check interpreter (session `06b2896b-131c-46c4-aa33-b78ea278d965`) were captured. Server2 is the wrong host for that canary: the container user-settings seed already carries this key (`DindRunnerContractTests`). The FakeClaude row is Windows because `FakeClaudeContractTests.SkipIfUnavailable` skips unless the OS is Windows.

## Ground truth

Citations are this base. The collision files match `origin/master` byte for byte: `RunnerTerminalSession.cs`, `GrokStartupReadiness.cs`, `AgentTaskDispatcher.cs`, and `SessionMessageQueueService*.cs`. Nothing on `origin/master` past this base touches them.

| Premise | What the code does | Implication |
|---|---|---|
| The check interpreter hides the operator's already-accepted bypass setting. | `CheckSpecialistLaunchPolicy.Apply` appends `--setting-sources ""` and `--settings` pointing at `check-tool-policy-v1.json` (`CheckSpecialistLaunchPolicy.cs:74-76`). That file is the deny-all hook JSON plus `disableAllHooks: false` and `remoteControlAtStartup: false` (`:56-58`). `IsArmed` deep-equals that same shape (`:15-18`). | S0 adds `skipDangerousModePermissionPrompt: true` on that armed object and in `IsArmed` only. |
| The shared deny-all document is a different file. | `SpecialistSpec.BuildDenyAllToolsSettingsJson` is hooks only (`SpecialistSpec.cs:41-58`). `SpecialistExecutionEvidence.PolicyFingerprint` hashes `DenyAllToolsSettingsJson` under `claude-check-isolated-settings-mcp-v1`. The provisioner writes that string to `.claude/settings.json`. | Leave `DenyAllToolsSettingsJson` and the fingerprint alone. |
| The container seed is already past this prompt. | `DindRunnerContractTests` expects `skipDangerousModePermissionPrompt` in the dind settings seed. `RealCliStubClaudeConfig` writes the same key. | S0 does not edit those seeds. |
| The live dialog is a generic Choice with no answerer. | Kinds are `None`, `TrustFolder`, `ToolPermission`, `Choice`, `EffortChoice`, `Question` (`ClaudeBlockingPrompt.cs:6-21`). After effort, trust, and tool-permission text, everything else with a choice footer is `Choice` (`:186`). | A new kind matches the captured title, both labels, and the footer, and only that screen. |
| Startup treats "do not answer" as ready. | `ClaudeReadinessResult.Ready` is `Ready` or `NotAnswerable` (`ClaudeStartupReadiness.cs:9`). Any other prompt logs `Skipping input probe` and returns `NotAnswerable` (`:83-87`). | A bypass launch must not take that arm. A launch without the flag still does. |
| Enter on the captured screen selects No. | The investigation's rendered screen defaults to `> No, exit`, with `Yes, I accept` unselected, footer `enter to confirm · esc to cancel`. `ReadHighlight` maps `noexit` to No and has no `yesiaccept` arm (`ClaudeBlockingPrompt.cs:238-243`). | The accept confirms a Yes highlight, then sends one Enter. Enter while the highlight is No is refused. |
| The accept keys are not measured. | No key was sent to session `06b2896b`. The trust ladder is `j`, Down (`\x1b[B`), Ctrl+N (`\x0e`) (`ClaudeTrustDialogKeys.HighlightNextCandidates`, `:108`). The CLI string table has `y` beside `Yes, I accept`. | M-1 measures the keys on a throwaway. Until that note exists, the candidate list is the trust ladder and `y` is absent. |
| The runner will not type into this dialog through the startup writer. | `RunnerTerminalSession.WriteStartupAsync` maps only `TrustFolder` and `EffortChoice` to an intent (`RunnerTerminalSession.cs:146-153`). Any other blocked kind is `ClaudeDialogInputIntent.None`, and `CheckDialogInput` then returns `ModalBlocked` (`SessionRunnerRuntime.RunnerSession.cs:172-186`). | This card does not edit `RunnerTerminalSession.cs`. Bypass keys go out through `WriteGuardedAsync` with a new intent. |
| Attach does not see launch args. | `StartAsync` has `spec.Args` (`RunnerClaudeAdapter.cs:55-63`). `AttachAsync` has only the session id (`:65-71`). `AgentSession` stores no args. `ResumeLaunch` is already derived from `request.Args` into `TranscriptSidecar` (`TranscriptSidecar.cs:38`, saved at `SessionRunnerRuntime.RunnerSession.cs:719-730`) and is not on `RunnerSessionDto`. | S4 stores the bypass fact the same way and projects it on the session DTO so attach can read it. |
| Recovery re-enters the same readiness. | Reconciliation and the delivery watchdog re-attach. Both call `WaitForReadyAsync`. This plan does not edit `SessionReconciliationService`, `AgentTaskDispatcher`, or `SessionMessageQueueService*.cs`. | Answering inside readiness covers a fresh start, an AlwaysOn restart, and a recovery attach once the attach flag exists. |
| The profile flag is the Claude one. | `server/appsettings.json:133` `ArgsTemplate` for the Claude profile is `["--dangerously-skip-permissions"]`. | The launch fact is that exact argv token on the process that was started. |

Captured screen, investigation §3, the unit fixture (plain rendered text; the detector's `Compact` drops ANSI and CHA). Paste it as a raw string:

```text
────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────
  WARNING: Claude Code running in Bypass Permissions mode

  In Bypass Permissions mode, Claude Code will not ask for your approval before running potentially dangerous
  commands.
  This mode should only be used in a sandboxed container/VM that has restricted internet access and can easily be
  restored if damaged.

  By proceeding, you accept all responsibility for actions taken while running in Bypass Permissions mode.

  https://code.claude.com/docs/en/security

  > No, exit
    Yes, I accept

  enter to confirm · esc to cancel
```

## Decisions

- **D-1. S0 lands alone.** Add `"skipDangerousModePermissionPrompt": true` on the object `Apply` writes and on the object `IsArmed` compares. Both sites today set `disableAllHooks` and `remoteControlAtStartup` after parsing `DenyAllToolsSettingsJson`. The new key is the third assignment. A file missing the key is not armed.
- **D-2. The canary decides whether S0 is the root fix.** H-1 launches a throwaway check-shaped Claude on the desktop, on the pinned CLI, with `--dangerously-skip-permissions`, `--setting-sources ""`, and a settings file that contains the new key. Capture is a rendered-screen snapshot after the normal ready wait, plus `claude --version`, stored in the task report. The session id is new. It is not `06b2896b` and it is not a `--resume` of that session. No key is sent to any operator session. Composer reached and the warning title absent: S0 is the root fix. The warning title still up and the process alive: the CLI ignored the key from `--settings`; S0 stays (the armed file and `IsArmed` agree) and S1–S4 are the fix. The process exits or the screen is a settings error: a follow-up commit on the S0 branch removes the key before land, and S1–S4 proceed without it.
- **D-3. The kind is `BypassPermissionsWarning = 6`.** Append it. Do not renumber. Detect it only when the compacted screen contains all of `warningclaudecoderunninginbypasspermissionsmode`, `noexit`, `yesiaccept`, `entertoconfirm`, and `esctocancel`. Insert that match after the tool-permission arm and before the generic `Choice` return. A changed title, a missing label, or a numbered menu stays `Choice`.
- **D-4. The Yes reader is new.** `ReadBypassHighlight` maps a highlighted line whose compact form contains `yesiaccept` to Yes and `noexit` to No. `ReadHighlight` stays as it is, so `> Yes, I accept` remains `Unknown` for the trust dialog.
- **D-5. The answerer runs only for a flagged launch, inside `ClaudeStartupReadiness`.** New outcome `BypassFailed`, appended, and `Ready` does not include it. New launch block `AgentLaunchBlockKind.BypassDialogNotCleared = 4`. The arm: while the highlight is No, send the next candidate from `ClaudeTrustDialogKeys.HighlightNextCandidates` and poll; when the highlight is Yes, send one Enter and poll for clearance. One retry of that sequence. Enter is never sent while the highlight is No or Unknown. Two Enters is the ceiling. Clearance uses the existing trust settle budget (`ClaudeReadinessOptions.TrustBudget` and `HighlightSettle`). No new appsettings key. Success logs once through the adapter at Information: `accepted bypass-permissions dialog`, session id, launch exe, and `cliVersion`. `cliVersion` is `unknown` unless the process already knows a version. Readiness does not spawn `claude --version` (the dialog is the thing being cleared, and a CLI process there is a startup stall). H-1 and M-1 record `claude --version` in the report.
- **D-6. Bypass keys use a new intent, `StartupBypassAccept`, appended on `ClaudeDialogInputIntent`.** `ClaudeDialogActions.AllowsBypassKey` is the owner: blocked screen, kind is `BypassPermissionsWarning`, Enter only when `ReadBypassHighlight` is Yes, a highlight-next candidate only when it is No, otherwise false. `CheckDialogInput` gains one arm that calls it. `RunnerClaudeAdapter` passes a write delegate that, for this kind and only when the flag is set, calls `WriteGuardedAsync(input, ct, StartupBypassAccept)`, and otherwise calls `WriteStartupAsync`. The in-process `ClaudeAdapter.WriteStartupAsync` (`ClaudeAdapter.cs:111-123`) calls `AllowsBypassKey` for this kind so the same readiness function can write there too. `RunnerTerminalSession.cs` is not edited.
- **D-7. The attach flag lives on the runner sidecar.** `TranscriptSidecar.PermissionBypassLaunch` is a bool, default false, so an old sidecar file deserializes closed. It is set at the Claude launch save from an exact `--dangerously-skip-permissions` argv token (split on `=`, same shape as the policy's flag scan). A longer token that merely contains that string does not match. `RunnerSessionDto` and `SessionRunnerSessionDto` gain an optional trailing `bool? PermissionBypassLaunch = null`. `ToDto` copies the sidecar value (null when no sidecar). `RunnerContractMapper.Map` copies the field. `StartAsync` sets the adapter flag from `spec.Args`. The adapter constructor stores the `ISessionRunnerClient` it is already given (today that reference lives only inside `RunnerTerminalSession`). `AttachAsync` calls `GetAsync` and sets the flag only when the DTO value is true. Null and false do not answer. An old runner omits the JSON field; the server treats that as closed.
- **D-8. S1, S2, S3, and S4 ship as one land after S0.** S1 without the answerer only renames a dialog that startup still treats as ready. S2 without S4 answers `StartAsync` (including an AlwaysOn `--resume`) and leaves the recovery attach loop, which is the live 394-line skip, unanswered. S3 is the PTY proof the card asked for; its code is in that land, and its executing row is Windows. M-1 is a measurement, not a land slice.
- **D-9. M-1 sends keys only to a session launched for the measurement.** Desktop, pinned CLI, new session, settings file that omits the skip key so the dialog appears, same `--dangerously-skip-permissions` and `--setting-sources ""`. Snapshot, send one candidate, snapshot again. Stop at the first key that moves `>` from `No, exit` to `Yes, I accept`. Then one Enter, and record whether the dialog clears. Candidates in order: `j`, Down, Ctrl+N. Try `y` only after those three leave the highlight on No, on that same throwaway. Do not send Enter while No is highlighted except as the final observation on that throwaway if the question is specifically what Enter-on-No does. Do not attach to `06b2896b`. If M-1 names a different move key, the follow-up changes `HighlightNextCandidates` usage in the bypass arm only (a dedicated list constant if the trust list must stay). FakeClaude is the stand-in until M-1 exists; it is not a measurement of CLI 2.1.341.
- **D-10. A session waiting on this dialog is a startup block, not a park.** Parking stays disabled. This plan adds no release deadline (CARD-1083). The existing readiness budget is the only wait. On `BypassFailed` the launch is not ready and the block reason is set. The reconciliation loop is unchanged and stays CARD-2400's.

Rejected: editing `RunnerTerminalSession.WriteStartupAsync` to map the new kind (CARD-2400 owns that file; this card's collision rule forbids it). Classifying the warning as `TrustFolder` (the trust reader never treats `Yes, I accept` as Yes, and the screen is not a trust prompt). Re-deriving the flag from the agent profile's current `ArgsTemplate` at attach (a profile edit between launch and attach would answer, or stop answering, a session whose actual argv was the other way). Putting the key into `DenyAllToolsSettingsJson` (that string is the hook file and the policy fingerprint). Sending Enter as the first key (the captured default is `No, exit`). Putting `y` on the candidate list before M-1. Adding a recovery backoff in the dispatcher.

## What this plan does not change

`RunnerTerminalSession.cs`, `GrokStartupReadiness.cs`, `AgentTaskDispatcher.cs`, `SessionMessageQueueService*.cs`, `SessionReconciliationService`, the deny-all hook document, the dind settings seed, the trust highlight reader, and the generic Choice / tool-permission refusal (CARD-1541). `PermissionWaitSurfaceTests` lists `Choice`, `ToolPermission`, and `Question`; it is not retitled. No new project and no new dependency. The rule owner is `ClaudeDialogActions.AllowsBypassKey`. The launch-fact owner is `TranscriptSidecar`, projected onto the session DTO. Callers if that projection were removed: `RunnerClaudeAdapter.AttachAsync` would have no per-launch fact and would leave the dialog standing.

Activation, already on the card: a server restart and a session-runner restart on the desktop, together. A new server talking to an old runner sends `StartupBypassAccept` and the old runner's default arm refuses it. The interpreter stays on the dialog until both sides are the new build.

## Slices

| Slice | Files and outcome | Direct evidence |
|---|---|---|
| S0 | `CheckSpecialistLaunchPolicy.cs` armed object and `IsArmed`. `CheckSpecialistLaunchPolicyTests` gains `C2402_ArmedSettingsFileSetsSkipDangerousModePermissionPrompt`. | Red run, then CP-1. H-1 before anyone calls S0 the root fix. |
| S1 | `ClaudeBlockingPromptKind.BypassPermissionsWarning`, the detect match, `ReadBypassHighlight`. Tests below. `ClaudeDialogObservation` stays a pass-through: Blocked plus the new kind. | CP-2, CP-3. |
| S2 | Readiness arm, `BypassFailed`, `BypassDialogNotCleared`, adapter write wrapper, in-process `ClaudeAdapter` allow, `AllowsBypassKey`. | CP-4, CP-5. |
| S3 | `ANTIPHON_FAKE_BYPASS_DIALOG=1` in `src/Antiphon.FakeClaude/Program.cs`. Paints the fixture, highlight starts on No, the trust-ladder keys move it to Yes, Enter on No exits nonzero, Esc exits nonzero, Enter on Yes clears to the ready banner. One method on `FakeClaudeContractTests`. | CP-6, Windows. |
| S4 | Sidecar bool, both session DTOs, mapper, `ToDto`, `CheckDialogInput` arm. | CP-7, CP-8. |
| M-1 | No product edit unless D-9's follow-up is required. Desktop throwaway only. | A short note in the Code report: version, key that moved the highlight, whether Enter then cleared. |

S0's failing test is committed before the production edit. The red command is an unlisted `scripts/antiphon build-slot` run because a checkpoint `Expect` cannot record an expected failure. Reason: that red witness. Native output. No `-o`, `--output`, or `OutputPath`.

`C2402_ArmedSettingsFileSetsSkipDangerousModePermissionPrompt` uses the existing scratch and `Apply`. It asserts the written JSON boolean is true, rewrites the object without that property, asserts `IsArmed` is false, calls `Apply` again, and asserts `IsArmed` is true. Red before S0: the property is absent.

Classifier witnesses, pasted fixture:

- `C2402_CapturedBypassScreen_is_blocked_with_bypass_kind` asserts state Blocked, kind `BypassPermissionsWarning`, `CanCancel` true. Red before S1: kind is `Choice`.
- `C2402_ChangedWording_stays_a_generic_choice` changes the title line and asserts the kind is not `BypassPermissionsWarning` and that no bypass writer would be allowed (`AllowsBypassKey` false).
- `C2402_NumberedBypassMenu_is_not_the_bypass_kind` uses `1. Yes, I accept` / `2. No, exit` and asserts the new kind does not match.
- `C2402_BypassHighlight_no_exit_is_no`, `C2402_BypassHighlight_yes_i_accept_is_yes`.
- `C2402_TrustHighlight_does_not_call_yes_i_accept_yes` asserts `ReadHighlight` on `> Yes, I accept` is still `Unknown`.

Readiness witnesses use the existing scripted screen. The screen flips inside the write callback, so the poll returns on the next snapshot. They do not wait out `HighlightSettle`.

- `C2402_BypassLaunch_moves_to_yes_and_enters_once`: flag on, first candidate moves the highlight, one Enter, outcome ready, Enter count 1.
- `C2402_FlagOff_does_not_write`: exact screen, flag off, `NotAnswerable`, zero writes.
- `C2402_LookAlike_does_not_write`: flag on, changed title, zero writes.
- `C2402_NoHighlight_never_sends_enter`: every candidate leaves the highlight on No, zero Enters, `BypassFailed`.
- `C2402_StuckYes_sends_at_most_two_enters_then_blocks`: highlight is already Yes and the screen never clears, Enter count is 2, `BypassFailed`.

Adapter witnesses in `RunnerClaudeAdapterTrustPromptTests`, scripted client, no real runner:

- `C2402_Start_with_bypass_flag_accepts` — args contain the flag, dialog then composer, ready.
- `C2402_Attach_with_sidecar_flag_accepts` — `GetAsync` returns `PermissionBypassLaunch: true`.
- `C2402_Attach_without_flag_does_not_write` — null flag, zero writes, ready via `NotAnswerable` (today's behavior).
- `C2402_LookAlike_on_bypass_launch_does_not_write`.

`C2402_BypassDialog_reaches_ready_only_after_accept` launches FakeClaude with the env switch, asserts the warning is visible before the accept write, and asserts ready only after Enter-on-Yes. The test calls `SkipIfUnavailable`.

`C2402_StartupBypassAccept_allows_only_the_measured_keys` on `ClaudeDialogInputGuardTests`: Enter on No is `ModalBlocked` and the child receives nothing; a ladder key on No is allowed; Enter on Yes is allowed; the same intent on the trust fixture is `ModalBlocked`.

`C2402_PermissionBypassLaunch_roundtrips_and_defaults_false` on a new `PermissionBypassLaunchSidecarTests`: JSON without the property deserializes false; true round-trips; an args scan accepts the exact token and rejects a token that only contains it.

Existing tests affected under [CARD-1782](../../testing-and-build.md#impacted-classes-card-1782). No migration, route, operation label, remote script, or statement budget. The public DTO edit matches the `contracts` glob (`server/**/Dtos/**`) and names `ContractSnapshotTests`. `src/Antiphon.Agents.Pty/**` and `src/Antiphon.FakeClaude/**` match `pty-host-fixture` (`Card1277PtyHostFixtureTests`, `windows: required`). `SessionRunnerRuntime.RunnerSession.cs` matches `temp-family-registry` (`C1677TempFamilyRegistryTests`). Under the 2026-11-30 rule, Code does not run those rows; rc qualification covers them. Code still runs `scripts/antiphon impacted-classes --path <touched paths> --json` and quotes the kinds it returns. `ContractSnapshotTests` does not snapshot `RunnerSessionDto`; this slice adds no HTTP route body.

Attribute counts at this base, for TestDesign's floor, not as executed proof: `CheckSpecialistLaunchPolicyTests` 6 `[Test]` (argument rows 2, 11, 2, 3 plus two unparameterized); `ClaudeDialogObservationTests` 6 `[Test]`; `ClaudeStartupTrustPromptTests` 11 `[Test]` of which one has 6 `[Arguments]`; `ClaudeStartupReadinessTests` 5 `[Test]` of which one has 2 `[Arguments]`; `RunnerClaudeAdapterTrustPromptTests` 8 `[Test]`; `FakeClaudeContractTests` 50 `[Test]`; `ClaudeDialogInputGuardTests` 6 `[Test]`. The investigation's "9 `[Test]`" on the readiness class is not this base.

## Performance budget

Apply [performance standards](../../testing-and-build.md#performance-standards) and [R5](../../test-performance-standards.md#rules). No duration here is a measured p95. There is no timing sample for these classes at `4170e7165`. The figures are provisional. The first green receipt replaces them. A row whose cold build exceeds 30 minutes is a Debug timing task with the receipt; it is not a reason to rerun unleased or to widen a product timeout.

Selection is the new methods, Claude-runner category. Downstream of the pty library are the server adapters and the session-runner guard; those are the CP-5, CP-7, and CP-8 rows. No messaging batch and no git batch. Projects: `tests/Antiphon.Tests`, `tests/Antiphon.Agents.Pty.Tests`, `tests/Antiphon.Tests.Tui`, `tests/Antiphon.SessionRunner.Tests`. One build per project, later rows of the same project reuse it with `--no-build` inside one `After` group.

Phase budgets. No container, no AppHost, no migration, no database snapshot. S0's isolation is the class's existing temp directory, deleted on dispose. Scripted dialog tests keep their screen in memory and flip it in the write callback. FakeClaude starts one `fakeclaude` process, bounded by the helper's existing 45-second ready wait and 2-second kill. H-1 and M-1 each start one real `claude`, outside the checkpoint table, on the desktop. Build and slot wait are recorded apart from the test body. The body of each scripted new test is the first-snapshot path, provisional under 2 seconds. FakeClaude body is provisional under 1 minute. Teardown is the temp delete or the existing kill. External calls in the scripted rows: none. The FakeClaude row's external call is that one process. Unavailable phases stay unknown, not zero. Recording is the checkpoint TRX and the tool's phase lines. Per-test duration is the TRX. Slot wait is the `BUILD SLOT` line.

Timeouts. Add no `[Timeout]`. Do not raise `HighlightSettle`, the readiness budgets, or the FakeClaude 45-second bound. Those production waits are not test timeouts. A scripted test that actually slept 1500 ms per candidate would be the wrong shape; D-5's witnesses flip the screen in the callback. Provisional per-test bound for the scripted methods is about 2 seconds, well under the existing class watches. The importer's 15-minute floor and 3× estimate are CARD-1720 facts, not this budget. Do not emit `totalTimeoutMinutes`. Do not pass `--row-timeout`.

`EstimatedMinutes` below is provisional wall clock for that row including its build when the row builds. CP-1 uses 12 because an `Antiphon.Tests` filtered build is the cost and a single method body is not. The first pty build uses 8, the TUI build 8, the session-runner build 8. A `--no-build` scripted row uses 2. The Windows FakeClaude row uses 4, including the one process. Each row is its own invocation. The column sum is not a batch. None of those provisional figures is over 30 minutes.

R10. Scripted tests and the S0 test start no child process. CP-6 starts one FakeClaude. H-1 and M-1 are the only real Claude processes, and the subject of each is the CLI dialog. They are headed and opt-in, the same posture as `ClaudeTrustPromptCanaryTests` (`ANTIPHON_HEADED_TESTS=1`), and they are not checkpoint rows.

## Proposed checkpoints

TestDesign turns this roster into the closed `### Checkpoints` table. Filters already use a parenthesized trailing `*` on every OR operand. A single method has no OR and no suffix. Pipes in the table are escaped. Suffix check at this base: no second class ends with these names.

Direct red runs use native `bin/` and `obj/`. Checkpoint builds use the isolated directories below, each ending in a forward slash. `Antiphon.Tests` and `Antiphon.Agents.Pty.Tests` stay sequential with each other. CP-6 is serial and is never scheduled beside an `Antiphon.Tests` row. Linux Code does not import CP-6; a skip is not a pass. Windows Code imports CP-6 and runs the Linux-capable rows too.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---|---|---|
| CP-1 | S0 | tests/Antiphon.Server.Specialists.Tests -> bin-c2402-policy/ | policy-key | `/*/*/CheckSpecialistLaunchPolicyTests/C2402_ArmedSettingsFileSetsSkipDangerousModePermissionPrompt` | S0 | all listed, 0 failed | 1 | 12 | true |
| CP-2 | S1-S4 | tests/Antiphon.Agents.Pty.Tests -> bin-c2402-pty/ | classify-screen | `/*/*/ClaudeDialogObservationTests/(C2402_CapturedBypassScreen_is_blocked_with_bypass_kind*)\|(C2402_ChangedWording_stays_a_generic_choice*)\|(C2402_NumberedBypassMenu_is_not_the_bypass_kind*)` | S1 screen | all listed, 0 failed | 3 | 8 | true |
| CP-3 | S1-S4 | CP-2 | classify-highlight | `/*/*/ClaudeStartupTrustPromptTests/(C2402_BypassHighlight_no_exit_is_no*)\|(C2402_BypassHighlight_yes_i_accept_is_yes*)\|(C2402_TrustHighlight_does_not_call_yes_i_accept_yes*)` | S1 highlight | all listed, 0 failed | 3 | 2 | true |
| CP-4 | S1-S4 | CP-2 | readiness | `/*/*/ClaudeStartupReadinessTests/(C2402_BypassLaunch_moves_to_yes_and_enters_once*)\|(C2402_FlagOff_does_not_write*)\|(C2402_LookAlike_does_not_write*)\|(C2402_NoHighlight_never_sends_enter*)\|(C2402_StuckYes_sends_at_most_two_enters_then_blocks*)` | S2 readiness | all listed, 0 failed | 5 | 2 | true |
| CP-5 | S1-S4 | tests/Antiphon.Tests.Tui -> bin-c2402-tui/ | adapter | `/*/*/RunnerClaudeAdapterTrustPromptTests/(C2402_Start_with_bypass_flag_accepts*)\|(C2402_Attach_with_sidecar_flag_accepts*)\|(C2402_Attach_without_flag_does_not_write*)\|(C2402_LookAlike_on_bypass_launch_does_not_write*)` | S2 adapter | all listed, 0 failed | 4 | 8 | true |
| CP-6 | S1-S4 | CP-2 | fake-bypass-windows | `/*/*/FakeClaudeContractTests/C2402_BypassDialog_reaches_ready_only_after_accept` | S3 | all listed, 0 failed | 1 | 4 | true |
| CP-7 | S1-S4 | tests/Antiphon.SessionRunner.Tests -> bin-c2402-runner/ | bypass-intent | `/*/*/ClaudeDialogInputGuardTests/C2402_StartupBypassAccept_allows_only_the_measured_keys` | S4 guard | all listed, 0 failed | 1 | 8 | true |
| CP-8 | S1-S4 | CP-7 | bypass-sidecar | `/*/*/PermissionBypassLaunchSidecarTests/C2402_PermissionBypassLaunch_roundtrips_and_defaults_false` | S4 sidecar | all listed, 0 failed | 1 | 2 | true |

Headed, not rows: H-1 (D-2) on the desktop after S0's green CP-1. M-1 (D-9) on the desktop before the accept keys are called verified on CLI 2.1.341. Neither sends a key to session `06b2896b`. The procedures, receipts, and the M-1 key follow-up are in Verification design.

## Verification design

Closed roster for S0 alone and for S1–S4 together. No production code in this dispatch. Payloads below are unbound: **binding required after Code**. Every positive-control variant is classified `higher-tier-required` with reason `binding-missing` until binding records file, context, preimage, and the assertion text on the landed sources.

### Inspection

| Bodies read | Boundary |
|---|---|
| This plan at `c3376cebaae027f7d4d35fab1ab0b84f72ff0abe`: D-1 through D-10, slices, performance budget, proposed checkpoints | V-1 through V-19 and R-1 through R-12. The proposed table stays as input. |
| Investigation `029a851df47b755e621d47988c3829e4205bc158` §1, §3, §5 | Captured screen, kind fall-through to `Choice`, accept keys unmeasured, session `06b2896b-131c-46c4-aa33-b78ea278d965` left untouched. |
| `CheckSpecialistLaunchPolicy.IsArmed` and `Apply` (`CheckSpecialistLaunchPolicy.cs:11-18` and `:56-58`); `CheckSpecialistLaunchPolicyTests` scratch and `Apply` | V-1, V-2, R-1, R-2. The new method uses that scratch. |
| `SpecialistSpec.BuildDenyAllToolsSettingsJson` and `SpecialistExecutionEvidence.PolicyFingerprint` (hashes `DenyAllToolsSettingsJson` under `claude-check-isolated-settings-mcp-v1`) | V-2. Those strings gain no key. |
| `ClaudeBlockingPromptDetector.Detect` fall-through to `Choice` (`ClaudeBlockingPrompt.cs:177-186`); `ReadHighlight` (`:223-243`); `HighlightNextCandidates` (`:108`); `PollScreenAsync` (`:487-501`, `DateTime.UtcNow`) | V-3 through V-8, V-11, V-12. |
| `ClaudeStartupReadiness.Ready` includes `NotAnswerable` (`ClaudeStartupReadiness.cs:9`); unrelated kinds return `NotAnswerable` (`:83-87`) | V-8 through V-12. `BypassFailed` is appended and stays outside `Ready`. |
| `ClaudeDialogActions.AllowsTrustKey`; `CheckDialogInput` default arm (`SessionRunnerRuntime.RunnerSession.cs:172-180`); in-process `ClaudeAdapter.WriteStartupAsync` (`server/Infrastructure/Agents/Pty/ClaudeAdapter.cs:111-123`) | V-18, R-7. The in-process else-if is fail-closed if omitted and is outside the closed-row oracle (see PC-18). |
| `ClaudeDialogObservationTests` inline screens; `ClaudeStartupTrustPromptTests.ScriptedScreen`; `RunnerClaudeAdapterTrustPromptTests.ScreenScriptedRunnerClient`; `ClaudeDialogInputGuardTests.Fixture`; `FakeClaudeContractTests.SkipIfUnavailable` and `LaunchReadyFakeAsync` | Recipes below. |
| `TranscriptSidecar.ResumeLaunch` default false; `ClaudeDialogInputIntent` has no bypass member; `AgentLaunchBlockKind` ends at `EffortDialogNotCleared = 3` | V-13, V-15, V-19. |

`ClaudeStartupReadinessTests` at this commit has five `[Test]` methods. Four of them carry `[Arguments]` of 2, 2, 4, and 4. With the two unparameterized methods the existing executed count is 14. The plan's "one has 2 `[Arguments]`" undercounts that file. Closed `Min` values count only the new unparameterized methods, because every filter is method-scoped. Class totals are not floors. No second class ends with these names: `CheckSpecialistLaunchPolicyTests`, `ClaudeDialogObservationTests`, `ClaudeStartupTrustPromptTests`, `ClaudeStartupReadinessTests`, `RunnerClaudeAdapterTrustPromptTests`, `FakeClaudeContractTests`, `ClaudeDialogInputGuardTests`. `PermissionBypassLaunchSidecarTests` is new.

Excluded from V/R: `RunnerTerminalSession.cs`, `GrokStartupReadiness.cs`, `AgentTaskDispatcher.cs`, `SessionMessageQueueService*.cs`, `SessionReconciliationService`, the dind settings seed, and session `06b2896b-131c-46c4-aa33-b78ea278d965`. CARD-2400 owns the first three files. This card does not edit them, and no mutant may edit them.

### Delivery inventory

Two new deliveries. Neither is a queue and neither is a user prompt. There is no `UserPrompt` transcript in this slice. Request text, a queue insert, and an ack are not receipts.

Startup keys. The producer is the bypass arm inside `ClaudeStartupReadiness`, reached from `WaitForReadyAsync` on start and on attach. The destination is the write delegate: `WriteGuardedAsync(input, ct, StartupBypassAccept)` when the launch flag is set and the kind is `BypassPermissionsWarning`; otherwise the existing `WriteStartupAsync`. The in-process adapter allows the same kind only through `AllowsBypassKey`. The persistence boundary is the child input of that process. Recovery is the existing re-attach into the same readiness function once the sidecar flag is true. This plan does not edit the reconciliation loop. The scripted input list plus the readiness outcome is the substitute for a live PTY on CP-4 and CP-5. CP-6's substitute is one `fakeclaude` process: the warning is on screen before the accept write, and the ready banner is on screen only after Enter-on-Yes. A busy screen is the dialog still up. An already-eligible screen is the highlight already on Yes. A crashed child is the existing `Exited` outcome. There is no enqueue failure to observe.

Sidecar flag. The producer is the Claude launch save. The destination is `TranscriptSidecar.PermissionBypassLaunch`, then `ToDto`, then `RunnerContractMapper.Map`, then `AttachAsync`'s `GetAsync`. The persistence boundary is the sidecar JSON file. An old file omits the property and deserializes false. The receipt is the adapter's write list when that value is true, and an empty write list when it is null or false. The round-trip test is the file substitute. `GetAsync` returning true is not a receipt by itself; `C2402_Attach_with_sidecar_flag_accepts` has to show the accept writes and ready.

### Red before green

Each red witness is unlisted. A checkpoint `Expect` cannot record an expected failure. Reason on every one: `CARD-2402 red witness before the production edit`. Native `bin/` and `obj/`. No `-o`, `--output`, or `OutputPath`. Start a witness only when `/proc/loadavg`'s first field is below 16. Two leases per witness: one `scripts/antiphon build-slot` around `dotnet build -p:UseAppHost=false`, then one around `dotnet run --no-build -p:UseAppHost=false`. `TEMP=/tmp` and `ANTIPHON_LINUX_COMPILER_POLICY=0` on the Linux runner. Exit 4 means that witness did not run. Do not retry it unleased or with `--no-slot`.

S0, committed before any edit to `CheckSpecialistLaunchPolicy.cs`. The test compiles against current `Apply` and `IsArmed`. Filter `/*/*/CheckSpecialistLaunchPolicyTests/C2402_ArmedSettingsFileSetsSkipDangerousModePermissionPrompt`. Project `tests/Antiphon.Tests`. Decisive failure: `settings["skipDangerousModePermissionPrompt"]!.GetValue<bool>().ShouldBeTrue()`. The property is absent, so that assertion fails. Later steps are not reached.

S1 screen and highlight, one Pty build, two runs. Commit `BypassPermissionsWarning = 6` and a `ReadBypassHighlight` that returns `Unknown` for every line. Do not add the detect match or the Yes/No mapping in this commit. Project `tests/Antiphon.Agents.Pty.Tests`.

- `C2402_CapturedBypassScreen_is_blocked_with_bypass_kind`: state `Blocked` passes, `CanCancel` true passes, then `Kind.ShouldBe(BypassPermissionsWarning)` fails with actual `Choice`.
- `C2402_BypassHighlight_no_exit_is_no`: `ShouldBe(No)` fails with actual `Unknown`.
- `C2402_BypassHighlight_yes_i_accept_is_yes`: `ShouldBe(Yes)` fails with actual `Unknown`.

`C2402_ChangedWording_stays_a_generic_choice`, `C2402_NumberedBypassMenu_is_not_the_bypass_kind`, and `C2402_TrustHighlight_does_not_call_yes_i_accept_yes` pass on this commit. They guard the negative and are not the red witness.

S2 readiness, after the detector matches and before the arm. Commit `BypassFailed` and a `permissionBypassLaunch` parameter whose default is false, plus the five methods. Project `tests/Antiphon.Agents.Pty.Tests`.

- `C2402_BypassLaunch_moves_to_yes_and_enters_once`: `Enter count ShouldBe(1)` fails with actual 0.
- `C2402_StuckYes_sends_at_most_two_enters_then_blocks`: `Enter count ShouldBe(2)` fails with actual 0.
- `C2402_NoHighlight_never_sends_enter`: Enter count 0 passes, then `Outcome.ShouldBe(BypassFailed)` fails with actual `NotAnswerable`.

`C2402_FlagOff_does_not_write` and `C2402_LookAlike_does_not_write` pass before the arm (zero writes, `NotAnswerable`). Their red is a positive control after the arm exists.

Adapter, before the write wrapper. Project `tests/Antiphon.Tests.Tui`. `C2402_Start_with_bypass_flag_accepts` fails at `ready.ShouldBeTrue()` because the screen is still the unanswered warning. Attach-true fails the same way. Attach-null, attach-false, and the adapter look-alike pass (zero writes).

S4 guard, before the `CheckDialogInput` arm. Commit the `StartupBypassAccept` enum member so the test compiles. Project `tests/Antiphon.SessionRunner.Tests`. `C2402_StartupBypassAccept_allows_only_the_measured_keys` fails at the ladder-key-on-No allow (actual `ModalBlocked`) and at Enter-on-Yes allow (actual `ModalBlocked`). Enter-on-No, `y`, Unknown, and the trust fixture already return `ModalBlocked`.

S4 sidecar. Add `PermissionBypassLaunch` as a bool default false so the missing-property assertion and the true round-trip pass. Omit the argv scan. `C2402_PermissionBypassLaunch_roundtrips_and_defaults_false` fails at the exact-token `ShouldBeTrue()`.

S3 is Windows-only. Linux does not run it. On Windows, before `ANTIPHON_FAKE_BYPASS_DIALOG=1` paints the warning, `C2402_BypassDialog_reaches_ready_only_after_accept` fails at the warning-visible assertion. A Linux skip is not this witness and is not a pass.

### Test recipe

S0 uses the class's existing `TempWorkspace` and `Apply`. The written `check-tool-policy-v1.json` boolean is true. The test then rewrites that object without the property, asserts `IsArmed` is false, calls `Apply` again, and asserts `IsArmed` is true. It also asserts `SpecialistSpec.BuildDenyAllToolsSettingsJson` does not contain `skipDangerousModePermissionPrompt`. That string is the fingerprint input. The scratch directory is deleted on dispose. Zero child processes.

Classifier fixtures are in-process string compares. The captured screen is the Ground truth raw string. `Compact` drops ANSI, so the plain text is the fixture. The changed-title fixture keeps both labels and `enter to confirm · esc to cancel`, and replaces the title with `WARNING: Claude Code running in restricted mode`. The numbered fixture keeps the real title and footer and uses `1. Yes, I accept` and `2. No, exit`. Its compact form contains the five bypass tokens and also `1yes` / `2no`. The detector matches the kind only when all five tokens are present and the compact form does not contain `1yes` or `2no`. A changed title, a missing label, or a numbered menu stays `Choice`, and `AllowsBypassKey` is false. `ReadBypassHighlight` maps a highlighted line containing `yesiaccept` to Yes and `noexit` to No. `ReadHighlight` on `> Yes, I accept` stays `Unknown`. Zero child processes.

Readiness copies `ScriptedScreen.HighlightedList` with the bypass labels. The screen flips inside the write callback, so a successful poll returns on the next snapshot. Pass `TrustBudget` and `HighlightSettle` of 50ms and an outer budget of 400ms. Do not add a `[Timeout]`. Do not sleep `HighlightSettle`. Enter count is the number of writes equal to `\r`. Happy path: flag true, first candidate `j` moves the highlight, one Enter, outcome `Ready`, Enter count 1, and `Ready` is true. Flag false on the exact screen: `NotAnswerable`, write count 0. Flag true and the changed title: write count 0. Every candidate leaves No: Enter count 0, outcome `BypassFailed`, `Ready` false. Highlight already Yes and the screen never clears: Enter count 2, outcome `BypassFailed`, `Ready` false. The failure path waits the short real `TrustBudget` because `PollScreenAsync` uses `DateTime.UtcNow`. The pass/fail oracle is the count and the outcome. Zero child processes.

Adapter copies `ScreenScriptedRunnerClient` and records each write's `ClaudeDialogInputIntent`. `C2402_Start_with_bypass_flag_accepts` has two phases in one method. Phase 1: args contain the exact flag, the dialog then the composer, ready, `LaunchBlock` null, and the bypass writes carry `StartupBypassAccept`. Phase 2: the same flag, highlight already Yes, screen never clears, ready false, `LaunchBlock.Kind` is `BypassDialogNotCleared`, Enter count 2. Attach-true: `GetAsync` returns `PermissionBypassLaunch: true`, then the same accept. Attach-without: one arrangement with null, then one with false; both are `NotAnswerable` and write count 0. Look-alike on a flagged launch: write count 0. Zero child processes.

Guard uses the existing in-process `Fixture` and `Child`. No `fakeclaude` and no `claude`. Order of arrangements: Enter on No is `ModalBlocked` and `Child.Inputs` stays empty; a ladder key on No is allowed; Enter on Yes is allowed; `y` on No is `ModalBlocked` and the child receives nothing; Enter on a screen with no highlight marker is `ModalBlocked`; the same intent on the trust fixture is `ModalBlocked`.

Sidecar: JSON without the property deserializes false; true round-trips; the scan accepts `--dangerously-skip-permissions` and `--dangerously-skip-permissions=true` (split on `=`); it rejects `--dangerously-skip-permissions-extra`. Zero child processes.

FakeClaude, Windows only. `ANTIPHON_FAKE_BYPASS_DIALOG=1` paints the ground-truth screen with the highlight on No. `j`, Down, and Ctrl+N move it to Yes. That move list is the stand-in until M-1, not a measurement of CLI 2.1.341. Enter on No and Esc exit nonzero and do not use the 45-second banner wait; they are observed inside the helper's existing 2-second kill. Enter on Yes is the only path that waits for `Fake Claude ready`, and the warning was visible before that write. The test calls `SkipIfUnavailable` first. One `fakeclaude` process.

### Proves it works now

- V-1 | `C2402_ArmedSettingsFileSetsSkipDangerousModePermissionPrompt` | written boolean true; property removed makes `IsArmed` false; `Apply` again makes `IsArmed` true.
- V-2 | same method, after V-1's boolean | `BuildDenyAllToolsSettingsJson` does not contain `skipDangerousModePermissionPrompt`.
- V-3 | `C2402_CapturedBypassScreen_is_blocked_with_bypass_kind` | `Blocked`, kind `BypassPermissionsWarning`, `CanCancel` true.
- V-4 | `C2402_ChangedWording_stays_a_generic_choice` | kind is not `BypassPermissionsWarning`; `AllowsBypassKey` false.
- V-5 | `C2402_NumberedBypassMenu_is_not_the_bypass_kind` | kind is not `BypassPermissionsWarning`.
- V-6 | `C2402_BypassHighlight_no_exit_is_no` and `C2402_BypassHighlight_yes_i_accept_is_yes` | No, then Yes.
- V-7 | `C2402_TrustHighlight_does_not_call_yes_i_accept_yes` | `ReadHighlight` is `Unknown`.
- V-8 | `C2402_BypassLaunch_moves_to_yes_and_enters_once` | flag on, inputs `j` then Enter, outcome `Ready`, Enter count 1.
- V-9 | `C2402_FlagOff_does_not_write` | `NotAnswerable`, write count 0.
- V-10 | `C2402_LookAlike_does_not_write` | write count 0.
- V-11 | `C2402_NoHighlight_never_sends_enter` | Enter count 0, `BypassFailed`, `Ready` false.
- V-12 | `C2402_StuckYes_sends_at_most_two_enters_then_blocks` | Enter count 2, `BypassFailed`, `Ready` false.
- V-13 | `C2402_Start_with_bypass_flag_accepts` | phase 1 ready, intent `StartupBypassAccept`, `LaunchBlock` null; phase 2 not ready, kind `BypassDialogNotCleared`, Enter count 2.
- V-14 | `C2402_Attach_with_sidecar_flag_accepts` | DTO true, accept writes, ready.
- V-15 | `C2402_Attach_without_flag_does_not_write` | null then false: each is `NotAnswerable` and write count 0.
- V-16 | `C2402_LookAlike_on_bypass_launch_does_not_write` | write count 0.
- V-17 | `C2402_BypassDialog_reaches_ready_only_after_accept` | warning visible before the accept write; Enter-on-No and Esc nonzero; ready banner only after Enter-on-Yes.
- V-18 | `C2402_StartupBypassAccept_allows_only_the_measured_keys` | the six arrangements in the recipe, in that order.
- V-19 | `C2402_PermissionBypassLaunch_roundtrips_and_defaults_false` | missing property false; true round-trips; exact token and `=true` accepted; the `-extra` token rejected.

### Guards the regression

- R-1 | A file missing the key is not armed. The strip step of V-1.
- R-2 | The deny-all hook string, and therefore the fingerprint input, has no skip key. V-2.
- R-3 | A changed title and a numbered menu stay `Choice`. V-4 and V-5.
- R-4 | `ReadHighlight` leaves `> Yes, I accept` as `Unknown`. V-7.
- R-5 | A launch without the flag writes nothing. V-9.
- R-6 | A look-alike on a flagged launch writes nothing, in readiness and in the adapter. V-10 and V-16.
- R-7 | Enter is sent only when `ReadBypassHighlight` is Yes. No and Unknown stay `ModalBlocked` with an empty child. V-11 and V-18.
- R-8 | A stuck Yes sends two Enters and then stops. V-12.
- R-9 | `BypassFailed` is outside `Ready`, and the adapter records `BypassDialogNotCleared`. V-12 and V-13 phase 2.
- R-10 | A null sidecar and a false sidecar both leave the dialog standing. V-15.
- R-11 | An argv token that only contains the flag does not set the sidecar. V-19.
- R-12 | FakeClaude Enter-on-No does not reach the ready banner. V-17.

### Guard inventory

| Guard | Plan invariant | Control |
|---|---|---|
| G-1 | D-1. The armed object and `IsArmed` both require `skipDangerousModePermissionPrompt: true`. | PC-1 |
| G-2 | D-1. `DenyAllToolsSettingsJson` and the fingerprint input omit that key. | PC-2 |
| G-3 | D-3. The kind requires all five compact tokens. | PC-3 |
| G-4 | D-3. A numbered menu stays `Choice`. | PC-4 |
| G-5 | D-4. `ReadBypassHighlight` maps `yesiaccept` to Yes and `noexit` to No. | PC-5 |
| G-6 | D-4. `ReadHighlight` does not map `yesiaccept` to Yes. | PC-6 |
| G-7 | D-5. The arm runs only when the launch flag is set. | PC-7 |
| G-8 | D-3 and D-5. Readiness writes the bypass keys only for `BypassPermissionsWarning`. | PC-8 |
| G-9 | D-6. The adapter wrapper writes only for that kind. | PC-9 |
| G-10 | D-5. Enter is withheld while the highlight is No. | PC-10 |
| G-11 | D-5 and D-6. Enter is withheld while the highlight is Unknown. | PC-11 |
| G-12 | D-5. One retry, two Enters, then `BypassFailed`. | PC-12 |
| G-13 | D-5. `Ready` does not include `BypassFailed`. | PC-13 |
| G-14 | D-5. The adapter block kind is `BypassDialogNotCleared`. | PC-14 |
| G-15 | D-5. A flagged matching screen moves once and sends one Enter. | PC-15 |
| G-16 | D-7. Missing JSON is false, and only the exact flag token matches. | PC-16 |
| G-17 | D-6 and D-9. `AllowsBypassKey` allows a ladder key on No and Enter on Yes, and refuses `y`, Unknown, No, and the trust fixture. | PC-17 |
| G-18 | D-6. Bypass writes on the runner path carry `StartupBypassAccept`. | PC-18 |
| G-19 | S3. FakeClaude Enter-on-No does not become ready. | PC-19 |
| G-20 | D-7. Attach answers only when the DTO value is true. | PC-20 |

20 guards, 20 controls, none missing, no control mapped to two guards. G-8 and G-9 are the two look-alike sites. G-10 and G-11 are the two highlight sites. G-20 covers null and false at one comparison.

### Positive controls

Code runs V/R only. Review judges these recipes before land. SourceLanding Mutation runs every variant after land, method-scoped, one variant at a time, on the landed SHA. Filter `/*/*/Class/ExactMethod`. Each variant is baseline, compiling edit, red, restore, green. A fresh build for each phase. Local inherited execution only. Zero executed tests, a compile error, or an extra failed assertion is not a red result. Restore every edit before the next variant. Do not edit `RunnerTerminalSession.cs`, `GrokStartupReadiness.cs`, or `AgentTaskDispatcher.cs`.

Baseline and restored: exit 0, executed 1, passed 1, failed 0, skipped 0. Mutant: exit 1, executed 1, passed 0, failed 1, skipped 0, and the failed assertion is the one named here. PC-19 runs on Windows only. Binding is required after Code. Classification of every row is `higher-tier-required` / `binding-missing`.

| PC | Variant | Case | Compiling defect and reachability | Oracle |
|---|---|---|---|---|
| PC-1 | v1 | `C2402_ArmedSettingsFileSetsSkipDangerousModePermissionPrompt` | Remove the key assignment from `Apply` only. | The written-boolean assertion fails. Later steps are not reached. |
| PC-1 | v2 | same | Remove the key from the `IsArmed` expected object only. The written boolean still passes. The stripped file is still not armed, so that assertion passes. | The re-`Apply` `IsArmed` true assertion fails. |
| PC-2 | v1 | same | Add the key to the string `BuildDenyAllToolsSettingsJson` returns. The armed-file steps still pass. | The deny-all absence assertion fails. The fingerprint hashes that string, so this one edit moves it. |
| PC-3 | v1 | `C2402_ChangedWording_stays_a_generic_choice` | Drop the title token from the detect conjunction. The captured screen still matches. | `kind is not BypassPermissionsWarning` fails. |
| PC-4 | v1 | `C2402_NumberedBypassMenu_is_not_the_bypass_kind` | Delete the `1yes` / `2no` rejection. | The kind assertion fails. |
| PC-5 | v1 | `C2402_BypassHighlight_yes_i_accept_is_yes` | Map `yesiaccept` to No. | `ShouldBe(Yes)` fails. |
| PC-5 | v2 | `C2402_BypassHighlight_no_exit_is_no` | Map `noexit` to Yes. | `ShouldBe(No)` fails. |
| PC-6 | v1 | `C2402_TrustHighlight_does_not_call_yes_i_accept_yes` | Map `yesiaccept` to Yes inside `ReadHighlight`. | `ShouldBe(Unknown)` fails with actual Yes. |
| PC-7 | v1 | `C2402_FlagOff_does_not_write` | Run the arm even when the flag is false. | Write count 0 fails. |
| PC-8 | v1 | `C2402_LookAlike_does_not_write` | When the flag is on, answer every blocked kind. The changed-title kind assertion is a different method and is not this run. | Write count 0 fails. |
| PC-9 | v1 | `C2402_LookAlike_on_bypass_launch_does_not_write` | The adapter calls `WriteGuardedAsync` for every blocked kind when the flag is set. Readiness itself still checks the kind. | Write count 0 fails. |
| PC-10 | v1 | `C2402_NoHighlight_never_sends_enter` | Send Enter while the highlight is still No. | Enter count 0 fails. |
| PC-11 | v1 | `C2402_StartupBypassAccept_allows_only_the_measured_keys` | `AllowsBypassKey` treats Unknown as Yes. Enter-on-No still blocks, so that arrangement passes. | The no-marker Enter arrangement fails at `ModalBlocked`. |
| PC-12 | v1 | `C2402_StuckYes_sends_at_most_two_enters_then_blocks` | Remove the one-retry cap. The 400ms outer budget still returns. | Enter count 2 fails. |
| PC-13 | v1 | same | Add `BypassFailed` to the `Ready` predicate. The outcome assertion still passes. | `Ready` false fails. |
| PC-14 | v1 | `C2402_Start_with_bypass_flag_accepts` | Treat `BypassFailed` as ready and leave `LaunchBlock` null. Phase 1 still passes. | Phase 2 `ready` false fails. |
| PC-15 | v1 | `C2402_BypassLaunch_moves_to_yes_and_enters_once` | The arm returns `NotAnswerable` without writing. | Enter count 1 fails with actual 0. |
| PC-16 | v1 | `C2402_PermissionBypassLaunch_roundtrips_and_defaults_false` | Deserialize a missing property as true. | The false assertion fails. |
| PC-16 | v2 | same | Match the flag with `Contains`. The exact token still passes. | `--dangerously-skip-permissions-extra` `ShouldBeFalse` fails. |
| PC-17 | v1 | `C2402_StartupBypassAccept_allows_only_the_measured_keys` | Allow Enter on the trust fixture for `StartupBypassAccept`. The bypass arrangements still pass. | The trust fixture fails at `ModalBlocked`. |
| PC-17 | v2 | same | Allow `y` on No. Enter-on-No, the ladder key, and Enter-on-Yes still pass. | The `y` arrangement fails at `ModalBlocked`. |
| PC-17 | v3 | same | Refuse the ladder key on No. | The ladder allow assertion fails. |
| PC-18 | v1 | `C2402_Start_with_bypass_flag_accepts` | Pass `StartupTrust` for the bypass writes. Phase 1's ready result can still hold. | The intent assertion fails. Reachability limit: deleting only the new else-if in `ClaudeAdapter.WriteStartupAsync` stays green on this row. That call is fail-closed (it throws `ModalBlocked` and writes nothing). No closed row calls it. Classification of that one site is `adequacy-gap` until a bound test names it. Do not add that test in this roster, and do not edit `RunnerTerminalSession.cs` to reach it. |
| PC-19 | v1 | `C2402_BypassDialog_reaches_ready_only_after_accept` | Enter on No clears to the banner and exits 0. The warning-visible assertion still passes. | The nonzero-exit assertion fails. Windows only. |
| PC-20 | v1 | `C2402_Attach_without_flag_does_not_write` | Arm the adapter when the DTO value is not false. Null is first. | The null write-count assertion fails. |
| PC-20 | v2 | same | Arm the adapter when the DTO value is present, including false. The null arrangement still refuses. | The false write-count assertion fails. |

26 variants. guards=20, mapped=20, missing=0, duplicate PC maps=0.

### Desktop throwaways

H-1 and M-1 are not checkpoint rows, not `ANTIPHON_HEADED_TESTS` suite runs, and not server2 runs. The container seed already contains the key (`DindRunnerContractTests`). Both run on the desktop, where Claude 2.1.341 and the check interpreter were captured. Each starts one new `claude` process. Neither attaches to session `06b2896b-131c-46c4-aa33-b78ea278d965`, neither passes `--resume`, and neither calls the runner HTTP API for that id. The working directory is a new temp directory, not `C:\logs\antiphon\check-interpreter`.

Record `claude --version` first. The pinned binary is `C:\Users\lndco\.local\bin\claude.exe`. When the printed version is not 2.1.341, the receipt says so. That run does not certify 2.1.341. S0 is not called the root fix from it, and S1–S4 still proceed as the defence.

H-1, after CP-1 is green. Write a settings file that is the armed object: deny-all hooks, `disableAllHooks` false, `remoteControlAtStartup` false, and `skipDangerousModePermissionPrompt` true. Argv includes `--dangerously-skip-permissions`, `--setting-sources`, an empty argument, and `--settings` plus that file. Send no key. Wait the existing ready budget. Snapshot this process only, then stop this process only. Receipt in the Code report: version text, pid, session id if one was printed, whether the warning title was on the snapshot, whether a composer was on the snapshot, the exit code when the process exited, and the sentence `06b2896b-131c-46c4-aa33-b78ea278d965 not attached and no key sent`.

H-1 results, from D-2. Composer reached and the warning title absent: S0 is the root fix. Warning title still up and the process alive: the CLI ignored the key; S0 stays; S1–S4 are the fix. Process exits or the screen is a settings error: a follow-up commit on the S0 branch removes the key before land, and S1–S4 proceed without it.

M-1, before anyone calls the accept keys verified on CLI 2.1.341. Same argv, and the settings file omits `skipDangerousModePermissionPrompt` so the dialog is expected. Snapshot first. When the warning is absent, stop and record that. Send no key. When the highlight is on `No, exit`, send one candidate and snapshot again. Order: `j`, Down (`\x1b[B`), Ctrl+N (`\x0e`). Stop at the first key that moves `>` onto `Yes, I accept`. When all three leave the highlight on No, send `y` once on that same process. When a key moved the highlight to Yes, send one Enter and record whether the dialog cleared. Send Enter while No is highlighted only as the last observation on this same process, and only to record what Enter-on-No does, then discard the process. Receipt in the Code report: version, pid, session id or `none`, each key with the highlight before and after, the key that moved or `none`, whether Enter-on-Yes cleared, whether the Enter-on-No observation was taken, and the same not-attached sentence.

When M-1 names a different move key, Code keeps `HighlightNextCandidates` as the trust list and changes only the bypass arm:

- The moving key is `j`, Down, or Ctrl+N. No product edit. The bypass arm keeps using `HighlightNextCandidates`. Record the key.
- Those three leave No and `y` moves it. The bypass arm gets its own list: the trust ladder, then `y`. `y` stays off `HighlightNextCandidates`. Re-run CP-4, CP-6, and CP-7. The guard assertion that `y` is refused changes in that same follow-up: `y` is allowed on No only as the last candidate. Until that commit, `y` stays refused.
- Some other key moves it. The bypass arm gets a dedicated list containing that measured key only. Re-run CP-4, CP-6, and CP-7.
- No candidate, including `y`, moves the highlight. Code invents no key. The unit rows keep the trust ladder as the stand-in. The Code report says the CLI keys are unverified. Land does not call them verified.

### Out of scope

`RunnerTerminalSession.cs`, `GrokStartupReadiness.cs`, `AgentTaskDispatcher.cs`, `SessionMessageQueueService*.cs`, `SessionReconciliationService`, the deny-all document's hook shape, the dind seed, `ReadHighlight`'s trust labels, generic `Choice` and tool-permission refusal (CARD-1541), and `PermissionWaitSurfaceTests`. Parking stays disabled (CARD-1083). No new appsettings key. The in-process `ClaudeAdapter` else-if is the PC-18 reachability limit. Live session `06b2896b-131c-46c4-aa33-b78ea278d965` is never the subject of H-1 or M-1.

### Existing tests affected

New or edited test classes: `CheckSpecialistLaunchPolicyTests`, `ClaudeDialogObservationTests`, `ClaudeStartupTrustPromptTests`, `ClaudeStartupReadinessTests`, `RunnerClaudeAdapterTrustPromptTests`, `FakeClaudeContractTests`, `ClaudeDialogInputGuardTests`, and new `PermissionBypassLaunchSidecarTests`.

No migration, route, operation label, remote script, or statement budget. The public DTO edit matches the `contracts` glob and names `ContractSnapshotTests`. `ContractSnapshotTests` does not snapshot `RunnerSessionDto`. `src/Antiphon.Agents.Pty/**` and `src/Antiphon.FakeClaude/**` match `pty-host-fixture` (`Card1277PtyHostFixtureTests`, `windows: required`). `SessionRunnerRuntime.RunnerSession.cs` matches `temp-family-registry` (`C1677TempFamilyRegistryTests`). Under the 2026-11-30 rule, Code does not run those three classes. Code runs `scripts/antiphon impacted-classes --path <touched paths> --json` and quotes the kinds it returns. rc qualification covers them.

### Cost

No measured p95 exists for these classes at `4170e7165a64ec1c6509231a3ff36ecd42f94fd1`. The figures stay provisional. The first green checkpoint receipt replaces them. R5's 2× p95 is not available; the importer's 15-minute floor and 3× estimate are CARD-1720 facts, not this budget. No row's `EstimatedMinutes` exceeds 15, so no row trips the 45-minute advisory (`3 × 12 = 36`). No `[Timeout]`, no `totalTimeoutMinutes`, no `totalTimeoutOverrideReason`, and no `--row-timeout`.

Ordinary Code floor is the table sum, 46 minutes: CP-1 12, CP-2 8, CP-3 2, CP-4 2, CP-5 8, CP-6 4, CP-7 8, CP-8 2. S0's own run is CP-1 only. Derived total `max(30, 2×12+10) = 34` minutes. The Linux S1–S4 selection omits CP-6, so its sum is 30 and its derived total is `max(30, 2×30+10) = 70`. That selection is at the R1 boundary and gains no further row. Windows runs the same Linux-capable rows as one invocation (sum 30) and runs CP-6 as its own invocation (sum 4, derived total 30). A measured wall over 30 minutes on any of those invocations is a Debug timing task with the receipt, the SHA, the host, and the load. It is not a reason to rerun unleased.

Linux red witnesses, unlisted, provisional: S0 12, S1 screen-plus-highlight 10, S2 readiness 8, adapter 8, guard-plus-sidecar 8. Subtotal 46 minutes. Windows S3 red witness 4 minutes. Those minutes are outside the 46.

R10 process starts. CP-1 through CP-5, CP-7, and CP-8 start zero child processes per test. Setup is the existing temp directory, an in-memory screen, or the in-process guard fixture. CP-6 starts one `fakeclaude`. H-1 and M-1 are the only real `claude` processes, one each, and the subject of each is the CLI dialog. They sit outside the table. The success-path poll returns on the callback flip, so it does not depend on host speed. The stuck path's oracle is the Enter count, with the 50ms budget as the wait. Negative FakeClaude arrangements use the 2-second kill, not the 45-second banner wait.

PC floor: 26 variants × 3 phases × 8 minutes = 624 minutes. Eight minutes is the same provisional build-dominated method run, with no measured phase p95. The variants edit overlapping sites, so they run one at a time. The saving against a class-wide phase is the unrun methods of that class (policy executed about 20, observation 6, trust 11 plus one six-argument method, readiness 14, adapter 8, FakeClaude 50, guard 6). The saving against an `Antiphon.Tests` assembly phase is about 25.5 minutes, and the build remains. That saving is not zero.

Slot-queue time is unknown, not zero. Build and slot wait stay off the test-body clock. Recording is the checkpoint TRX, the `CHECKPOINT` line, and the `BUILD SLOT` line. Per-test duration is the TRX.

Code floor 46 minutes. Linux red witnesses 46. Windows red witness 4. PC floor 624. Total 720 minutes before authoring and before slot queue time. H-1 and M-1 add one desktop process each, provisional 5 minutes of wall each, outside this total. All 26 variants run at Mutation.

### Checkpoints

Linux unit rows omit `--runner` and omit `--platform`. They run on the server2 worktree. CP-6 is Windows-only. Linux Code does not import it. A `SkipIfUnavailable` result (`ConPTY only on Windows`) is not a pass. Windows Code runs CP-2, CP-3, CP-4, CP-5, CP-7, and CP-8 in one invocation and CP-6 in its own invocation. CP-1 is the earlier S0 invocation on either host. `Serial` true keeps `Antiphon.Tests` and `Antiphon.Agents.Pty.Tests` from overlapping, and keeps CP-6 alone. Each row writes its own TRX. Pty rows share `bin-c2402-pty/`. Output names contain no `ref` substring.

S0, after the S0 commit:

`scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-10-card-2402-claude-bypass-permissions-dialog-plan.md --expected-source-sha <full HEAD> --rows CP-1`

Linux S1–S4, one invocation: `--rows CP-2,CP-3,CP-4,CP-5,CP-7,CP-8`

Windows S1–S4: that same row list, then a second invocation `--rows CP-6`.

Head mode. The checkpoint tool takes its own slot. Do not wrap it in `build-slot`. Start it only when the one-minute load is below 16. A row already admitted keeps running if the load later rises. Exit 75 means wait. Exit 4 means the row did not run.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S0 | `tests/Antiphon.Server.Specialists.Tests -> bin-c2402-policy/` | policy-key | `/*/*/CheckSpecialistLaunchPolicyTests/C2402_ArmedSettingsFileSetsSkipDangerousModePermissionPrompt` | V-1, V-2, R-1, R-2 | all listed, 0 failed, 0 skipped | 1 | 12 | true |
| CP-2 | S1-S4 | `tests/Antiphon.Agents.Pty.Tests -> bin-c2402-pty/` | classify-screen | `/*/*/ClaudeDialogObservationTests/(C2402_CapturedBypassScreen_is_blocked_with_bypass_kind*)\|(C2402_ChangedWording_stays_a_generic_choice*)\|(C2402_NumberedBypassMenu_is_not_the_bypass_kind*)` | V-3, V-4, V-5, R-3 | all listed, 0 failed, 0 skipped | 3 | 8 | true |
| CP-3 | S1-S4 | CP-2 | classify-highlight | `/*/*/ClaudeStartupTrustPromptTests/(C2402_BypassHighlight_no_exit_is_no*)\|(C2402_BypassHighlight_yes_i_accept_is_yes*)\|(C2402_TrustHighlight_does_not_call_yes_i_accept_yes*)` | V-6, V-7, R-4 | all listed, 0 failed, 0 skipped | 3 | 2 | true |
| CP-4 | S1-S4 | CP-2 | readiness | `/*/*/ClaudeStartupReadinessTests/(C2402_BypassLaunch_moves_to_yes_and_enters_once*)\|(C2402_FlagOff_does_not_write*)\|(C2402_LookAlike_does_not_write*)\|(C2402_NoHighlight_never_sends_enter*)\|(C2402_StuckYes_sends_at_most_two_enters_then_blocks*)` | V-8, V-9, V-10, V-11, V-12, R-5, R-6, R-7, R-8, R-9 | all listed, 0 failed, 0 skipped | 5 | 2 | true |
| CP-5 | S1-S4 | `tests/Antiphon.Tests.Tui -> bin-c2402-tui/` | adapter | `/*/*/RunnerClaudeAdapterTrustPromptTests/(C2402_Start_with_bypass_flag_accepts*)\|(C2402_Attach_with_sidecar_flag_accepts*)\|(C2402_Attach_without_flag_does_not_write*)\|(C2402_LookAlike_on_bypass_launch_does_not_write*)` | V-13, V-14, V-15, V-16, R-6, R-9, R-10 | all listed, 0 failed, 0 skipped | 4 | 8 | true |
| CP-6 | S1-S4 | CP-2 | fake-bypass-windows | `/*/*/FakeClaudeContractTests/C2402_BypassDialog_reaches_ready_only_after_accept` | V-17, R-12 | all listed, 0 failed, 0 skipped | 1 | 4 | true |
| CP-7 | S1-S4 | `tests/Antiphon.SessionRunner.Tests -> bin-c2402-runner/` | bypass-intent | `/*/*/ClaudeDialogInputGuardTests/C2402_StartupBypassAccept_allows_only_the_measured_keys` | V-18, R-7 | all listed, 0 failed, 0 skipped | 1 | 8 | true |
| CP-8 | S1-S4 | CP-7 | bypass-sidecar | `/*/*/PermissionBypassLaunchSidecarTests/C2402_PermissionBypassLaunch_roundtrips_and_defaults_false` | V-19, R-11 | all listed, 0 failed, 0 skipped | 1 | 2 | true |
