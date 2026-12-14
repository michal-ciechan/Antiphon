# Check interpreter session 06b2896b stuck on the Bypass Permissions dialog

Investigated 2026-12-14 (task 2c3290dc). Read-only: the session was not killed, messaged, or restarted. Timestamps are UTC. The API base was `ANTIPHON_API` (`https://antiphon.desktop.codeperf.net`).

## Verdict

**Confirmed.** Desktop runner session `06b2896b-131c-46c4-aa33-b78ea278d965` (pid 33236) is the AlwaysOn check interpreter. Its process has been the same generation since 2026-12-10T08:04:06Z. The screen is Claude Code's Bypass Permissions warning, highlight on `No, exit`. The queue withholds every prompt with `Claude dialog blocks input`. The interpreter has produced no transcript since 2026-12-10T06:15:58Z, and every check since then degrades. The one prompt that did get a reading is an October check that was answered in the previous generation.

Ending this process is safe for the work it is probing, and it is the only way off the dialog. Doing that on the server that is running now brings the same dialog back. The skip-key and the startup accept landed in CARD-2402 and are not in the running server build.

## What the open task is

`GET /api/agent-tasks/c7e6337b-8134-4796-9b63-2258d1adb460` at 2026-12-14T06:23Z, still the same on a reread a few minutes later:

| Field | Value |
|---|---|
| Id | `c7e6337b-8134-4796-9b63-2258d1adb460` |
| Title | check #1 on task 85be01fa |
| Kind / role / tier | Worker / Check / Low (haiku, ClaudeCode) |
| Status | Dispatched. `completedAt` null, `failureReason` null |
| Created | 2026-12-14T06:17:10.195643Z |
| Dispatched | 2026-12-14T06:17:15.920599Z |
| Card | none (`cardId` null) |
| Parent task | none. It is a root Check row |
| Agent | `antiphon-check-interpreter` `be5d4502-89df-4412-8ebb-26c1e9171021` |
| Session | `06b2896b-131c-46c4-aa33-b78ea278d965` |
| Runner / cwd | `desktop` / `C:\logs\antiphon\check-interpreter` |
| Workspace | Shared |

Events on that row:

1. 06:17:10 Created. "Interpretation of check #1 on task 85be01fa. Execution: ClaudeCode/Low/haiku. Session: 06b2896b-131c-46c4-aa33-b78ea278d965 at 2026-12-10T08:04:06.9627100Z."
2. 06:17:15 Dispatched. "Delivered into standing agent 'antiphon-check-interpreter's live session."
3. 06:17:32 Warning. `ProviderInputWait` state `open`, dialog `provider dialog`, observed 2026-12-14T06:17:22.9251485Z, output sequence 9, prompt 1, call `unknown`.

The task it was checking, `85be01fa-a194-43f6-b5be-7f1d0588c102` ("review forced reset repair round three", Review, High, server2), had already Succeeded at 2026-12-14T06:17:13.120119Z, three seconds after this check was captured. Its Check event at 06:18:10 begins `interpreter: task c7e6337b, timed out` and then the SUPERSEDED banner: captured 06:17:10, settled 06:17:13, status Succeeded. The check row itself was left Dispatched.

## What the session is waiting on

Runner slot `GET /api/session-runners/desktop/slots`, read at about 06:26Z:

- `06b2896b-131c-46c4-aa33-b78ea278d965` status Running, pid 33236, `ageSeconds` 339764 (94.4 h, matching `startedAt` 2026-12-10T08:04:06.96271Z), `occupiesCapacity` true, `orphan` false, `openTaskId` `c7e6337b-8134-4796-9b63-2258d1adb460`, park null.
- The same read also showed two other occupying rows. They are not this session: orphan `550246fe-e229-4023-8a90-ed688520929a` pid 39784 age 19010 s, and non-orphan `3858e1d6-713f-4442-b967-3c54f6c18daa` pid 2104 age 83 s, open task `3edc7fb0-152f-4b72-8e17-e45ac41edda8` ("native windows rerun of the rc29 repaired classes retry", Debug, Dispatched, runner desktop).
- `GET /api/session-runners` at 2026-12-14T06:26:53Z: desktop `capacity` 2, `occupied` 1, `capacityKind` `delegatedTasks`, `available` true. Slots `occupied` was 3. Those two counters are not the same number; the slot row above is the one that names this pid.

