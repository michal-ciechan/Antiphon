# CARD-2402: Claude's Bypass Permissions accept dialog is not answered (investigation, 2026-12-10)

Investigate stage, task be064ef5. Read-only: no key was sent to any session, and session
06b2896b was left on the dialog for the operator. Code citations are origin/master `4170e7165`.

## Verdict

**Root cause confirmed.** The dialog is not a CLI regression on its own: Antiphon launches the check
interpreter in a way that hides the CLI's own "already accepted" setting.

1. `CheckSpecialistLaunchPolicy.Apply` appends `--setting-sources ""` to every Check launch
   (`server/Application/Services/CheckSpecialistLaunchPolicy.cs:76`). This has been in place since
   CARD-0415, 2026-09-09. The flag stops Claude from loading user, project and local settings.
2. The operator's acceptance lives in the **user** settings
   (`C:\Users\lndco\.claude\settings.json`: `"skipDangerousModePermissionPrompt": true`, in the
   claude-home repo since 2026-06-08 `c482746`). The interpreter therefore never sees it. Nothing in
   Antiphon seeds that key or any equivalent: a grep of `src server scripts docker` finds no
   `skipDangerousModePermissionPrompt` or `bypassPermissionsModeAccepted`. `~/.claude.json` has no
   top-level bypass key either.
3. The only settings file the interpreter loads is the flag file
   `C:\logs\antiphon\check-interpreter\.antiphon\check-tool-policy-v1.json`. It holds only
   `hooks`, `disableAllHooks:false` and `remoteControlAtStartup:false`, rewritten at every launch
   (mtime 2026-12-10 08:04:04Z).
4. Claude 2.1.341 itself carries the message fragment
   `needs "skipDangerousModePermissionPrompt": true … relaunch with user settings on`. This is a
   string-table read of `C:\Users\lndco\.local\bin\claude.exe`; the logic around it could not be
   reconstructed. It is consistent with the mechanism above.
5. Antiphon recognises the screen as a **generic** blocking `Choice`, not as Unknown, and never
   answers it. Startup readiness counts "not auto-answerable" as Ready
   (`src/Antiphon.Agents.Pty/ClaudeStartupReadiness.cs:9`, `:83-87`). The boot brief is then held by
   the dialog guard, and two recovery loops re-attach the session about 3 times a minute with no
   cap (measured below).

So the card's "not discovered" is precise in one sense only. The live classification is
`state=Blocked kind=Choice canCancel=true`; there is no Bypass-Permissions kind and no answerer.

## 1. The classifier and the known dialog kinds

- **Kinds:** `ClaudeBlockingPromptKind { None, TrustFolder, ToolPermission, Choice, EffortChoice, Question }`
  (`src/Antiphon.Agents.Pty/ClaudeBlockingPrompt.cs:6-21`). No bypass kind exists.
- **Detector:** `ClaudeBlockingPromptDetector.Detect` (`ClaudeBlockingPrompt.cs:142-187`).
  1. Effort picker first.
  2. Then a `hasChoices` gate over compacted text: `1yes`, `2no`, `entertoconfirm`,
     `esctocancel`, `entertoselect`, `spacetoselect`, `entertosubmit`.
  3. Then trust text, then tool-permission text (`doyouwanttoproceed` and similar).
  4. **Everything else is `Choice`** (`:186`).

  The bypass screen passes the gate on `entertoconfirm`/`esctocancel` and falls through to `Choice`.
- **Observation:** `ClaudeDialogObservation.Observe` (`src/Antiphon.Agents.Pty/ClaudeDialogObservation.cs:23-70`).
  With no readable composer and a detected prompt, the last row `enter to confirm · esc to cancel`
  gives `footer.Contains("enterto")`. That yields `Blocked`, with `canCancel=true` from
  `esctocancel` (`:61-69`).
  - A screen with no detected prompt is `Unknown` (`:57-58`).
  - Unknown and Blocked both refuse automated writes. This is `claudeDialogGuardV1`
    (`src/Antiphon.SessionRunner.Contracts/ProviderDialogObservation.cs:14`; the runner composes it
    at `src/Antiphon.SessionRunner/SessionRunnerRuntime.RunnerSession.cs:136-167`).
