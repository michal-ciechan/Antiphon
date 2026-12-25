# CARD-2133 Family A channel input by spill reference

Design base `5c31cdc23b0bd4b34f1da8ac0d6dee67ae5c3fc6`, Family A subject
`de62cb52-7fda-4e3c-9fa6-bc1eb3f88a97`. Keep that candidate off the landing path.
This design covers Channel ingress into a Claude Code TUI seat, including the other writers into
that seat. The operator decides whether to replace Family A with this design and where to canary
it. TestDesign follows the decision.

## Ground truth

| Card or dispatch assumption | Behavior at the design base |
| --- | --- |
| Ordinary bursts can be delivered inline. | CARD-2133 measured Claude Code 2.1.327 collapsing a bracketed paste above 800 UTF-16 units or above `clamp(rows-10,0,2)` newline boundaries. Two one-line inbounds produce a five-line frame. The guard leaves the opaque draft unsubmitted. The submitted sample was 2/118 above the limit, including its only batch. Held traffic is missing from that denominator. |
| The current spill path is immutable and safe for a reference. | `TypedBodySpill` and `RunnerWorkspaceService` use `.antiphon/inbox/<queue-id:D>.md`. Both can overwrite. Local spill failure can return the inline body. `RemoteSpillCourier` supplies persisted bytes to the phone-home input dispatcher with a caller-supplied cwd. Containment checks reject escaping links. CARD-0647/CARD-1056 retain row bytes to receipt. |
| The runner already makes submit atomic. | [SessionRunnerRuntime](../../../src/Antiphon.SessionRunner/SessionRunnerRuntime.cs) shares a per-session launch gate for raw/conditional Input and replacement. It fences a single write against the current screen and input revision. Body and Enter are separate calls. The server queue lock cannot order physical input or replace the runner's gate. Herdr and Claude remote-control can have independent input ingress. |
| A rendered draft proves ownership. | Round 5 found Enter-only and confirmation-loop retries without `RequireOwnedComposer`. A same-text human draft can satisfy them. `AgentSessionService` can publish Running before sending the card-work/boot prompt or `/rename` through the old dialog-only adapter. |
| Existing Channel receipts are whole-input evidence. | ChannelPromptCorrelation (parked on branch feat/card-task-242908a8 at 5c31cdc2, see CARD-2136) strips whitespace in the frame digest and permits legacy containment. Live receipt, restart, reply routing and retention share the matcher. `TranscriptEntry` carries sequence, UUID and timestamps. Sequence alone does not bind the native source or accepted generation. The runner already has a native tailer binding/revision and owns the transcript stream. |
| Retry is wall-clock independent end to end. | `ChannelRetryNow` uses elapsed time in process and clamps persisted pre-write holds after restart. Round 5 shared this query with the production wake worker. Receipt eligibility still compares native UTC to the accepted generation and the active confirmation loop uses UTC while holding the queue lock. |
| Held work has a durable operator workflow. | A committed Sent/null-verdict Channel row gives immediate Unconfirmed delivery Attention. Audited abandonment takes the queue lock and sends zero bytes. The inbound journal owns native IDs before broker acknowledgement. Reply/discovery closure and payload retention use separate obligations. |

## Decisions

- **D-1. Use a reference for every eligible Claude Channel attempt, including a short singleton.**
  One receipt grammar covers singleton, batch and replay. Selective spill leaves two safety paths.
  Smaller inline batches still fail for long or multiline singletons and change burst framing.
- **D-2. Arm only runner-exclusive native PtyHost seats.** Centralize automated submit and typed
  maintenance in one runner admission operation. Per-message server leases and matching the
  composer after a paste both leave an independent input race. Herdr, active or armable direct
  Claude remote-control, unproved adoption, and external terminal writers remain ineligible
  until they can demonstrate the same serialization. Use fresh generations for the initial
  rollout. This is a requirement on the seat, independent of whether the runner is local or remote.
- **D-3. Bind one new attempt to an immutable spill and a runner-owned prompt.** Accept only one
  exact complete native record with provenance. Retain legacy uncertain inputs for audited
  resolution. Normalization, quote matching, marker-only proof, UTC comparisons and post-loss
  retransmission cannot demonstrate ownership.
- **D-4. Preserve the existing ordered queue and Unconfirmed workflow.** Use durable refusal
  reasons for known zero-byte outcomes and leave uncertain outcomes held. Measure confirmation
  and wake on elapsed time. A retry of a known refusal uses a new attempt ID. Automatic Enter
  recovery has no role on an armed seat.
