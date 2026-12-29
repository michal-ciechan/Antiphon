# CARD-2854: type a brief again after a crash, with proof that nothing was written

Read on master `9312a0fce5`; nothing was run. `Q` = `server/Application/Services/SessionMessageQueueService.cs`, `R` = `src/Antiphon.SessionRunner/SessionRunnerRuntime.cs`, `RS` = `…/SessionRunnerRuntime.RunnerSession.cs`.
**Short answer:** do not build the runner journal now. The page of CARD-2844 is enough until a count shows otherwise. If the count in part 5 says so, build step A first: one column in the server database closes most of the gap without touching the runner.

## 1. Facts

**Order today.** The attempt is stored (Q 3329-3365; "Now" Q 1286-1293; "Send now" Q 2014-2023). Then come reads: task state, generation, dialog, kind, snapshot, overlay (Q 3378, 4833-5028). Only then is the body sent (Q 5034), and Enter after it (Q 5129).
- **Every one of those reads is in the gap, not only a crash.** A cancellation, timeout, HTTP or IO error that escapes from one of them counts as "uncertain" (`InputDeliveryUncertainException.Is`, lines 15-21; Q 3388), although this server knows that it has written nothing. An orderly server stop at that moment can therefore have the same result.
- Codex: `RecoverPointerAsync` holds the row unless the generation changed or the complete brief is in the box (`…CodexPointers.cs` 133-153). Grok: `HoldComposerlessUnknownLockedAsync` holds the session's queue (Q 4000-4018).

| What the runner knows | Where | Usable as proof? |
|---|---|---|
| Conditional input: generation, output counter, input revision | `ConditionalInput.cs`, R 1655-1750 | No. It proves that a screen reading is fresh, not which attempt was written. Codex and Grok use the plain input (`AgentSessionRuntime.cs` 2436-2458). |
| Input revision, input log, delivery evidence | RS 1876-1920, `SessionInputLog.cs` | No. Memory only; the input log is "deliberately NOT persisted". |
| `FirstInputAtUtc` in the sidecar file, set before the first byte | RS 1913-1917 | Not as it is. Any key sets it, a failed save is only logged (RS 1176-1189), there is no flush to disk, and no route returns it. |
| `RecordTaskHandoff`, called just before the write | R 1111, RS 1158 | Right place, wrong content: task and task attempt, not the queue attempt, and the same save that may fail. |
| Pty-host: output counter, manifest | `PtyHostMessages.cs` 99, 143 | No. `InputMessage` has no id and no answer, so nobody can tell "partly" from "fully". |

| Restart of | What survives | Lost |
|---|---|---|
| Server (server and runner together: the losses of both rows) | The row with attempt, generation and baseline; everything in the runner | Whether the body was sent |
| Runner | Agent and pty-host (adopted through the manifest), sidecar file; with herdr the pane | Input revision, input log, evidence; the runtime epoch is new (R 32) |
| Pty-host, or herdr itself | Nothing of the process | A new process has a new generation, and today's code then types again. No proof needed. |

Windows and Linux follow the same code here. On server2 the runner's files are on the `/state` volume. Its pty-hosts live in the container, so a replaced container ends its sessions (my inference from the drain-to-zero rule in `docs/docker-stack.md`, step 5). In herdr, text typed directly in the pane is unknown to the runner; that does not matter for the question "was attempt X written".

## 2. Proposal

**Step A, server only.** New nullable column `UntypedAttemptAt` on the queue row.
1. Storing an attempt also sets `UntypedAttemptAt = LastDeliveryStartedAt` (the three places above).
2. Immediately before the first byte of the body, one conditional update commits: set it to null where row and time still match. If not every row of the run matches, type nothing. This belongs in one helper, called before Q 5034 and before the local-command write (Q 6948).
3. Recovery, under the session lock and before the Codex and Grok holds: if both times are equal, nothing was sent. One conditional update on the same time gives the attempt back completely (the fields of `RevertRunAsync`, Q 3906-3923), and the ordinary path types it, with all its checks.
4. Limits: only when `DeliveryAttempts == 1`, because an earlier attempt may have been typed, and only within an hour of `CreatedAt`, so that a repeating fault still ends in today's page.

