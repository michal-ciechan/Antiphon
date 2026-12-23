# CARD-2146 — Drain late phone-home results before decoding

**Goal.** When a v1 Result reaches the server after its waiter has gone, consume that message within the wire limit without materializing the body. The next reply must reach its own caller on the original connection. Keep the live receipt page limit and ordinary Transcript reads intact.

Base `ff9c8f554e4a4265945c2d2c735021de0a97debe` carries the [investigation and six loopback observations](../../investigations/2026-12-23-card-2146-late-phone-home-replies-are-decoded-after-the-waiter-is-gone-and-can-close-the-connection.md). TestDesign follows separately. Append the formal verification design here, refining the controls, budget and single checkpoint table in place.

## Ground truth

| Card assumption | Code at the base | Consequence |
|---|---|---|
| The receipt times out in five seconds. | `server/Application/Services/AgentSessionRuntime.ReceiptReadiness.cs:54–60,105–107,201–203` bounds the whole observation. `PhoneHomeRunnerClient.cs:517–527` sends `page = 1`. `PhoneHomeLiveConnection.cs:414–440,463–466,504–530` gives ordinary Transcript 60 s, flags a receipt waiter, and removes the ID on cancellation or timeout. | Exercise caller cancellation after the peer sees the ID. Leave both clocks and request cleanup alone. |
| The page cap should stop the late reply. | In `src/Antiphon.SessionRunner.Contracts/PhoneHomeFraming.cs:31–111` the server predicate runs only above 4 MiB and only for a recognized Transcript Result. `IsReceiptResult` at `PhoneHomeLiveConnection.cs:1016–1017` returns false for both an absent waiter and a live ordinary one. | A larger size check misses V-4. Treating false as permission to discard loses V-5. |
| The server already ignores expired results. | `ReceiveLoopCoreAsync` at lines 634–684 ignores an unmatched ID **after** `Decode`. A string in the nullable integer `statusCode` field of `PhoneHomeContracts.cs:767–777` faults first. `server/Api/Endpoints/SessionRunnerEndpoints.cs:522–573` disconnects and disposes. `PhoneHomeLiveConnection.cs:857–874` fails pending Health. | V-1 and V-4 demonstrate decoding. The valid 5 MiB V-3 alone would pass on the defective code. |
| One limit applies to a large transcript. | `SessionRunnerContracts.cs:452–457` caps receipt payload JSON at 4 MiB. Framing allows 512 bytes for the envelope and measures borderline payloads. `PhoneHomeContracts.cs:17,721–735` defaults the configurable wire cap to 16 MiB. `CanAccept` counts every fragment. | V-2 is a correlated 413. V-6 remains a connection failure, including during discard. |

Server filenames without a directory above are under `server/Infrastructure/Agents/SessionRunner/`. Contract filenames are under `src/Antiphon.SessionRunner.Contracts/`.

## Decisions

**D-1. Let the connection choose what to do with a Result.** Replace the four-argument reader's Boolean predicate with a small three-way callback on epoch and request ID, e.g. `Func<long, Guid, PhoneHomeResultDisposition>`. Keep cancellation last. Bind the delegate once outside the server receive loop. The connection owns the dictionary and remains the only code that knows about waiters.

| Canonical Result header | Decision | Reason |
|---|---|---|
| Wrong connection epoch, or no entry for this ID | Drain | Neither can be delivered here. A pending Health with another ID is irrelevant. |
| Current ID with `ReceiptTranscript` | Receipt | Apply the existing limit only to the recognized Transcript object payload. |
| Other current ID | Decode | An ordinary Transcript may legitimately exceed a receipt page. |

Use one non-consuming `TryGetValue` at admission. Preserve the existing epoch check and atomic `TryRemove` for final delivery of decoded replies and receipt errors. Consuming a waiter at the header could strand its caller on close or decode failure. Reject a second pending-ID store, expiry timers, waiter lookups per fragment and changes to the five-second budget.

**D-2. Inspect one bounded prefix, including short messages.** Generalize `ReceiptResultHeader` in the existing framing loop. With a server callback, inspect once when 512 bytes have accumulated or at end of message, whichever comes first. Use only actual bytes, capped at 512, with the existing non-final `Utf8JsonReader`. Assemble a split prefix across receives. Recognize the v1 ordered numeric Result kind, epoch and GUID request ID before reading the body. Use the coordinates even for operations with array or scalar payloads. Only a receipt candidate needs the remaining existing Transcript operation, object start and payload offset checks. Keep ordinary decoding for other kinds, including Error, and for unrecognized prefixes. A prefix parse failure must grant no discard authority. Preserve normal decode faults for live frames.