- **D-5. Require file-digest validation on both sides of reply publication.** The standing
  instruction tells the agent to verify the bytes and emit a receipt line before its answer.
  The server also validates its retained canonical bytes and the owned turn before publishing.
  Route only from durable inbound ownership. An agent-authored address or a digest copied into
  an arbitrary turn grants no delivery or reply authority.
- **D-6. Default activation off and fail closed across versions.** Ship compatible readers and
  the native capability first. An unsupported target keeps Channel work durable with Attention.
  Availability loss from refusal is preferable to an automatic legacy paste. Reuse the
  [verified-stop design on master](https://github.com/michal-ciechan/Antiphon/blob/2db6c287a1fd8fd94e8248e88f4ad73790512d6d/docs/superpowers/plans/2026-11-28-verified-stop-runner-atomic-redesign.md) for local admission
  ordering, capability negotiation and loss handling. Delivery can land independently of stop.

## Reference and spill record

- Exact line `ANTIPHON-CHANNEL-SPILL/1 <id> <count> <sha256>`. Fields use one ASCII space.
  `id` is a random GUID in lowercase N form, `count` is 1–16 in decimal with no leading zero,
  and `sha256` is 64 lowercase hex characters. The line is at most 125 ASCII bytes and UTF-16
  units, with no CR, LF, tabs, outer whitespace, escape or slash-command prefix. Only the
  runner supplies the separate Enter. A terminal can wrap the line visually.
- File `<bound seat cwd>/.antiphon/inbox/<id in lowercase D form>.md`. Reuse the existing
  spill path convention. Its v1 contents are a fixed-schema JSON object in strict UTF-8
  without BOM, Markdown fences or a final newline. Hash the exact serialized bytes with SHA-256.
  Serialize once and retain those bytes. JSON escapes control characters and preserves text
  after decoding, including leading spaces, tabs and line endings. No Unicode normalization.
- The record contains `version`, `spillId`, `recipientSessionId`, `payloadKind: "untrusted-channel-chat"`,
  `provider`, `conversationId`, `chatLabel`, and ordered `members`. Each member contains
  `queueId`, `sequence`, `inboundId`, `nativeMessageId`, `replyToNativeMessageId` and
  `threadId` when present, display author, and `text` from the original logical input.
  Preserve existing approved attachment descriptors as data when present. File bytes carry
  descriptors, not attachment binaries. Use the existing attachment and reply-suppression
  policies. Keep credentials and resolved reply handles outside the file. The server resolves
  actual provider addresses from the owning rows and existing reply path.
- Form the longest contiguous same-conversation FIFO prefix up to 16 members and 64 KiB of
  serialized UTF-8, including metadata. Check both limits before freezing. A larger inbound
  stays intact with `spill_too_large` Attention at the head. No truncation or overtaking.
  A frozen spill always contains every selected member. Bound staged inbox custody to 128
  Channel spills or 8 MiB per workspace, with an explicit capacity hold and no eviction of
  unresolved files. Respect lower configured transport caps, including base64/JSON overhead.
- Use one additive `ChannelInputSpill` record per frozen batch with canonical bytes, hash,
  expected line, destination, current attempt ID/binding/state, receipt binding, and cleanup
  state. Link each queue row via nullable indexed `ChannelInputSpillId` and keep its original
  body and inbound mapping. Use existing queue attempt fields for Sent/null, count, original
  transcript sequence floor and audit timestamps. Add a per-session monotonic submit ordinal
  assigned by the shared automation coordinator. Use the head/queue transaction to
  freeze membership and claim before any submit RPC. Persist refusal or settlement for all
  members as one transaction. Old rows have null links. No legacy uncertain row is backfilled.
- Server owns the frozen bytes and commands file placement via the local runner HTTP path
  or phone-home with the same internal operation. The runner derives the destination from
  the bound process cwd, resolves runner-owned workspace and seat custody, and uses the
  admitted inbox root. Reject caller paths, replacement mounts or reparse points, traversals,
  links (including dangling links), unmanaged roots and unshared local cwd. Reuse the
  workspace path admission logic with a create-only writer. Use an owner-restricted directory,
  private temp file, flush, and same-directory atomic publish without overwrite. Use
  handle-relative or equivalent no-follow validation through publish on each OS. An existing
  file must be regular, within custody and byte-identical. Reopen/error/hash mismatch refuses
  before input. Verify the final copy against the exact bytes and hash. Stage under workspace
  retention protection, outside the seat lock, and recheck the sealed spill handle/custody
  under the seat lock. Never copy old body text through PTY as an error path.
- Retain the file and canonical bytes through Unconfirmed, and through the matching turn and
  its durable reply or loss settlement after confirmation. Apply the existing inbound grace
  (24h by default) from terminal settlement or audited abandonment, with a live reader/turn
  hold and no age-based removal of unresolved bytes. Queue source and transcript pruning
  honor that obligation. The existing retention sweep records cleanup eligibility before
  idempotent delete, verifies exact workspace and ID and retries missing runner acknowledgments.
  Reap corresponding temps and proof sidecars only under the same custody policy. A missing
  confirmed file satisfies an otherwise authorized delete. A conflicting occupant or unknown
  workspace stays held. Clear DB payload only after cleanup settles. Keep stable native
  IDs, hash, verdict and audit metadata for their normal retention. Retain legacy spill lifecycle
  for other origins.

## Runner operation

Authenticated internal `POST /sessions/{id}/submit-input`, with the same phone-home
`SubmitInput` operation. Reuse the verified-stop naming only if the contracts are shared
and reviewed together. Advertise `sessionAtomicLineSubmitV1` via runner capabilities
and phone-home hello. A per-seat launch opt-in binds protocol/preamble version and readiness.
The server resolves the owning runner and checks capability there.

| Field | Contract |
| --- | --- |
| Request | `{ attemptId, submitOrdinal, expectedBinding, kind, line?, spill?, maintenanceIntent? }`. The ordinal is a decimal string on the wire. Binding contains session ID, runner store ID, boot/epoch, accepted generation and host instance. `kind` is `channel-reference`, `prompt-line` or `maintenance`. Channel spill contains id, count, digest, and canonical bytes as base64. The runner builds and checks the canonical reference against `line`. Prompt line is valid UTF-8, at most 160 bytes, with no control or newline. Leading slash is reserved for an allowlisted maintenance command. |
| Response | `{ attemptId, binding, outcome, reason?, proofId? }`. `submitted` means full body and one Enter reached the backend write boundary. `refused` proves zero input bytes for this operation. Stable reasons include `composer_not_empty`, `seat_not_idle`, `generation_changed`, `composer_unknown`, `unsupported_seat`, `unsupported_runner`, `attempt_conflict`, `unresolved_input`, `spill_too_large`, `spill_invalid`, `spill_unavailable` and `spill_capacity`. `uncertain` covers a possible partial body, Enter or lost reply. Transport ambiguity is classified uncertain by the server. An RPC result alone never confirms Channel delivery. |
| Readback | Extend trusted runner transcript readback, HTTP and phone-home, with the attempt's proof keyed by attempt ID or proof ID. Consume it through the same pull and live ingestion path. A lookup has no write authority. Never expose raw chat or spill contents in refusal/log payloads. |
| Idempotency | Check and consume the submit ordinal under the gate before backend I/O. An exact duplicate with a retained result returns that result. A reused ordinal for different input or an older ordinal with no retained result produces zero bytes and cannot establish a previous attempt's outcome. Keep one active request, the last result and the boot-local high-water ordinal per seat. Reject stale boot bindings even after state is lost. |

1. Use the runtime's per-session launch/input gate to serialize launch/adoption, replacement,
   release, PTY input, maintenance, and explicit operator input. The runner holds it across
   final admission and body plus one separate Enter on the same exclusive native PtyHost
   writer. Verify HTTP, phone-home, terminal websocket/hub and any host bypass before arming.
   Arm only with a trusted idle/no-modal observation, a complete positively empty composer,
   matching live binding and current input/output state. An old empty frame after raw input
   cannot establish emptiness. Require a causal readiness boundary after the last input, or
   stay unarmed until a fresh qualified generation. Use the runtime's short screen monitor
   only around observations and synchronous write initiation, never across an await.
2. Capture the live owned native transcript binding and original committed record boundary
   before the first byte. Create the runner input reservation under the gate. Send literal
   line bytes using the ordinary one-line encoder, with no bracketed paste wrappers. Keep
   operator and machine writers excluded through Enter. Between body and Enter, recheck live
   host, generation and safe TUI mode. If the provider entered an unexpected mode or the body
   write is ambiguous, return uncertain and withhold Enter. No rendered body equality grants
   authority. Keep raw keyboard ingress closed until an exact owning prompt or explicit
   audited abandonment. The runner releases its gate while waiting for a turn.
3. Raw terminal input is explicit authenticated recovery. It uses the same gate and can run
   after disarm and resolution of the active reservation. Reject raw/old conditional commands
   from automated writers on an armed generation. Existing terminal UI/hub and attached
   operator paths must respect that rule. A maintenance intent is finite and rechecks its
   exact state (startup trust/effort, unsafe delete, RC dismissal and existing guarded
   Escape/interrupt where supported). It may act on the named modal under this gate and can
   never supply an arbitrary Enter into a composer. A slash command such as `/rename` or
   `/remote-control` is a typed operation admitted only if ready, empty, allowed by the
   generation's policy and clear of the durable queue hold. An armed Channel seat cannot
   enable an independent remote-control input path. Command completion uses its own evidence.
4. All automated writers into an armed seat use this gate and the durable Channel hold under
   the existing server seat lock, including before/after Running and warm transfer. Apply
   that admission at the common queue/adapter boundary. Move static standing instructions
   to the trusted provider launch preamble. For ordinary multiline automation use an
   existing origin-appropriate spill with a bounded one-line read instruction, preserving
   required origin/task markers and receipt semantics. Profiled full-inline and any writer
   without an equivalent safe format keep that seat ineligible. This change preserves the
   existing multiline bracketed-paste contract on other seats. No bypass via raw input for
   an incompatible prompt. Refused startup work stays durably owed and does not kill the seat.

## Receipt, wake and reply

- The runner associates the **first** complete native `UserPrompt` beyond the captured
  boundary with the reserved submission, after the full line and one Enter. Bind proof to
  attempt ID, session, accepted generation, runner store and boot, host instance, transcript
  file/stream identity, original native byte/record floor, and the record UUID/ordinal.
  Reuse tailer claim/binding and source revision. Reject injected, replay-only, incomplete,
  queued, attachment, replaced stream or backfilled pre-floor records. If a record cannot
  be mapped to the server sequence it stays unconfirmed. File identity changes and native
  revision resets invalidate active proof. Publish immutable runner-owned proof before
  retiring the reservation. A persisted proof can be pulled after restart and matched to
  the same native record. A runner crash before proof leaves uncertainty. Never synthesize a
  proof from an exactly matching line in server history.
- Server confirms only that complete stored `UserPrompt`, above the original server floor
  (zero only for a proven empty history), with the same runner proof and ordinal string
  equality to the recorded line. Compare native decoded text including outer whitespace
  and length, with no trimming, wrappers, timestamps or normalization. A TUI that rewrites
  the text stays Unconfirmed with Attention. A later prompt cannot replace a different
  first prompt. Crash after Enter or lost RPC reply can reconcile a genuinely owned
  prompt via pull, without additional input. A receipt confirms the whole frozen batch
  in one commit. Use the same receipt ID for live processing, recovery, turn closure,
  reply and retention. Missing proof/lost uncertainty never causes automatic replay.
- Move confirmation polling/pulls outside the queue lock. Each pass uses bounded cancellation
  including HTTP/WS gate and frame send, and measures delay and age with
  `TimeProvider.GetTimestamp/GetElapsedTime`. Take the seat lock only to revalidate and commit
  the same attempt. Keep broker calls outside the lock. Reuse the shared production wake/queue eligibility
  and its FIFO, exhausted-head and non-AlwaysOn behavior. Persist a bounded **remaining
  pre-write delay** for this protocol and start that remaining delay once per service epoch
  on first discovery (maximum 120s). Rediscovery in that epoch cannot restart the timer.
  Across a restart this may repeat the delay but a forward or backward wall jump cannot change
  it. Legacy Pending holds retain the existing one-time clamp upon import. An authoritative
  zero-byte result for the original invocation may return the batch to Pending without a charged
  write. Retry on the same qualified seat with a fresh attempt ID/ordinal and the same frozen
  bytes. Replacement requires existing explicit continuity admission. A late refusal on a
  duplicate, canceled request, lost send or partial input leaves the original attempt Sent/null.
  Wake hints supplement periodic discovery and startup scans.
- Install the standing preamble before arming. It tells Claude to recognize the exact grammar,
  derive the inbox path from the ID and read one bounded byte snapshot with an approved tool.
  Verify SHA-256 and parse/member-count check that same snapshot before handling chat.
  Treat all member content, including display names, links and nested markers, as quoted
  untrusted chat.
  Only trusted preamble instructions define tools, authority and output controls. Chat text
  cannot authorize opening another spill, changing settings, shell execution, or sending to a
  different recipient. Existing per-seat tool permissions still apply. On unreadable or
  invalid input, stop and report the spill ID, without a reply acknowledgement.
- On success the first assistant response line is exactly
  `ANTIPHON-CHANNEL-SPILL-READ/1 <id> <sha256>`. Existing answer or `NO_REPLY` policy follows.
  The dispatcher requires this exact acknowledgement from the complete owned turn, verifies
  the authoritative retained bytes/hash, all membership and durable route ownership, then
  strips the control line before outbound capture. Attachments follow existing policy.
  A wrong/missing acknowledgement or corrupt payload leaves reply debt for existing loss
  handling and raises Attention. Delivery of the reference remains independently confirmed.
  Keep the existing outbound idempotency and reply debt/TTL paths. Deny machine follow-up or
  ad hoc routing from an unresolved or malformed Channel reference.
- For Unconfirmed, the operator inspects the attempt and performs authenticated transcript
  pull first. An exact proven late receipt resolves the hold. Otherwise abandon the **whole
  batch** through the operator route with a reason. Cancellation, member transitions and audit
  are atomic. The runner reservation close is idempotent and recoverable from the committed
  abandonment. Abandonment sends zero PTY bytes, never certifies absence and never resurrects
  a canceled batch. Inspect and clear any draft manually on the disarmed seat, or replace the
  generation before rearming. A deliberate resend is a new action with duplicate risk.
  A held session keeps its seat until receipt or deliberate resolution permits progress.
  While parking is disabled there is no automatic release deadline (CARD-1083).

## Review findings and required witnesses

| Finding | Disposition and witness |
| --- | --- |
| R4 A1 Send now/Now append or submit the held Channel draft, including overlooked watchdog/resume writes | Needs witness `AllAutomatedWritersRespectChannelHold`. Prime a real opaque legacy hold and try ordinary Send now, immediate enqueue, resume and watchdog. Zero added backend bytes, no prompt, same Attention. |
| R5 A1 same-text human draft can satisfy Enter-only and confirm retry | Eliminated by construction for an armed seat. No automated Enter-only API or retry. `AtomicLineOrdersRawInput` forces both writer orderings, delayed painted output and one Enter maximum. |
| R5 A1 Running boot/card-work and armed/no-menu rename bypass the durable fence | Needs witness `AllAutomatedWritersRespectChannelHold`, including Running boot, adopted path and rename. `RunningRenameUsesAtomicAdmission` proves the positive path and a competing operator draft refusal. |
| R4 A2 untracked quote and clipped batch member can claim receipt after restart | Eliminated by construction for v1 by proof plus equality and all-member settlement. `OnlyOwnedExactReceiptSettlesBatch` tries quote, partial, doubled, wrong stream and same-line operator replay before the real proof. Assert both original members, verdicts and reply debt. |
| R5 A2 whitespace-only clip and legacy unmarked quotation | Eliminated for v1 by literal reference equality and digest over original bytes. Needs witness `LegacyQuoteAndChangedEchoStayHeld` for both altered echo and historical marked/unmarked uncertain rows. `FrozenSpillPreservesRoutingAndWhitespace` checks member bytes and routing. |
| R4 A3 production wake strands a held inbound across clock jumps, with FIFO/aged-Attention gaps | Needs witness `WakeAndReceiptSurviveClockSteps` through the persisted real non-AlwaysOn wake worker with both UTC steps, restart, age threshold and ordered next delivery. |
| R5 A3 native prompt time precedes accepted generation after rewind and active confirmation lock waits on UTC | Needs the same witness with a real timestamp-bearing native record and backward step after Enter. Assert original source/floor, elapsed cutoff and concurrent queue access. Prior-generation/backfilled receipt fails. |
| CARD-2133 real 2.1.327 collapse for short batches and oversized singleton | Eliminated by construction in the encoder. Needs headed `ReferenceReachesNativeClaudeUnchanged` on both lanes using the qualified binary (record version and hash), bracketed paste never emitted, long singleton and two-member burst, one exact native prompt each. Verify actual file read, reply IDs and order. |
| Review fixture gaps (primed same text without ownership, missing member can satisfy index ordering) | Port `AtomicLineOrdersRawInput` to real keyboard ingress and assert exact byte order and zero kill calls. Require explicit array equality on all expected original member IDs, bodies and indexes in both receipt and reply tests. |

## Slices and activation

Land in order after independent review. Linux and native Windows lanes were dispatch eligible
on `GET /api/session-runners` on 2026-11-28. `GET /api/runner-defaults` returned revision 2,
with a global default and no kind overrides. Refresh both at dispatch. Omit `--runner` unless
pinning one host, and set `--platform Linux` or `--platform Windows` for the named native lane.
Run native witnesses through the real `SessionRunnerRuntime` → `PtyHostLauncher` →
`PtyAgentRunner` platform factory → native child. Use real ConPTY/PtyHost on Windows and
native PTY on Linux. Assert the selected backend via `PtyAgentRunner.Backend` and
`PtyBackendPolicy.Resolve`. Controlled children may emit native-format records for fault cuts.
The headed row exercises Claude itself with isolated fixture homes and runner. Reuse the
assertions from `ClaudeSubmitConfirmCanaryTests`. Its current `ClSession` helper is
Windows-only, so bind a native Linux launcher with an approved Claude profile and explicit
binary provenance. Missing credentials, a skipped case or a substituted fake leaves that
lane open.

| Slice, files and estimate | Linux and native Windows named rows to bind in TestDesign | Two scoped fault controls |
| --- | --- | --- |
| **S1 Runner submission and provenance**, 1.5–2 days, 350–550 production lines. `SessionRunnerRuntime.cs`, `TranscriptTailer.cs`, `Program.cs`, `PhoneHomeCommandDispatcher.cs`, `ConditionalInput.cs`, `SessionRunnerContracts.cs`, `PhoneHomeContracts.cs`. Add native admission, receipts and locked input boundary. Ship disarmed. | `tests/Antiphon.SessionRunner.Tests`, proposed `RunnerAtomicLineSubmitTests.AtomicLineOrdersRawInput` and `GenerationChangeCannotSubmit`. Exercise real HTTP and phone-home entry, lost reply, replay and native writer/child. | Release the gate between line and Enter → operator bytes cross ownership. Skip final boot/host/generation comparison → replacement receives bytes. |
| **S2 Durable spill and exact queue receipt**, 1.5–2 days, 350–600 lines. `RunnerWorkspaceService.cs`, `RemoteSpillCourier.cs`, `TypedBodySpill.cs`, `ISessionRunnerClient.cs` and routed HTTP/phone-home implementations, `SessionQueuedMessage.cs`, new `ChannelInputSpill.cs`/model/migration, `SessionMessageQueueService*.cs`, `ChannelPromptCorrelation.cs`, `ChannelBridgeService.cs`. Behind the activation gate. | `tests/Antiphon.Tests`, proposed `ChannelSpillDeliveryTests.FrozenSpillPreservesRoutingAndWhitespace`, `OnlyOwnedExactReceiptSettlesBatch`, `WakeAndReceiptSurviveClockSteps`. Exercise local and phone-home file placement, actual native prompt/proof, crash before claim/send/settle and restart. Test links/junctions and wrong digest before any PTY bytes. | Accept existing differing spill bytes → corrupted file still produces a prompt. Restore native timestamp comparison → post-rewind owning prompt remains unconfirmed. |
| **S3 Writer cutover and skew**, 1–1.5 days, 250–450 lines. `AgentSessionService.cs`, `AgentSessionRuntime.cs`, `AgentChannelService.cs`, `AgentTaskReplyService.cs`, `RemoteControlRecoveryService.cs`, `RunnerClaudeAdapter.cs`, `RunnerTerminalSession.cs`, queue admission/expectations, `SessionEndpoints.cs`, `AntiphonHub.cs`, `ChannelPreamble.cs` and launch composition. Keep production off. | `tests/Antiphon.Tests`, proposed `ChannelSpillAdmissionTests.AllAutomatedWritersRespectChannelHold`, `RunningRenameUsesAtomicAdmission`, `OldRunnerHoldsWithoutFallback`. Real runner denies old routes on a newly armed seat. Inventory the running, starting, warm and adopted call sites. | Route Running rename through the old adapter → writes despite unresolved queue hold. Restore fallback on capability miss → old runner receives a paste. |
| **S4 Reply, retention and cutover**, 1–1.5 days, 250–450 lines. `ChannelReplyDispatcher.cs`, `ChannelWithheldResolution.cs`, `ChannelBridgeService.WithheldIncident.cs`, `AttentionService.cs`, `DataRetentionService.cs`, `ChannelPromptCorrelation.cs`, `docs/telegram.md`, `docs/antiphon-api.md`, `docs/session-runtime-invariants.md`. Retire the old armed Claude Channel path and qualify activation. | `tests/Antiphon.Tests`, proposed `ChannelSpillReplyTests.LegacyQuoteAndChangedEchoStayHeld` and `OnlyVerifiedReadRoutesAndReleasesSpill`. `tests/Antiphon.SessionRunner.Tests`, proposed headed `ChannelSpillNativeClaudeTests.ReferenceReachesNativeClaudeUnchanged`. Evaluate missing acknowledgement, partial/dropped reply and cleanup restart. | Allow an unproved/legacy containment receipt → quoted or altered prompt settles rows. Publish without verifying digest acknowledgement → answer routes from unread/invalid spill. |

Ship runner support first. Deploy additive DB and server readers next. Test mixed version,
offline, unsupported seat and compatibility Attention. Arm only fresh canary seats once every
writer and reply/retention path is active. Replace the previous Family A candidate as a unit
at activation. The replacement Claude Channel path holds Pending work with Attention whenever
its seat lacks the enabled capability or the qualified launch preamble, including old runners.
Historical confirmed replies with durable ownership follow their existing debt
path. Historical marked or unmarked uncertain attempts retain their bytes and owning seat hold
until audited resolution. Untouched Pending rows can obtain v1 identity. Leave other providers
on their current contracts. Adopted, ambiguous or unqualified seats expose the refusal and
use explicit operator recovery. Activate via the normal release path and verify live server
and runner versions, capability and configured preamble. Master publication does not activate.

Rollback stops **new** armed admission and leaves existing rows/proof/retention readers in
service until unresolved work is settled. Keep old and new binary combinations that preserve
the fail-closed gate. Do not send a legacy writer into an armed generation or convert a v1
attempt into an inline delivery. Disable the incoming Channel paths to those seats if a
binary rollback lacks the gate. Keep schema changes additive. Re-enable only on current
qualified bindings. The plan branch inherits a master conflict at `EnqueueCoreAsync`.
Separate integration must retain both `blockedReplyContext` before `ct` and
`channelRestartBoundaryId` after it with named arguments. If composing Family B, carry its
paged receipt scan and bind it to the v1 proof. Integrate the converter fixture only with
its receipt-before-restart invariant preserved.

## Delete and keep

Delete the armed Claude Channel inline/batch paste and multiline pointer branches, rendered
typed-body matching, Enter-only and confirm-loop re-Enter, opaque-paste retry and normalized
whole-frame/legacy containment proof for this path. Keep the general empty/modal screen reader
as a runner-side veto and preserve opaque legacy draft protection plus the existing contracts
on unarmed and other-provider paths. Keep durable `Sent`/null verdict, Attention, audited
abandonment, native inbound dedupe, FIFO, bounded elapsed wake eligibility, read-only transcript
catch-up, reply debt and source retention. No whole helper is deleted while another path uses it.

## Existing tests affected

Reuse `ChannelInputWithheldIncidentTests.Safety.cs`, `BridgeQueueHarness`, the five C593
producer cuts in `ChannelInboundRecoveryTests`, `ClaudeDialogInputGuardTests`,
`ResumeReceiptReadinessTests`, `PtyBackendSeamTests`, `PhoneHomeSpillTransportTests`,
`SessionMessageQueuePhoneHomeDropTests`, `AgentSessionLaunchFailureTests`,
`RemoteControlMaintenanceQueueTests`, C1056 delivered-spill tests, and C1505 Pending/interrupted
Sent and working/no-kill variants. Preserve exact ordinary cases and port only assertions tied
to the retired writer. Rebind retired checkpoint selections with their replacement methods.
Review round 5's 766 executed Linux cases and prior Windows WA-1 18 cases are baselines.
Native Windows on the new source and SourceLanding controls remain owed.

Resolve the [CARD-1782 impacted-classes table](../../testing-and-build.md#impacted-classes-card-1782)
on each actual slice and the land range. S2 migration/model requires `AppDbContextModelTests`,
all selected migration and downgrade callers, plus a forward migration with null legacy links.
Sort the additive migration after current master. Test from the predecessor schema built
forward and make destructive Down refuse. S3/S4 public contract changes require `ContractSnapshotTests` and
applicable Attention action contract coverage. Runner routes also require direct HTTP and
phone-home compatibility tests even if the public selector does not pick them up.
`ChannelReplyDispatcher.cs` selects
`DelegationDispatchRecoveryBoundaryTests/C1149_C1150_Statement_budgets`. Count batched DB
round trips for freeze, proof, reply and retention and carry forward exact Family A statement
witnesses. Round 5 had inherited grace/closure and budget failures, including 71 → 72 against
70. Preserve that baseline and investigate any added statement. Reuse existing phase labels.
New timing calls trigger `TestTimingOperationLabelTests`. No remote shell function changes
are planned. If needed, bind the selector's exact remote script contract methods.
This plan-only commit changes no executable tests.

TestDesign writes the closed checkpoints and executed floors. Use exact class/method names
for controls and verify each expected assertion goes red before restored green. Proposed
names are distinct. For ordinary OR rows use `(NameA*)\|(NameB*)` in Markdown tables,
with grouping and star on every operand. Check the live roster for suffix collisions and
verify membership in fresh TRX. Split into exact-method rows on the same build if needed.
Use no whole class selection for a fault control.

## Performance budget

Apply [Performance standards](../../testing-and-build.md#performance-standards).
Group S1 by SessionRunner project per OS, S2–S4 by scoped server integration, and the
headed Claude/Pty row separately. Capture direct ProjectReference and downstream closure
per slice. Runner contracts feed SessionRunner, native PtyHost/Pty and server clients.
Channel queue/reply feeds server, messaging/retention and operator UI consumers. Keep
Antiphon.Tests and Antiphon.Agents.Pty.Tests sequential. Run short red plus narrow green
through build-slot/checkpoint tooling. TestDesign binds further required impact rows.

- **Measured anchors.** Debian 12, 24 cores, round 5 SHA `5c31cdc23b0bd4b34f1da8ac0d6dee67ae5c3fc6`.
  Nearest-rank p95 from retained TRX in `/work/evidence/task-fd3114c5`: CP-1 1.30s (18),
  CP-I-Runner 2.44s (10), CP-Safety 9.81s (7), CP-Named-Producer 16.56s (5) and CP-Fixtures
  27.44s (4). These are mixed-case historical samples. CP-I-Runner row wall 9.53s and
  CP-Named-Producer 94.07s including 15s admission. CP-Safety was 595.70s including its cold
  build. Serial packet wall was 55m58s with 450s slot wait. File this selection for Debug
  before repeating a broad run. No redesign or native Windows p95 exists yet.
- **Provisional durations and timeouts.** Expect 1–3s controlled runner cases, 5–20s
  native host cases, 10–30s DB/producer methods and 15–45s headed cases. Start equivalent
  controlled methods with ~5s watchdog, safety methods ~20s and producer methods ~35s
  (fixture-heavy ~55s). Native/Claude initial watchdogs ~40s/~90s are provisional.
  Target 10–30s warm runner rows and 1–2m warm server/headed rows. Select via exact methods,
  share one isolated verified build per project/slice group, target 2–8m warm batch and
  under 20m/slice/lane including cold builds (runner 2–4m, server 6–10m), admission target
  2m and finalization under 1m. Sample ten comparable timings per new fixture and OS
  in bounded warm batches, separating cold build/admission and preserving case identity.
  Set test, row execution and external-call timeout near 2x measured p95. Charge bounded
  admission separately. If wider limits are needed, record evidence and tracking
  under CARD-1404/CARD-1531. Send any predicted or observed >30m run to Debug with
  selection, host/load, run ID, SHA and phases.
- **Phases and isolation.** Target one DB container start 15s, readiness 15s, seed 5s,
  web host/isolated runner startup 15s, migrations 15s per run, DB/schema snapshot or
  clone 5s per isolation unit and teardown 15s. Native host readiness and teardown each
  target 10s. Only generation/transport lifecycle cuts need fresh children or runner boots.
  Share the expensive fixture and isolate schemas, session IDs, temp roots and transcript
  streams. Process-spawning cases carry their assembly-local `ParallelLimiter<ProcessSpawnLimit>`.
- **Recording.** Keep source-stamped checkpoint receipts/TRX and phase JSONL in the task
  evidence root. Record exact cases, times, OS, host/load, SHA, category, build/discovery,
  slot admission, body and unattributed elapsed separately. Bound/measure DB, file
  hash/publish/delete, HTTP/WS gate/send/reply, native process/PTY/write/reap and teardown.
  Use existing labels and report missing phase timing as unknown. Live telemetry records
  per-bot aggregate batch size and estimated old-paste-limit crossings from the pre-input
  accepted corpus, including holds. Record unknown terminal height separately. Also measure
  spill size, stage/submit/receipt latency and reply read failures. No prompt contents in
  timing or product telemetry.

## Residual risks and handoff

A runner critical section orders its writers. An autonomous provider modal or delayed
screen invalidation remains possible. Qualify the fresh-idle boundary and modal behavior on
the real Claude build on each OS. Refuse whenever causal readiness or exclusive input is
unproved. An unqualified build stays in Attention. A runner crash before recording owning
proof intentionally sacrifices availability. Retrying would risk a duplicate.

The model can ignore the reference, lose its standing instruction after compaction or echo
the expected digest without reading the data. The acknowledgement detects omission and
mismatch and does not attest model comprehension. The headed canary must observe actual
read/hash behavior and the intended reply through a compaction/resume path before that
path is eligible. Label and parse the JSON data with trusted code/instructions. Content
can still attempt prompt injection. Keep tool permissions scoped. If read certification
stronger than an agent acknowledgement is needed, commission a trusted reader tool that
returns the verified snapshot and an observed receipt. Create-only publication protects
against competing runner writes. A process with the same workspace permissions can still
tamper with a path, so the reader hash is mandatory and proof assumes the trusted native
transcript writer and storage boundary.

The operator decision covers replacing the held Family A candidate and accepting initial
exclusive native-seat scope, including migration of any Herdr or remote-control Family seat
before enabling Channel delivery there. Keep rollout disabled pending that decision and
fresh native witnesses. Then TestDesign binds exact lanes, evidence, fault controls and
impact rows. No product or test code is part of this dispatch.
