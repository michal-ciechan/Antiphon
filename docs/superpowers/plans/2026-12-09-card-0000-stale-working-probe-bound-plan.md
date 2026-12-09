# Bound the stale-working probe of a very large session

Plan task `e77398ac` (2026-12-09). The task has no card. The filename uses `card-0000` for that unbound task, the same way `2026-12-06-card-0000-bound-session-transcript-lookups-plan.md` does. This plan does not edit that lookup plan.

Investigate `414c82f8`. Source base `1088d7c73dad6af042ad409560f5d27faae3c29f` (`origin/master` at plan time). The cited lines were read at that SHA. No later commit on master replaces `GetTranscriptAsync` inside `ProbeWorkingTranscriptAsync`, removes the whole-row fallback, or removes the session-wide `count(*)`.

## Problem and evidence

Desktop server PID 62728, started 2026-12-09 18:12:51Z, holds about 4.5–5.8 GB. A gen2 collection drops the process to about 1.6 GB and it climbs back within about 30 seconds. Server GC is on, and `GCHeapHardLimit` and `GCConserveMemory` are absent. The feeder is the stale-working probe of session `b2f1a869-9bc5-4974-b8ae-53686448fd20`: database sequence 3,964,973, runner `lastSequence` 132,213, 156 probe results since 18:12Z, 154 of them `cancelled`. Each attempt is cut at 10 seconds and spends 2–5 seconds in the session-wide `count(*)`.

A separate Investigate (`feat/card-task-7253659c`, dispatched, branch not on origin at plan time) is asking why that session has about 30 times as many database rows as the runner stream. This plan does not answer that. The bound does not need the answer. Stopping the full refetch and the 15-second retry is valid whether those rows are duplicates or not. Certifying that particular session idle still requires its frontier to sit inside the bounded window below. If the duplicate-ingestion result says the frontier is not on the runner, this probe keeps returning Unknown for that session and backs off. It does not wait for that result to land.

## Ground truth

| What the incident assumes | What `1088d7c73` does | Consequence |
|---|---|---|
| A cancelled probe stays due every 15 seconds. | `LastSuccess` is set only when the outcome is not `Unknown` (`StaleWorkingTranscriptRecovery.cs:211`). `Due` is true while `LastSuccess` is null (`:155`). `Admit` skips a session only until `PollSeconds` after `LastAttempt` (`:165-180`). `PollSeconds` is 15 and `ProbeTimeoutSeconds` is 10 (`StaleWorkingTranscriptSettings.cs:9-11`). A cancel returns `Unknown` / `cancelled` (`AgentSessionRuntime.cs:1160-1162`). | One stuck session is probed on every poll. The first retry at 15 seconds is pinned by `C1205_Failed_probe_retains_debt_and_retries`. |
| The database read is the 64-row tail. | `TranscriptRecoveryRead.ReadTailAsync` returns the newest 64 rows (`TailRows` at `TranscriptRecoveryRead.cs:15`, SQL at `:76-103`). If those rows have no recovery activity and the session is longer, `ReadRecoveryObservationAsync` materializes every column of every row, including `Text` and `ToolInput` (`AgentSessionRuntime.cs:1220-1235`). | A long quiet tail reads the whole session. `C1969_tail_without_activity_falls_back_to_the_whole_read` requires that fallback (`readRows >= 372`). |
| The runner read is a bounded page. | The probe always calls `GetTranscriptAsync` (`AgentSessionRuntime.cs:1088`), then copies every entry into a `SessionStateSnapshot` (`:1106-1108`). `GetReceiptTranscriptAsync` already passes `boundedTranscript: true` (`SessionRunnerHttpClient.cs:800`) and is not used here. | A body over the 64 MB hold (`TranscriptReadHold.cs:15-16` and `:56-58`) is dropped, and `TranscriptSinceRead` fetches from sequence 0 on the next call (`TranscriptReadHold.cs:166-174`; the type lives in that file). |
| `count(*)` is a cheap stamp. | Both `TailSql` (`TranscriptRecoveryRead.cs:83-90`) and `AddedSql` (`:106-114`) count every row of the session. The unique `(AgentSessionId, Sequence)` index exists (`AppDbContextModelSnapshot.cs` index `IX_TranscriptEntries_AgentSessionId_Sequence`). | The count is an index walk of every row. On this session it costs 2–5 seconds and helps the 10-second probe budget expire. CARD-1969 uses that count so a middle delete changes the stamp (`C1969_middle_row_deleted_between_reads_is_observed`, `C1969_middle_row_deleted_at_the_fence_is_rejected`). |
| `GCConserveMemory=5` is already in the AppHost. | `Antiphon.AppHost/Program.cs:68-83` sets runner URL, environment, channel bridge and pty backend. It does not set a GC variable. | Conserving memory is a later AppHost restart, after this probe is bounded. |