- **Highlight reader:** `ReadHighlight` (`ClaudeBlockingPrompt.cs:223-247`) already maps
  `> No, exit` to `No`, because `noexit` is shared with the trust dialog's No label. It has no Yes
  mapping for `Yes, I accept`.
- **Startup answerers:** only TrustFolder (`ClearStartupTrustPromptAsync`, `:360-389`; the
  highlighted-list ladder `j` / Down / Ctrl+N, poll for Yes, then Enter, `:418-463`) and EffortChoice.
  - `ClearStartupTrustPromptAsync` returns `NotAnswerable` for any other kind (`:369-370`).
  - `ClaudeStartupReadiness.RunAsync` logs `Skipping input probe: {Kind} is not auto-answerable.`
    and returns `NotAnswerable` (`ClaudeStartupReadiness.cs:83-87`), which `Ready` treats as ready
    (`:9`).
- **Existing bypass handling:** none for the warning dialog. Every match for "bypass permissions"
  in `src/`, `server/` and the dialog tests is the **footer** `⏵⏵ bypass permissions on`:
  - `ClaudeScreen.cs:60`, `:179`, `:260`
  - FakeClaude `Program.cs:332`
  - `ClaudeDialogObservationTests.cs:15`, `:39`, `:214`
  - `ClaudeScreenTests.cs:69-73`

  `ClaudeDangerousTests` launches with the flag but asserts no dialog. Confirmed: no test covers the
  warning screen.
- **The Unknown refusal (CARD-1541/0680) is intact.** The bypass screen is not Unknown; it is a
  recognised blocking modal with no answerer.

## 2. How the bypass flag is passed, and why 06b2896b hits the dialog

- **Profile:** `server/appsettings.json:130-135`, definition `claude` →
  `ArgsTemplate: ["--dangerously-skip-permissions"]`.
- **Claude launch env:** `AgentTuiLaunchResolver.ApplyClaudeEnvironmentDefaults`
  (`server/Application/Services/AgentTuiLaunchResolver.cs:640-655`) sets `DISABLE_AUTOUPDATER=1`,
  `CLAUDE_CODE_DISABLE_ALTERNATE_SCREEN=1` and the nesting markers. No settings pre-seed.
- **Live command line, pid 33236** (Win32_Process; the system prompt is elided):
  `claude.exe --dangerously-skip-permissions --name antiphon-check-interpreter --effort low --append-system-prompt "…" --model haiku --setting-sources "" --strict-mcp-config --mcp-config C:\logs\antiphon\check-interpreter\.antiphon\check-no-mcp-v1.json --settings C:\logs\antiphon\check-interpreter\.antiphon\check-tool-policy-v1.json --resume 06b2896b-131c-46c4-aa33-b78ea278d965`
- **Same Claude home as the operator.** The transcript is
  `C:\Users\lndco\.claude\projects\C--logs-antiphon-check-interpreter\06b2896b….jsonl`; no
  `CLAUDE_CONFIG_DIR`.
- **Ordinary delegates do not hit the dialog.** They launch without `--setting-sources ""`.
  Delegate `c125142f` was launched 2026-12-10 07:55:41Z on the same 2.1.341 binary. The runner
  tailed its transcript at 07:56:17Z and the dispatcher delivered its brief, so it got past
  startup.
- **CLI versions installed** (`C:\Users\lndco\.local\share\claude\versions`):
  - 2.1.339 at 2026-12-08 07:00Z
  - 2.1.340 at 2026-12-08 22:24Z
  - 2.1.341 at 2026-12-10 07:00Z

  The installs come from the operator's own `autoUpdatesChannel: latest`. `DISABLE_AUTOUPDATER`
  covers only Antiphon children.
- **Timeline** (server `C:\src\Antiphon\server\logs\antiphon-2026120{8,10}.log`, runner
  `%TEMP%\antiphon-logs\session-runner-20261210.log`, pty-host
  `C:\logs\antiphon\session-runner\pty-hosts\logs\06b2896b131c46c4aa33b78ea278d965.log`):

