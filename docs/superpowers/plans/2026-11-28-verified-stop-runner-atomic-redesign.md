# Verified stop at the runner

Design base `6a41c436d80f709dae9589e26984c74178ee21d9`, original Code owner `43a985de-8ff2-4fda-8ed6-197a667864ea`. This work was dispatched without a card number. Keep the verified-stop candidate off the landing path until the replacement gates pass. Preserve the operator's existing eligibility and publication checks. Original plan (parked on branch feat/card-task-7540fb7e at 6a41c436, see CARD-2132) · Operator rule (parked on branch feat/card-task-7540fb7e at 6a41c436, see CARD-2132)

## Ground truth

| Premise | Behavior at the design base |
|---|---|
| The runner can decide under its own session lock. | `SessionRunnerRuntime._launchLocks` serializes launch, raw/conditional input and generation kill. `RunnerSession` has its own short state lock and transcript observations. PtyHost is a separate local process. `KillGenerationAsync` normally checks the accepted start only. The Windows branch adds host-instance and native birth checks. |
| The final caller check protects the kill. | `VerifiedSessionStopService` checks the standing caller before and after marking the audit possibly sent. Routing and transport still follow the final check. No runner call carries caller identity or revocation state. |
| Generation and host identify ownership. | A warm claim in `AgentTaskDispatcher` can replace the task without replacing the child or host. The existing audit hold is checked in dispatch and input, separately from runner termination. |
| Input is settled when both writes return. | `AgentChannelService` invokes `AgentSessionRuntime.SubmitInputAsync`, which separately writes paste and Enter. On cardless seats manual tracking can clear before the prompt. `BackendInput` is a write history, so its count cannot prove the input queue is empty. `PhoneHomeLiveConnection` starts its reply timer after frame send. |
| Expiring an unsent request reopens ordinary delivery. | `SessionStopAudit` uses a prepared state and a possibly-sent marker. `SessionReconciliationService` expires prepared state after 60 seconds plus sweep latency. An authority read can fail after the marker commit and strand input. A stop-only durable wake currently compensates for released preparations. |
| Windows reaping uses current ownership. | `ZombieAgentReaper` uses a server census and issues a generation/host-bound fallback to Windows. Same-handle birth verification solves PID reuse. It cannot detect a later same-generation warm claim. |
| A server or UI acknowledgement proves an exit or prompt. | Exit needs the matching generation and native stop evidence. Delivery needs a complete matching `UserPrompt` in that generation. Browser join and input have different paths. Adopted, Herdr and remote-control seats may lack positive attachment evidence. |

## Decisions

- **D-1. Runner owns the ordering.** Reuse the per-session launch gate, then its short state lock for final observation and native signal. Reuse the transcript and input observers. A second server check, DB fence, lease or transport acknowledgement cannot make the runner action atomic.
- **D-2. Authority is revocable at the same runner.** Start with delegated stops where the live standing caller and target resolve to the same runner boot. Use an explicitly scoped server service principal for Windows reaping. A signed token with a short expiry alone cannot see a revoked binding. Cross-runner delegated stop returns `caller_runner_mismatch`. Supporting it requires a separate authority protocol that orders remote caller death with target execution.
- **D-3. Fail closed on unobserved state.** Eligible targets are explicitly armed, unowned, unattached Codex/Grok PtyHost seats with a current publication/custody check and a supported local termination primitive. Reject unknown owners, attachments, transcript or OS identity. Preserve standing, AlwaysOn Check, open or Blocked tasks, specialists, custody/sealed verification, Herdr, Claude and other unobservable seats. Process inactivity or a server idle flag alone conveys no eligibility.
- **D-4. Stop-first input is requeued.** UI messages and Reply remain durable with their original order and destination binding. If stop wins, runner admission returns `session_stopping` before any bytes. The producer defers that attempt through the ordinary queue worker and surfaces the stable reason. Deliver to the same live generation only if the runner proves no signal and reopens, or follow the existing explicit successor/abandon policy. Raw terminal keystrokes get a synchronous refusal and remain at the client for explicit retry. Automatic replay of keystrokes could target a different composer.
- **D-5. Separate signal from observation.** The atomic decision ends with one local, identity-safe native termination invocation. Wait for exit outside the gate. A guessed outcome or a delayed generic kill would give an old request authority over new work. Observation and audit retries are read-only.
- **D-6. Start as an additive, opt-in capability.** Advertise runner support only with a usable verifier and signal path. Arm seats only once the upgraded writers use the protocol. Keep existing audit storage and historical readers. An older component yields an explicit compatibility refusal. Keep legacy destructive reaping disabled throughout the mixed-version window.