Runner placement was read at plan time and is not pinned. `GET /api/runner-defaults` revision 2 names global runner `server2`. `GET /api/session-runners` showed `server2` draining and not accepting new work, and `desktop` on Windows accepting work. Checkpoints omit `--runner` and `--platform`. Code reads those routes again at dispatch.

## Decisions

- **D-1. The probe calls `ISessionRunnerClient.GetReceiptTranscriptAsync` and never `GetTranscriptAsync`.** At most two calls. The first is `since: 0`, `stream: null` (`?page=1`). If that page's last entry sequence equals `LastSequence` and `PageRefusal` is null, that page is the whole stream and there is no second call. Otherwise, when the page names a stream and stops before `LastSequence`, one tail call uses `since = LastSequence > TranscriptPage.MaxRows ? LastSequence - TranscriptPage.MaxRows : 0` and that stream. Accept the tail only when `PageStart` equals that `since`, the stream matches, `PageRefusal` is null, and the last entry sequence equals `LastSequence`. Any other shape, including `transcript_page_too_large`, is `Unknown` and is not folded. HTTP already cuts the body at `TranscriptPage.MaxBytes` (4 MiB) before decode. Phone-home `GetReceiptTranscriptAsync` already returns an empty body with that refusal when the mapped weight exceeds the 64 MB hold. There is no third page and no fallback to the unbounded read.
- **D-2. Fold only the accepted page.** A page that reaches `LastSequence` may contain more than `TranscriptPage.MaxRows` rows when a test double returns a complete body under the 4 MiB cap. That keeps `C1969_unchanged_working_probe_reads_a_bounded_tail` at n = 1200. A page that does not reach `LastSequence` is not folded, even if it contains a `TurnEnd`. Classify Working with `SessionStateSnapshot.Append` on the accepted entries only.
- **D-3. Persist the page only when it contains the database frontier and reaches `LastSequence`.** The frontier is the newest recovery-activity row inside the database window in D-5. Idle certification requires that frontier's identity in the accepted page, the generation match that already exists, and a folded page that is not Working. A complete tail whose fold is Working returns `CheckedWorking` and persists nothing. A short page, a refused page, or a complete tail that does not contain the frontier returns `Unknown` (`frontier_outside_page` or `incomplete_snapshot`) and persists nothing. That avoids marking idle from a tail of annotations whose closing row sits outside the page, and it avoids inserting a tail into a hole ahead of an unseen frontier.
- **D-4. Delete the session-wide `count(*)`.** Replace it with index seeks: newest row, oldest row, and `ORDER BY Sequence DESC OFFSET 64 LIMIT 1` to learn whether the session is longer than the tail. `ReadAddedAsync` counts rows with `Sequence > beforeMax` inside `LIMIT 65`, and reports 65 when the cap is hit. The stamp compared by `RecoveryUnchanged` becomes `(MaxSequence, FirstRowId, TopRowId)` plus the 64-row tail. A delete below that tail no longer changes the stamp or the fence. `C1969_middle_row_deleted_between_reads_is_observed` and `C1969_middle_row_deleted_at_the_fence_is_rejected` change to expect `RecoveredIdle` and a committed end. Tail edits and top-row replacement stay observed. This does not read `SessionTranscriptSummaries`. That table is the CARD-0000 lookup plan's S5 and is default-off. A later slice can put an exact count back as a single summary read.
- **D-5. The whole-session materialization goes away.** Keep the newest 64 full rows for the stamp. When they contain recovery activity, or the session is not longer than 64, the frontier is the newest activity row in that tail. When the session is longer and the tail has none, walk older rows in keyset pages of 64, selecting `Id`, `Sequence`, `Kind`, `Timestamp`, and `left(Text, 80)` only. Stop at the first activity row or at 512 rows examined, including the original tail. 512 is `TranscriptPage.MaxRows`. Load the one chosen row by primary key for `RecoveryIdentityMatches`. If no activity row appears inside 512, return `Unknown` / `activity_frontier_beyond_bound` and do not call the runner. Seventy-two trailing `QueueEnqueue` rows stay inside this window, so the renamed W-7 witness still recovers. `Full` is never set, and the `whole: true` branch in `ReadRecoveryObservationAsync` is deleted.
- **D-6. Consecutive Unknown outcomes back off.** The first Unknown still retries after `PollSeconds`, so `C1205_Failed_probe_retains_debt_and_retries` stays. Each further consecutive Unknown doubles the wait, for at most three doublings, and the wait never exceeds `IntervalSeconds`. With the defaults that is 15, 30, 60, then 120 seconds. `CheckedWorking` and `RecoveredIdle` clear the streak and set `LastSuccess` as today. A new directory entry, including a generation change, starts at streak 0. No new setting and no validator change. A stuck session is still probed at the same cadence as a healthy Working session once the streak reaches the cap. A stall whose frontier is inside D-3's window is recovered on the next admitted probe.
- **D-7. `GCConserveMemory` and `GCHeapHardLimit` stay out of this change.** One in-flight unbounded body can still be rooted until the probe returns. A heap cap under that peak can terminate the server. After this bound is what production runs, a separate AppHost change may set `DOTNET_GCConserveMemory=5` on the server resource next to the existing `WithEnvironment` calls. That change needs its own restart. Workstation GC is not part of either change.
- **D-8. Two slices, tests first.** S1 changes witnesses and adds the new ones, with production code unchanged, so those witnesses fail. S2 makes them pass. No migration, no route, no operation-label change, no public DTO change.