| UTC | Event |
|---|---|
| 12-08 21:28:13 | Interpreter session c917bd7d gone (runner restart); agent flipped Working→Failed |
| 12-08 21:29:23 | Supervised restart launches cea73d57 (binary 2.1.339). No "Tailing transcript" line and no jsonl for cea73d57 ever exists, so it never got past startup |
| 12-10 06:13:20 | `BootStallNeedsOperator` on cea73d57 |
| 12-10 06:15:12 | Fresh session 06b2896b (2.1.340) |
| 12-10 06:15:21.9 | `~/.claude/settings.json` rewritten, same content (mtime; claude-home git shows no diff). Consistent with someone accepting the dialog, since accepting re-persists the key to user settings |
| 12-10 06:15:53 | First UserPrompt (Check task 53437ee8) |
| 12-10 06:17:51 | Killed after the next delivery failed `NoTranscriptRecord` |
| 12-10 06:18:52 | `--resume` relaunch (2.1.340). No transcript record from then until 08:03, so it was stuck again |
| 12-10 08:03:34 | Killed by request (no server-side stop line; origin not established) |
| 12-10 08:04:09 | `--resume` relaunch (2.1.341). On the dialog at capture, 08:5xZ |

- **Earlier interpreter launches did not stop on this dialog**, but their CLI version and launch
  time are not established. c917bd7d was already running and was adopted at 12-07 11:34Z. The
  12-06 and 12-07 server logs have no interpreter restart line.

## 3. The real screen (read-only snapshot, 2026-12-10 ~08:55Z)

From `GET http://localhost:17204/sessions/06b2896b-131c-46c4-aa33-b78ea278d965/snapshot`:
`lastSequence=9`, `startedAt=2026-12-10T08:04:09.001965Z`, and
`dialog={state:2 (Blocked), kind:"Choice", canCancel:true, inputRevision:0, inputHistoryKnown:true, adopted:false}`.

Rendered screen, 120 columns, trailing blank rows dropped:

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

Raw-output details that matter for a fixture:

- The rule and the WARNING line are `38;2;255;107;128` (red), and WARNING is bold.
- The highlighted option is `\x1b[3G\x1b[38;2;177;185;249m>\x1b[5GNo,\x1b[9Gexit`.
- `Yes, I accept` is at column 5, unstyled.
- The footer is `38;2;153;153;153`.
- Words are positioned with CHA (`\x1b[nG`), not spaces.
- The cursor is hidden (`\x1b[?25l`).
- The options are **unnumbered**. The **default selection is "No, exit"**.

Keys to accept, inferred and **not measured**, because no key may be sent: move the highlight
to `Yes, I accept`, then Enter.

- On modern ConPTY, the trust dialog's Select component took `j` then Enter (CARD-0390,
  `docs/testing-and-build.md` trust canary). The same `j` / Down / Ctrl+N ladder with
  poll-for-highlight is the obvious candidate.
- **Enter alone selects "No, exit", and Esc is "cancel".** Both very likely end the Claude process.
  So a bare Enter, like the delivery Enter retries, is not just wrong but destructive.
- `CanCancel=true` is reported, but no code sends Esc on the strength of it. The only readers are
  `PtyObservationMatch.cs:77` and `SessionRunnerRuntime.RunnerSession.cs:159`, both for display and
  matching.
- The binary's string table has `tengu_bypass_permissions_mode_dialog_shown  y    Yes, I accept`.
  Whether `y` is a hotkey is unknown.

## 4. Recovery paths on a session sitting on the dialog

Measured on `antiphon-20261210.log`, 00:00 to 08:59Z.

| Line | Count |
|---|---|
| `Claude startup: Skipping input probe: Choice is not auto-answerable.` (RunnerClaudeAdapter) | **394**, 2-4 per minute every minute from 06:28 to 08:03 and from 08:15 on |
| `Interrupted brief: session … is Running with dispatch brief debt` (SessionReconciliationService) | 313 |
| `delivery watchdog handing session … to running brief recovery` (AgentTaskDispatcher) | 145 |
| `Running brief recovery could not attach session …` (AgentNotReadyException; readiness ended `"Exited"; startup deadline exhausted`) | 64 |
| `LIVE_SLOW_CALL … GET http://localhost:17204/sessions/06b2896b…` | 2,293 completed + 34 failed |
| `runner.get … TimeoutRejectedException` on that session | 30 |

**Loop mechanism:**