**D-3. Drain through the real end of this message.** Keep one receive path, pooled scratch buffer, close handling, connection token and cumulative `CanAccept` before accepting each fragment. On Drain, release the prefix stream, retain no further bytes and skip both payload measurement and `Decode`. At end of message start a fresh read with counters and disposition reset. Reserve null for socket close. Do not synthesize an error, complete any waiter, skip the following frame or swallow a transport exception. The scratch fragment can contain body bytes. Keep storage independent of the expired body's length, with at most the buffered prefix plus one existing 64 KiB fragment before discard. No whole-message allocation followed by a JSON catch.

For a live receipt retain the existing fast refusal above `TranscriptPage.MaxBytes + 512`, drain to end under the wire cap and return the same correlated Error. Run `ReceiptPayloadExceedsLimit` only in the existing borderline range above the page size. A smaller live frame follows normal decode. Avoid setting exact stream capacity on every fragment from byte zero now that receipt identification occurs earlier. Preserve ordinary stream growth up to the page boundary to avoid quadratic copying.

**D-4. Keep server policy out of the runner.** A repository search for `PhoneHomeFraming.ReadFrameAsync`, `IsReceiptResult` and `isReceiptResult` in C# found only `PhoneHomeLiveConnection` supplying the predicate. Migrate that caller and delete the old predicate in the same slice. Keep the three-argument overload and its null-policy behavior for `PhoneHomeConnectionService.cs:371` and test peers. Without the callback the server would have to duplicate framing or receive a materialized payload to make this decision. No wire field, version, serializer setting, caller API on the runner, project reference or endpoint change.

## Implementation slices

### S1 — Commit the failing witness

Add only `tests/Antiphon.Server.PhoneHome.Tests/Application/PhoneHomeLateReplyTests.cs` in `Antiphon.Tests.Application`, category Unit. Both Server and Tests.Support already grant this assembly internal access. Use the existing APIs so this commit builds without S2. Commit and push before running CP-1. Expect the two recorded canaries and the two compact unmatched controls below to fail at Health (V-1, V-4, R-1 and R-2, with six green controls). Retain the actual red outcomes.

- Share one in-process `PhoneHomeTestHost.StartAsync` without a database across the class. Serialize methods sharing its runner identity. Use a fresh `ConnectPeerAsync` ticket, epoch, peer and live connection per scenario. The fixture waits for the new epoch. Dispose the peer after its requests finish and join host disposal at class end. See `tests/Antiphon.Tests.Support/TestHelpers/PhoneHomeTestHost.cs:60–106,231–266,489–539,550–582,674–685`.
- For paired exchanges, hold both requests with the peer's `SilentWhen` and signal their captured frames. Use `RequestReceiptTranscriptAsync` with the actual page shape or ordinary `RequestAsync`. After observing Transcript, advance a caller-owned five-second `CancellationTokenSource` on a `FakeTimeProvider` for V-1. Cancel explicitly for V-3/4/6. Await the cancellation and assert `PendingWaiters == 0` before issuing Health. The fake models the caller token at the transport boundary. The production observation still uses `CancelAfter`.
- Start Health on that same live object and wait for the peer to see it **before** releasing the first reply. Assert distinct IDs, original epoch and one pending waiter after cancellation, two for a live first request. Serialize writes on the peer. Send raw fragmented text with the original coordinates, a split header, repeated 64 KiB ASCII chunks and a final trailer. The ordinary writer would reject V-6 locally. Use valid JSON with `"statusCode":"decode canary"` or numeric 200. Count UTF-8 bytes including the envelope.
- Answer the captured Health with a distinctive payload after the last fragment. Assert Result, ID, epoch, payload, reference equality with the directory's live snapshot and zero pending waiters. Never reconnect or retry. On expected or baseline disconnect, capture the outstanding RPC outcome and recorded disconnect reason even if the peer's last write fails. A sender error or watchdog expiry proves nothing. Observe and clean up all tasks on failure.

### S2 — Change the reader and its sole policy caller