### Operator defaults

The decisions above are the defaults this plan is written under. The below-tail delete hole in D-4 is accepted because the brief requires the session-wide count to go, and an exact count of this session is the multi-second read. The lease revision still rejects a writer that goes through the session-state store. Restoring an O(1) exact count belongs to the summary reader, not this slice.

## Overlap

In-flight work on project Antiphon at 2026-12-09, compared with `git diff --name-only origin/master...origin/<branch>`:

| Branch | Subject | Files that meet this plan |
|---|---|---|
| `feat/card-task-fb8817c6` | CARD-2133 channel paste spill | None. Queue spill and channel tests. |
| `feat/card-task-db98a91f` | CARD-2152 fourth Review refusal | None. Review round guard. |
| `feat/card-task-3b72fd5c` | CARD-2149 Review short mode | None. Dispatcher ceiling and review mode. |
| `feat/card-task-24a1ca1c` | CARD-1891 rc admission counters | None. `scripts/lib/Antiphon.Nightly/RcAdmission.cs`. |
| `feat/card-task-0d0cc54a` | CARD-2370 slot reflog | None. `RunnerWorkspaceSlotPool.cs`. |
| `feat/card-task-79b1b447` | CARD-2144 generation-qualified stop retry | None. Reconciliation tests and its plan. |
| `feat/card-task-7253659c` | 30x transcript sequence Investigate | Not on origin. Out of scope here by D-4's sibling note above. |

CARD-2145 and CARD-2291 are Backlog. Their plan files do not name `AgentSessionRuntime`, `TranscriptRecoveryRead`, or `StaleWorkingTranscriptRecovery`. The 2026-12-06 lookup plan's S5 wants the recovery stamp to read a valid summary later. This slice does not edit the summary, the seed, or the prompt span.

`tests/impacted-classes.json` lists `StaleWorkingTranscriptWatchdogTests` on the `resilience-tests` id. That id's globs are `src/Antiphon.Resilience/**` and `tests/Antiphon.Resilience.Tests/**`. The files this plan edits are not those globs. CARD-1969's impacted-classes run for the recovery files returned no rows. Code runs `scripts/impacted-classes.ps1` on the S2 paths and records the result. No migration, public DTO, route, operation label, remote script, or statement-budget row changes. The observe SQL shape changes. Code confirms no budget test keys off `rt.recovery.observe`. The new narrow walk uses a new tag, `rt.recovery.frontier`.

This plan does not add or change a session that waits for input.