- **Pass 1 of reconciliation** (`SessionReconciliationService.cs:385-422`) finds a Running session
  with brief debt that this process does not own, and calls `_ownership.ResumeInterrupted`. It has
  no backoff and no dialog check.
- **The delivery watchdog** (`AgentTaskDispatcher.cs:3020-3070`) sees an `unattempted`/`absent`
  brief on an `Eligible` listing. It hands off the same way and waits up to 30 s.
- **Both land in `AgentSessionService.RecoverRunningDispatchBriefAsync`**
  (`server/Application/Services/AgentSessionService.cs:1305-1437`).
  1. It attaches a fresh `RunnerClaudeAdapter` and runs `WaitForReadyOrThrowAsync` →
     `RunnerClaudeAdapter.WaitForReadyAsync`
     (`server/Infrastructure/Agents/SessionRunner/RunnerClaudeAdapter.cs:161-221`). That re-runs
     the quiet wait, the trust check and `ClaudeStartupReadiness` over runner snapshots.
  2. The outcome is either `NotAnswerable` (Ready), after which ensure and flush are refused by the
     dialog guard, or `Exited`/not ready (the "could not attach" warning).
  3. Neither outcome persists anything that stops the next tick, so the cycle repeats every
     reconciliation or watchdog tick.
- **The AlwaysOn supervisor** restarts with `--resume` into the same flags. It therefore returns to
  the same dialog: restarts 12-08 21:29, 12-10 06:18 and 08:04.

**Where the accept belongs.** The one choke point that both the launch and every recovery attach
pass through is `RunnerClaudeAdapter.WaitForReadyAsync` → `ClaudeStartupReadiness.RunAsync`. That
is where TrustFolder and EffortChoice are already answered. A bypass arm there covers:

- (a) a fresh launch,
- (b) a recovery attach, and
- (c) the AlwaysOn restart

without touching the recovery loops.

**Safety needs a fact the attach path does not have.**

- `StartAsync` sees `spec.Args` (`RunnerClaudeAdapter.cs:55-63`), but `AttachAsync` (`:65-71`) has
  no launch spec.
- `AgentSession` stores no launch args (`server/Domain/Entities/AgentSession.cs`).
- The runner already derives a launch fact from `request.Args` into its transcript sidecar
  (`ResumeLaunch = IsResumeLaunch(request.Args)`, `SessionRunnerRuntime.RunnerSession.cs:680-720`;
  `TranscriptSidecar.cs:38`). This precedent survives adoption and runner restart.

## 5. Test infrastructure, and where each wanted test goes

| Wanted test | Holder | Pattern |
|---|---|---|
| (a) Classifier over the real screen, red first | `tests/Antiphon.Agents.Pty.Tests/ClaudeDialogObservationTests.cs` (6 `[Test]`), plus `ClaudeStartupTrustPromptTests.cs` (11 `[Test]`, 6 `Arguments`) for `Detect` and `ReadHighlight` | Inline verbatim screen strings (`:15`, `:39`, `:214`). Paste the §3 block as a raw string; the red assertion is `Kind == <new kind>` (today `Choice`) |
| (b) Dialog at startup; Ready only after the accept keys | Scripted: `tests/Antiphon.Agents.Pty.Tests/ClaudeStartupReadinessTests.cs` (9 `[Test]`, 12 `Arguments`, `EffortTestScreen` fake with `AfterWrite`/`OnSnapshot`), and `tests/Antiphon.Tests.Tui/Agents/RunnerClaudeAdapterTrustPromptTests.cs` (8 `[Test]`, a scripted runner client modelling a composer, `[Category("Unit")]`). PTY: `src/Antiphon.FakeClaude/Program.cs` has **no startup-dialog scenario** (env switches `:146-325`: RC menu, overlay, deaf start and others); a new switch would paint the §3 screen, honour `j`/Down, and exit on Enter-on-No or Esc. The holder would be `tests/Antiphon.Agents.Pty.Tests/FakeClaudeContractTests.cs` (`[NotInParallel("Headed")]`, `[Category("Pty")]`, `LaunchReadyFakeAsync` `:74`) | Mirror `A_launch_into_an_untrusted_directory_answers_the_dialog_before_reporting_ready` (`RunnerClaudeAdapterTrustPromptTests.cs:76`) |
| (c) A look-alike is not accepted | Same two scripted classes | Mirror `A_permission_modal_at_launch_is_not_auto_confirmed_and_is_not_probed_either` (`RunnerClaudeAdapterTrustPromptTests.cs:155`). Rows: changed wording; a Yes-default variant; a numbered variant; a non-bypass launch; and `> Yes, I accept` that never clears (Enter at most once) |
| (d) Recovery path | `tests/Antiphon.Tests.Tui/Agents/RunnerClaudeAdapterTrustPromptTests.cs` through `AttachAsync` (the adapter-level choke point), and/or `tests/Antiphon.Tests/Application/AgentSessionInterruptedLaunchResumeTests.cs` (11 `[Test]`, 12 `Arguments`, `[Category("Integration")]`, Postgres) | Recovery attach on the dialog answers once and reaches the ensure/flush; a second tick does not re-key |
| Live canary, opt-in, not for Code | `tests/Antiphon.LiveClaude.Tests` / `tests/Antiphon.Agents.Pty.Tests/ClaudeTrustPromptCanaryTests.cs` pattern, `ANTIPHON_HEADED_TESTS=1` | Re-capture per `docs/cli-upgrade.md` on CLI change |