Server session row (`GET /api/agents/be5d4502-89df-4412-8ebb-26c1e9171021`): status Running, `working` false, `createdAt` 2026-12-10T06:15:11.257774Z, `startedAt` 2026-12-10T08:04:06.96271Z, `lastSeenAt` 2026-12-10T08:04:18.024542Z, `lastTranscriptAt` 2026-12-10T06:16:03.8511Z, `endedAt` null. The runner still reports the pid. The server row stopped seeing output twelve seconds after this generation started.

`GET /api/sessions/06b2896b-131c-46c4-aa33-b78ea278d965/messages?since=0`: `modalBlocked` true, `modalBlockedReason` "Claude dialog blocks input", `working` false, 42 messages, every one `Pending`. Forty are `origin` Delegation and two are Supervision (2026-12-11T19:41:27Z and 2026-12-12T22:47:22Z). The oldest, `9b9996e0-8b59-40da-bf42-2d3797a3e8dd` at 2026-12-10T06:16:58Z, is the only one with `deliveryAttempts` 1 (check `20055191`, check #2 on task `c0b84c75`). The other 41, from 2026-12-10T06:28:08Z through 2026-12-14T06:17:32Z, have `deliveryAttempts` 0. The newest is check `c7e6337b`. Counts by day: 13, 6, 9, 9, 5.

`pending-notes` reports the same withhold: `modalBlocked` true, `withholdReason` "Claude dialog blocks input".

### Transcript

`GET /api/sessions/06b2896b-131c-46c4-aa33-b78ea278d965/transcript?since=0` is four entries, `lastSequence` 4. Nothing newer than 2026-12-10T06:15:58Z. The last forty lines of that text are the tail of one pasted check and the reading that followed:

```
  commits=0 changed=0 untracked=0

DELEGATE QUEUE: nothing pending.
INCIDENTS: none on this session.

Return exactly one physical line, at most 240 characters: ...
[antiphon-task:53437ee8]

--- seq 2 2026-12-10T06:15:58.444Z TurnEnd ---
--- seq 3 2026-12-10T06:15:58.809Z AssistantText ---
On track: it is mid-turn writing a failing test harness for the snapshot script, and six tests failing before implementation is the expected starting state. Git still shows no commits or changed files, so the test file write isn't confirmed.

[antiphon-report:53437ee8 done]
--- seq 4 2026-12-10T06:15:58.809Z TurnEnd ---
```

That reading belongs to check `53437ee8-71a9-4a14-bb3d-79c6053046fc` ("check #1 on task 7d4b009e", CARD-1405), created 2026-10-21T15:08:41Z and completed 2026-12-10T06:16:04.016635Z. In the agent list since 2026-12-09 it is the only Succeeded row for this agent.

### Screen

`GET /api/sessions/06b2896b-131c-46c4-aa33-b78ea278d965/buffer` is 401 lines of cursor-addressed ANSI, `lastSequence` 9. The final paint (from line 385) reconstructs to:

```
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

The `>` is the highlighted row. It is on `No, exit`. An earlier paint in the same buffer shows the composer (`Claude Code v2.1.340`, Haiku 5.5, cwd `C:\logs\antiphon\check-interpreter`), the 6:15 reading, then `[Pasted text #2 +57 lines]`, then this dialog painted again. The highlight-on-Yes flicker is only in that first paint, before the composer. The frame on screen now has the highlight on No.

## What the interpreter is, and who depends on it

AlwaysOn agent `antiphon-check-interpreter`, id `be5d4502-89df-4412-8ebb-26c1e9171021`, created 2026-08-16T20:01:54Z, `updatedAt` 2026-12-10T08:04:06.967996Z (the same instant as this generation). Definition `claude`, model haiku, `sessionBackend` PtyHost, `remoteControlEnabled` false, cwd `C:\logs\antiphon\check-interpreter`. Its `systemPromptAppend` is the CHECK INTERPRETER contract v5: one physical line, at most 240 characters, from a read-only fact bundle. Supervision on the agent row: not suspended, `consecutiveFailures` 0, `restartBackoffFailures` 0, `nextRestartAt` null.

The Claude definition launches with `--dangerously-skip-permissions` (`server/appsettings.json` ArgsTemplate). Check launches also pass `--setting-sources ""` and `--settings` pointed at `check-tool-policy-v1.json` (`CheckSpecialistLaunchPolicy.Apply`). That empty setting-sources list hides an operator's already-accepted bypass setting, so without `skipDangerousModePermissionPrompt: true` in the check file the CLI stops on this warning.

Caller-facing check notes are built in `AgentTaskCheckService.BuildNote`. When the degraded reason starts with `interpreter unavailable`, the header gains the literal marker `INTERPRETER DOWN` (`AgentTaskCheckService.cs` `InterpreterDownMarker`, and the bit added in `BuildNote`). The 60-second path uses `interpreter unavailable: no reading within {CheckInterpreterWaitSeconds}s`. `DelegationSettings.CheckInterpreterWaitSeconds` defaults to 60, and the live incidents use that same sentence.

What that looks like in this outage, from rows rather than from a caller queue (the caller message was not retrieved):

- Newest 20 incidents on the agent, 2026-12-14T01:15:32Z through 06:26:40Z, are all `CheckInterpreterUnavailable`: "check interpreter 'antiphon-check-interpreter' could not complete a run (no reading within 60s)." A take of 80 was still that kind, plus one `DeliveryTransportFailed`.
- Checks for this agent with `since=2026-12-09`: 608 Canceled, 39 Failed, 1 Succeeded (the October reading above), 1 Dispatched (`c7e6337b`).
- A canceled example, `1348c491-c662-41c6-bff1-21f74fe90836` (check #1 on task `e8f9279d`): created 06:25:40, never dispatched, Held at 06:25:41 with "Held: standing agent 'antiphon-check-interpreter' is busy with task c7e6337b (Dispatched) on its live session.", completed 06:26:40, `failureReason` "The caller that asked for it stopped waiting."
- A failed example, `6c2857ec-dae2-4151-b2fb-c7dd86e2180a`: Dispatched 2026-12-14T01:28:57Z, `ProviderInputWait` at 01:29:08Z, Failed at 05:15:45Z because the boot prompt was never delivered and the brief was still Pending with no attempt.

So one Dispatched check sits on the dialog and is the busy head. Later checks are held behind it, then canceled when the 60-second waiter gives up (`SpecialistTaskRunner` cancels only while the row is still Queued). The checked tasks keep running. Their callers get the timeout note (and, when the subject settles during the wait, the SUPERSEDED banner) instead of a reading. `c7e6337b` is that head right now. Canceling or losing it without clearing the dialog just elects the next check as the next head.

`EnsureAsync` does not restart an agent that already exists. It reconciles the contract and returns. The supervisor treats a Running session as live and leaves it (`AgentSupervisorService.SuperviseAsync`). A Running-but-modal session is therefore invisible to restart. `restartBackoffFailures` is 0, so the first schedule after a real exit is `BackoffBaseSeconds` (default 5) and the start happens on a later tick.

## Why it stalled

This generation's process started at 2026-12-10T08:04:06Z, before CARD-2402. The previous generation, created 06:15:11 the same morning, got one prompt through and answered it at 06:15:58. This generation's screen is the warning, and it has written no transcript.

The running server is `GET /api/version` `57d4ec4a22e205cd55f473aca6344f14b47f40f3` (2026-12-09 18:01:41, "fix(grok): startup readiness accepts the 1.0.92 square-corner composer"). That commit does not contain CARD-2402. Both of these are ancestors of this checkout's HEAD `832af806d737a266bf30aaed0ca60f6b331cc48c` and are not ancestors of the running server:

- S0 `ce76b737820ad460896ec79ff050b289163b5329` (2026-12-10 11:41:09) writes `skipDangerousModePermissionPrompt: true` into the armed check settings file.
- S1–S4 `300db028cbb5bee3a07d44d5393d5c87a7686a4d` accept the dialog during startup readiness.

On a build that has S1–S4, acceptance runs only inside `ClaudeStartupReadiness`, and only when that launch's own argv contains `--dangerously-skip-permissions`. The accept moves the highlight off `No, exit` with `j`, Down, then Ctrl+N, and sends Enter only once the highlight is `Yes, I accept`, at most two Enters (`ClaudeBlockingPrompt.Bypass.cs`). Ordinary delivery does not use that path. `DialogDeliveryAdmission` withholds with "Claude dialog blocks input" and does not increment `deliveryAttempts`. Nothing in the supervisor tick answers a dialog on a session that is already Running.

The desktop runner advertises `claudeDialogGuardV1`. This investigation did not read a runner build SHA, so it does not claim the runner binary contains `StartupBypassAccept`. The plan's activation line is the constraint that matters: a new server talking to an old runner sends `StartupBypassAccept`, the old runner's default arm refuses it, and the interpreter stays on the dialog until both sides are the new build (`docs/superpowers/plans/2026-12-10-card-2402-claude-bypass-permissions-dialog-plan.md`).

## Is it safe to end, and what brings the interpreter back

Safe for the probed work. `c7e6337b` is a check whose subject already Succeeded and whose caller already got the timeout. The interpreter has no card, is not mid-turn (`working` false), and holds no delegate repo work. The kill has to name `06b2896b` only. The desktop Debug session `3858e1d6` (pid 2104, task `3edc7fb0`) is unrelated, and so is orphan `550246fe`.

Not sufficient on the current binaries. The supervisor resumes a dead AlwaysOn check seat with `Fresh: false` (`AgentSupervisorService.StartSupervisedRestartAsync`). Check seats are excluded from the automatic-fresh exception (`StandingRestartEscalationPolicy.CanReserve`). That resume goes through `CheckSpecialistLaunchPolicy.Apply` only on the server that is actually running. Today's server does not write the skip key and does not accept the dialog, so a kill now starts another generation onto the same warning. The 42 Pending messages stay on this session id and stay withheld.

Pre-accept that survives a relaunch is the settings key, written at the next Check launch into `C:\logs\antiphon\check-interpreter\.antiphon\check-tool-policy-v1.json`. The keypress accept is the fallback, and only during readiness of a launch whose argv has the bypass flag. Neither exists on the running server. There is no standing poll that will press Yes on pid 33236.

A person at the desktop console can accept the current dialog by moving the highlight to `Yes, I accept` and then pressing Enter. Enter while `No, exit` is highlighted exits Claude. The API will not do this: messages and input are withheld while the dialog is up, and a raw key from the old server is not the startup-accept intent. A console accept drains the 42 stale prompts into this same process. It does not arm the next launch.

### Recovery sequence

Do this only after the desktop server process and the desktop session-runner process are both a build that contains `ce76b737` and `300db028`. The plan requires those two restarts together. Which server command that is depends on whether production is still the desktop AppHost (`scripts/antiphon restart-apphost`) or has moved (`scripts/antiphon restart-linux-server`). The runner command is `scripts/antiphon restart-session-runner` on the desktop, without `--kill-sessions` (that flag is for a different, narrower case). Confirm `GET /api/version` is no longer `57d4ec4a22e205cd55f473aca6344f14b47f40f3` before the kill.

Then end only this session:

```
curl -sS -X POST -H "X-Antiphon-Task-Token: $ANTIPHON_TASK_TOKEN" \
  "$ANTIPHON_API/api/sessions/06b2896b-131c-46c4-aa33-b78ea278d965/kill"
```

Leave supervision to resume it. With the observed `restartBackoffFailures` 0 the first schedule is about 5 seconds, and the start is the tick after that. The start is `POST /api/agents/be5d4502-89df-4412-8ebb-26c1e9171021/start` with `{"fresh":false,"ignoreSubscriptionQuota":true}` inside the supervisor. Do not send that start yourself while the kill is still in flight.

After the new generation's `startedAt` moves:

- `GET /api/sessions/06b2896b-131c-46c4-aa33-b78ea278d965/buffer` shows the composer, not the warning title.
- `GET /api/sessions/06b2896b-131c-46c4-aa33-b78ea278d965/messages?since=0` has `modalBlocked` false.
- The next check either completes with a one-line reading or, if it times out, is a new incident rather than another `ProviderInputWait` against pid 33236.

The resume keeps this session id, so the 42 Pending prompts are eligible once the dialog is gone. Most of their check rows are already Canceled or Failed. That drain is stale readings, not new delegate work. Abandoning them first is the operator route `POST /api/sessions/06b2896b-131c-46c4-aa33-b78ea278d965/messages/{messageId}/abandon` with `X-Antiphon-Operator-Token`, one id at a time. It is not required to get the interpreter back.

## Not done, noted

No product change. CARD-2402 is already on this checkout and is not on the running server; activating it is a restart, not a further patch.
