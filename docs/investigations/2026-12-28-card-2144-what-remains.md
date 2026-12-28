# CARD-2144: what remains (2026-12-28)

Base `d790681538dee236bdc464f786a7e2d49748dff8`. Old branch `feat/card-task-db0f22a6` at `7bc1a2cea1d39000cab49c336f95611105bfcfab`. No product change.

| Point | Verdict |
|---|---|
| a. A stop that is never acknowledged holds everything | **Still true** for the session, seat and work folder. The card claim is held too, but no production code creates a remote session with a card. |
| b. The later stop attempt ends a session by id alone | **Settled** by `12f1fb2adc27a7e4bf183fb0988ef928604c06fa` (2026-12-09), which the running server contains. |
| Old branch | **Drop it.** Its deadline covers only remote sessions with a card, the case production does not create. |
| Card | Keep it open for one small repair of about 45 product lines, then close it. |

## Point a: still true

Two kinds of stopping row exist for a remote runner.

| Row | Runner answers | Runner is silent for good |
|---|---|---|
| Ordinary stop, with a `pending:kill-generation:` intent | Ends at the first answer, also when the runner says it does not know the session (`RunnerSlotService.cs:360-362`, CARD-2798) | Held for ever. Closing the intent as operator does **not** end the row: `CloseIntentAsync` writes its proof only to Stopped and Failed rows (`RunnerSlotService.cs:229`, `RunnerSlotStore.cs:128-138`) |
| Stop during launch (`DirectResumeCancellation.PendingReason`) | Ends on `LaunchFenced`. With a changed store the client answers false on every sweep (`PhoneHomeRunnerClient.cs:947`), so it is held for ever unless an operator releases the slot | Never asked (`SessionReconciliationService.cs:137-144`). It has no intent, so an operator has nothing to close, and a slot release is refused |

- **Who meets it.** `StopRemoteAsync` writes the second kind for every remote session stopped while Starting (`AgentSessionService.cs:2195-2207`). That includes delegates and standing agents.
- **Card claim.** All eight `new AgentSession` sites were read. The two that set a card (`OrchestratorService.cs:502`, `AgentSessionService.cs:2900`) set no runner. The ones that set a runner (`AgentTaskDispatcher.cs:6591` and `:7141`, `AgentControlService.cs:866`) set `CardId = null`. No later writer of either field was found.
- **Changed store.** The binding is only in memory (`PhoneHomeRunnerDirectory.cs:372`, `:409`). After a server restart a runner with a new store registers under the old id without a retirement.
- **No exit for a dead runner.** `RunnerRetireService.ForceAsync(runnerId, reason, ct)` would settle such rows (CARD-2438), but it has had no production caller since `0ee82b845d` (CARD-2436). The HTTP route refuses when the inventory cannot be read (`RunnerRetireService.cs:129`). The idle retirement waits while a row is bound.
- **It is reported.** `SessionStopStuck` appears after five minutes. For the second kind it names no action.

The hold itself is intended: `docs/session-runtime-invariants.md` (CARD-2584) keeps everything bound until the runner confirms. The missing part is a way out.

## Point b: settled

The reconciler's retry sends `kill-generation` with the generation it read (`SessionReconciliationService.cs:1000-1052`). It skips a different generation and a runner without `sessionGenerationV1`, and has no fallback to an id kill. The remote retry was already bound to a generation (`RunnerSlotService.cs:328`).

**Likelihood with today's runners: none on this path.** `desktop`, `server2` and the retired `server2-temp` all advertise `sessionGenerationV1` (`GET /api/session-runners`, 2026-12-28 09:30Z). An older runner gets no kill, so its process stays up and is reported.

Outside the card's point, the **first** stop of a desktop session still goes by id (`AgentSessionService.cs:2424`, `:2456`, `RunAttemptStallDetector.cs:107`).

- A resume is refused while the row is live (`AgentSessionService.cs:2574`), so a replacement must appear between reading the row and sending the kill.
- That is normally milliseconds. The stall detector reads its list once, so a later entry can wait behind earlier kills. This was read, not reproduced.

## Review findings that also hold on master

The branch had three reviews, not two: `1903b9af`, `915d68e0`, `7e64c24f`.