## Runner protocol and state

### Identity and local state

`SeatBinding = { runnerStoreId, runnerBootId, sessionId, generation, hostInstanceId, seatEpoch }`.
`generation` is the normalized accepted start in UTC. The host instance comes from the live
PtyHost handshake. `seatEpoch` is a checked unsigned 64-bit counter encoded as a decimal string
on JSON wires to avoid JS rounding. Initialize it at 1 for an eligible fresh generation.
Runner boot IDs make reuse across a runner restart impossible. Restarted/adopted targets start
unarmed. Adoption, missing state or counter overflow can never reconstruct eligibility from DB history.

The runner changes the epoch under the session gate before acknowledging every assignment
or reservation, warm claim, accepted raw/conditional/compound input, attachment join/leave,
ownership/scope change, release, and accepted stop. Transcript progress has its own native
binding/revision/sequence and is compared separately. Stop sees ownership `Unarmed`,
`Claimed` or `Idle`, plus input, attachment and stop state. Register the protected class and
normalized workspace scope at launch. Unarm before changing any scope/protected flag or
using a writer that cannot attest its participation. Keep the current worktree clean/published
inspection as a prerequisite for manual or reaper eligibility, keyed to the verified seat and
workspace revision. A workspace or task custody change invalidates eligibility before transfer.

### Transport and request

| Surface | Wire |
|---|---|
| Capability | `sessionVerifiedStopV1` in direct `GET /capabilities` and phone-home hello. Per-seat snapshot independently exposes readiness and supplies the current binding. |
| Inspect | `GET /sessions/{id}/verified-stop`, phone-home `InspectVerifiedStop`. Authenticated response `{ binding, ownership, attachment, transcriptRevision, turnEndSequence, eligibility, reason }`. Refuse an unobservable seat. Reaper can enumerate candidate IDs from runner inventory as discovery. |
| Mutate seat | `POST /sessions/{id}/seat-state`, phone-home `UpdateSeatState`. `{ operationId, expectedBinding, action, ownerAttemptId?, attachmentId?, authorityVersion?, scopeId? }`. Actions `arm`, `claim`, `release`, `attach`, `detach`, `set-authority`, `revoke-authority`, `unarm`. Return `{ operationId, accepted, reason, binding }`. Require authenticated server control scoped to action and runner boot. Bind idempotency to the complete operation and reject reusing an ID with a different body. |
| Submit prompt | `POST /sessions/{id}/submit-input`, phone-home `SubmitInput`. `{ attemptId, expectedBinding, body }`, with existing provider input size bounds. Reply `{ attemptId, admission, reason, binding }` where admission is `accepted`, `refused` or `uncertain`. Same attempt reads its existing disposition and does not submit twice. Existing raw input remains for keystrokes and conditional maintenance through the same gate. |
| Execute | `POST /sessions/{id}/verified-stop`, phone-home `VerifiedStop`, one attempt `{ requestId, expectedBinding, expectedTranscriptRevision, expectedTurnEndSequence, authorityToken }`. Tracing uses request ID. The server keeps the human-readable audit reason. |
| Outcome | `{ requestId, binding, outcome, reason, exitEvidence? }` with the **admitted** binding, `outcome` in `refused`, `signal_issued`, `exited`, `unknown`. Evidence includes the request ID, generation, host instance and native issued/exit observation. Read-only `GET /sessions/{id}/verified-stop/{requestId}` or `ReadVerifiedStopOutcome` can recover a lost reply. An absent result proves no exit. |

A malformed runner request is HTTP 400 `invalid_request`. An internally valid decision,
including refusal, is HTTP 200 with a typed outcome. Reject transport authentication before
dispatch. Refusal reasons and precedence after validating the request and its signature
are `authority_invalid`, `authority_expired`, `caller_runner_mismatch`, `authority_revoked`,
`scope_mismatch`, `session_missing`, `generation_changed`, `runner_boot_changed`,
`host_changed`, `seat_epoch_changed`, `session_stopping`, `protected_seat`,
`ownership_unknown`, `seat_owned`, `attachment_unknown`, `seat_attached`,
`input_pending`, `transcript_unknown`, `transcript_changed`, `seat_busy`,
`signal_unsupported`, `signal_not_issued`. Report `already_exited` as a refusal unless the
requested action has matching issued and exit proof. Never disclose another scope's binding.

### Authority and execution

