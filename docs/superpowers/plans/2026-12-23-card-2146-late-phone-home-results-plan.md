# CARD-2146 — Drain late phone-home results before decoding

**Goal.** When a v1 Result reaches the server after its waiter has gone, consume that message within the wire limit without materializing the body. The next reply must reach its own caller on the original connection. Keep the live receipt page limit and ordinary Transcript reads intact.

Base `ff9c8f554e4a4265945c2d2c735021de0a97debe` carries the [investigation and six loopback observations](../../investigations/2026-12-23-card-2146-late-phone-home-replies-are-decoded-after-the-waiter-is-gone-and-can-close-the-connection.md). The [verification design](#verification-design) binds these observations to the [single checkpoint](#checkpoints).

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

## Verification design

### Inspection

At Plan `87a45356e012a4ecaff44434c340b70455e07633` there is no changed test body yet. S1 adds only `PhoneHomeLateReplyTests`. The names below are its required methods. Code and Review must compare their bodies and first assertions with this design.

| Bodies read | Boundary and coverage |
|---|---|
| `AgentSessionRuntime.ReceiptReadiness.cs` observation, `PhoneHomeRunnerClient.GetReceiptTranscriptAsync` and `GetTranscriptAsync`, `PhoneHomeLiveConnection.RequestAsync` and `RequestReceiptTranscriptAsync` | Caller token and removal in V-1/3/4/6 and R-1. Receipt flag versus ordinary waiter in V-2/5 and R-3/4. Observe the raw RPC because the client maps both an oversized receipt and an in-flight close to the same page refusal. |
| `PhoneHomeFraming` read overloads, header, size checks, decode and write, `PhoneHomeFrame`, `TranscriptPage`, `PhoneHomeConnectionService.ReceiveLoopAsync` | Split prefix, discard and next frame in V-1/3/4 and R-1/2. Page and wire bounds in V-2/5/6 and R-3. Live decode in R-4. Only the server supplies policy. The peer exercises the three-argument read for requests. |
| `ReceiveLoopCoreAsync`, `IsReceiptResult`, `DisposeAsync`, endpoint receive/close handling, directory registration, accept, disconnect and snapshot | Current epoch and final removal for every reply. V-6 and R-4 distinguish the two fatal causes. R-2 reaches the epoch decision before the final dispatch check. |
| `PhoneHomeTestHost` start, registration, peer connect, epoch wait and disposal, `PhoneHomeScriptedPeer` silence, read, default reply and disposal, assembly hooks through `SharedStoreWarmup` | One database-free loopback host. Hold requests by signal because a default peer answers immediately. The fixture disables heartbeat expiry. |
| `PhoneHomeConnectionTests` old epoch, timeout, correlation, fragment limit, disconnect and receive fault, `PhoneHomeBackpressureTests.Bounds.cs` overflow, `StandingResumeReceiptReadinessTests.Pages.cs` legacy size and close | A valid stale reply can survive decoding. A local writer refusal never enters the server. The live receipt test observes the typed transcript decoder. None proves that framing skipped a late body. |

**Bounded drain review (D-1–D-4, G-1/3/4/6).** Trace the split prefix through one non-consuming decision using at most 512 actual bytes. On Drain the stream must be released by that decision, with at most the prefix plus one 64 KiB receive fragment buffered. Follow subsequent fragments to the wire check and end of message with no body writes, payload scan, decode or waiter lookup. Inspect reset, close, cancellation, exception and pool return paths. Live receipt growth stays amortized until the page boundary. Unrecognized prefixes and other kinds retain normal decoding. Keep the final epoch check and atomic removal on deliverable frames. A canary detects decoding but cannot detect buffering followed by discard. Record this inspection alongside CP-1.

### Delivery inventory

The only changed delivery is an in-memory RPC response. The server registers a waiter and sends a request through its send gate. A scripted runner writes to a real WebSocket through Kestrel, framing and the live receive loop to the original awaiting caller. Retain the runner ID, epoch, request GUID and operation with each outcome. There is no durable message ID, persistent queue, enqueue, replay or process-crash recovery here. Session input, busy/eligible queue scheduling and complete UserPrompt receipts are outside this read path. The peer substitutes for runner dispatch and the fake deadline for the caller budget. Neither replaces server delivery.

| Recipient state | Delivery or recovery evidence | Controls |
|---|---|---|
| Removed waiter or wrong epoch | No recipient for that frame. A cancelled task stays cancelled. The already waiting Health caller receives only its own marked result on the original connection. | PC-1, PC-3, PC-4, PC-7, PC-8 |
| Live receipt or ordinary read, with Health also waiting | The first caller receives its own Result or correlated 413 and Health receives its distinct reply. | PC-2, PC-5, PC-9 |
| Wire overflow or bad live JSON | The endpoint records the cause and disposal faults all outstanding written RPCs. No retry. | PC-6, PC-10 |

**Schedule for CP-1.** Serialize the exchanges on the shared S1 host with a fresh ticket for each. Keep the same boot and store. Use `SilentWhen` to signal and hold each observed request. Leave auto-reply enabled so the predicate runs. Capture request frames before cancellation or response. Use `{ sessionId, since, stream, page = 1 }` for receipts. Omit paging for ordinary Transcript. Observe one waiter. In V-1 advance only the caller's `FakeTimeProvider` by five seconds. In V-3/4/6 and R-1 cancel explicitly. Await caller cancellation and zero waiters **before** starting Health. In live cases retain the first waiter. Hold Health until observed with the live epoch and a different ID. After Health arrives require one pending waiter for cancelled pairs or two for live pairs. R-2 starts directly with Health and requires one waiter.

Send the first reply, then the real Health reply in socket order without waiting for the server to close. Attempt the Health reply even in the two closure cases if the socket permits. If a close races a send, collect both the send error and the actual RPC outcomes before asserting or disposing. Never credit a send, a log alone, a timeout, a peer abort or a reconnect. Bound and join outstanding work even on red.

- **Health OK** means the awaited frame is a Health Result with the captured GUID and epoch and a unique payload marker distinct from defaults and the stale frame. Require the same live object in `SnapshotLive`, open socket, no disconnect and zero pending waiters.
- **413** means a Transcript Error on the first request's ID and epoch with status 413 and code `phone_home_message_too_large`. Require matching ID, epoch and operation on successful first replies too.
- **Closed(reason)** means Health throws `PhoneHomeTransportException` with code `phone_home_connection_closed_in_flight` and the captured live object's `LastDisconnectReason` equals the stated reason. Require an empty live snapshot and zero waiters. R-4 also requires that code on Transcript. Use **JSON** for `receive_fault:JsonException` and **wire** for `phone_home_message_too_large`. Collect outcomes first. Compare Health before any other outcome in closure and late cases, and the first RPC before Health for V-2/5 and R-3. Include the actual code and reason in assertion failures.

### Proves it works now

Use CP-1 for all ten loopback tests. For the six Transcript cases below, reproduce the investigation wire shape. Send raw fragmented UTF-8 text, splitting inside the GUID and setting end-of-message only on the trailer. Use the v1 order `kind, epoch, requestId, operation, payload, statusCode`, numeric enums, a D-format GUID, no whitespace and `{"text":"..."}` with repeated ASCII content. The trailer is either numeric 200 or the JSON string `"decode canary"` in the nullable integer field. Both are syntactically valid JSON. Count 65,536 bytes per chunk. The [investigation](../../investigations/2026-12-23-card-2146-late-phone-home-replies-are-decoded-after-the-waiter-is-gone-and-can-close-the-connection.md) totals include 124 bytes of overhead for 200 or 136 for the canary at a one-digit epoch. Adjust for extra epoch digits.

| ID | Method on `PhoneHomeLateReplyTests` | First frame | Required outcome |
|---|---|---|---|
| V-1 | `Deadline_drains_large_result` | Expired receipt, 80 chunks and canary, 5,243,016 bytes | Caller remains cancelled and Health OK. S1 fails at Health with Closed(JSON). |
| V-2 | `Live_receipt_refuses_large_result` | Live receipt, same 80 chunks and canary | 413 before decode and Health OK. |
| V-3 | `Valid_late_result_keeps_connection` | Cancelled receipt, 80 chunks and 200, 5,243,004 bytes | Caller remains cancelled and Health OK. This passes even with the old decode then drop. |
| V-4 | `Short_late_result_skips_decode` | Cancelled receipt, one chunk and canary, 65,672 bytes | Health OK. S1 fails at Health with Closed(JSON) below the page cap. |
| V-5 | `Ordinary_transcript_keeps_body` | Live ordinary Transcript, same valid body as V-3 | Result containing all 5,242,880 expected text characters and Health OK. |
| V-6 | `Late_result_obeys_wire_limit` | Cancelled receipt, 256 chunks and 200, 16,777,340 bytes planned | Closed(wire) on the server. The envelope pushes this message over 16 MiB. Bypass only the peer writer's size check. |

### Guards the regression

| ID | Method on `PhoneHomeLateReplyTests` | Boundary | Required outcome |
|---|---|---|---|
| R-1 | `Compact_late_list_skips_decode` | Cancelled List, empty array payload and canary, under 512 bytes total | Health OK. S1 fails at Health with Closed(JSON). No Transcript header or object is available. |
| R-2 | `Stale_result_cannot_take_health` | Compact Health Result with the pending Health ID, epoch minus one, stale marker and canary, followed by the current reply | Only the current marker reaches Health, with Health OK. S1 fails at Health with Closed(JSON) before final epoch rejection. |
| R-3 | `Receipt_measures_payload_bytes` | Live receipts with 200, first 4,194,304 payload bytes then 4,194,305. Use 4,194,293 and 4,194,294 ASCII text bytes plus 11 bytes of object syntax. Both envelopes place the frame above 4 MiB and within the 512-byte allowance. | Full correlated Result at equality, then 413 at +1. Require Health OK in each exchange. One test result. |
| R-4 | `Live_decode_fault_remains_visible` | Same short canary as V-4 with an ordinary Transcript waiter still present | Closed(JSON) for Health and in-flight failure for Transcript. |

### Guard inventory

| Guard | Plan decision and protected invariant | Positive control |
|---|---|---|
| G-1 | D-1/D-3. A current-epoch miss enters bounded drain before decode. | PC-1 |
| G-2 | D-1/D-3. A live receipt over the fast threshold gets a correlated 413. | PC-2 |
| G-3 | D-3. Finish exactly the drained message and resume with fresh state. | PC-3 |
| G-4 | D-2. Admit a split prefix at 512 bytes even below the page limit. | PC-4 |
| G-5 | D-1. A live ordinary Transcript retains its full body up to the wire limit. | PC-5 |
| G-6 | D-3. Count every fragment against the wire limit throughout discard. | PC-6 |
| G-7 | D-2. Inspect a short final prefix using coordinates alone. | PC-7 |
| G-8 | D-1. A stale epoch takes precedence over an otherwise live ID. | PC-8 |
| G-9 | D-3. Borderline receipts allow equality and measure only payload JSON. | PC-9 |
| G-10 | D-2/D-3. A live decode fault still terminates the connection. | PC-10 |

Guards=10, mapped=10, missing=0, duplicate PC maps=0. D-4 preserves the existing runner entry point and introduces no runner policy.

### Positive controls

**Unbound recipes, binding required after Code.** One variant A per PC, one non-parameterized case per filter. All ten are `higher-tier-required` for `binding-missing`. After confirmed land, the binder resolves the exact production edits, file and blob identities, unique contexts, hashes, assertion sites, commands and evidence paths against the landed SHA under the [mechanical PC contract](../../mechanical-pc-contract.md). Recheck reachability against the S1 bodies and S2 branches before classifying eligibility. Change only the named behavior, never the peer, timers or assertions.

| PC | Compiling defect for variant A and why the case reaches it | Detecting filter | First red assertion, expected → observed |
|---|---|---|---|
| PC-1 | In the connection callback return Decode on a same-epoch dictionary miss. V-1 has removed only the receipt ID. No live receipt can intercept the oversized canary. | `/*/*/PhoneHomeLateReplyTests/Deadline_drains_large_result` | Health Result → Closed(JSON). |
| PC-2 | Return Decode for a live receipt. V-2 holds both waiters and exceeds page plus allowance but stays under the wire limit. The trailer now reaches decode. | `/*/*/PhoneHomeLateReplyTests/Live_receipt_refuses_large_result` | First RPC 413 → in-flight close with JSON reason. Health also closes. |
| PC-3 | In framing return null at drained message end. V-3 uses a valid cancelled reply, so only the false close prevents reading the waiting Health reply. | `/*/*/PhoneHomeLateReplyTests/Valid_late_result_keeps_connection` | Health Result → Closed(close_received). |
| PC-4 | Gate the whole prefix decision on received bytes exceeding the page limit, including at message end. V-4 crosses 512 but never 4 MiB. | `/*/*/PhoneHomeLateReplyTests/Short_late_result_skips_decode` | Health Result → Closed(JSON). |
| PC-5 | Route an ordinary live Transcript waiter to Receipt. V-5 has an object payload over the fast threshold, valid status and no cancellation. | `/*/*/PhoneHomeLateReplyTests/Ordinary_transcript_keeps_body` | First RPC Result → Error 413. |
| PC-6 | Bypass CanAccept on every fragment after Drain is chosen. Keep counting and reset at message end. V-6 crosses the cap well after admission. Finish the trailer and send Health on the still-open mutant socket. | `/*/*/PhoneHomeLateReplyTests/Late_result_obeys_wire_limit` | Health Closed(wire) → marked Result. |
| PC-7 | Remove the end-of-message alternative to reaching 512 bytes. The complete R-1 array reply stays short, so the canary reaches decode. | `/*/*/PhoneHomeLateReplyTests/Compact_late_list_skips_decode` | Health Result → Closed(JSON). |
| PC-8 | Omit only the admission epoch comparison. R-2 reuses the actual live ID, so lookup selects Decode. The JSON fault precedes the retained dispatch epoch check. | `/*/*/PhoneHomeLateReplyTests/Stale_result_cannot_take_health` | Health Result → Closed(JSON). |
| PC-9 | Make ReceiptPayloadExceedsLimit return false after skipping the object. R-3 stays inside the envelope allowance, so fast refusal cannot mask it. | `/*/*/PhoneHomeLateReplyTests/Receipt_measures_payload_bytes` | First exchange stays green. Second receipt 413 → Result at +1. |
| PC-10 | In Decode catch JsonException and return a 413 Error with the original epoch, ID and operation read via JsonDocument from the same bytes. R-4 has valid JSON, invalid typed status and a live ordinary waiter. Send the real Health reply. | `/*/*/PhoneHomeLateReplyTests/Live_decode_fault_remains_visible` | Health Closed(JSON) → marked Result. Transcript receives 413. |

Code runs ordinary V/R. Review judges those results and the pending designs. Separately commissioned post-land SourceLanding Mutation runs all ten, one at a time, using the CP-1 project and only the method shown, Min 1. With the bound checkpoint driver, force each build and await each phase. Baseline green, apply defect, named red, restore exact bytes even on failure, restored green. Require one execution, zero skips each time, exit 0 with one pass for each green and exit 1 with only the named assertion failure for red. Build, selection, fixture, watchdog and unrelated failures are invalid. Keep distinct baseline, mutant and restored TRX, logs, verified loaded output identities and restoration evidence in the external evidence root. Never commit from the snapshot.

### Out of scope

- Cancellation **after** live header admission can still race decode. Final removal prevents delivery to a gone waiter. These schedules establish absence before the first byte. No polling, tombstone or new timing guarantee.
- No new runner policy, reordered-prefix discard, DTO parsing guarantee, real five-second observation, heartbeat test or allocator benchmark. See D-4 and Known issues. Repeated checks for outside writes to owned paths add complexity under CARD-2590.

### Existing tests affected

The [CARD-1782 lookup](../../testing-and-build.md#impacted-classes-card-1782) on the three proposed paths selected `C1729LayeringGuardTests` and `TestFixtureCleanupGuardTests`, with derived readers including `PhoneHomeConnectionTests`, `PhoneHomeReadAdmissionTests`, `PhoneHomeConnectionServiceTests`, `PhoneHomeServerHeartbeatDeadlineTests` and `PhoneHomeBackpressureTests`. No Windows-only filters. Reconcile the actual range at Code. No migrations, public DTOs/routes, operation labels, remote scripts or statement budgets change. Leave those wider consumers and `StandingResumeReceiptReadinessTests.Pages.cs:227–291` (live oversize and peer abort) to rc. Only the new class runs here.

### Cost

| Work | Build and test allowance | Floor in minutes |
|---|---|---:|
| Code ordinary V/R, CP-1 exact class | One 11-minute row per committed SHA | 11 per pass, 22 for S1 and S2 |
| Mutation, each exact method filter above | 3 forced build and driver phases at 11 min plus 1 min to edit and restore | 34 per PC, 340 total |
| Combined | Ordinary plus all ten independent cycles | 351, or 362 including S1 red |

These are sums of separate allowances, excluding authoring, binding, discovery of additional controls, launcher bootstrap, queue waits, reruns and reporting. At the phase estimates above, CP-1 costs 44 + 20 + 5 + (8 × 3 + 3 × 5) + 5 = 113 s plus remainder. Grouping ten methods saves nine build, discovery and host cycles per SHA, about 9 × 74 s = 11.1 min versus separate runs. For Mutation, using those same provisional costs, each phase is about 77 s, 79 s for V-6 and 84 s for R-3, before any forced-build premium. No savings claimed across mutants sharing the receive path. Each phase is its own run. A forecast or observed run, selection or batch over 30 min triggers Debug.

**Timeout calculation.** The default total would be max(30, 2 × 11 + 10) = 32 min. The single row already budgets twice the larger measured pair p95, ceil(2 × 304.23 / 60) = 11 min. Applying the default again would double that allowance and add 10 min. The four same-project samples alone would give 4 min. The 212 s probe is one observation. Use the pooled 23-run proxy provisionally for CARD-2146/1404. The explicit 6 min build/driver override replaces the importer's 33 min row default. The 12 min wall allows 1 min beyond the execution budget for admission. Report actual slot wait separately even if it consumes more of the wall budget.

**[R10 and R11](../../test-performance-standards.md#r10-cheap-seams)** apply to every method, including both R-3 exchanges.

| Questions | Estimate and decision |
|---|---|
| 1–3, 6 | Setup, product and teardown start 0 / 0 / 0 children on Linux and Windows, including launchers, so Windows start premium is 0 × 0.6 s. Build and driver are per pass. Use direct requests and generated bytes on one in-process host, no setup replay, database, CLI contract or command assertions. The actual socket and endpoint supply fragment and close behavior. |
| 4–5 | Compact messages suffice for R-1/2. Retain one chunk for the short comparison, 80 for the investigation comparison, 256 to cross the wire limit and exact sizes for R-3. Use the S1 fake caller clock and peer signals. Neither the 60 s RPC timer nor elapsed speed determines a pass. |
| 7–8 | Reuse each captured frame, one chunk and one prefix decision. A final removal serves delivery because a waiter may disappear. Count bytes once, avoid repeated concatenation, rescans and exact capacity growth per fragment. Doubling input should double transfer work. |
| 9–10 | Methods share one runner slot and directory, so parallel connects would supersede one another. Serialize them. Each exchange owns its peer, epoch, IDs, tokens and tasks. No child-process limiter needed. |
| 11–12 | No forced cold Code builds. Schedule one native build per SHA, potentially cold on first use. All ten results share it. There are no other Unit shards. CP-1 covers both server caller paths and the next Health. No missing seam or budget. Exact-class, forced-build and Windows timings remain provisional under the collection plan above. |

### Checkpoints

Closed list for Code. **Any lane**, no runner or platform pin. Both defaults and catalogue were checked via `GET /api/runner-defaults` and `GET /api/session-runners`. Eligible Linux and Windows lanes support this loopback fixture. The proposed class name has no existing match or suffix collision. Use one isolated checkpoint build and one exact class filter per pass, with native warm outputs. The table is the green target. Run once at committed S1 and repeat the same row at committed S2. Require a fresh `.antiphon/checkpoints/<run-id>/rows/CP-1/run.trx` per pass with all ten methods exactly once. S1 expects exit 1, six passes and only V-1, V-4, R-1 and R-2 red at Health with Closed(JSON). S2 expects exit 0 and ten passes. No skips or retries. Min sets `--min-executed 10`. R-3 contributes one result.

totalTimeoutMinutes: 11
totalTimeoutOverrideReason: CARD-2146 single row already rounds twice the 304.23 s paired p95 (n=23) up to 11 min. The default 32 min counts that margin twice. Admission is separate.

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