Checkpoint rows a Code stage would run. Counts are `[Test]` attribute counts; `Arguments`
expansion makes the executed number larger, so record it at base before adding tests.

| Row | Project / build | Filter | Expected |
|---|---|---|---|
| CP-1 | `tests/Antiphon.Agents.Pty.Tests` (native output) | `/*/*/(ClaudeDialogObservationTests*)\|(ClaudeStartupTrustPromptTests*)\|(ClaudeStartupReadinessTests*)/*` | base executed count + new (about 6 classifier/look-alike + 3 readiness); new ones red before |
| CP-2 | `tests/Antiphon.Tests.Tui` | `/*/*/RunnerClaudeAdapterTrustPromptTests/*` (or a new sibling `RunnerClaudeAdapterBypassPromptTests`) | 8 + new (launch, attach, non-bypass, look-alike) |
| CP-3 (if the FakeClaude scenario is added) | `tests/Antiphon.Agents.Pty.Tests` | method-scoped `/*/*/FakeClaudeContractTests/<NewMethod>*` | 1-2; `ProcessSpawnLimit` lane; run after CP-1, never beside `Antiphon.Tests` |
| CP-4 (if the server recovery test is added) | `tests/Antiphon.Tests` | `/*/*/AgentSessionInterruptedLaunchResumeTests/*` | base + 1 |
| CP-5 (if the runner sidecar fact is added) | `tests/Antiphon.SessionRunner.Tests` | the sidecar class touched | base + 1 |

## Recommended slices

1. **S1 – classify (Agents.Pty).**
   - Add a distinct kind (for example `BypassPermissionsWarning`) to `ClaudeBlockingPromptKind`.
   - Detect it in `ClaudeBlockingPromptDetector.Detect` by exact compacted text: the title
     `warningclaudecoderunninginbypasspermissionsmode` plus both labels `noexit` and `yesiaccept`
     plus `entertoconfirm`.
   - Add a bypass-specific highlight read (Yes means `yesiaccept`). Leave the trust `ReadHighlight`
     unchanged.

   Files: `src/Antiphon.Agents.Pty/ClaudeBlockingPrompt.cs` (and the partial siblings if split),
   `tests/Antiphon.Agents.Pty.Tests/ClaudeDialogObservationTests.cs`, `ClaudeStartupTrustPromptTests.cs`.
   `ClaudeDialogObservation.cs` needs no logic change: Blocked plus the new Kind flows through.
   **Check all `Kind ==`/`switch` consumers** of `ClaudeBlockingPromptKind`, including
   `SessionRunner` and the `ProviderDialogObservation` string kind, so the new value is not
   misread as Clear.
