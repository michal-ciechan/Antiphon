# CARD-2144 generation-qualified stop retry

The local reconciler still re-issues a failed stop with `KillAsync(row.Id)`. That call can kill a newer generation of the same session id. The retry must send the generation the failed stop observed, and it must not fall back to an unqualified kill.

Ground truth is `origin/master` `1088d7c73dad6af042ad409560f5d27faae3c29f` (fetched 2026-12-09). `git log origin/master --grep=CARD-2144`, `--grep=observedGeneration`, and `-S RetryFailedKillAsync` / `-S observedGeneration` on `SessionReconciliationService.cs` show no later fix. The unqualified call is still `server/Application/Services/SessionReconciliationService.cs:948`. This branch is `feat/card-task-373dbb74` at base `d08f69d9bf5ee493bbaf1db005fdd659c3d6682b`; the cited lines match that tree and `origin/master`.

CARD-2145 and CARD-2291 are separate plans and both name `AgentTaskDispatcher.cs`. This plan does not edit that file, `AgentSessionService.cs`, `AttentionService.Leaks.cs`, or `RunnerSlotService.cs`.

## Ground truth

| What the card assumes | What the code does |
| --- | --- |
| CARD-2129 left two residuals. This dispatch is the stop-retry residual. | The card text is both residuals. Residual 1 is canceled-resume retention with no deadline (`RetryDirectResumeCancellationsAsync` at `SessionReconciliationService.cs:196`, reported by `AttentionService.Leaks.cs` `SessionStopStuck`). Residual 2 is the unqualified retry. This plan closes residual 2 only. |
| The first terminal-card stop is generation-fenced, and the retry is not. | `TryStopTerminalCardGenerationAsync` (`AgentSessionService.cs:2175`) publishes `Stopping` only while `StartedAt` still equals the generation it read (`:2184-2195`) and calls `RequestGenerationKillAsync` (`:2202`). On failure it returns false and leaves that row. `RetryFailedKillAsync` (`:943`) then calls `_runnerClient.KillAsync(row.Id, ct)` (`:948`) for every `Stopped` row the local runner still lists as Running (`:535`) and for a `Stopping` row once `LastSeenAt` is older than `StoppingRetryAfterSeconds` (default 60, `:939-941` and `:538`). |
| A stale retry can kill a replacement that starts after the row is read. | `ResumeAsync` refuses while status is `Stopping` (`AgentSessionService.cs:2398`). A `Stopped` row can be resumed: one save sets `StartedAt` to `SessionGeneration.Next` and status to `Starting` (`:2426-2452`). Pass 3 has already loaded the old row. `KillAsync` posts `POST /sessions/{id}/kill` with no generation (`SessionRunnerHttpClient.cs:1042`). |
| The runner advertises `sessionGenerationV1` and can refuse a mismatched generation. | `ISessionRunnerClient.KillGenerationAsync` (`ISessionRunnerClient.cs:191`) posts `POST /sessions/{id}/kill-generation` in the HTTP client (`SessionRunnerHttpClient.cs:1051`). The runner returns `killed`, `mismatch`, `missing`, or `already-exited` (`KillGenerationOutcomes`). A new server already refuses a generation-bearing launch unless the runner advertises `sessionGenerationV1` (`docs/session-runtime-invariants.md` CARD-0502 bullet). The retry does not consult that token. `GetCapabilitiesAsync` defaults to null, which the interface says is not evidence (`ISessionRunnerClient.cs:41`). |
| The retry is the local pass. | `ReconcileRunnerAliveSessionsAsync` runs only for the local runner (`ScanAsync`, `owner is null`, `:142-146`). A remote undelivered kill is already `RunnerSlotService.KillGenerationAsync` (`:270`), which records a mismatch and does not call `KillAsync`. |
| Line numbers in the card (~1005) are the current retry. | The retry is `:943-967`. `KillOnAsync` (`AgentSessionService.cs:2275`) is a different first kill and still calls unqualified `KillAsync`. It is not this residual. |

The CARD-2129 source audit path on the card (`/work/review-evidence/b82083ae.6fdpJj/source-audit.md`) is not on this runner. The table above is from this checkout and `origin/master`.

## Decisions