- Use compact JWS ES256 with fixed type `antiphon-verified-stop+v1`, `kid`, fixed issuer, audience
  `verified-stop:<runnerStoreId>:<runnerBootId>`, `iat`, `exp`, request ID and SHA-256 binding
  of the canonical typed request without the token. The payload carries purpose
  `orchestrator-idle-stop` or `windows-idle-pool-reap`, principal type/id, caller
  session ID and accepted generation for orchestrators, authority version, normalized
  workspace/project/board scope, and complete target binding. Service grants name the Windows
  runner and pool scope, with no synthetic caller session. TTL ceiling 10 seconds provisional.
  Verify algorithm, issuer, audience, trusted key, strict typed claims, exact request and expiry
  at admission and recheck time after waiting. Require a sane local clock and no expiry grace.
  Keep private key server-side and publish pinned public keys to runners under existing operator
  credential custody. Different token types/domains cover server control commands. Neither
  delegation tokens nor signed stop grants appear in logs, URLs, audit text or script output.
- Server authenticates the current scoped standing principal before minting. Under the runner
  gates, compare the grant to active authority state `{ callerSessionId, generation, agentId,
  authorityVersion, scopeId }`, and corroborate the live caller process. When caller
  generation, role, scope or credential changes, revoke or advance runner state **before**
  acknowledging the mutation as effective for issued grants. Re-enable only from a committed,
  newer version using compare-and-set. Route all authority writers through this path and inventory
  them before activation. Serialize mint and disarm in the authoritative issuer across server
  instances. Block stale issuers from publishing grants after disarm or across server failover.
  Disconnect, unknown binding, lost update or runner restart disables minting.
  If a revoke cannot be delivered, disable minting immediately and acknowledge effective revocation
  only after the last possible grant expiry plus verified clock skew budget. Track this as a
  bounded authority transition without a queue/seat/DB lock or stop retry. If clock bounds
  cannot be proved, treat runner authority as disabled until boot/key state is re-established.
  Use a runner-wide versioned service grant with the same revocation ordering for the reaper.
- Acquire caller and target runner gates in session-ID order for a user grant, and use the local
  service grant gate first for a reaper grant. Publish caller exits and authority changes through
  the same gates. Prepare native handles, journal preparation and read current transcript/host state
  before the final short critical region. Under the gates compare caller, exact seat tuple,
  protected/owned/attachment state and fresh transcript (complete latest `TurnEnd`, matching
  revision/sequence, current tailer binding, zero pending input or unsent composer data).
  Then transition to `Stopping(requestId)`, advance epoch and invoke one local signal.
  No await, remote call, or delayed pty-host kill frame between final checks and signal.
- Keep a retained Windows process handle and generation-owned job identity, validating birth
  and terminating through the same handle or job. On Linux require a pinned pidfd and positively
  owned tree/custody termination capability. Prove equivalent descendant cleanup on both.
  Reuse existing native primitives and `ProcessStopIntentStore` evidence shape where possible.
  PtyHost may supply/prove the local capability before the critical region. If the runner cannot
  signal that generation safely from its own critical region, refuse `signal_unsupported`.
  Do not use a PID-only or deferred IPC fallback. Record the exact issued request for exit attribution.
  A journal gap may leave the result unknown. Clear `Stopping` only with definite no-signal
  evidence for the same host. Issued/unknown signals exclude that generation from runner
  assignment and input until exact exit or proven no signal. Keep replacement generations independent.

### Producers, persistence and public behavior

- **Dispatch.** Reserve the runner seat for the exact task attempt before committing a DB warm
  claim. Do it outside the DB transaction, then revalidate DB task/agent revisions before
  publication. If stop won, try the normal fresh-seat path. For lost reply or rollback, inspect
  the exact claim and compensate only after proving that attempt cannot publish an assignment.
  Release/return-to-pool uses compare-and-release after settlement and input recovery, outside
  the transaction. A reservation with ambiguous DB outcome remains claimed until reconciliation,
  never unlocked by a timer while a delayed commit can still happen. Unarmed seats can follow
  established launch/input behavior while this capability rolls out.