| Finding | On master |
|---|---|
| Round 1 no. 1, round 2 no. 1, round 3 no. 1: the audit of an ordinary slot release ends a generation that began later | **True, reproduced in four of five cases.** `a82ad0797d` (CARD-2787) covers only a release finished from the list against a Created or Starting row (`RunnerSlotService.cs:510-512`) |
| Round 1 no. 4: a launch is not bound to the store saved on the session | **True by reading.** `PhoneHomeRunnerClient.StartAsync` checks no store. The branch's guard is set only in `ResumeAsync`, which needs a card, so it protects no session production creates. A standing relaunch was not tested |
| Round 1 nos. 2, 3, 5, 6, round 2 no. 2, round 3 no. 2 | Faults of the branch itself |

The audit fault is rare. It needs an operator release, or an unfinished one, at the moment the same session starts again. Since `d5c0931f26` (CARD-0683) a release also ends a launch in progress on the runner. The running server `746d22b4e9` has neither that commit nor `a82ad0797d`.

## Probes (not committed)

One throw-away class in `tests/Antiphon.Server.PhoneHome.Tests`, real PostgreSQL, a separate schema per test, build-slot lease `cd078ee2-7c9b-40f0-9f6d-6566c4220359`. 13 cases: 9 passed, 4 failed. The four failures are the audit fault, whose assertions state the correct behaviour.

| Probe | Result |
|---|---|
| Stop during launch, runner answers "not fenced", three sweeps over 30 days | Stopping, card claim, seat and work folder held, no intent. An operator slot release then sets Stopped |
| Same, runner unreachable | Zero requests, slot release refused, everything held |
| Ordinary stop, runner unreachable, operator closes the intent, sweep | Everything still held |
| Ordinary stop, runner answers "missing" | Stopped |
| Local retry: replacement in the list, replacement after the list, runner without the feature, control | Zero id kills in all four. The control and the late replacement get one `kill-generation` for the old generation |
| Release audit, later generation: list/Starting | Left alone |
| Release audit: direct/Starting, direct/Running, list/Running, list/Stopping during launch | All four set to Stopped |

## Smallest repair

About 45 product lines, estimated and not written.

| Change | Files under `server/` | Lines |
|---|---|---:|
| Closing a deferred kill also ends the Stopping row of that generation, with the operator's proof. The guide already says that closing records the process as gone | `RunnerSlotService.cs`, `IRunnerSlotStore.cs`, `RunnerSlotStore.cs` | 6 |
| A stop during launch that is 10 minutes old, and whose launch no one here still owns, becomes an ordinary stop with a deferred-kill intent. Do this before the inventory check. It then has the ordinary retry, report and operator exit. Nothing is freed by time alone | `SessionReconciliationService.cs`, `ISessionReconciliationStore.cs`, `SessionReconciliationStore.cs`, `DirectResumeCancellationWrites.cs` | 33 |
| The release audit leaves every generation alone that began after the release was requested, on both paths and in every state | `RunnerSlotService.cs` | 6 |

- **Condition for the second change.** "Missing" is proof only when the runner ends launches in progress on a kill, as `d5c0931f26` does. Roll the runner with or before the server. Ten minutes is well above the 120 s launch reply limit.
- **Age.** `LastSeenAt` can be renewed by session output while Stopping, which only delays the change.
- **Left over.** A release that arrives after the new generation is computed but before its launch reaches the runner is still not told apart. The launch then takes seconds against milliseconds for the audit.
- **Tests.** About 90 lines in `PhoneHomeDeferredKillTests` (Integration), taken from the probes. Adapt three doubles: `RunnerSlotServiceUnitTests`, `RunnerSlotReconcileJobUnitTests`, `SessionReconciliationPolicyTests`.
- **Windows classes.** None. The code does not depend on the platform.
- **Documents.** `docs/ops-http.md` (CARD-2078) and `docs/session-runtime-invariants.md` (CARD-2584), a sentence each.

**Taken over literally from the branch: nothing.** Its versions of `RunnerSlotService.cs`, `SessionReconciliationService.cs` and `DirectResumeCancellationWrites.cs` conflict with master. The idea of the third change is in `350360b816` (`AuditAsync`, `session.StartedAt <= requestedAt`). The store guard from the same commit (`AgentLaunchSpec.cs`, `PhoneHomeRunnerClient.cs`) still applies cleanly but has no use, as explained above.

## Not known

How many rows are stuck now. `GET /api/attention` did not answer within 30 s and 20 s, and the list of release intents needs the operator token.