- **D-1. The observed generation is the row's `StartedAt`, snapshotted before any runner call.** No new column and no write on the first-kill failure path. `TryStopTerminalCardGenerationAsync` only publishes `Stopping` while `StartedAt` equals the generation it observed, and neither that failure nor `RecordUndeliveredKillAsync` changes `StartedAt`. `ResumeAsync` will not change `StartedAt` while the row is still `Stopping`, and a `Stopped` resume replaces `StartedAt` and status in the same save. A sweep that still selected `Stopped` or due-`Stopping` therefore still holds the generation the failed stop observed. `RetryFailedKillAsync` copies `row.StartedAt` into a local `observedGeneration` and passes that copy. It never reads `StartedAt` again after the lock check to pick up a newer token. Rejected: a `FailureReason` prefix or a second column. `StartedAt` is already the CARD-0502 identity, and a second store can drift from it.
- **D-2. The retry calls `KillGenerationAsync(row.Id, observedGeneration)` and never `KillAsync`.** Same-generation `killed` or `already-exited`, with `SessionGeneration.Equal` on the echoed `AcceptedStartedAt`, returns 1 and leaves the row for the exit observer, which is what the current success path does. `mismatch`, `missing`, an echoed generation that differs, or a throw returns 0. A throw keeps today's error alert `reconciler:kill:{id}` and still does not fall back. Rejected: `PreventLaunch=true`. The first terminal-card request does not set it, and setting it here could fence a legitimate later launch.
- **D-3. A generation that no longer matches is skipped, audited once, and not written.** Compare the list DTO first: null `AcceptedStartedAt`, or not `SessionGeneration.Equal` to `observedGeneration`, means no runner kill. Then open a short transaction, `LockAndReloadAsync`, and require the row still `Stopped` or still due-`Stopping` with the same `StartedAt`. End that transaction before the runner call. A failed recheck is the same skip. Do not change status, `FailureReason`, or claim. The superseded mark is one Warning per session per server uptime on the existing singleton `SessionGenerationCompatState`, with a separate latch from `TryReport` so an unbound-exit report cannot eat it. Dedup key `reconciler:kill-superseded:{id}` (`Guid` format D, matching `reconciler:kill:{id}`). The latch gates the audit only. The next sweep reads the list and the row again and may still kill when the observed generation matches. Rejected: holding the row lock across `KillGenerationAsync`. `RunnerSlotService` holds an intent row across that call; doing it for the session row would block resume for the runner round-trip. The runner's mismatch result is the fence for a replacement that starts after the lock is released. Rejected: a new session status. The replacement already owns the row once its save commits, and flipping the old row would race that save.
- **D-4. A runner that does not advertise `sessionGenerationV1` is refused.** Once per local pass that has a kill candidate, read `GetCapabilitiesAsync`. Null, a failed read, or a feature list without `RunnerCapabilityFeatures.SessionGenerationV1` means no `KillGenerationAsync` and no `KillAsync` for every candidate in that pass. Audit once per session per uptime with dedup key `reconciler:kill-legacy:{id}`, again without suppressing a later sweep that does advertise the token. Do not add a second capability cache. The HTTP client already probes with a five-minute TTL (`SessionRunnerHttpClient.CapabilityProbeTtl`). One read per sweep uses that probe. Rejected: posting `kill-generation` and treating HTTP 404 as the refusal. That still sends a stop-shaped request at a legacy route, and a 404 must not become `KillAsync`. Rejected: treating the interface default null as "capable". The interface says null is not evidence.
- **D-5. Files.** Edit `SessionReconciliationService.RetryFailedKillAsync` and its comment, add the two latches on `SessionGenerationCompatState`, extend `SessionReconciliationServiceTests.FakeRunnerClient`, and add one sentence to the CARD-0502 bullet in `docs/session-runtime-invariants.md`: the local stop retry sends `kill-generation` with the snapshotted `StartedAt`, and a mismatch or a missing `sessionGenerationV1` advertisement skips it and never posts `/sessions/{id}/kill`. No constructor change, so `PhoneHomeReconciliationTests` and `SessionReconciliationPolicyTests` keep compiling. Architecture: this is a local behavior change of the existing reconciler. `KillGenerationAsync` stays the shared seam. No new seam, so the deletion test does not apply. `KillAsync` remains the first-kill path in `AgentSessionService.KillOnAsync`, which this card leaves.
- **D-6. What this closes and what it leaves.** Closes residual 2: a local `Stopped` or due-`Stopping` retry can no longer kill by session id, including after the row was read and including against a runner that does not advertise `sessionGenerationV1`. Leaves residual 1: a canceled resume that never acknowledges still holds the claim, with no new deadline; `SessionStopStuck` still reports a `Stopping` row after five minutes. Leaves the remote deferred-kill path, which is already generation-qualified. Leaves `KillOnAsync`'s first unqualified kill. Leaves `AgentTaskDispatcher.cs` for CARD-2145 and CARD-2291.

## Slices