- **Input.** UI queue, send-now, Reply, dispatch and channel use the same durable delivery attempt
  and runner admission. Persist the ordinary FIFO row/attempt before transport. A queued row
  is durable work awaiting runner admission, even when the UI receives a queued receipt.
  Release the queue lock before transport. Competing workers use its durable attempt identity
  and refetch under the lock after the response. An epoch-only input refusal permits a fresh
  observation for the same destination and queue head. A generation/host change requires
  existing recovery rules. Stop-first leaves durable work requeued or
  explicitly undeliverable under D-4. Input-first advances the epoch and protects the generation
  through a matching generation/binding/sequence/content `UserPrompt`, followed by a new complete
  `TurnEnd`. Submit LF-normalized bracketed paste and a separate Enter under one runner gate.
  Track a pending composer on raw input and a pending submission independent of card/task
  association. Partial/ambiguous writes preserve existing transcript-based recovery and rule
  out a stop even if transport returns. Reuse the existing delivery history and composer seams.
- **Attachment.** `AntiphonHub` must register an attachment at the runner before enabling the
  browser terminal, and runner admission checks the bound attachment on interactive writes.
  Refused join stays disabled with the current retry UX. Detach only the matching attachment,
  and a disconnect or restart without proof leaves the seat ineligible for stop. Native/remote
  attachment entry points outside this ownership model remain excluded.
- **Phone-home and HTTP.** Start end-to-end budgets at entry, covering routing, send-gate wait,
  frame write and reply. Classify a provably unstarted write separately from a partial or
  ambiguous write. Cancel/join or close the poisoned phone-home connection on a timed-out
  partial write so a later frame cannot inherit the old writer. No stop path holds a queue
  lock across HTTP or phone-home. Bound local paste/Enter writes separately. If they stall,
  cancel/join the writer and retain uncertainty until transcript recovery. Keep ordinary
  queue ordering through durable attempt identity.
- **Server API and audit.** Keep `GET /api/sessions/{id}/stop-preconditions` and the existing
  authenticated `POST /api/sessions/{id}/kill` conditional surface. Add nullable inspection
  fields `binding` and `transcriptRevision`. Conditional query adds `requestId`,
  `expectedRunnerStoreId`, `expectedRunnerBootId`, `expectedHostInstanceId`,
  `expectedSeatEpoch` and `expectedTranscriptRevision`. Generation and session ID come
  from the existing expected generation parameter and route. Return
  `409 session_stop_precondition_required` when the new fields are missing.
  Existing owner/task/turn fields still serve stale-review and publication checks. Restart with
  fresh inspection if any changes. Map runner domain refusals to stable 409 detail codes,
  scope/authority denial to 403, and missing capability/operation to
  `409 session_stop_runner_unsupported`. A runner known unreachable before send returns
  `503 session_stop_runner_unavailable`. Persist request, authenticated actor, reason, binding,
  expiry and outcome in the existing audit record. The audit records intent and outcome only.
  An unsent record simply expires with no admission hold. If a frame may have landed, report
  `409 session_stop_exit_unconfirmed` and retain request-scoped Attention until observation or
  operator disposition. Once the grant expires, a delayed unadmitted request cannot issue a
  signal. A transport timeout cannot prove it was unadmitted. The public response claims
  `Exited` only with proof for the exact admitted request/generation and no owner.
  Preserve existing receipt fields and add `requestId` and `binding`. Reconciliation must
  never replay the stop. Keep the separate operator-authenticated unconditional stop path.
- **Windows reaper.** Retain dry-run and policy/candidate age limits. Route Windows pool candidates
  through server service-principal minting/audit to the same `VerifiedStop` call. Replace server
  ownership census and raw fallback with the runner decision. An unavailable server/runner,
  missing capability, 403, 503 or unknown result must cause zero fallback kills. Preserve
  Windows exact native-exit correlation and distinguish natural exit from a stop request.

## Reviews and witnesses

“By construction” means the prior mechanism disappears. Each named witness still proves the
production boundary. Method names below are proposed unless an existing receipt is identified.

