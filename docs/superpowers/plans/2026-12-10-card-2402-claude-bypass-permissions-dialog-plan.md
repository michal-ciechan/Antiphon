# CARD-2402 Detect and accept Claude's Bypass Permissions dialog

Plan date: 2026-12-10. Planning base `4170e7165a64ec1c6509231a3ff36ecd42f94fd1`, which is `origin/master` at this check. Investigation `029a851df47b755e621d47988c3829e4205bc158` on `feat/card-task-be064ef5` (`docs/investigations/2026-12-10-card-2402-claude-bypass-permissions-dialog.md`). No production code in this dispatch.

Test design is not folded into this dispatch. The checkpoint roster below is the list TestDesign closes: exact method witnesses, execution floors, and `## Verification design`. This document does not certify those floors.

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
| CP-1 | S0 | tests/Antiphon.Tests -> bin-c2402-policy/ | policy-key | `/*/*/CheckSpecialistLaunchPolicyTests/C2402_ArmedSettingsFileSetsSkipDangerousModePermissionPrompt` | S0 | all listed, 0 failed | 1 | 12 | true |
| CP-2 | S1-S4 | tests/Antiphon.Agents.Pty.Tests -> bin-c2402-pty/ | classify-screen | `/*/*/ClaudeDialogObservationTests/(C2402_CapturedBypassScreen_is_blocked_with_bypass_kind*)\|(C2402_ChangedWording_stays_a_generic_choice*)\|(C2402_NumberedBypassMenu_is_not_the_bypass_kind*)` | S1 screen | all listed, 0 failed | 3 | 8 | true |
| CP-3 | S1-S4 | CP-2 | classify-highlight | `/*/*/ClaudeStartupTrustPromptTests/(C2402_BypassHighlight_no_exit_is_no*)\|(C2402_BypassHighlight_yes_i_accept_is_yes*)\|(C2402_TrustHighlight_does_not_call_yes_i_accept_yes*)` | S1 highlight | all listed, 0 failed | 3 | 2 | true |
| CP-4 | S1-S4 | CP-2 | readiness | `/*/*/ClaudeStartupReadinessTests/(C2402_BypassLaunch_moves_to_yes_and_enters_once*)\|(C2402_FlagOff_does_not_write*)\|(C2402_LookAlike_does_not_write*)\|(C2402_NoHighlight_never_sends_enter*)\|(C2402_StuckYes_sends_at_most_two_enters_then_blocks*)` | S2 readiness | all listed, 0 failed | 5 | 2 | true |
| CP-5 | S1-S4 | tests/Antiphon.Tests.Tui -> bin-c2402-tui/ | adapter | `/*/*/RunnerClaudeAdapterTrustPromptTests/(C2402_Start_with_bypass_flag_accepts*)\|(C2402_Attach_with_sidecar_flag_accepts*)\|(C2402_Attach_without_flag_does_not_write*)\|(C2402_LookAlike_on_bypass_launch_does_not_write*)` | S2 adapter | all listed, 0 failed | 4 | 8 | true |
| CP-6 | S1-S4 | CP-2 | fake-bypass-windows | `/*/*/FakeClaudeContractTests/C2402_BypassDialog_reaches_ready_only_after_accept` | S3 | all listed, 0 failed | 1 | 4 | true |
| CP-7 | S1-S4 | tests/Antiphon.SessionRunner.Tests -> bin-c2402-runner/ | bypass-intent | `/*/*/ClaudeDialogInputGuardTests/C2402_StartupBypassAccept_allows_only_the_measured_keys` | S4 guard | all listed, 0 failed | 1 | 8 | true |
| CP-8 | S1-S4 | CP-7 | bypass-sidecar | `/*/*/PermissionBypassLaunchSidecarTests/C2402_PermissionBypassLaunch_roundtrips_and_defaults_false` | S4 sidecar | all listed, 0 failed | 1 | 2 | true |

Headed, not rows: H-1 (D-2) on the desktop after S0's green CP-1. M-1 (D-9) on the desktop before the accept keys are called verified on CLI 2.1.341. Neither sends a key to session `06b2896b`.