| Slice | Files and tests |
| --- | --- |
| S1. Red witnesses | `tests/Antiphon.Tests/Application/SessionReconciliationServiceTests.cs` only. Three new methods, plus fake support they need. No production edit. Existing `KillGenerationCalls.ShouldBeEmpty()` assertions stay in this commit so they still describe current behavior. |
| S2. Qualified retry | `server/Application/Services/SessionReconciliationService.cs`, `server/Application/Services/SessionGenerationCompatState.cs`, the two existing assertion flips in the same test class, and the one sentence in `docs/session-runtime-invariants.md`. |

**Existing tests affected.** None in the CARD-1782 table: `SessionReconciliationService.cs` and `SessionGenerationCompatState.cs` are not globs in `tests/impacted-classes.json`. No migration, public DTO, route, operation label, remote script function, or statement budget. The route `POST /sessions/{id}/kill-generation` and the token `sessionGenerationV1` already exist. Directly edited witnesses are the two methods below; they are the test class itself, not a downstream impacted row. [Impact policy](../../testing-and-build.md#impacted-classes-card-1782).

`A_stopped_session_the_runner_still_serves_gets_its_kill_re_issued` and `Stopping_session_the_runner_still_serves_past_the_retry_window_gets_the_kill_reissued` today expect `Killed == [sessionId]` and `KillGenerationCalls` empty. S2 flips both to one `KillGeneration` call with the seeded `StartedAt` and `Killed` empty. `Stopping_session_inside_the_retry_window_is_left_alone` stays no kill of either kind. `A_pass_that_closes_nothing_commits_the_alert_and_exit_evidence_it_flushed` seeds a `Stopped` row whose list status is `Exited`, so pass 3 does not select it. It is not in the checkpoint.

## Fake and witnesses

`FakeRunnerClient.GetCapabilitiesAsync` returns a `RunnerCapabilitiesDto` whose `Features` contain `sessionGenerationV1`, unless the test sets `Features` to null or to a list without that token. `KillGenerationAsync` records the call. If the test set `KillGenerationResult`, return that. Otherwise return `killed` with the expected generation when it equals the listed session's `AcceptedStartedAt`, and `mismatch` with the listed generation when it does not. Do not also append to `Killed`.

Red before S2, on the S1 commit, filter `/*/*/SessionReconciliationServiceTests/(C2144_*)`. All three must fail because current production calls `KillAsync`:

- `C2144_Stale_list_generation_is_not_killed`. DB `Stopped` at G1. List the same id `Running` with `AcceptedStartedAt` G2. Assert `Killed` empty, `KillGenerationCalls` empty, status and `StartedAt` unchanged. This is the replacement the list already shows. The retry must not send G2.
- `C2144_Mismatch_does_not_fall_back_to_an_id_kill`. DB and list both G1. Force `KillGenerationResult` to `mismatch` echoing G2. Assert the call is exactly `(sessionId, G1)`, `Killed` empty, and the row unchanged. Run `ScanAsync` twice on the same service and assert one `reconciler:kill-superseded:{id}` warning. This is the replacement that starts after the read: the runner refuses, and the retry must not post `/kill`.
- `C2144_Unadvertised_generation_refuses_the_retry`. Due `Stopping`, list generation equal to `StartedAt`, `Features` set to a list without `sessionGenerationV1`. Assert both call lists empty and one `reconciler:kill-legacy:{id}` warning across two scans. A second scan on a new service with `Features` null (the interface default) also makes no kill. The audit latch must not block a later scan on the same service once `Features` contains the token and the generation still matches: that scan calls `KillGeneration` with the observed generation.

S2 then makes those three green and flips the two existing re-issue assertions. The inside-window method stays green across both commits.

## Risks

- Fail-closed refusal leaves a `Stopping` process up when the local runner does not advertise `sessionGenerationV1`, or when a capability read fails. `SessionStopStuck` still reports it after five minutes. This plan does not add a deadline. That is residual 1, left open.
- A transient capability failure delays a legitimate same-generation retry by one sweep (`IntervalMs` default 15000) after the existing 60-second window. The next sweep reads capabilities again.
- The live catalogue on 2026-12-09 already advertises `sessionGenerationV1` for every listed runner, so the legacy branch is a contract witness, not a claim that a current fleet runner lacks the token.
- `SessionReconciliationServiceTests` is `[NotInParallel]` and its default context is the shared `TestDbFixture` database. These methods stay row-scoped and clean up by marker. Do not run another `Antiphon.Tests` session shard beside CP-1.

## Activation

No migration and no settings change. `StoppingRetryAfterSeconds` stays 60. The runner contract is already `sessionGenerationV1` plus `POST /sessions/{id}/kill-generation`. Code does not restart the server or the runner. A master land does not restart hosts. The running server keeps the unqualified kill until the process that hosts `SessionReconciliationService` is replaced. After that replacement, a matching local retry posts `kill-generation`. Confirm activation separately from the land.

Platform: `GET /api/runner-defaults` revision 2, `globalRunnerId` server2, kind defaults empty (operator 2026-09-26). `GET /api/session-runners` lists a windows runner and two linux runners; each features list includes `sessionGenerationV1`. The card is `platform Any`. Checkpoints omit `--runner` and `--platform`. The witness is in-process against the fake. Placement follows the live default.

## Performance budget

One selection, `Antiphon.Tests`, category Integration, six methods in `SessionReconciliationServiceTests`. The project graph is the server test host: Core, Integrations, Server, then `tests/Antiphon.Tests`. No client, runner exe, or pty project. Downstream rc coverage stays with rc qualification. This row is under 30 minutes; a run that exceeds 30 minutes is a Debug task with the selection, SHA, host, and timings, not a retry.

| Phase | Budget | Source |
| --- | --- | --- |
| Slot wait | Reported separately, not in `EstimatedMinutes` | CARD-1531 |
| Build | Provisional 8 minutes | Not measured for this filter. Nearest cited Debian checkpoint build p95 is 469 s on small `Antiphon.Tests` rows, 2026-11-28 to 2026-11-30, in the CARD-0271 plan. That sample is not this SHA. |
| Fixture | Once per assembly: existing `TestDbFixture` readiness, migrations, and template. These six methods do not set `Store`, so they use that shared database. No per-test container. | `CreateContext` at `SessionReconciliationServiceTests.cs:2276` |
| Test body | Provisional 90 seconds for six scans, two of them double scans | Unmeasured. Each body seeds one session, scans, and deletes by marker. |
| Teardown | Inside the test `finally` | Marker delete, not a second migration |
| External calls | Database only, through the shared fixture. Zero runner HTTP. The fake returns in memory. | — |

No new `[Timeout]`. Provisional per-test bound is about 2x a few seconds of body, well under a minute; the row's cost is the build. `EstimatedMinutes` 12 covers the provisional build plus body. Five ordinary receipts of this filter do not exist. Code records build, slot wait, fixture startup, body, and teardown on the CP-1 receipt and replaces this provisional 12 when that measurement exists. Do not set `totalTimeoutMinutes` below `max(30, 2*12+10)` = 34. The importer default is that bound. [Performance standards](../../testing-and-build.md#performance-standards).

Recording: checkpoint `report.json`, TRX, and per-test timing under `.antiphon/card-2144-checkpoints/` (gitignored). Record SHA, lane Any, host load, the six method names, and unknown phases as unknown.

## Verification design

S1's red run is unlisted on purpose: a checkpoint row must be green, and this run must fail. Run it through `scripts/antiphon build-slot` in the worktree's native output, with no `-o` or `OutputPath`, filter `/*/*/SessionReconciliationServiceTests/(C2144_*)`. Require three failed tests and zero passed, each failing because `Killed` is not empty. Then commit S2 and run only CP-1.

Suffix check on this tree: nothing else starts with `C2144_`, `A_stopped_session_the_runner_still_serves_gets_its_kill_re_issued`, `Stopping_session_the_runner_still_serves_past_the_retry_window_gets_the_kill_reissued`, or `Stopping_session_inside_the_retry_window_is_left_alone`.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
| --- | --- | --- | --- | --- | --- | --- | ---: | ---: |
| CP-1 | S2 | `tests/Antiphon.Tests -> bin-c2144-retry/` | c2144-stop-retry | `/*/*/SessionReconciliationServiceTests/(C2144_*)\|(A_stopped_session_the_runner_still_serves_gets_its_kill_re_issued*)\|(Stopping_session_the_runner_still_serves_past_the_retry_window_gets_the_kill_reissued*)\|(Stopping_session_inside_the_retry_window_is_left_alone*)` | V-1, V-2, V-3 | six methods, 0 failed/skipped | 6 | 12 |

- **V-1.** `C2144_Stale_list_generation_is_not_killed` and `C2144_Mismatch_does_not_fall_back_to_an_id_kill`.
- **V-2.** `C2144_Unadvertised_generation_refuses_the_retry`.
- **V-3.** The two flipped re-issue methods and `Stopping_session_inside_the_retry_window_is_left_alone`.

Complexity: small. One private method, two audit latches, no new route, no schema, no dispatcher edit.