What remains open is one round trip: from that commit until the runner has the input. Only the runner can answer for it.

**Step B, runner, only if A leaves real cases.**
1. `RunnerInputRequest` gets an optional attempt id: row id + `LastDeliveryStartedAt`. The row gets a second column, `JournaledAttemptAt`, set to the same time when the attempt is stored. The server asks only if the two times are equal; otherwise an attempt typed by an older server, which sends no id, would be missing in the journal and look like "no".
2. In the existing `beforeBackendWrite` hook (R 1111) the runner stores "X started", flushed to disk, in a small file per session and generation that is opened at launch. If that fails, it refuses the input: nothing was written. The write pattern exists in `RunnerAbsenceEvidenceStore.WriteAtomic`.
3. New operation "close attempt X", under the same per-session gate as input (`_launchLocks`, R 1102-1118). It answers **no** only if the generation matches, the file has been there since launch and X is not in it. **In the same step it stores X as closed, so an input X that arrives late is refused.** A plain question without closing is unsafe: the old request may still be on its way.
4. Every other answer is **unknown**. "Partly" and "fully" are not offered, because the pty-host does not confirm input. Only "no" leads to step A.3; everything else keeps the page.

## 3. Dangerous cases

| Case | A | B |
|---|---|---|
| Old runner, new server | Not affected | Capability `inputAttemptJournalV1` is missing: unknown, page |
| New runner, old server | Not affected | No id is sent, nobody asks: as today |
| Server rolled back, then forward | The old server sets a new start time and not the column: no match, page | `JournaledAttemptAt` does not match: not asked, page |
| Session started by an old runner, adopted by a new one | Not affected | No file since launch: unknown, page |
| Runner replaced in a rollout | New generation: typed again, as today | Same |
| Journal lost or damaged | No journal | Unknown, page; never read as "no" |
| Crash during the write, or partly written | Column already null: page | "X started" is there: unknown, page |
| Two servers | Both updates check the same time, so one wins; the loser types nothing | Closing X refuses the late write |
| Database slow or gone before the write | The update fails, nothing is typed, proof stays | Same |

## 4. Cost (estimates from reading)

- **A:** entity, one migration, queue store (two conditional updates), `SessionMessageQueueService` (three places, helper, recovery). About 5 files plus the migration, no runner rollout. Trap: the update bypasses the tracked row, so the entity in memory must be changed too.
- **A, tests** (`Antiphon.Server.SessionQueue.Tests`, fake adapter): stop after storing → typed exactly once, for Codex and Grok; stop after the update → no input, page; error in the snapshot read → typed again; second attempt → page; two services on one row → one copy. `C1521_Recovery_reconciles_before_input(two-empty-screens)` must stay green unchanged.
- **B:** contract, capability, journal store, runner, HTTP route, phone-home operation, both server clients, fakes: about 10-12 files, a second migration, tests for restart and lost file, and a rollout of every runner before it helps.
- **First small step, before either:** count (part 5).

## 5. Recommendation

**Keep the page, do not build B, and decide on A with a number.** The page costs a person one look; a wrong "no" costs a brief that runs twice.
- The count so far (0 rows `Sent` without a verdict, 60 min to 24 h old, 2026-12-28 17:37Z) **does not cover Codex**: `DeferPointersAsync` turns such a row into `Pending` with `NoComposerEvidence` (`…CodexPointers.cs` 155-164). It is a usable sign for Grok only, and for one day.
- Count these over two weeks: pages with `Reason.NoSecondCopy` (Codex) and incidents `input-delivery-unknown` (Grok). Compare each with the server's stop times.
- Zero or one: close the card with the page. Two or more near a server stop or a read error: build A. B only if cases remain after A in which the column was already null.