| Review and finding | Mechanism and disposition | Witness |
|---|---|---|
| R1 `7736e099`, attachment and reassignment missing from operator stop | Needs witness. Runner attachment and claim changes use stop's gate. Protected target classes stay excluded. | `Stop_refuses_protected_or_attached_seat`, `Claim_and_stop_serialize_on_same_seat` |
| R1, structured Blocked recommendation lost on enqueue/crash | Outside stop replacement. Preserve settlement outbox and correlated delivery witness. | `Structured_blocked_note_reaches_the_caller_once_with_parking_disabled` (CP-34) |
| R1, Final receipt rejected after finalization deadline | Needs fresh SHA-validated, bounded rows through receipt finalization. Historical cases are preserved. | Per-slice receipts with phase and source proof |
| R2 `aaa72a66`, missing caller/operator credential and actor audit | Needs witness at both public branches and transport. Preserve actor/reason and exact exit outcome. | `Stop_requires_live_scoped_authority_and_records_actor` |
| R2, browser input before join | Needs witness at join, raw write and reconnect. Runner attachment and write admission share gate. | `Browser_join_and_input_serialize_with_stop` |
| R2, stop-first lost readback permitted reuse | By construction for the DB gap. Runner Stopping owns reuse eligibility. | `Lost_stop_receipt_cannot_publish_warm_claim` |
| R2, missing open/protected/Claude/revision and wrong-exit cases | Needs witnesses at the new runner decisions and public receipt. | `Stop_refuses_protected_or_attached_seat`, `Stop_checks_exact_observation_and_exit_binding` |
| R3 `70f6e07d`, taskless/card/general delegation token authorizes stop | Needs negative witness. Mint only current standing grants or the separate reaper principal. | `Stop_requires_live_scoped_authority_and_records_actor` |
| R3, pre-command crash holds healthy seat | By construction. Audit does not participate in input or ownership admission. | `Unsent_stop_never_strands_two_fifo_prompts` |
| R3, send-now/flush bypasses an unresolved stop | Needs witness with signal issued and reply lost. Runner refuses bytes, compositions remain durable. | `Stop_first_requeues_input_without_writing_bytes` |
| R3, refused browser join stays disabled | Needs witness. Preserve retry and require matching runner attachment before the next keystroke. | `Browser_join_and_input_serialize_with_stop` and existing `SessionTerminal.test.tsx` |
| R3, Windows fallback bypasses audit and misattributes native exit | By construction for fallback. Needs issued evidence and natural-exit negative. | `Reaper_refusal_never_falls_back`, `Reaper_exit_requires_exact_issued_signal` |
| R4 `e5107675`, stale caller waiting on server lock | By construction for lock ordering. Needs runner-side revoked-generation witness. | `Stop_refuses_revocation_after_server_check` |
| R4, stop splits paste/Enter | By construction when both writes use the runner gate. Witness complete prompt. | `Stop_cannot_split_paste_enter_or_delayed_receipt` |
| R4, release commit to wake gap or full hint channel | By construction. No stop-release wake. Keep ordinary queue recovery under fault injection. | `Unsent_stop_never_strands_two_fifo_prompts` |
| R4, replacement generation/host killed or intent flag misclassified | Needs native replacement and exact issued evidence witness. | CP-36 port and `Reaper_exit_requires_exact_issued_signal` |
| R5 `9298edb0`, revoke after last server check | Needs expiry and independent revocation witnesses after token mint, before final runner admission. Include concurrent revoke versus stop, with both orderings and zero signal when revoke wins. | `Stop_refuses_revocation_after_server_check` |
| R5, cardless prompt receipt delayed and stalled phone-home send | Needs separate delayed receipt and send-gate/write failure assertions. | `Stop_cannot_split_paste_enter_or_delayed_receipt`, `Transport_deadline_includes_gate_and_frame_write` |
| R5, cancellation/DB fault after marker strands FIFO | By construction. Inject both failures after audit and before send and prove ordinary worker delivers two complete FIFO prompts. | `Unsent_stop_never_strands_two_fifo_prompts` |
| R5, same-generation Windows warm claim | Needs native witness. Runner counter and claim state change before DB dispatch. | `Claim_and_stop_serialize_on_same_seat`, `Windows_claimed_child_survives_stale_reap` |

## Slices and rollout

Review and land slices in order. Estimates include implementation and focused verification,
with Lines as production diff size estimates. Keep destructive activation disabled until the
last lane's integration and native receipts are clean. Linux means native Linux. Windows
means native Windows with the Windows apphost and actual PtyHost/ConPTY where the witness
claims a native child or signal. Both lanes are presently dispatch-eligible in
`GET /api/session-runners`. `GET /api/runner-defaults` returned revision 2 with the global
default set and no kind overrides. Resolve again at dispatch. Omit `--runner` unless pinning
one host and set `--platform` only to select the required OS.