Edit `src/Antiphon.SessionRunner.Contracts/PhoneHomeFraming.cs` and `server/Infrastructure/Agents/SessionRunner/PhoneHomeLiveConnection.cs` together per D-1 through D-4. Leave request creation, waiter removal, endpoint, receipt client and runner unchanged. Check the old predicate has no callers and inspect the discard branch for bounded storage and pooled-buffer release on all exits. Commit and push, then rerun CP-1 on this SHA. Require all named outcomes. Preserve the red receipt separately.

## Required outcomes and positive controls

Each row names one non-parameterized method on `PhoneHomeLateReplyTests`. V-1 through V-6 use the investigation inputs. Byte totals below are the observed sizes at the probe's epoch. Preserve the body and threshold relationship if the epoch width changes. **Health OK** always includes the identity and payload checks in S1. All closures below must fail Health with `phone_home_connection_closed_in_flight` and the stated reason.

| ID and method | Input | Decisive outcome after S2 |
|---|---|---|
| V-1 `Deadline_drains_large_result` | Expired receipt, 80 chunks and canary, 5,243,016 bytes | Caller stays cancelled, Health OK. Base closes with `receive_fault:JsonException`. |
| V-2 `Live_receipt_refuses_large_result` | Live receipt, same canary | Original ID and epoch, Error 413 `phone_home_message_too_large`, Health OK. |
| V-3 `Valid_late_result_keeps_connection` | Cancelled receipt, 5,243,004 valid bytes | No resurrection or misdelivery, Health OK. |
| V-4 `Short_late_result_skips_decode` | Cancelled receipt, one chunk and canary, 65,672 bytes | Health OK. Base closes with the same JSON fault as V-1. |
| V-5 `Ordinary_transcript_keeps_body` | Live ordinary Transcript, 5,243,004 valid bytes | Correlated Result with all 5,242,880 expected text characters, Health OK. |
| V-6 `Late_result_obeys_wire_limit` | Cancelled receipt, 256 chunks and valid trailer, 16,777,340 bytes | Closure with `phone_home_message_too_large` from the server. |
| R-1 `Compact_late_list_skips_decode` | Cancelled List, array payload and canary, entire message under 512 bytes | Health OK even when the prefix ends at message end. |
| R-2 `Stale_result_cannot_take_health` | With Health pending, send a compact Result with its ID, different epoch and canary, then the real reply. Health is the sole request | Only the current reply reaches Health. Base closes on the stale canary. |
| R-3 `Receipt_measures_payload_bytes` | Two live receipt exchanges with valid object JSON of exactly 4 MiB and one byte over, each frame within the 512-byte allowance | Result at equality, correlated 413 at +1, Health OK for both. One method result. |
| R-4 `Live_decode_fault_remains_visible` | Current live ordinary Transcript with the short canary | Closure with `receive_fault:JsonException`. No false success from blanket error suppression. |

### Guard and control pairs

Use the exact method named by each row with `/*/*/PhoneHomeLateReplyTests/<method>`. Each change below is independent. TestDesign should pin the first failing assertion and reachability. These are unbound recipes. Bind literal edits to the implemented source before separately commissioned post-land Mutation. Each cycle needs one passing baseline, one named assertion failure, restoration and one passing rerun on forced builds with fresh evidence. A timeout, build failure, fixture error or missing result is invalid. Code and Review run no mutants.

| Guard | Control on the production path | Expected red |
|---|---|---|
| G-1 Missing waiter bypasses decoding | PC-1 Return Decode on the same-epoch dictionary miss. | V-1 Health closes with the JSON fault. |
| G-2 Live receipt retains its page cap | PC-2 Route a live receipt as ordinary. | V-2 sees transport loss instead of the correlated 413. |
| G-3 Discard resumes reading the next message | PC-3 Return null at the end of a drained message. | V-3 Health closes with `close_received`. |
| G-4 Admission applies below the page limit | PC-4 Restore the 4 MiB threshold for starting header inspection. | V-4 Health closes with the JSON fault. |
| G-5 A live ordinary Transcript stays unrestricted by the page cap | PC-5 Classify a live ordinary waiter as Receipt. | V-5 receives Error 413 instead of the full Result. |
| G-6 Every drained fragment counts toward the wire cap | PC-6 Bypass `CanAccept` only while draining an expired result. | V-6 receives the queued Health Result instead of a typed closure. Send that reply if the socket permits. |
| G-7 A short final prefix suffices | PC-7 Inspect only after reaching 512 bytes. | R-1 Health closes on the compact canary. |
| G-8 Epoch precedes live ID lookup | PC-8 Ignore epoch in admission and look up the reused live ID. | R-2 decodes the stale canary before dispatch can reject its epoch. Health closes. |
| G-9 The borderline decision measures payload JSON | PC-9 Omit the final payload-size check while keeping the fast refusal. | R-3 returns Result for +1. |
| G-10 A faulty live response still faults the connection | PC-10 Convert a live decode JsonException to a correlated 413. | R-4 Health succeeds instead of closing with the JSON reason. |