## Slices

| Slice | Files | Tests first |
|---|---|---|
| S1 red | `tests/Antiphon.Tests/Application/WorkingTranscriptRecoveryTests.cs`, `tests/Antiphon.Tests/Application/StaleWorkingTranscriptWatchdogTests.cs` | Commit the witness edits below before any production edit. They fail on `1088d7c73`. |
| S2 green | `server/Infrastructure/Data/TranscriptRecoveryRead.cs`, `server/Application/Services/AgentSessionRuntime.cs` (`ProbeWorkingTranscriptAsync`, `ReadRecoveryObservationAsync`, the fence read it shares), `server/Application/Services/StaleWorkingTranscriptRecovery.cs`, `docs/session-runtime-invariants.md` (the Unknown-retry sentence under Stale Working transcript recovery) | Same witnesses pass. Existing C1205 recovery and watchdog cases stay green, including the first Unknown retry at `PollSeconds`. |

S1 witness edits:

| Witness | Contract | Why it fails on the base |
|---|---|---|
| Rename `C1969_middle_row_deleted_between_reads_is_observed` to `C1969_middle_delete_below_the_tail_does_not_block_recovery` (cache true and false). | n = 300, delete the stored prompt at index 150 during the pull. Outcome `RecoveredIdle`, one `TurnEnd` stored. | Base returns `Unknown` / `frontier_changed` and stores no end. |
| Rename `C1969_middle_row_deleted_at_the_fence_is_rejected` to `C1969_middle_delete_below_the_tail_does_not_fail_the_fence`. | Same delete at the identity hold. Outcome `RecoveredIdle`, one `TurnEnd` stored. | Base returns `frontier_changed_at_commit` and stores no end. |
| Rename `C1969_tail_without_activity_falls_back_to_the_whole_read` to `C1969_tail_without_activity_recovers_inside_the_row_bound`. | n = 300 plus 72 `QueueEnqueue` rows. Outcome `RecoveredIdle`. Full-row rows (the existing `ApiErrorTimeZoneId` counter) `<= 194`. A new flag on that counter is false when a command contains `count(*)` and `"TranscriptEntries"`. | Base reads at least 372 full rows and issues `count(*)`. |
| `BoundedProbe_over_hold_session_uses_only_bounded_reads` | One idle session. The handler records every transcript URI. Then it returns one JSON body larger than `TranscriptPage.MaxBytes` whose `LastSequence` matches its last entry. Every transcript GET contains `page=1`. Outcome `Unknown`, reason `transcript_page_too_large`, no `TurnEnd` stored, and no GET whose query omits `page=1`. | Base calls `GetTranscriptAsync` with no `page=1` and will accept a complete body. |
| `BoundedProbe_short_page_does_not_certify_idle` | First response is a short page (`pageStart` 0, a stream, last entry sequence less than `LastSequence`) that includes a `TurnEnd`. The second response is a tail page that also stops before `LastSequence`. Outcome `Unknown`, no `TurnEnd` stored, exactly two GETs, both containing `page=1`, the second containing `since=`. | Base issues one GET without `page=1` and does not ask for a tail page. |
| `BoundedProbe_activity_beyond_512_rows_is_unknown_without_a_full_read` | One prompt plus 600 `QueueEnqueue` rows, idle runner snapshot of the prompt plus a `TurnEnd`. Outcome `Unknown`, reason `activity_frontier_beyond_bound`. Full-row rows stay within the tail bound. HTTP hits are 0. | Base materializes the session, finds the prompt, and returns `RecoveredIdle`. |
| `BoundedProbe_second_unknown_waits_for_the_doubled_poll` in the watchdog class. | Two failed probes. Advancing `PollSeconds` after the second does not issue a third GET. Advancing another `PollSeconds` does. After a further failure, advancing `2 * PollSeconds` does not admit, and advancing `IntervalSeconds` from that attempt does. Clearing the failure on the admitted probe still recovers idle and sets `LastSuccess`. | Base admits again after every `PollSeconds`. |

`C1969_tail_row_changed_in_place_is_observed` and `C1969_top_row_replaced_at_its_sequence_is_observed` stay as they are. `C1205_Failed_probe_retains_debt_and_retries` stays as it is.