| Slice and files | Linux and native Windows checkpoints | Two method-scoped controls |
|---|---|---|
| **S1 Runner-owned decision**, 1–1.5 days, 350–550 lines. `src/Antiphon.SessionRunner/SessionRunnerRuntime.cs`, `Program.cs`, `PhoneHomeCommandDispatcher.cs`, contracts `SessionRunnerContracts.cs` and `PhoneHomeContracts.cs`, native helper seams in `PtyAgentRunner.cs`, PtyHost protocol/store. Add protocol and test-only arming with production readiness off. Land before any destructive client. | Both lanes, `tests/Antiphon.SessionRunner.Tests`: `RunnerVerifiedStopTests.Stop_refuses_revocation_after_server_check`, `Stop_refuses_protected_or_attached_seat`, `Stop_checks_exact_observation_and_exit_binding`. Prove positive signal/descendant cleanup with real processes on each OS. | Skip current caller version check → revoked grant signals. Skip seat epoch comparison → stale snapshot after epoch-only change signals when the seat has returned to idle. |
| **S2 Producer admission**, 1.5–2.5 days, 450–750 lines. `AgentTaskDispatcher.cs`, `SessionMessageQueueService*.cs`, `AgentSessionRuntime.cs`, `AgentChannelService.cs`, `SessionTerminalAttachments.cs`, `AntiphonHub.cs`, runner clients and input code. Integrate claim, release, both terminal surfaces and all write producers. Keep stop disabled. | Both lanes, `tests/Antiphon.SessionRunner.Tests`: `RunnerVerifiedStopTests.Stop_cannot_split_paste_enter_or_delayed_receipt`. Both lanes, `tests/Antiphon.Tests`: `VerifiedSessionStopTests.Claim_and_stop_serialize_on_same_seat`, `Browser_join_and_input_serialize_with_stop`, `Stop_first_requeues_input_without_writing_bytes`. Assert both claim orderings, rollback, lost ack and no duplicates. | Drop pending-receipt guard after Enter → old `TurnEnd` admits stop even with current epoch. Publish DB warm claim before runner reservation → stop signals a child already assigned work. |
| **S3 Public route, authority and audit**, 1–1.5 days, 250–450 lines. `VerifiedSessionStopService.cs`, `SessionEndpoints.cs`, `VerifiedSessionStopDtos.cs`, `SessionStopAudit.cs`, authority mutation entry points, `PhoneHomeLiveConnection.cs`, `SessionReconciliationService.cs`, `AttentionService.Leaks.cs`. Switch conditional route atomically with removal of stop-specific server fences. | Both lanes, `tests/Antiphon.Tests`: `VerifiedSessionStopTests.Stop_requires_live_scoped_authority_and_records_actor`, `Unsent_stop_never_strands_two_fifo_prompts`, `Lost_stop_receipt_cannot_publish_warm_claim`, `Old_runner_refuses_without_a_kill`; `PhoneHomeBackpressureTests.Transport_deadline_includes_gate_and_frame_write`. Native integration uses a real isolated runner on the target OS. | Restore audit-based delivery admission → two prompts strand upon pre-send fault. Begin transport timeout after frame write → gate or writer stall exceeds deadline. |
| **S4 Native reaper**, 0.5–1 day, 150–300 lines. `scripts/lib/Antiphon.Nightly/ZombieAgentReaper.cs`, `SessionTermination.cs`, runner client and protocol compatibility hooks, operator docs. Retire the legacy pool-reap consumer and route after version/skew checks. | Linux and Windows, `tests/Antiphon.Tests`: `ZombieAgentReaperTests.Reaper_refusal_never_falls_back`, `SessionGenerationExitTests.Reaper_exit_requires_exact_issued_signal`. Native Windows, `tests/Antiphon.SessionRunner.Tests`: `RunnerSessionGenerationTests.Windows_claimed_child_survives_stale_reap` and the CP-36 replacement scenario. | Restore by-ID fallback on 403/503 → runner call escapes atomic route. Ignore claim ownership on reaper path with a current binding → same-generation assigned native child dies. |

Provision operator-managed signing trust and ship runner/PtyHost first. Keep any existing
reaper invocation in dry-run across the transition. A new runner tolerates old callers
but stays unarmed. Upgrade server next, enable arming only for fresh, fully participating
seats, and use capability plus owning runner boot for every call. Older runners still
serve existing non-stop operations. Verify unsupported, offline, revoked, adopted and
mixed-version path behavior before enabling the route. Upgrade reaper last and qualify
its native Windows outcome before enabling execute. Rollback disables issuance/arming
and reaper execute before binary rollback. Reconcile issued actions by observation.
Never fall back from the conditional route. Activate server and session-runner/PtyHost
builds through the normal release path, then read their live versions and capabilities.
A master plan land has no activation effect.