### Existing tests affected

The [CARD-1782 lookup](../../testing-and-build.md#impacted-classes-card-1782) on the three proposed paths selected `C1729LayeringGuardTests` and `TestFixtureCleanupGuardTests`, with derived readers including `PhoneHomeConnectionTests`, `PhoneHomeReadAdmissionTests`, `PhoneHomeConnectionServiceTests`, `PhoneHomeServerHeartbeatDeadlineTests` and `PhoneHomeBackpressureTests`. No Windows-only filters. Reconcile the actual range at Code. No migrations, public DTOs/routes, operation labels, remote scripts or statement budgets change. Leave those wider consumers and `StandingResumeReceiptReadinessTests.Pages.cs:227–291` (live oversize and peer abort) to rc. Only the new class runs here.

## Known issues

- Admission is the point at which the bounded header becomes available. Cancellation after a live classification can still race body decoding. The existing final removal prevents delivery to a gone waiter. The investigation did not measure that window. Do not add per-fragment polling, locking or tombstones. Noncanonical field order outside the recognized v1 prefix retains normal decoding and its failure behavior.
- The canary proves whether the frame decoder was reached. Check memory retention by inspecting the stream writes and lifetime. A valid late body and healthy socket alone cannot distinguish a buffered discard. The wire limit bounds bytes, not peer latency. Existing heartbeat and shutdown owners remain responsible for liveness.
- No owned-path validation changes. Outside replacement of task or evidence paths after admission is unsupported under [sole ownership](../../project-context.md#threat-model-operator-decision-2026-11-29) and can invalidate evidence. Repeating path checks or hashes would add unnecessary complexity.

## Performance budget

Apply [performance standards](../../testing-and-build.md#performance-standards). One server-phonehome / Unit batch per committed version. The test project references SessionRunner, Tests.Support and Tests.Support.Web. The support graph brings in Server. Server and SessionRunner both consume Contracts. Preserve this graph. Broader downstream server, runner and transport coverage stays in rc.

**Evidence.** The investigation measured one Linux probe at `29d5afd4cded88d830438c16666adbc2b19ea742`, 212 s including build and a real 5.004 s cancellation. Load and phase split unknown. For cost, I sampled retained checkpoint reports dated 14–23 December UTC on Debian 12, 24 logical CPUs. Take the first qualifying row per run and project, green report, head mode, analyzers off, clean verified build and row, both leases granted, 1–20 passes, no failures, skips or reruns. Pair means summed build and driver `executedSeconds`. Rank their summed waits separately. Times are seconds, nearest rank.

| Sample | n and load | Median pair | Build / driver / pair / wait p95 | Pair p95 run, row and source |
|---|---|---:|---|---|
| Same project, provisional | 4 at 15.04–33.28 | 80.49 | 22.75 / 96.59 / 115.51 / 0 | 20261222-084547-4854 CP-4 `d94e511654a3dd8aa2ae28efffa8b1207f262032` |
| Server projects sharing Tests.Support.Web, including PhoneHome, ReviewWeb, AgentTui, Routing and Channels | 23 at 4.52–33.28 | 115.51 | 180.05 / 101.67 / 304.23 / 15 | 20261222-165117-e323 CP-1 `5c91912e2fdae5f9e25dd29a4c2de797020fe058` |

- Expect about 2 min execution per row, batch and run, 4 min across red and green. Plan for one build per SHA, about 44 s typical, discovery and driver overhead 20 s, shared host start/readiness 5 s, scenario bodies up to 39 s combined and shutdown 5 s. Keep unmeasured remainder explicit. One in-process Kestrel host per pass with independent loopback connections. No container, migration, seed, snapshot, clone, PostgreSQL or production runner. The selected tests stay off the shared store path in `TestDbFixture.InitializeAsync`.
- Allow 3 s per ordinary scenario, 5 s each for V-6 and each R-3 exchange. Within that allow 1 s registration/connect, under 0.5 s preparation, 1–3 s send/receive and assertions, and 0.5 s cleanup. Reuse the chunk, stream bytes once and serialize access to the shared host. Zero child starts per method in setup, product and teardown on Linux and Windows, including launchers. No limiter change. Advance fake time only after the request signal. Never sleep through a product deadline.
- Provisional under CARD-2146/1404, bound asynchronous operations by the remaining scenario watchdog, 6 s normally, 10 s for V-6 or each R-3 exchange, around twice the phase estimates. Budget 10 s each for shared startup and shutdown. Use cancellable I/O, dispose and join on failure. Keep fixture readiness and peer waits bounded. Record individual registration, connect, request, cancellation, fragment send, Health and cleanup durations using elapsed times in test output. Group fragment totals and report the slowest send. No new production timer or timing operation label.
- The exact class, Windows and forced rebuilds have no measured p95 yet. Use the larger pooled proxy until comparable runs accrue. Allow 6 min per scheduled build or driver (about twice the slower phase p95), 11 min total execution (ceil of twice 304.23 s), plus 1 min admission margin (twice 15 s rounded up) under a 12 min wall per run. Slot expiry exit 4 means unrun. Send any forecast or observed selection, batch or run over 30 minutes to Debug with SHA, filter, host/load and timing evidence.
- Keep SHA, OS/load, slot waits, exact membership, phase breakdown and per-method durations with the unedited CHECKPOINT lines and ignored `.antiphon/checkpoints/<run-id>/` report, logs and fresh `rows/CP-1/run.trx`. Retain [phase timings](../../testing-and-build.md#opt-in-per-test-phase-timing-card-1514) when available. Mark unknown splits. Collect the two passes and up to 20 comparable ordinary successes per platform over 14 days, excluding reds from p95. Recalibrate to about twice observed p95. No timing-only runs.

### Cost

**Ordinary floor 11 min** per CP-1 pass, **22 min** including the required S1 red and S2 green. One exact class saves nine repeated build and discovery cycles per version. **Mutation floor 340 min** across ten separate method filters above, each 3 × 11 min for baseline, defect and restored build plus driver, and 1 min for edit and restore. **Combined floors 351 min**, or **362 min including Code red**. These are sums of independent allowances. No aggregate run is proposed. Exclude authoring, binding, bootstrap, queue waits, reruns and reporting.

### Checkpoints

Closed list for Code. **Any lane**, no runner or platform pin. Both defaults and catalogue were checked via `GET /api/runner-defaults` and `GET /api/session-runners`. Eligible Linux and Windows lanes support this loopback fixture. The proposed class name has no existing match or suffix collision. Use one isolated checkpoint build and one exact class filter per pass, with native warm outputs. The table is the green target. Run once at committed S1 and repeat the same row at committed S2. Check all ten named methods in each fresh TRX, including the first expected failures. Internal exchanges do not add results.

totalTimeoutMinutes: 11
totalTimeoutOverrideReason: CARD-2146 single row at twice the 304.23 s paired proxy p95 rounded up, with admission separate.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Server.PhoneHome.Tests -> bin-c2146-late/` | late-results | `/*/Antiphon.Tests.Application/PhoneHomeLateReplyTests/*` | V-1, V-2, V-3, V-4, V-5, V-6, R-1, R-2, R-3, R-4 | 10 executed, 0 failed, 0 skipped | 10 | 11 |

```sh
plan=docs/superpowers/plans/2026-12-23-card-2146-late-phone-home-results-plan.md
scripts/antiphon checkpoints run --plan "$plan" --rows CP-1 \
  --expected-source-sha "$(git rev-parse HEAD)" --row-timeout 6m \
  --total-timeout 11m --total-timeout-override-reason "CARD-2146 twice paired proxy p95" \
  --hard-wall-timeout 12m
```

Wait on the same run through any exit 75. Each row acquires its own slot. Preserve original counts, failures and build provenance. Code and Review run `scripts/antiphon evidence-diff --base <task-base>`. Before reporting, fetch with `git fetch origin master` and require a clean `git merge-tree --write-tree origin/master HEAD`. Report the tree and pushed commit separately.

## Activation

This plan and a master-only land require no restart. **Restart the server when the changed rc activates. No runner rollout.** Only the server supplies the new admission policy. Keep v1 wire compatibility and the runner's three-argument reader. Follow [standing rules 7 and 9](../../orchestration-loop.md#standing-operating-rules) for activation and a reviewed rc port if the affected code is on that line.