Suffix check at `1088d7c73`: no method starts with `BoundedProbe_` or with `C1969_middle_delete_below_the_tail_` or with `C1969_tail_without_activity_recovers_inside_the_row_bound`. The checkpoint operands use those full names plus a trailing `*`.

## Performance budget

No new duration sample was taken for this plan. The class walls below are the CARD-1969 checkpoint estimates for these same two Integration classes (recovery about 15 minutes for the then-66 cases, watchdog about 10 minutes for 53 cases), not a measured p95 from `1088d7c73`. TestDesign is folded into the checkpoints here. Code records the fresh phase split on the green rows and does not treat these estimates as that sample.

The red rows run the new and rewritten methods only. Each recovery case owns the existing `SessionStateTestFixture` schema. The watchdog case owns the existing isolated schema. Setup stays once per test through that fixture. There is no AppHost, no production runner, and no per-case container beyond the fixture's Postgres. The beyond-512 witness seeds 601 small rows. The over-hold witness allocates one body of `TranscriptPage.MaxBytes + 1` bytes. Neither witness seeds millions of rows or a 64 MB transcript.

| Phase | Provisional |
|---|---|
| Build | Cold `Antiphon.Tests` compile. CARD-1969 treated it as the bulk of a 15-minute recovery row. Charged on CP-1 and CP-3. CP-2 and CP-4 reuse that slice's build. |
| Fixture | Existing Postgres schema per case. No extra migrate or clone. |
| Cases | Red recovery: 7 cases, one 4 MiB body, one 601-row seed. Red watchdog: one fake-clock case. Green: the full classes. |
| Teardown | The fixture's existing dispose. |
| Slot wait | Separate from the row deadline. Five minutes on the row command. |

Row deadlines are about twice the provisional estimate. A row that runs past 30 minutes stops for a Debug task. The deadline is not raised to absorb it.

| Row | Provisional minutes | Row deadline |
|---|---:|---:|
| CP-1 | 10 | 20 |
| CP-2 | 4 | 8 |
| CP-3 | 15 | 30 |
| CP-4 | 10 | 20 |

## Activation and risks

- Designation is **SERVER**. The runner already serves `page=1`. A master land does not restart the server and does not activate this. An rc activation that restarts the server is what picks it up. This plan does not restart anything.
- A real stall whose frontier is inside the newest 512 database rows and inside the accepted runner page still recovers, at the next admitted probe. After a streak of Unknowns that wait is at most `IntervalSeconds` (120 by default).
- A stall whose only activity is older than 512 trailing non-activity rows, or whose frontier is absent from the one accepted runner page, stays Unknown and is retried at the capped interval. It is not certified idle.
- A middle delete below the 64-row tail during the probe window is no longer a fence rejection (D-4). Tail changes and top-row replacement still are.
- The first of the two runner calls can still transfer up to 512 rows or 4 MiB to learn `LastSequence`. It does not transfer the rest of a 132,213-row stream.
- Rollback is the previous server build. No setting flag and no migration to undo.

## Verification design

### Proves it works now

| ID | Method | Red on S1 | Green on S2 |
|---|---|---|---|
| V-1 | `BoundedProbe_over_hold_session_uses_only_bounded_reads` | GET has no `page=1`, or a huge complete body is accepted | Every GET has `page=1`. Oversized body is `transcript_page_too_large`, no end stored |
| V-2 | `BoundedProbe_short_page_does_not_certify_idle` | One GET, no tail `since` | Two paged GETs, `Unknown`, no end stored |
| V-3 | `C1969_tail_without_activity_recovers_inside_the_row_bound` | Full-row rows `>= 372` and `count(*)` | `RecoveredIdle`, full-row rows `<= 194`, no `count(*)` |
| V-4 | `BoundedProbe_second_unknown_waits_for_the_doubled_poll` | Third GET arrives after one poll | Third GET waits out two polls; the capped streak waits out `IntervalSeconds`; the admitted idle probe still recovers |

### Guards the regression