Delete stop-only `SessionStopAudit` admission queries and prepared/possibly-sent protocol,
`SessionInputAdmission` fences added for verified stop, stop gate in
`SessionTerminalAttachments`, and stop hold calls from dispatcher, queue, endpoints and
runtime. Remove `ReleaseUnsentAsync` wake insertion and the stop-preparation sweeper after
handling historical rows. Drop reaper's ownership census as a kill source, legacy fallback
and Windows-specific legacy runner dispatch only after confirming all callers switched.
Keep shared queue ordering/recovery, terminal attachment UX, Blocked outbox and parking
behavior, general operator stop, non-reaper generation kills and other recovery fences.
Keep audit reason and actor, the native issued/exit correlation and Attention for unresolved
outcomes. Read old audit rows without mutation authority. Settle legacy prepared rows
audit-only as expired, let older uncertain rows remain observable without replay, and
check forward/backward compatibility before dropping admission checks. Existing old queue
rows resume through the ordinary delivery worker once runner state proves safety.

## Existing tests affected

Use the [CARD-1782 impacted-classes table](../../testing-and-build.md#impacted-classes-card-1782)
with the actual slice diff, including fixed gates and required Windows selections. Public
DTOs/routes select `ContractSnapshotTests`. Dispatcher paths select the ref-only composition
and pressure tests and
`DelegationDispatchRecoveryBoundaryTests/C1149_C1150_Statement_budgets`. Count new
claim/release statements and round trips explicitly. `TestTimingOperationLabelTests`
applies if existing phase labels change or new timing calls trigger the row. No planned
schema migration, remote shell function change or new operation label. If any becomes
necessary, include downgrade selector, exact remote-script methods or label-contract
coverage in the affected slice. The plan-only commit has no affected executable tests.

Carry forward existing stop API authorization and eligibility variants, wrong-generation
exit, queue FIFO/readback/uncertainty, Reply and pool tests, and the four CP-25 browser
files. Port marker/lease assertions to runner admission and audit behavior. Retire an
exact selected method only when its replacement checks the same observable invariant.
Round 5 retains 741 server + 60 browser passing executed cases at
`8c87115d5d63eaff66dcb4fa14e2d749c0ef1002`, including CP-35's 14 and CP-34's six.
The 118 low-load repeats add timing/provenance and include repeated cases. These receipts
are regression baselines from the earlier implementation. Keep typecheck/lint if browser
or public client contracts change. Source: Review `9298edb0` and
`/work/review-evidence/task-9298edb0/{server,browser-replay,rebuild}/report.md`.

Retain native CP-36 at `6a41c436d80f709dae9589e26984c74178ee21d9` from task
`7540fb7e`: 1/1 replacement survived, 3/3 prefix guard, 2/2 runner roster guard,
and restored 1/1 after the native mutant killed the replacement. Reuse its registered
`liveness-tests` root from `PtyHostLeakSweep.cs` and preserve
`C1677TempFamilyRegistryTests` and the SessionRunner roster checks. Port CP-36 to the
unified route under its exact name
`RunnerSessionGenerationTests.Windows_reaper_stale_generation_and_host_epoch_leave_the_replacement_running`
and add the independent same-generation warm-claim case. The historical Windows fixture
failure never reached a product assertion.

TestDesign writes the closed checkpoint table, exact method floors and the controls.
Use one exact method for each mutant (expected assertion failure, then restored green).
The proposed classes and methods are distinct within each slice. If grouping ordinary
rows, use `(NameA*)\|(NameB*)` with one escaped Markdown pipe and a star inside every
operand. Verify prefix collisions against the live roster and actual fresh TRX, including
generated parameter cases. Split into exact methods sharing a build when a suffix
would widen selection. Zero tests or a fixture failure cannot satisfy red or green.

## Performance budget

- **Selections and graph.** Per OS, S1 selects the three named `RunnerVerifiedStopTests`
  methods. S2 selects its compound-input method plus the three named `VerifiedSessionStopTests`
  methods. S3 selects its four named API methods plus the one transport method, and S4 selects
  its two portable methods plus both named native Windows generation methods. Budget one red
  and one narrow green per changed boundary during Code. TestDesign binds exact regression
  methods and any required impact rows. Runner contracts/PtyHost/Pty feed SessionRunner and
  the server transport, which feed HTTP, dispatch, messaging, Script/Nightly and browser
  consumers. Keep runner/Pty and server integration in distinct batches. Include the
  targeted terminal/Attention Vitest group when its contract is touched. Save actual
  ProjectReference and downstream closure per affected slice with its manifest.
- **Measured anchors.** On Debian 12 (24 cores), SHA `8c87115d5d63eaff66dcb4fa14e2d749c0ef1002`,
  nearest-rank p95 from retained TRX: CP-35 22.34s (14 cases), CP-1 36.86s (41),
  CP-5 4.00s (125), CP-34 11.57s and 13.03s (six each including lower-load replay).
  Cases in a row are not repeated independent timing trials for the new method. CP-35 row
  executed in 63.67s with a separate 60s slot wait. CP-36 was one native Windows sample at
  the design base, 232s including launch/build/slot, with no comparable per-phase p95.
  The Linux full replay was 38m56s with 300s admission and 549s cold build. Preserve that
  cost and send the run to Debug with checkpoint timings before repeating a broad replay.
- **Planning estimates, provisional.** In-memory barriers under 2s per method, native child
  witnesses 5–25s, server/DB cases 10–40s. Allow roughly 1–3 minutes executed per narrow
  row, 2–8 minutes per slice/OS batch and under 20 minutes end to end including one cold build
  target (runner build 2–4 minutes, server 6–10 minutes), admission (target at most 2 minutes)
  and receipt finalization (target under 1 minute). Split packs to avoid a predicted
  >30-minute run and dispatch Debug for any observed overrun. Sample 10 comparable green
  timings per new fixture/OS in bounded batches, borrowing existing equivalent timings only
  if the phase breakdown matches. Track provisional costs with CARD-1404, CARD-1514 and
  CARD-1531. Start with test watchdogs near 2x the applicable anchor, e.g. 45s for a CP-35-like
  case and 75s for a CP-1-like case. For a comparable narrow server row start near 130s
  execution from the CP-35 sample, separate from build and admission limits. Refine per-test,
  per-row and external-call timeouts to about 2x measured p95 before claiming gate credit.
  Keep any exception documented with the card, measurement and justification.
- **Phase budgets.** For one shared DB run provision 15s container start, 15s readiness,
  5s seed, 12s host startup, 15s migrations, 5s per isolated schema/clone, up to 40s per
  server test body and 15s teardown. Native runner fixture target is 10s PtyHost/build-output
  readiness, 5–25s body and 10s cleanup. Record absent phases as inapplicable and missing
  elapsed values as unknown. Keep container, migrations, seed and app/runner startup once
  per assembly/run where the subject permits it. Isolate by schema/clone and unique temp
  roots, runner, transcript and child identity. The native replacement and boot-compatibility
  methods intentionally use fresh child/runner processes and time their startup independently.
- **Evidence.** Lease all builds and test drivers. Use checkpoint runner per committed
  slice group and keep receipts/TRX, phase JSONL and source validation in the task evidence
  store. Capture load, OS/host, SHA, case names and sample sizes, timings for DB,
  filesystem, runner HTTP/WS send gate/write/reply, local process/exit, PTY and teardown.
  Report slot wait, discovery/build, actual execution, finalization and unattributed wall
  time separately. Share one isolated build per project group and use an assembly-local
  `ParallelLimiter<ProcessSpawnLimit>` on process-spawning methods. Run Antiphon.Tests
  and Antiphon.Agents.Pty.Tests sequentially. Own fake transport stalls and join on teardown.

## Residual risks and handoff

Authorized state changes are serialized locally. The child can act on its own after the
last transcript observation and before the native signal. Accept that narrow race only for a seat
already verified idle, unowned and with no possible admitted input or attachment. Refuse
providers with autonomous/background activity that makes the idle observation unreliable.
The same observation limit applies to a caller's physical process death during the final
non-await region. Observed exit and effective revocation serialize, and no grant survives
a generation change or runner restart. Keep both orderings in the native witness.

Loss of journal acknowledgement, runner reboot, ambiguous claim outcome and unsent
composer bytes can keep a particular seat ineligible. Surface that reason, retain the
generation-bound evidence and allow unrelated work to proceed. A refusal or uncertainty
never authorizes cleanup of a replacement. A workspace edited externally after inspection
also remains a point-in-time observation. Preserve the operator publication/custody
requirement and exclude seats whose workspace has another active owner.

No new task waiting state is introduced. A Blocked session still resumes via Reply or
authorized Continue. It keeps its seat without an automatic release deadline while parking
is disabled. Audit expiry only closes an unsent stop request.

Next stage is TestDesign for this multi-component change. Bind the two native termination
primitives and writer/revocation inventory as activation gates, then write the exact Linux
and Windows checkpoints, floors and controls. Use the plan-only commit for publication.
The inherited candidate has a separate TestDesign bundle conflict with master.