2. **S2 – answer at startup and attach (Agents.Pty plus the server adapter).**
   - Add a bypass arm in `ClaudeStartupReadiness.RunAsync`, modelled on the TrustFolder arm. It is
     enabled only by an explicit `permissionBypassLaunch` input.
   - Use the highlight ladder with poll-confirm, then one Enter, then poll for clearance. Allow
     one bounded retry and never send Enter while the highlight is on No.
   - Report a named launch block (for example `BypassDialogNotCleared`) on failure.
   - Log at Information with the session id and CLI version.
   - `RunnerClaudeAdapter` passes the flag from `spec.Args` (`--dangerously-skip-permissions`) on
     `StartAsync`. On `AttachAsync` it needs the fact from somewhere: see the decision below.

   Files: `src/Antiphon.Agents.Pty/ClaudeStartupReadiness.cs`,
   `server/Infrastructure/Agents/SessionRunner/RunnerClaudeAdapter.cs`, and possibly
   `server/Infrastructure/Agents/Pty/ClaudeAdapter.cs:144` (the in-process twin), plus the tests
   in CP-1 and CP-2.
3. **S3 – FakeClaude scenario and PTY interaction test (optional but requested).**
   `src/Antiphon.FakeClaude/Program.cs`, `tests/Antiphon.Agents.Pty.Tests/FakeClaudeContractTests.cs`.
4. **S4 – the attach-side bypass fact, if the runner carries it.** Record it in the runner sidecar
   the way `ResumeLaunch` is recorded, and expose it on the session listing or snapshot.
   Files: `src/Antiphon.SessionRunner/SessionRunnerRuntime.RunnerSession.cs`, `TranscriptSidecar.cs`,
   contracts. Alternative: derive it server-side from the agent definition's `ArgsTemplate` at
   attach.

**Decision for Plan:** where the attach path learns "Antiphon launched this with the bypass flag".

- Recommended: the runner sidecar fact (S4). It is exact per launch and survives adoption.
- Cheaper alternative: the server re-derives it from the profile. That risks a profile edit
  between launch and attach.

**Collision risks:**

- **CARD-2400** touches `RunnerTerminalSession.cs`, `GrokStartupReadiness.cs` and the watchdog
  loop. S2 touches `RunnerClaudeAdapter.cs`, which **calls** `_terminal.SnapshotScreenAsync` and
  `WriteStartupAsync` on `RunnerTerminalSession`. Keep S2 to the adapter and readiness, and do not
  edit `RunnerTerminalSession.cs` or `AgentTaskDispatcher.cs`. The recovery loop is then fixed
  indirectly, because attach answers the dialog.
- **CARD-2145 S2** touches `SessionMessageQueueService.DispatchBrief.cs`. None of these slices need
  it.
- S4, if chosen, touches `SessionRunnerRuntime.RunnerSession.cs`, which CARD-2400 does not list.
  Confirm before dispatch.

## Uncertainties

- **The accept keys are not measured.** No key could be sent. Whether `j`, Down, or a `y` hotkey
  moves this Select, and whether Enter on No and Esc actually exit, is inferred from the trust
  dialog (CARD-0390) and the string table. A headed canary, or the operator's accept with a
  pty audit, would settle it.
- **Whether the CLI honours `skipDangerousModePermissionPrompt` from a `--settings` flag file**
  under `--setting-sources ""` is unknown (see the root-cause fix idea below).
- **Why earlier interpreter launches did not stop** (before 12-08 21:29Z) is not established: no
  launch line or CLI version for c917bd7d. Plausibly, an older CLI kept the acceptance outside the
  setting sources (for example `~/.claude.json`); the key is absent there now.
- **Who accepted at 06:15:21Z** is inferred from the `settings.json` mtime, not observed. So is who
  killed the session at 08:03:34Z.
- **Why some recovery attaches end `"Exited"` rather than NotAnswerable** (64 of about 456) was not
  traced. It is plausibly the read saturation of CARD-2400 cancelling the readiness budget.

## Not done, noted

- **Fix idea for the root cause, not designed here:** have `CheckSpecialistLaunchPolicy` put
  `"skipDangerousModePermissionPrompt": true` into `check-tool-policy-v1.json`, which needs
  `IsArmed`'s DeepEquals updated too. That would stop the dialog appearing for the Check seat, if
  the CLI honours the key from flag settings. Measure that with a canary before relying on it. The
  card's auto-accept is still wanted as defence in depth.
- Fix idea (CARD-2400 scope): the reconciliation and watchdog handoff could skip a session whose
  runner dialog observation is Blocked with a non-answerable kind, instead of re-attaching every
  tick.