| ID | Method | Assertion |
|---|---|---|
| R-1 | `BoundedProbe_activity_beyond_512_rows_is_unknown_without_a_full_read` | `Unknown` / `activity_frontier_beyond_bound`, no runner GET, full-row read stays on the tail |
| R-2 | `C1969_middle_delete_below_the_tail_does_not_block_recovery` and `C1969_middle_delete_below_the_tail_does_not_fail_the_fence` | Below-tail delete still recovers, which is the D-4 hole made explicit |
| R-3 | `C1969_tail_row_changed_in_place_is_observed`, `C1969_top_row_replaced_at_its_sequence_is_observed` | Tail edit and top replacement stay `frontier_changed` |
| R-4 | `C1205_Failed_probe_retains_debt_and_retries` | The first Unknown still retries at `PollSeconds` and then recovers |
| R-5 | Existing C1205 recovery cases and the rest of `C1969_unchanged_*` | Small and 1,200-row complete snapshots still classify and still stay inside the 64-row database bound |

### Checkpoints

Lane: portable. Omit `--runner` and `--platform`. One build per slice, shared by the two rows of that slice. Counts: recovery class is 68 cases today; S1 adds 3 methods, so the green class is 71. Watchdog class is 53 cases today; S1 adds 1, so the green class is 54. S1 red rows execute 7 recovery cases and 1 watchdog case.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-probe-red/` | probe-red-recovery | `/*/Antiphon.Tests.Application/WorkingTranscriptRecoveryTests/(C1969_middle_delete_below_the_tail_does_not_block_recovery*)\|(C1969_middle_delete_below_the_tail_does_not_fail_the_fence*)\|(C1969_tail_without_activity_recovers_inside_the_row_bound*)\|(BoundedProbe_over_hold_session_uses_only_bounded_reads*)\|(BoundedProbe_short_page_does_not_certify_idle*)\|(BoundedProbe_activity_beyond_512_rows_is_unknown_without_a_full_read*)/*` | V-1, V-2, V-3, R-1, R-2 | 7 executed, 7 failed, 0 skipped | 7 | 10 |
| CP-2 | S1 | CP-1 | probe-red-watchdog | `/*/Antiphon.Tests.Application/StaleWorkingTranscriptWatchdogTests/BoundedProbe_second_unknown_waits_for_the_doubled_poll*` | V-4 | 1 executed, 1 failed, 0 skipped | 1 | 4 |
| CP-3 | S2 | `tests/Antiphon.Tests -> bin-probe-green/` | probe-green-recovery | `/*/Antiphon.Tests.Application/WorkingTranscriptRecoveryTests/*` | V-1, V-2, V-3, R-1, R-2, R-3, R-5 | 71 passed, 0 failed/skipped | 71 | 15 |
| CP-4 | S2 | CP-3 | probe-green-watchdog | `/*/Antiphon.Tests.Application/StaleWorkingTranscriptWatchdogTests/*` | V-4, R-4, existing T18–T35 | 54 passed, 0 failed/skipped | 54 | 10 |

```sh
scripts/antiphon checkpoints row --name CP-1 --project tests/Antiphon.Tests --output-path bin-probe-red/ --filter '/*/Antiphon.Tests.Application/WorkingTranscriptRecoveryTests/(C1969_middle_delete_below_the_tail_does_not_block_recovery*)|(C1969_middle_delete_below_the_tail_does_not_fail_the_fence*)|(C1969_tail_without_activity_recovers_inside_the_row_bound*)|(BoundedProbe_over_hold_session_uses_only_bounded_reads*)|(BoundedProbe_short_page_does_not_certify_idle*)|(BoundedProbe_activity_beyond_512_rows_is_unknown_without_a_full_read*)/*' --min-executed 7 --results-root .antiphon/probe-bound-checkpoints/red-recovery --expected-source-sha "$(git rev-parse HEAD)" --row-timeout 20m --slot-wait-minutes 5
```

CP-2 uses the same `--output-path bin-probe-red/` after CP-1 has built it, `--no-build`, filter `/*/Antiphon.Tests.Application/StaleWorkingTranscriptWatchdogTests/BoundedProbe_second_unknown_waits_for_the_doubled_poll*`, `--min-executed 1`, `--row-timeout 8m`. CP-3 and CP-4 use `bin-probe-green/`, `--row-timeout 30m` and `20m`, `--min-executed 71` and `54`.

### Code handoff

Start from the pushed S1 tip. Implement D-1 through D-6 in the three server files and the one invariants paragraph. Leave the AppHost alone. Run CP-3 and CP-4 on the S2 commit. The activation designation is **SERVER**.
