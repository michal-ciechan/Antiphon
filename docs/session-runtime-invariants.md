# Session runtime invariants

## Task conversation identity (GitHub #111)

For task launches with native transcript tailing, the server sends the task ID and attempt
as runner launch metadata. The runner adds the accepted launch generation to its transcript
sidecar and records each native conversation once per generation when the existing tailer binds
it. Grok uses its deterministic transcript path. The runner session read exposes this history
through the server's runner client. A resumed process gets a distinct generation even when it
continues writing the same native file. Consumers must scope evidence by task, attempt and
generation. A history entry identifies a file and does not copy or authorize access to its contents.

At the final guarded write of a task brief, a warm-seat handoff closes the previous task's byte
range and records a new range at the current native file length. Retries of the same task attempt
and generation keep the original boundary. The runner range API validates task, attempt and range
ID against the sidecar and serializes its read with handoff. A confirmed child exit or settled review
task closes the range. On a resumed process, prior sidecar paths provide the pre-launch offset
where available. A late discovery without a prior offset starts at the observed length, so historical
conversation bytes cannot be attributed to a new task.

The review service reconciles those ranges into bounded, redacted execution artifacts. Each resume
has its own artifact, with partial snapshots updated in place and final snapshots sealed. A graceful
server shutdown takes a last bounded snapshot. Detached children that survive runner or server
shutdown remain partial. Native logs and runner sidecars stay available for reconciliation after
restart. Review artifact retention governs the copied snapshots.

## Input uncertainty (CARD-1892)

A missing Input reply, cancellation or transport failure after readiness is not a
failed launch verdict. Keep the process and runtime ownership alive. A charged
queue attempt retains its generation, transcript baseline and clock with no
delivery verdict; transcript/composer reconciliation owns confirmation or retry.
The rules deadline cannot convert that unresolved attempt into failed-start
cleanup. Confirmed spawn, readiness and provider failures retain their cleanup.
For agents without a composer reader, submitted text in scrollback and a clear
rendered screen cannot resolve an unknown attempt. Never send another Enter or
retype that Sent/null-verdict row from either screen classification, including
the rules row itself. Keep Claude and Codex's existing composer recovery paths.
After InterruptedAttemptAge (80 seconds with production defaults), the next
flush/watchdog pass records a durable Error-level incident in ATTENTION requiring an orchestrator decision,
without changing the attempt or stopping the process. Receipt/attention discovery
continues beyond the retry window and while the session is working. A complete
matching UserPrompt may still confirm the original attempt after that incident.
An operator may explicitly abandon an unresolved Sent attempt through
POST /api/sessions/{id}/messages/{messageId}/abandon with the operator credential
and a reason. Queue and attention expose those rows even when stopped, unstartable
or beyond incident recency. Cancellation and a permanent actor/time/reason audit
commit together under the queue lock. This sends no input and makes no claim that
delivery failed: the message may already have reached the agent. It is never
automatic. A later prompt remains in the transcript and is ignored for the
Canceled row; it does not resurrect or re-deliver that message.
Queue snapshots page pending and unconfirmed rows by `since`/`limit` (50 by
default, at most 100), with `nextSince` and `truncated`; the pending-note body-byte
convention also applies. Attention pages its parked/unconfirmed rows using
`parkedSkip`/`parkedLimit` and returns `parkedMessagesNextSkip` and
`parkedMessagesTruncated`, while preserving the full kind census. The panels
offer next and first page navigation. An abandoned current Grok rules read also
retains explicit attention naming a fresh start (`fresh=true`); that generation
stays closed. A late prompt or rules refresh does not reopen the canceled read.
A new rules generation removes that notice. This is an operator decision, and
listing or abandoning never sends input.
A caller that leaves, for example because its phone-home connection dropped, cancels a
pty-host command only before the first byte of its frame. After that the frame is completed
without the caller, so the text may still be typed; the attempt stays unknown. The write has
no time limit: a healthy host takes no command while its agent does not read the terminal.
A kill or a release ends the commands that wait for such a host, and when the host does not
confirm the kill within its bound, the runner kills the host's verified process tree. A
tracked execution is the exception, because only its own host can prove its end (CARD-2780).
A pty-host that gets a frame it cannot read, or a command without a field it needs, closes that
connection without an error frame, keeps
its session and listens again. After two such connections in a row it waits a quarter of a second
before each next one, and logs only the 1st, 2nd, 4th, 8th and so on (CARD-2785).
When the pipe of a running session is lost and its verified host process lives, the runner connects
again: at most eight attempts, after 250 ms and then twice as long each time up to 8 s, each under
the session's gate for about two seconds at most and never under the workspace mutation gate. A pipe
that is lost again within a minute goes on with the same count. The peer and the host instance must
prove themselves as at an adoption, the lost client is closed first, and the host replays exactly
what follows the last output the runner has, then the exit if there was one. When the host no longer
keeps all of that, the mirror starts again from what it does keep and `SessionAdopted` tells open
terminals to read the buffer. No command is sent again. A stop, a release or the runner's own end
wins over an attempt, and a tracked execution is never reconnected. When all attempts fail, the
session is a held pending row `pty_host_unreachable` (Starting, no SessionExited): the agent is not
killed, the last screen is still served, and the server raises its pending incident. The runner goes
on with one attempt a minute, and the first that succeeds makes the session Running again. When the
host process is dead there is no attempt: the vanish sweep reports the exit, or the session is held at
once if the agent outlives its host. A kill or release still ends the host's process tree, and a restarted runner adopts the host again.
When the agent's own process is dead and the host lives, only the host knows the exit code and the last
output. The sweep then has a held session try once at once, and reports `ProcessVanished` and ends the
host only when that attempt failed. For five seconds after a successful attempt it leaves the exit to
the host's replay (CARD-2785).
While the runner reconnects, and while a session is held, it refuses an input before its first byte
and before any record of it, so the next one is not withheld for an uncertain input. Input answers 503
`herdr_unreachable`, with a text that names the terminal host and the remedy. ConditionalInput answers
the outcome `observation-unknown`, because the server takes an error there for a possible write. The
queue defers on both without a charged attempt. An input under way at the loss stays uncertain
(CARD-2785).
When the confirm loop repeats an Enter and a pty session's runner refuses it with this 503, the loop goes on
waiting for the record within its usual limit, and that Enter is not spent. At the limit the row stays
`Sent` with an unknown result, so nothing types the prompt again without the transcript being asked.
From a Herdr pane the same 503 can follow a write, and ends the wait at once (CARD-2785).
The boot prompt of a card's launch is typed outside the queue. When it is refused like this, the launch
keeps the process and saves the prompt as a queue row: unsent when nothing was typed, or as an attempt
with an unknown result when the body was typed and only the Enter was refused. The attempt waits in
`AwaitingInput`. The stall scan lets the queue deliver a row that was never typed (`Pending`, no attempt, no
verdict), because the stranded-queue watchdog leaves the sessions of cards alone. It has no other row typed: an
attempt with an unknown result may have been submitted. A prompt that is still `Pending` at `StallTimeoutMs`,
whatever was tried, ends the launch, unless the agent was given other work or the transcript shows a prompt within
that time. It does so whatever withheld the input: `observation-unknown` also stands for a screen that is never recognized
and for an input history that an adopted session cannot know (CARD-2785).
The note of a launch is one queue row, also when it is typed at once, and nothing queues it a second time.
While its delivery is neither confirmed nor still pending, the launch goes on and records a warning
incident with the reason `launch-note-unconfirmed` (CARD-2800).
An open launch note (waiting, or sent with an unknown result) belongs to its conversation only. It does not block a
switch to another conversation, manual or automatic, and does not move along: the accepted start cancels it in the
same transaction and keeps its verdict, and the new conversation gets its own note. A resume of the same conversation
leaves the row to the ordinary queue recovery.
An input that a stop refuses before its first byte is not recorded, so the runner's own
knowledge of the session's input stays valid when the stop does not happen.
Input and ConditionalInput use the runtime's per-session gate. A file spill to a workspace
slot takes only that slot's gate for the lease check and file write. Settlement takes
the same gate to record Releasing. A release request also closes spill admission
during deferral. Resize and ClearBuffer take neither gate (CARD-2780). A newer
Resize of a session replaces the one that still waits for its host.
An operation that holds the workspace mutation gate waits at most two seconds for a session's
gate, which such an input can hold much longer. Then a compaction stop answers `busy`, a park
`park_session_busy`, a terminal seat release `PendingDelivery` and absence evidence
`absence_evidence_unavailable`, each without a change to the session. So the mutation gate is
held for at most those two seconds plus the operation's own time. A refused seat release also
ends its qualification: the server repeats a release only with a new observation token. A kill
of the session's own generation and a release do wait, because they end the input. The server
repeats a busy compaction stop with the same attempt, for as long as the configured silence,
and then asks for a decision (CARD-2786). A custody read records its reservation and its seal
under the mutation gate, or answers `Unknown` with `custody_session_busy` and records nothing.
Then it waits for the session's host without the mutation gate, but with the session's gate and
custody lease, for at most 40 seconds or until a stop of the session. That limit does not cover the
helper that ends what a dead host left, which has 45 seconds of its own. A receipt that the host has
saved counts without its answer. No answer is no proof that the host is gone: a sealed Linux
execution whose host still runs answers `custody_host_still_present`.
A reservation gets its directory in the custody store in one rename, with its binding in it,
because every launch reads all reservations and takes a directory without one for a corrupt
store. It is prepared in `verification-custody.staging`, which nothing reads (CARD-2791).
Retention remains serialized with Launch/Mirror and
keeps its live/recent-use and holder checks. Slow workspace gate owners log their
operation, request identity, wait and hold milliseconds after releasing the gate.

## Exit evidence (CARD-1619; combined qualification pending)

Process exit evidence consists of an actual nullable code and a separate nullable
signal: null is unknown, zero is observed without a POSIX signal, and a positive
signal is an observed Linux signal. A zero legacy code does not prove success or
self-exit. Newly observed unsolicited signals fail the session and its agent;
already authorized policy stops and CPU-spin reclamation retain their resumable
stop semantics. Memory kills fail. Only a report can supply a task outcome.

Protocol adapters return compatibility -1 for a positive signal or missing code,
otherwise the actual code. Persistence and launch-cleanup ownership read the
structured observation, never that compatibility value. PtyAgentRunner.Exited
retains the actual integer. Unknown replay cannot erase complete evidence, and
generation/time/first-source guards remain mandatory.

The reconciler compares an ended session's stored evidence with the runner's snapshot before it locks the row, and
skips the lock only when the evidence rule would change and refuse nothing. Every other row is decided again on the
locked, reloaded row. A row that changes after the comparison is compared afresh by the next pass.

Dispatcher, attention, supervisor, attempts and diagnostics describe the signal,
a known normal code, or unknown evidence. ProcessExit is an observation source,
not proof of a voluntary exit. A stored server stop request proves a request only.
Known signals are attributed to Antiphon's matching request only when the actual
issuer retains successful attempt evidence in memory, bound to the accepted
generation, issuer boot, host instance and target PID/start (or custody identity).
Live host replay is checked against the connected host and child. Disk/manifest
loads always become RecoveredUnverified, even when a planted file says LiveIssuer.
A new process cannot rebuild issuer authority from that file. An observed policy
cause alone cannot create a server request for a known signal.

ProcessStopIntentStore publishes requested and issued/failed under its memory gate.
Custody/helper operations run between those publications with the shared gate released;
an unrelated stop or observer never waits for their helper. Direct signal publication
remains atomic with exit observation. Retention evicts the oldest request in FIFO order.
Only after releasing that gate does it offer diagnostic IO. TryRecordAsync enforces 100 ms from offer, including queue
wait, on an injected clock. One worker and one pending snapshot bound each owner's
IO; an expired in-flight writer remains owned and rejects additional work until
it returns. Stop, observation and shutdown never await it. Timeout does not cancel
kernel fsync. Failure/timeout/saturation leaves the record nondurable and logs once;
it cannot revoke matching live issuer attribution. Fakes release and join stalled
writers in teardown. A normal-exit race or failed call cannot become an issued kill.

Durable diagnostic writes use create-new, WriteThrough, Flush(true), atomic rename,
and Linux directory fsync. The ordinary host manifest's file flush alone does not
supply directory durability. Recovered files remain untrusted regardless of their
durability claim. Qualified text says either matching stop request recorded or stop
record not durable; server request alone says sender unconfirmed; a planted record
says sender unconfirmed (untrusted stop record). Host-target and helper-target stops
never substitute for child wait evidence. Linux disposal records the existing
master-close/SIGHUP as an unobservable request, and closes before joining the reader.
Refused/unobserved Linux PID stops retain their existing owner/sidecar and stop debt.
Only observed process exit or existing custody accounting discharges that debt.
Herdr Linux child stops require the persisted boot ID and `/proc/<pid>/stat` field 22
start ticks, parsed after the final parenthesis of comm. UTC Process.StartTime is not
a cross-process Linux identity. Missing legacy, unreadable or mismatched identities
refuse the PID kill with a warning and retain ownership. An issued SIGKILL gets at most
one second of OS exit observation before it is treated as unobserved.

Exit codes and diagnostic records supply no new
custody, janitor, terminal-seat or stop-debt release authority. Windows native
spawn, kill and signed exit-code behavior remain unchanged.

CARD-1521: a queued Delegation Codex task-brief pointer requires the complete
normalized pointer in the current bottom composer before any submitting Enter.
Recheck after the existing settle window. A complete UserPrompt beyond the original
attempt baseline and in its accepted generation remains delivery authority.
Partial/ambiguous consumption retains the typed attempt and holds later input,
including canceled/capped rows; it is not a refunded pre-type attempt or proof of
a boot wedge. Reconcile receipts first, then allow Enter-only recovery only from
a complete idle composer. A positively changed generation can take the ordinary
first-write path. Other providers and ordinary messages retain their existing rules.

## pty-host rendezvous and peer proof (CARD-1653 S2)

Two runner settings, both default off. With the defaults the pipe names, the client
`PipeOptions.Asynchronous` and the frame order are unchanged, and launch skips the peer probe. Forced stops and legacy adoption use the independent
checks below in every mode.

- `SessionRunner:PtyHostSocketDirMode` = `Legacy` (default) | `Owned`; `SessionRunner:PtyHostSocketDir`
  overrides `<PtyHostDir>/sock`; null, empty and whitespace-only (an empty environment variable
  binds `""`) mean unset, and a trailing separator is dropped before the length bound. A setting
  that names no directory (an embedded NUL) fails an Owned launch as `pty_host_socket_dir_unsafe`
  and is never read by adoption in a way that can throw. Under Owned a new non-custody Linux launch binds
  `<sock>/<id:N>`. The launch first proves the directory: owned by the runner's euid, mode exactly
  0700 (an owned wider mode is tightened and re-read), not a symlink, every ancestor (a symlinked
  ancestor is resolved) owned by the euid or root and not group- or other-writable unless sticky,
  and `<sock>/<32 hex>` within 107 UTF-8 bytes. A failure is `pty_host_socket_dir_unsafe` or
  `pty_host_socket_path_too_long` before any host is spawned; there is no `/tmp` fallback.
  Custody launches keep `PtyHostProtocol.PipeNameFor` (the custody ledger pins it), and Windows
  keeps `antiphon-pty-<id:N>` in every mode (Owned logs one ignored line at startup). The
  adoption sweep runs the same directory check as a diagnostic only: adoption is proven per path.
- `SessionRunner:PtyHostPeerCheck` = `Off` (default) | `Observe` | `Enforce`. After connect and
  before the hello the client asks the kernel who is behind the pipe: on Linux the socket file must
  be a socket owned by the euid (checked before connect, and again after a connect that waited for
  an absent file) and `SO_PEERCRED` must name the expected pid and the euid; on Windows Enforce
  adds `PipeOptions.CurrentUserOnly` and `GetNamedPipeServerProcessId` must name the expected
  pid. The expected pid is the host this launch spawned, or `manifest.HostPid` alive at its
  recorded start for an adoption. Unreadable credentials are unproven, and so is a proof step that
  throws (a socket-file probe, the peer reader or the start-time liveness read): no configuration
  value or probe fault may make the adoption sweep kill a live host it has not proven (D-1).
  - Enforce writes nothing to an unproven peer, not even the hello, and ends that attempt. A fresh
    launch fails (`pty_host_peer_mismatch: launch refused for session <id>`) and tears down the
    host it spawned. An adoption refusal (`pty_host_peer_mismatch: adoption refused for session
    <id>`) never kills `manifest.HostPid` or deletes its manifest: the session is a held pending
    row `pty_host_peer_unproven` (Starting, no SessionExited). The vanish sweep releases it as
    `Exited/ProcessVanished` once the host pid is dead at its start, exactly as S1's
    `pty_host_identity_unproven`. A protocol failure also holds the row. Only a stop or release can authorize a forced stop.
  - Observe connects anyway and logs `pty_host_peer_mismatch (observe): session <id>` once per
    connect. Windows Observe does not set `CurrentUserOnly` (it would refuse, not log).
  - Under Owned, adopting a host still on `/tmp/antiphon-pty-<id>` logs
    `pty_host_legacy_socket_path: session <id>` once; it gets the same checks and is never
    refused for its path.

Every line names the session and a fixed token only, never a claimed pid, uid or path. Returning a
flag to Off or Legacy is a runner restart; no host change is involved. S2 changes no protocol
message, host code or manifest schema. Witnesses: `Card1653SocketDirTests` (Linux),
`Card1653PeerCheckTests` (portable).

### Forced stops after adoption (CARD-0829)

The liveness window selects reconnect candidates. After the workspace and custody
census, the runner contacts the hosts concurrently. Each attempt gets five seconds
for connect, greeting, status and attach together. Startup then releases the API even
if a host never replied. An unproven or silent host retains its manifest, its session
id and a visible Starting row with Pending set to `pty_host_stop_unproven` or the
specific peer or identity reason. The liveness sweep retries unbound holds under
the session launch gate. Repeated resync replies hold the session as
`pty_host_attach_resync` even after a verified greeting. Adoption never stops a host.
Absence or a different recorded kernel identity releases the hold, removes the
manifest and publishes one exit. An unreadable record holds its file id as
`pty_host_manifest_unreadable` until a sweep can read it or an explicit release clears
it. The row's PendingMessage and the server incident describe recovery. A runner
shutdown only detaches. Workspace conflicts and verification
custody keep their separate admission and release rules.

Before a forced stop the runner matches the host executable, generation and exact
session argument. Windows pins the process handle and checks boot identity and
UTC creation time. Linux checks boot ID, PID namespace and kernel start ticks.
A current unbound Linux host serves a separate same-user socket named by its
instance in the session socket directory. The runner checks the connected peer
PID. The host checks the session id, stops its terminal and gives itself 500 ms
to exit even if a terminal write blocks dispatch. A bad request leaves the
listener available.

Hosts from 746d22b4e9 have no HostIdentity. For a connected session the runner
captures the generation after matching the socket's kernel peer, session and
instance. For an explicit stop or release of a held session it can read the
kernel peer PID directly from the listening socket even when the host cannot
greet it. A conflicting greeting rules out that shortcut until adoption succeeds.
The same executable, generation and session argument checks still
apply. No legacy manifest is upgraded. On Linux 4.15 a private pipe's F_SETOWN
binds the target before verification. Only a verified stop enables notification.
An agent can ignore terminal hangup, and the watchdog can beat teardown. A
separate child stop requires proof of a direct child of the verified live host,
with the captured generation for legacy sessions. A failed stop retains the
row and manifest. A host exit alone does not prove a child exit.

## Ceiling supervision (CARD-1610 S2)

The role ceiling pauses while Blocked (CARD-1081). Within the current dispatch,
a Blocked or Conflicted event opens a pause and the first accepted blocked
answer closes it. Duplicate openings, overlay replies and incomplete intervals
earn no additional credit. Earlier work still counts after Reply. Rearming and
the 720-minute caller cap use the same charged time, including Working holds.
The latest-turn clock, model and tool clocks keep their own origins. A change
of task revision during the transcript pull or before the locked hold decision
defers the decision to the next sweep.

Attention reports the latest block at 60 minutes and promotes it at 360 by
default, even without a seat. A repeated conflict can refresh the displayed
age within one continuous pause. These thresholds never stop or release a
session. With parking disabled there is no automatic release deadline.
With parking enabled the existing publication and conditional release rules apply.

A confirmed Working task at its role ceiling stays Working and counted. Its typed,
attempt-bound ceiling episode is separate from Blocked and ordinary question parking.
No failure, completion, workspace release, pool-idle mark or delegate input follows a hold.
The real 20-minute model-wait and 90-minute tool deadlines continue to apply and a breached
phase wins over a larger ceiling fraction. Boot remains detection only. An unavailable,
incomplete or wrong-generation transcript observation defers the ceiling decision.

Typed Reply carries only ceilingAction, episodeId and optional extendMinutes. Continue
re-arms one original ceiling interval from max(elapsed, next bound), clipped at 720 total
elapsed minutes. Extend refuses a bound above 720. At that cap the task stays held and
counted until Cancel or an authenticated operator Extend (1..240 minutes, bounded reason)
re-arms elapsed+minutes. A caller-supplied origin or boolean grants no operator authority.
The next breach holds again. These decisions preserve the report floor and send no input.
Ordinary reports settle a hold normally; Cancel and Retry retain their explicit stop authority.

The question and ceilingHold DTO expose the transcript tail, age and nullable phase clock.
For tails without a phase clock they explicitly say the ceiling is the only deadline.
S2 persists a separate CeilingParent notice obligation. S3 recovers that note, FailureDelegate
and LateFailedParent through the existing completion worker and WhenIdle queue. Each purpose
has its own queue identity and complete UserPrompt receipt beyond the recorded recipient floor;
Sent, queue admission and another purpose's completion stamp never establish Told. Retry,
settlement, episode and generation checks run again before queued input. Unavailable identity
retains visible debt. Historical rows without an original accepted generation require manual
triage; a current session row cannot supply the missing historical coordinate.

Failure writers save the delegate obligation with their Failed event.
When the delegate's own report settles the attempt as Failed, that event
already has a report. The FailureDelegate notice is NotApplicable
(CARD-2949). A server-initiated failure can still ask a live delegate for
its report. At session exit the queue cancels a stranded self-notice and
ends pending delivery without marking it Told. Parent notices are separate. The independent bounded
report scan continues after the delegate notice is Told and can read an ended generation's final
stored window. A complete later report produces a separate parent triage note with source range,
digest, lineage facts and next=decide. Failed, its reason/result/completion time and stage outcomes
stay unchanged. No report-forwarding path settles, retries, lands or reserves a handoff.
Unresolved notices retain their source, recipient transcript, queue row and task tree.

Report watches have a separate retry clock: 1, 2, 4, 8, 15, 30, then 60 minutes
between scans (the completion worker checks due work on its existing 15-minute sweep).
After an authoritative ended source's final stored transcript window is scanned, the
watch closes durably. Unknown historical identities are not watchable. Closed watches
consume no scan slots and confer no retention protection; independently pending parent
triage/delivery debt still retains its evidence. A resumed generation is a successor:
it never reopens the predecessor watch or supplies its accepted identity. Cancel commits
under the queue gate, then releases that gate before post-commit seat/workspace release.

A held result whose card/role has a successor since dispatch uses next=decide, including a
replacement created before the hold or one already terminal. Missing card lineage also needs
a decision. Handoff recording and child admission recheck under their existing card/handoff
locks; no new card lock is acquired inside the runtime session/task save fence. Detection,
notices and recovery grant no stop authority. S2/S3 must land together after verification.
S2 alone is not an activation boundary. S4 dispatch budgets, client controls and Deploy
changes remain separately ordered after their prerequisites.

## Deferred transcript effects (CARD-1259)

CARD-1574 receipt-readiness observation is separate from catch-up's "new rows"
result. It requires coverage through the reported stream end for the accepted launch,
the same physical standing owner and current agent pointer, unchanged route/store,
and committed persistence under the session write lease. The commit transaction
rechecks launch ownership under the session row lock. Ready returns the stored
transcript baseline, including zero for empty history; duplicate replay can be
Ready without adding rows. Behind and unsupported/unknown snapshots can still
ingest positive receipt evidence. Only a complete current binding qualifies absence. The observation's
five-second cancellation budget returns Unknown; caller cancellation propagates.
This observation grants no input, failure, kill or seat-release authority. A standing Claude resume note is one immutable keyed System queue row for its
normalized launch generation, committed before input without waiting for replay.
While that obligation is unresolved, queue flush, Now, SendNow and interrupted
recovery pull and persist readiness and reconcile the original attempt before
Working or additional input. Only a complete UserPrompt above its stored floor
confirms the note; screen and queued-command evidence do not. After confirmation
and grace, Behind/Unknown defers the negative verdict and preserves the original attempt
coordinates. A clipped UserPrompt that identifies the note on the final pull parks
that attempt as Truncated, even while Behind. Absence handling must preserve the park
and cannot restart the session over that note. Every receipt poll, including confirmation and grace, records a deduplicated
Attention incident on the first hard page refusal while holding input and recovery.
Attention, queue arbitration and retention use the exact active launch key and queue note ID
to associate the outstanding note with its incident. A complete matching
UserPrompt, cancellation of the Pending note, or the audited abandonment of the unconfirmed Sent
attempt resolves the hold. Restored reader readiness alone leaves the hold in place.
New launch notes carry a nonce in the queued body. Existing notes preserve their exact stored body.
Ready absence retains the existing Working/AlwaysOn/generation recovery brakes.
Observation timeout is a temporary deferral, never launch cancellation or seat
release. A resumed-note launch contains its final queue flush failures. Receipt
matching carries the keyed row contract explicitly; repeating a settled note's text
in an ordinary send does not activate it. Interrupted resume-note discovery has
no age expiry and includes capped attempts for receipt reconciliation only. Local
command opening Esc and watchdog direct sends obey the same pre-input fence. Both matching product components require activation qualification.

Receipt reads opt in to runner transcript paging with `page=1` on HTTP and phone-home
and reuse `since` and the opaque runner stream ID. Each bounded page contains up to
512 complete rows within a 4 MiB JSON budget. The page gives its starting cursor and the
observed stream end. A stale cursor restarts at page zero. The server advances its
process-local cursor only after a gap-free page is committed under the current owner,
launch, route and state-store fence. A server restart or state reload replays bounded
pages. A failed page write discards the receipt cursor and restarts catch-up at page zero.
A complete replay must cover the failed read's parsed file position before it can qualify
absence. An unverified write or a complete snapshot that cannot cover that position holds
the note for a matching committed UserPrompt or an audited decision. UUID-less rows use the
same source identities as ordinary transcript ingestion. Each observation reads up to
eight pages within the five-second budget. The runner measures rows whose encoded size is ambiguous with
the transport's JSON encoder. An oversized row is refused intact. Per launch, stream and cursor,
refused reads back off by 5, 10, 20, 40, 80, 160 and then 300 seconds. Legacy transcript requests retain
their full or delta response shape. A legacy unpaged receipt read preserves a retained write fault
through an all-duplicate replay. The receipt payload cap is 4 MiB for active HTTP and phone-home reads.
A phone-home close in flight for a receipt read reports the same refusal. Upgrade the runner first so cold and invalid cursors
can use bounded paging as soon as the new server starts.

Transcript ingestion commits each stored row and its `SessionRuntimeAction` in the
same transaction under the session write lease. UI publication, queue confirmation,
compaction recovery and reply routing run after the lease is released. Catch-up and
blocked-exit admission must not await those effects. Stored transcript rows remain
the delivery and working-state authority; the binary UI projection delta restores
display payloads only. A safe stub retains a separate manual-compaction scheduling
flag, which never overrides the stored working-state gate.

**UUID-less transcript records (CARD-2748).** A runner sequence can fall into a gap
below the stored maximum. Replaying that sequence must not append a new copy on every
pull. The existing per-session identity table stores one SHA-256 key alongside each
new UUID-less row, including individual saves and clipped stubs. The hash uses the
sanitized source before clipping. The first 512 keys share the ingest prelude, with
one lookup per additional chunk. A UUID still identifies a row together with its kind.

All keys include kind, UTC event time at database precision, parent, role and every
normalized payload field when present. Except for the existing queue keys, include
the preceding part's kind and UUID or its own content key. This distinguishes two
adjacent identical parts. Each UUID starts a fresh chain. A full snapshot starts
from scratch. Consecutive live events and verified successive receipt pages carry
one preceding key across the split. No following record is needed at the live edge.

| Source without a UUID | Distinguishing payload in addition to the shared fields |
|---|---|
| Claude `TurnTitle` | Title and preceding part. Measured titles lack a timestamp. |
| Claude `QueueEnqueue`, `QueueDequeue`, `QueueRemove` | Operation kind, time and content retain the CARD-2395 encoding. Identical operations at the same instant collapse. |
| Claude or Grok `UserPrompt`, Claude `QueuedUserPrompt` | Prompt text and preceding part. Grok uses agent milliseconds, falling back to whole seconds or no time. |
| `ToolCall`, `ToolResult` | Tool use ID, name, input, result text and error flag as emitted. Grok joins a result by call ID. |
| `AssistantText`, `Thinking` | Text, API call or Grok segment ID, usage, model and any API error fields. Grok coalesces chunks before ingestion. |
| `TurnEnd` | Stop reason, call or segment ID, usage, model, diagnostic and error fields. |
| `CompactBoundary` | Boundary text and any usage. Other UUID-less kinds also use every normalized field and the preceding part. |

The server cannot distinguish two independent records with identical normalized
fields and identical left context. This includes truncation by a normalizer and
isolated arrivals with no known predecessor. Losing that context can also make a
later complete history supply a different key. The existing sequence guard still
protects rows already at their source number, including legacy rows with no key.
It can suppress a new record on a reused occupied number. No backfill or rewrite
runs. A legacy row in a gap may be appended once before it has a durable key.
Codex supplies a synthetic UUID and the server gives restart boundaries a UUID.

The six-hour alert maintenance pass checks the highest stored sequence of each
ended session when alert routing is enabled. `CreatedAt` is that row's arrival.
An arrival within the last 24 hours and more than an hour after the end raises
one `late-transcript` warning, retained while the session exists. An older arrival
stays silent. A sweep raises at most three of those warnings. More than three
become one warning naming the count and the three sessions with the highest
stored sequences. Each session still has one warning. The warning never changes
session state.

Four hosted workers consume at most 128 session hints; ingestion uses nonblocking
offers. Durable discovery uses 128-session keyset pages, startup/overflow wakeups
and a one-second injected-clock backstop. Failed phases retain their action and
retry after 1/2/4/8/16/30 seconds. Session/transcript retention excludes outstanding
actions and rechecks under the transcript mutation lease. Host registration stops
the event pump before joining the action workers; a shutdown deadline does not
release an owner while its external effect is still running. This remains a
single-server-writer design.

Queue-phase deferrals use that same capped retry schedule. A Pending queue row
alone is not a reason to retain a transcript action: capped attempts, terminal
sessions, failed rules and policy-held input finish the queue step without typing.
Working on a Running session, unfinished routing and temporary transport, Herdr
or rules barriers can defer it. A newer routed boundary/status request replaces
an older deferred queue wakeup even before its due time. Replacement completes
the older boundary's finished notification and preserves its separate late-confirm
publication phase; narrow requests do not publish SessionFinished. Input attempts,
transcript confirmation and the 30-second delivery window are unchanged.
Typed review handoff actions retain their original identity through acknowledgement;
they are not coalescible boundary/status wakeups. A newer routed queue request can
execute a deferred typed handoff before its due time through the normal queue
path, preserving all delivery gates and late-confirm obligations. If the recheck
still defers, it persists the normal retry and ends the drain page without a
continuation. Without a newer request, the capped backoff remains unchanged.

Deferred task actions capture the task ID and attempt at admission. The action
entry point checks that identity and session generation; its database context
rechecks the attempt, original status/token and generation under row locks over
each save. Catch-up uses this same failure-propagating entry point and its stored
frontier. A replacement attempt cannot inherit a previously admitted report.

**Database lock order (CARD-1600).** Every transaction that takes more than one
of these locks takes task rows first, then session rows, then capacity provider
locks. Within a kind take ascending IDs (provider kind for advisory keys).
Skip absent kinds. Count foreign-key checks and writes in a shared save, including
changes staged by the caller. Explicitly lock before the first write or provider
acquisition when batch order would invert the sequence. Check ownership after
waiting. A fresh Check start moves only still-active assignments it reserved.
Reserve task and session rows for non-key writes with `FOR NO KEY UPDATE` so foreign-key checks can still take `KEY SHARE`.

The session reconciler finishes its runner inventory and refresh calls before taking any pass 1 reservation.
It processes live closures and terminal evidence together in session ID order. Each correction owns one short
transaction in the hosted sweep. After locking, reload and compare the generation, status and runner binding.
Leave changed rows for the next sweep. A failed write must leave no tracked changes for a later save.

A census reset sends retire before opening its write transaction. It commits
the admitted task and session failures, incident and retirement stamp together,
then updates the directory. If the runner acknowledged retire and that transaction
fails, repeat apply with the same operation ID on the same server before the
original 15-minute expiry. This retries only the database work for that drain,
even after disconnection. It cannot send retire again or fail replacement
attempts or generations. Success consumes the ID. Restart or expiry loses the
in-memory acknowledgement and requires a fresh operator assessment.

Direct channel replies retain their original route, accepted text frontier and
pending publication range on the source queue rows. Trailing text recovers from
those rows after restart. A completed producer failure releases only its own
pending range; acceptance followed by an acknowledgement failure retains an
uncertain range and never authorizes automatic replay. An open direct tail keeps
its queue/transcript evidence. Uncertain claims are excluded before selecting the
bounded recoverable-root page. A complete terminal snapshot must be persisted and
its final suffix published before closing the tail; closure rechecks terminal
generation after publication. Incomplete or stale snapshots retain the evidence.
Queue pruning rechecks eligibility while holding
the same mutation lease as transcript/action admission.

A failed channel reply does not hold the other phases (CARD-1422). Every other
failed phase still retains its action and holds this session's later actions in
sequence order, as above. When the channel phase (4) throws, the coordinator saves
a separate `channel` debt row (same sequence, attempt 1, capped retry) together
with the action's phase advance, so review routing, task settlement, refinement
confirmation and catch-up still run. A route action that reaches phase 4 while
earlier channel debt to the same destination is owed does not dispatch: it saves
its own debt row behind it, keyed by the turn's conversation (a turn that
addresses several conversations writes a null key and waits for every
destination). A machine-turn follow-up resolves that conversation once, as the
chat the follow-up publishes to: unified recovery uses the channel context
established before the injection, and the default path uses the newest channel
chat at that resolution. The debt row carries the key, and a later retry
publishes to it (CARD-1454). Late-confirmed sources for a different chat merge
onto that row and do not clear its key; the row still waits for those sources'
destinations as well as its own (CARD-1826). A row written before CARD-1454
still carries the chat that was newest at the time. With unified recovery on,
a retry of that pre-deploy row uses the stored key rather than the pre-injection
chat, while the reply handle still comes from the pre-injection chat. Only rows
live across the deploy are affected (give-up default 10 minutes); they drain or
expire, and nothing rewrites them. A route action with no publishable
boundary saves no debt. Only the earliest debt row per destination runs, and only
when due, so replies to one chat publish in transcript order while other chats'
replies flow (CARD-1434). A failed debt retry pushes later debt for a destination
it still owes to its new due time and does not end the drain page. The queue phase does not
wait for channel debt. A late-confirm publication that finds same-destination
debt owed at or below its sequence, or that fails, becomes debt at its own
sequence carrying the late-confirmed ids, so later queue actions proceed
(CARD-1433). A debt row that reaches `ChannelBridge:ReplyDebtGiveUpAttempts` or
`ReplyDebtGiveUpMinutes` (the time bound after at least one failed attempt,
counted from row creation) is
abandoned: its open correlations are settled with a Critical `ChannelReplyLost`
(`PublishFailed`) and the row is removed so later replies to that chat flow
(CARD-1434). A row whose correlations are already settled is still removed, with
a Warning that names the sequence (CARD-1455). `PendingReplyTtlMinutes` remains
the backstop. Retention excludes a
session only while such a row exists. Replay stays idempotent through the
dispatcher's existing claim and pending-range rules.
Pinned by `AgentTaskCatchUpSettlementTests.catch_up_settles_even_when_channel_reply_dispatch_throws`,
`AgentTaskCatchUpSettlementTests.a_throwing_settlement_phase_still_holds_the_later_actions_in_order`,
`SessionRuntimeActionRecoveryTests.C1422_failed_channel_reply_is_retried_in_order_after_the_dispatcher_recovers`,
`SessionRuntimeActionRecoveryTests.C1435_owed_channel_reply_does_not_hold_next_message_delivery`,
`SessionRuntimeActionRecoveryTests.C1435_late_confirm_publication_waits_for_an_earlier_owed_reply`,
`SessionRuntimeActionRecoveryTests.C1434_a_failing_reply_to_one_destination_does_not_hold_another_destination`,
`SessionRuntimeActionRecoveryTests.C1433_a_waiting_late_confirm_does_not_hold_later_queue_actions`,
`SessionRuntimeActionRecoveryTests.C1434_exhausted_channel_debt_is_reported_lost_and_later_replies_flow`,
`SessionRuntimeActionRecoveryTests.C1454_machine_turn_debt_follows_the_chat_it_publishes_to`,
`SessionRuntimeActionRecoveryTests.C1826_mixed_source_machine_note_keeps_its_own_chat`,
`SessionRuntimeActionRecoveryTests.C1455_time_bound_abandons_aged_debt_after_one_failed_attempt`,
`SessionRuntimeActionRecoveryTests.C1455_untried_aged_debt_keeps_its_one_attempt`,
`SessionRuntimeActionRecoveryTests.C1455_abandoning_settled_debt_is_a_warning`
and `ChannelMachineTurnTextTests.C1434_give_up_minutes_above_the_ttl_is_refused`.

Implementation and qualification status, including remaining routing/recovery
work, is recorded in
[the continuation evidence](superpowers/plans/2026-10-15-card-1259-code-s2-s4-evidence.md).

## Stale Working transcript recovery (CARD-1205 S4)

`StaleWorkingTranscript` defaults to enabled, interval 120 seconds, poll 15,
probe timeout 10, four workers and page size 128. T28/T29 in
`StaleWorkingTranscriptWatchdogTests` bind startup validation and settings limits.
T18/T19 bind configured monotonic evidence age, independently of UTC changes;
T20 protects that age from keepalives, cache reads, queue attempts and another
session's transcript activity. A successful checked Working observation refreshes
the age. Unknown retains debt. The first Unknown retries at the poll (T24).
Each further consecutive Unknown doubles that wait, at most three times, and
the wait never exceeds the interval. With the defaults that is 15, 30, 60,
then 120 seconds. Checked Working and recovered idle clear the streak. A new
directory entry, including a generation change, starts at streak 0.

CARD-1969 reads each probe observation as one snapshot: a stamp of the maximum
sequence, first row id, top row id, and whether the session is longer than the
64-row tail, plus those newest 64 full rows (`rt.recovery.observe`). The
frontier is the newest activity row inside a 512-row window. When the tail has
no activity and the session is longer, the probe walks older rows in keyset
pages of 64, selecting id, sequence, kind, timestamp, and the first 80
characters of text (`rt.recovery.frontier`), and stops at the first activity
row or at 512 rows including the tail. It does not read the whole session. An
in-place update or a replacement at the same sequence inside that tail is
observed. A delete below the tail is not. The probe does not treat a
`UserPrompt` as present or absent below the tail. Transcript-confirmed
`UserPrompt` evidence remains the delivery verdict.

The independent hosted driver reconstructs cold local Running Working sessions
from durable rows (T26/T30). Discovery and reconciliation each read one bounded
page; fair queued work is capped with the 1024-entry directory (T21/T23/T34).
T22 protects the worker cap and old-generation ownership until its probe joins.
Due/result logs identify the session, generation and server epoch; warnings expose
Unknown, discovery failure, overflow, deferred capacity and overdue owned work
(T18/T21..T25/T31). T25 binds shutdown joining a non-cooperative save.

For an already tracked session with a free worker, the nominal allowance is
I + P + D + B (145 seconds plus pass/commit delay with defaults). Here I is
IntervalSeconds, P is PollSeconds, D bounds the duration of one complete scheduler
pass, and B is ProbeTimeoutSeconds plus a bounded extra commit/join delay C.
Workers are replenished only once per pass, followed by the host's P-second delay.
For stable admitted N <= 1024 sessions with no generation churn, overflow or
non-cooperative owned operations, let K = ceil(N / MaxConcurrentProbes).
The conservative backlog completion allowance after its first admission is
(K-1)*(B+P+D)+B, not K*ProbeTimeoutSeconds. With defaults and D=C=0 this is
(K-1)*25+10 seconds. Discovery of L local Running candidates (including idle
candidates) adds M*(P+D), where M=ceil(L/PageSize) from an empty startup cursor,
or ceil(L/PageSize)+1 for a full arbitrary-cursor cycle. A conservative combined
allowance is I + M*(P+D) + (K-1)*(B+P+D) + B; cold startup need not wait I.
These formulas assume bounded successful scans and cooperative probes with a
bounded commit delay. Without finite D/C, or above directory capacity without a
free slot, there is no finite completion bound: retain and log visible debt.
T62's real hosted fake clock checks the poll-refill term using the actual defaults;
it does not certify arbitrary I/O latency or complete recipient delivery.

Recovery uses the S3 checked generation/frontier operation. Checked idle schedules
the existing coalesced completion flush outside the commit lease (T33/T61), even if reconciliation removed the directory entry before the probe returned; the normal
worker rechecks idle. T35 checks durable boundary/status and runner operation
spies for Working, Unknown and evidence-backed idle. This backstop does not create
a seat-release policy. T27 binds the explicit disabled-bound warning when either
this setting or SessionRunner is disabled. S5 owns complete recipient receipts.

## Runner workspace slots (CARD-0824 S1)

Both halves ship off: the runner's `PhoneHome:WorkspaceSlots:Enabled` and the server's
`Delegation:WorkspaceSlotsEnabled` default to false, and either one off keeps the per-task
`task-<id>` mirror request and its handling byte for byte (`C0824_FlagOffMirrorRequestUnchanged`,
`C0824_FlagOffRunnerKeepsTaskMirror`). The runner advertises `workspaceSlotV1` only with its flag on.
With both on, a Worktree task's mirror request carries `slot: true` (and `cold`) and the runner leases a
reusable directory `<allowed>/worktrees/ws-NN` from its pool (`RunnerWorkspaceSlotPool`, ledger
`<allowed>/workspace-slots/ledger.json`).

- A lease always yields exactly the requested SHA on the task's own branch with a clean tracked and
  untracked tree. Only native build output (`**/bin/`, `**/obj/`, `**/node_modules/`, `client/dist/`)
  and, on Linux, the CLI's build cache (`bin-launcher/`) survive a warm reset; an untracked file planted
  inside a kept `bin/` survives too (Q-3, accepted). A kept CLI build runs only with the content it was
  published with ([The CLI entry](testing-and-build.md), "Kept between tasks").
  The slot's previous state is never a base: the server resolves the SHA as before.
- CARD-2682. On ordinary settled Linux phone-home release the runner can select a
  `trim` reset after custody and evidence retention. It adds only real, outermost
  `bin/` and `obj/` directories that Git reports as exactly ignored. It preserves
  `node_modules`, `client/dist`, output containing dependencies or multiply linked
  files, and the ordinary warm keep-list on a held or unreadable qualification fence.
  A requested cold reset takes precedence. Terminal-inventory
  release, direct slots and lease checkout never select a trim.
- CARD-2908. When a settled slot fits its pool share but exceeds twice
  `SlotBytesEstimateGiB`, release trims just the eligible `bin/` and `obj/` roots
  under `tests/`. At twice the estimate the slot stays warm if it fits its share.
  The existing pool trim still applies above the share.
- Each slot gets an equal share of the budget left after reserving one slot estimate
  and open quarantines, divided by the larger of the active population and the
  configured target plus maximum overflow. Equality stays warm. Unknown quarantine
  hints defer to fresh maintenance measurements. All regular names count at logical
  length, even when hard-linked. Incomplete measurements cannot authorize a trim
  or overflow. A release walk has 8 seconds and a whole census has 60 seconds,
  cooperative at filesystem boundaries.
- At startup and on activity after 15 minutes, maintenance can trim the largest
  eligible oversized Free slot, breaking ties by lowest number. It reserves the same
  directory and lease generations as ColdResetting, takes workspace-use admission,
  runs the Free custody checks and persists Free before waking waiters. A denied
  admission returns the reservation. After an interrupted pass the next slot
  command runs startup recovery under the mutation lock, including after reconnect.
  Before unlinking any files in a selected directory, trim atomically renames it
  to a unique sibling under the ignored `bin-*/` pattern. A cut leaves either the
  intact directory or ordinary reset residue outside the warm keep-list. Ambiguous
  Linux file names make the entire size unknown. A trim creates no cold receipt and
  preserves idle age and release history. Cold and trimmed roots stay out until reuse.
  Writes by outside processes after admission are unsupported and can invalidate
  the selection.
- A release requires a terminal task, no occupied seat or pending generation kill and no live follow-up.
  A Blocked task keeps its slot with no deadline while parking is off. Held sync debt never needs the
  runner directory (CARD-2451). Pending debt normally holds the slot, including for `release-terminal`
  and its authority callback.
- CARD-2682. **Keep `Delegation:ReleaseWorkspaceSlotsWhileSyncPending` off (default) until every eligible
  runner has the B1 fix from Review `a5341b1b` live.** An older runner can reset a mirror containing
  unpublished work if it cannot read the HEAD reflog. Verify running builds and quarantine capacity
  before enabling this restart-only server option. It gates only early release. Existing debt can
  still recover with it off.
  When enabled, automatic reconciliation can return a separate Linux mirror of a Succeeded or Failed Worktree
  task while desktop sync is Pending. Every Pending row must match the attempt, original slot path,
  runner, desktop identity, baseline, endpoint and observed full SHA on the task's own ref. RefOnly also
  requires the captured workspace and task revision. A missing lease event, ambiguous preparation,
  changed store or conflicting platform keeps the slot. Runner custody checks still defer for holders
  and quarantine unpushed work or dirt. A confirmed release clears only the task's remote path and
  records the time. The slot ID, generation, task revision, sync debt, warning and ref protection stay.
  Recovery uses [the stored source](orchestration-loop.md#runner-sync-outcomes-card-0779) after reuse.
  A drain redirect can retain the old release time and slot identity beside a new per-task path.
  A live path must match the debt exactly. Only a cleared path requires stamped release evidence.
  A stamped slot is never owed again unless a new lease clears its stamp.
- CARD-2831. Phone-home settlement records Releasing before cleaning. Ordinary release,
  deferred retries and recovery share the same cleanup path. After giving up the lock,
  a pass skips a queued slot if its lease changed or it no longer needs work. The dispatcher
  keeps launch admission, custody and publication checks, checkout, ref changes and ledger
  transitions ordered. It drops the mutation lock for evidence copying, sizing, the clean
  (including nested repository custody and holder scans) and quarantine sizing. A live writer
  reserves the slot and its branch even while HEAD is detached. A duplicate release waits
  outside the lock. A mirror skips that writer during recovery and can use another Free slot
  or grow within the existing bounds. Only a Leased slot admits a launch or a spill.
  Session stops can still finish. A late cold request stays pending for the next checkout.
  Idle retirement requires Free. A failed clean returns to the lock for quarantine and re-home.
  The live writer disappears on interruption, leaving the durable transition for recovery.
  Direct slots and the separate terminal inventory release keep their existing gates.
- CARD-2843. Slot cleanup checks the mount table before discarding any part of an existing
  generation. A mount at the slot or below it, including a single-file bind, keeps the
  directory in quarantine. The reason names the mount. An unreadable table also holds
  cleanup. Unmount it before asking to release the quarantine, even with `AcceptLoss`.
  Phone-home retains the dispatcher gate for the mount read. A lease reads once when
  it first needs to clean an existing slot. Manual release checks before inspection and
  reads again before unlocking for removal, after any loss copies. Windows enumerates
  volume paths without elevation. Linux also checks mount IDs during the existing
  descriptor walk. Outside changes after admission are unsupported. A late mount may
  leave a partial clean or affect a subsequent Git command.
- CARD-2546. After an interruption a matching release can resume Releasing or Rehoming
  for that exact slot, generation and task. A slot mirror first checks all three interrupted
  states, including Leasing, since a lost reply may leave the server without coordinates.
  Recovery uses the startup custody checks and the saved settlement authority. An unresolved
  task cannot get a second lease. Startup isolates each failed phone-home transition,
  including a failed first add, so independent slots can still recover. A committed Leased
  owner survives and the same preparation can replay its receipt.
- A new directory has creation intent for its generation, SHA and attempt. Recovery can
  finish a first add only when both the path and Git registration are absent. A replacement
  resumes at its reserved generation. Before completing a missing stamp, prove the linked
  registration, detached target, clean tree, holder and publication checks. Account for
  uncertain replacements in quarantine within the original two attempts.
- A bound phone-home lease records its runner and store. The runner saves the completed
  release outcome with the final ledger transition. Even after reuse the stale mutation
  receives a generation refusal. Its optional receipt lets the server confirm the earlier
  release only for the connected runner and store and the exact slot, generation and task.
  A matching replay preserves the original quarantine warning. Neither replay changes
  quarantine removal authority. Legacy rows without a recipient cannot supply this proof.
- A runner heartbeat reports Leasing, Releasing and Rehoming at 300 seconds or later.
  Time alone never permits a second writer. Without another request the warning can persist.
  The transition clock survives repeated attempts in the same state. A legacy entry without
  a timestamp uses the first observation as a lower bound. Release age includes holder backoff.
  Both runner and server log each deferred answer. The server retains the path and release
  obligation and leaves the unknown-slot count unchanged.
- CARD-2549. The minute reconciler keeps its three-refusal bound. The operator's
  `release-terminal` targets one task revision on a Linux phone-home runner with
  `workspaceSlotReleaseTerminalV1`. Operation 57 holds the mutation lock through
  settlement. Before intent it checks the registration, ledger and owner stamp,
  session and process holders, pruned origin heads, HEAD and reflog publication,
  tracked index, sequencer state and nested repositories. An unverifiable tree
  stays leased. Concurrent outside writers are unsupported.
  The runner calls the authenticated `workspace-slots/release-authority` route after
  preflight. The server verifies the connection epoch, store, binding, task and
  eligibility again. Only this proof can upgrade a missing legacy recipient.
  The existing release journal and recovery protect post-intent failures. A receipt
  must match the preparation too, including after reuse. The server saves
  `workspace_slot_terminal_requested` before dispatch and writes
  `workspace_slot_terminal_completed` atomically with the conditional stamp.
  Only that completion can replay an already stamped request. A changed task keeps
  its path and fields. See the [operator procedure](ops-http.md#runner-workspace-slots-card-0824-s1).
- CARD-2689. One preservation check runs before anything destroys a slot's history:
  release, terminal release, the free-slot preflight (lease, cold reset, retirement),
  replacement resume, automatic quarantine removal and the operator `Pushed` and
  `Removed` (directory present) dispositions. Every commit named by the slot's own
  history must be reachable from origin: HEAD, ORIG_HEAD, every ref and reflog in its
  worktree registration (both sides of each reflog entry), a stopped rebase or merge
  autostash (`rebase-merge/autostash`, `rebase-apply/autostash`, `MERGE_AUTOSTASH`;
  CARD-2690), the task branch and its reflog, and a quarantine's recorded head. Other
  worktrees' branches never count.
  Release, `Pushed` and `Removed` first refresh every origin head once with pruning,
  so a branch deleted on origin proves nothing; terminal release and the automatic
  recheck refresh once before it. Free-slot checks do not refresh: the release already
  proved and deleted that history. Any unreadable, malformed or failed read, including a
  Git that cannot start or times out, keeps the directory. Only `AcceptLoss` bypasses it.
  An empty or missing HEAD log is valid; operator terminal intent still requires a
  nonempty primary log ending at HEAD. On a settled release a failed read defers the
  same lease on its own budget (`LingerRetries`, counted apart from lingering holders),
  then quarantines. Origin refresh failures have the separate rule below.
  Confirmed unpublished work quarantines at once. An autostash quarantine names
  the file and its commit. Only an authorized operator may review the full outgoing
  history and publish it to a new rescue ref. Verify the exact tip on origin before
  using `Pushed`. `AcceptLoss` keeps `git show` of it in `autostash.patch`.
- CARD-2923. Settled Linux phone-home releases and fresh automatic checks of
  their quarantines try the full refresh first. Within the same 15-second
  repository budget, allow 11 seconds for fetch and up to four for one
  `ls-remote --refs origin` after a fetch timeout or repeated Git failure.
  A network or lock refusal keeps the original hold. Verify the configured
  origin, require exactly the task and published heads and match the published
  tip to the local reset target. Only those two live IDs can exclude commits
  from the offline history walk. One missing commit can still be recovered.
  Only a completed empty walk proves publication. A miss leaves the release
  pending or the quarantine open because a third head might contain the work.
  Operator and interrupted removal checks still require the full refresh.
- CARD-2912. Without that proof a failed origin refresh keeps the requested release Leased with
  `ReleaseRequested` set, even on the first failure. This costs one slot and its
  current bytes per pending release. A launch, publication or lease replay cannot
  use that slot. The next release attempt or maintenance pass retries the ordinary
  custody and clean checks. Two consecutive failures raise the origin warning even
  if the cause changes. Only a proven old regular lock that the runner could not
  remove raises it immediately. Ref races and fresh locks count as one failure.
  The origin warning leaves new leases open. Each new lease fetches its task branch
  and verifies the exact requested tip before reserving a slot. A failed fetch or
  a mismatched tip leaves every slot untouched, even if the commit is cached.
  In a `blob:none` mirror the tracking ref can exist while checkout still needs
  files from origin. A successful task fetch leaves the full refresh warning in place.
  The ledger carries the cause across restarts. See [pool observations](ops-http.md#runner-workspace-slots-card-0824-s1).
- A Linux runner records the fetch's descendants before SIGTERM, gives Git two
  seconds to remove its locks, then stops surviving helpers even if the parent
  exited. A helper must still match its kernel start time and boot ID. During a failed atomic refresh
  the pool can unlink **one** exact path reported by local Git under the primary
  `.git`. Only origin tracking locks and `index.lock`, `packed-refs.lock`, `config.lock`
  and `HEAD.lock` qualify. The regular file must be older than
  `PhoneHome:WorkspaceSlots:StaleGitLockMinutes` (10 by default, nonpositive disables
  unlink). Links, mounts, a missing or incomplete privileged probe, a holder or Git
  activity in the repository or runner worktrees keep the lock. The repository
  lease and 15-second deadline span inspection and one retry. Outside writes after
  admission are unsupported. A hard kill can still leave a lock for a later refresh.
- A lingering process defers the release (1, 2, 4 min), then quarantines the directory. Unpushed commits
  (the CARD-2689 preservation check), dirt, an identity-broken directory or a reset that cannot finish
  quarantine the DIRECTORY in place: it is `git worktree lock`ed, never deleted or moved, and the slot
  re-homes to `ws-NN-dK` under the same id and lease generation. Two failed replacements mark only that
  slot Failed. More than three re-homes in 24 h retire it. Open quarantines above the configured
  limit (default 100) hold the pool (`workspace_slot_pool_degraded`). With any open quarantine,
  free space below the larger of 20 GiB and 10% of the worktree volume also holds new leases.
- CARD-2061. The terminal-task reconciler authorizes ongoing checks for a lingering custody
  quarantine on the exact released lease. Slot maintenance rechecks ownership, process holders,
  fresh origin reachability and tree cleanliness, and retains task evidence before an automatic
  `Pushed` removal. The runner holds when Git cannot read the recorded task branch or prove it
  absent, when index flags make tracked changes invisible to status, or when the tracked index
  contains a submodule. The quarantine row and
  the slot's re-home transition share one ledger write. The runner records each hold reason and
  audits confirmed removal. Linux maintenance also rechecks reset failures from incomplete scans
  or clean refusals naming no PID, including resets under a new lessee (CARD-2624), cold-reset
  clean refusals and interrupted leases with an incomplete scan naming no PID. For an unsettled
  row it proves the abandoned directory and HEAD history independently of any new lease.
  A settled release keeps its lease generation in the row also when a process held up the reset. The named process
  decides only when a removal may be tried; the removal then proves the owner stamp and the task branch. Older runners
  left the generation out of such a row. Before a recheck or an operator release the runner restores it from the
  directory's owner stamp when the stamp names the row's task. A stamp that cannot be read or names no complete lease
  refuses that attempt (`identity`); only another task's lease, or a directory that was never leased, makes the row
  unsettled. Pinned by `SlotResetHolderScanTests`.
  `AutoReleaseVerifiedQuarantines` defaults to true. Dirty and unpublished rows stay in custody.
- CARD-2923. A settled Linux phone-home release records the lease generation on a
  `custody/unpushed` quarantine. Only a positive generation with a task, branch,
  full recorded HEAD and successful worktree lock qualifies for an automatic check.
  Older rows without this grant remain manual regardless of age or error text.
  At startup and on activity after 15 minutes, the runner checks up to four rows,
  least recently checked first, including at most three `unpushed` rows. The runner
  never pushes a rescue ref. Only fresh proof of the entire history above, exact
  directory and lease ownership, clear use and qualification gates, an empty holder
  scan, clean index and tree, nested custody, evidence retention and the bounded
  no-follow inventory allow automatic `Pushed` removal. The successor lease stays
  in place. Remote refs may move after the check.
- CARD-2923. A checkpoint normally leaves `antiphon-build-output.lock` in the
  root of the worktree registration. Quarantine removal can include that file
  only when the runner opens it without following links, proves it is regular,
  empty, on the same mount and has one link, and takes a nonblocking exclusive
  `flock`. The runner holds the descriptor through journalled disposal and
  reacquires it on recovery if the file remains. It never unlinks the lock
  separately. Shared and exclusive holders, holder tokens, other locks, modules
  and uncertain probes keep the quarantine open. Outside writes after admission
  are unsupported and can invalidate the proof.
- CARD-2923. With `AutoReleaseVerifiedQuarantines` enabled, a Linux phone-home
  quarantine older than one hour can give back verified build output while
  staying open. The terminal release grant must match the task and lease on
  the registered, locked directory. Blocked and parked owners grant nothing.
  The same path, mount, use gate, qualification fence, holder scan and checkpoint
  lock rules apply. A settled manual hold such as dirty or nested work can
  authorize this trim alone. A started whole-tree removal uses its own recovery.
  The four rechecks share a 60-second census and one 100,000-entry, 20 GiB
  metadata inventory for trimming, charging logical file lengths even in output.
  Over-budget selections wait with the folder intact.
  A directory over 20 GiB exhausts the shared trim budget. Later directories
  in the same pass must also wait, even if their output is small.
  Only whole Git-ignored `bin/` and `obj/` beside an indexed C#, F# or VB
  project qualify. Tracked paths, links, nested repositories, dependencies and
  evidence (including `.antiphon`, `TestResults`, TRX and logs) protect an entire
  output root. No reset, checkout, stash or publication runs for a trim.
  Before unlinking in place, the ledger records the selected directory identities
  and logical bytes in `outputTrim`. Recovery proves remaining roots again.
  The final ledger write clears the intent, reduces `bytes` to the measured
  remainder and records `trimmedOutputBytes` once. The original hold and later
  publication checks remain in effect. Pinned by `C2541QuarantineAutoReleaseTests`.
- CARD-2908. Linux quarantine disposal after publication and the Linux trim above
  exclude regular file lengths inside whole Git-ignored `bin/` and `obj/` roots
  from the metadata inventory byte charge. The walk still checks every entry,
  including type, identity, mount, write stamp and nested repository custody.
  Other bytes, file counts and deadlines have the same limits. A missing
  worktree can complete an interrupted removal only with a saved registration
  proof and the [recovery checks](ops-http.md#runner-workspace-slots-card-0824-s1)
  (CARD-2908). A later sweep continues a removal whose folder is still present
  only when those same proofs pass again: published, clean, nobody holds the
  folder, the exact recorded path, and no link (CARD-2910). A missing proof is
  recorded and the folder stays. A second sweep during the first records
  `removal_in_progress`. Writes after admission are unsupported.
- A legacy removal never touches a slot: the runner refuses `slot_managed` for any `ws-*` path and the
  server treats that as removed. Ownership ambiguity compares (runner, slot, generation), never the reused
  path. A Claude `--continue` is refused in a slot cwd (`continue_in_shared_workspace`): it would resume
  the previous lessee's conversation; `--resume <id>` is unaffected.
- A cold reset (native output too) runs only for the slot of one task (`scripts/antiphon delegate create --cold-workspace`)
  or for the one slot an operator names (`scripts\antiphon.cmd workspace-slots cold-reset --runner <id> --slot <ws-NN>`), and
  never on a leased slot: there it is recorded as pending and runs inside that slot's release.
  One request names exactly one slot (operator, 2026-12-26). The command, the server route and the runner each refuse
  all slots, no slot, a list of slots and one slot named twice (`workspace_slot_cold_reset_one_slot`). The runner
  refuses more than one direct target too, so an older server cannot reset the pool on any runner, `desktop` included.
  There is no scheduled cold reset, and a request of an older runner for more than one slot does not survive the
  upgrade. When the ledger is read, a pending reset is dropped and logged once if its id starts with `schedule:`, if
  another slot names the same id as its pending or last reset, or if its direct receipt has more than one target. This
  also finds the last slot of a request that already reset the others. One case stays unknown on a phone-home runner:
  the other slots were quarantined, removed or reset again since, so nothing else names the id. That one slot is then
  reset once, as if it had been named. A `lease:` request and a request for one slot stay.
  Pinned by `NamedSlotColdResetTests`.
- At the bound (`MaxOverflowSlots` above capacity plus headroom, or the disk budget) the lease refuses
  `workspace_slot_unavailable:<bound>`; the task stays Queued with a Held event and never gets a per-task
  mirror. Resets, re-homes and overflow creation take no build slot.
- Nothing destructive runs in a slot directory until the runner proves it is that slot's own worktree
  (review 3a354688 D-1): canonical path `<worktrees>/<leaf>` with no link, a `.git` file naming a
  registration directly under `<primary>/.git/worktrees` whose `gitdir` points back at it, and the pool's
  owner stamp for that slot id and directory generation. A `.git` naming the primary `.git` or a sibling
  slot, or a linked directory, is quarantined with nothing run in it. A cold reset runs the same
  ownership, free-invariant and unpushed preflight before its clean (D-2): it removes keep-list native
  output only and quarantines anything a lease would.
- Holder scans around a Linux clean. A process can keep its working directory or an open file in a slot while its
  files are deleted, so the clean asks the host's process table. On a phone-home runner it scans twice: after the
  inventory and nested-repository custody and before the first deletion, and after the last deletion. The number of
  output folders does not matter. The first scan finding a holder deletes nothing; the last one refuses the reset.
  Both quarantine the directory, so it never returns to Free. Incomplete scans keep the CARD-2403 rule: a release
  retries twice over all its scans, every other reset not at all. A clean with nothing to delete runs neither scan;
  the callers' own scans remain (the preflight or the release's first checks, the one before the checkout and the
  free check), as before.
  Between the two scans the slot is Releasing, Leasing or ColdResetting, which no lease takes and no
  phone-home launch may enter. Ownership, identity, write-stamp and
  nested-repository checks still run for every candidate and entry.
  What the two scans do not see, which a scan before every folder could:
  - A process that enters after the first scan and exits before the last one. An agent in another slot can do this
    with `cd` or by opening a file. If it changed an entry that was not yet deleted or added one to a folder of the
    inventory, the per-entry checks refuse the clean (`changed_since_inventory`). The free check finds other new or
    changed files, but not a new keep-list folder such as a `bin/`, which stays as warm output. If it only read,
    nothing records it; it saw files disappear.
  - A process that enters after the first scan and stays is still found, but by the last scan: the remaining output
    is already deleted and the directory is quarantined. A scan before every folder stopped at the next folder.
  - `POST /sessions` on a phone-home runner starts a session without the mutation lock or a check of the slot state.
    The server does not use it there. The last scan quarantines the slot if such a session is still running; one that
    starts and exits between the scans is not noticed.
  A direct runner (`desktop`) starts its sessions over that route, so a Linux direct pool keeps one scan before every
  candidate. Windows cleans with `git clean` and has no scan inside the clean.
  Pinned by `SlotResetHolderScanTests`.
- Slots plus drains are supported only with the D-3 rule: a queued slot-bound task on a draining runner
  moves to the redirect only after the old runner confirms the slot released (`released`, `already_free`,
  `quarantined`); otherwise it stays on the old runner with a `workspace_slot_release_pending` hold. A
  runner restart keeps Leased slots (the server row still owes the release). The reconciler stops after
  three combined `slot_unknown` or unproved `slot_generation_mismatch` answers per runner,
  mirror preparation (bound to the store), slot, generation and task attempt. A redirect
  starts a separate count even if the new runner issues identical coordinates.
  The path transaction records the successful preparation in a `WorkspaceSlotLeased` event
  and changes the task revision. Replays retain that event. Its ID separates successive
  leases even when a returning store reuses an older preparation. A preparation request
  alone cannot supersede the recorded success. For pre-upgrade tasks the server accepts
  both earlier refusal formats for an unambiguous recipient. Multiple possible owners
  without a success record keep the path, block automatic and operator release and raise
  an Attention warning outside the reconciler's 50-row page.
  The reconciler records `workspace_slot_release_stuck`
  for that attempt (CARD-1649 A-1: the record-release route stamps only that attempt and never a Dispatched,
  Working or Blocked task; CARD-1656 A-1: the stamp is one conditional update, so a task that goes
  live after the checks keeps its lease). The
  drain rebind shares that bound (review f4c293bc D-1). After the third refusal the old runner is not
  asked again and the hold reads `workspace_slot_release_stuck`. An unknown slot is never taken as a
  release; the operator releases the lease where it is held, or records the release with
  `POST /api/session-runners/{runnerId}/workspace-slots/{slotId}/record-release`.
  Do not enable either flag on a server without this rule.
- Role allow-list (CARD-0824 S1c). With the server flag on, `Delegation:WorkspaceSlotRoles` decides which
  roles lease: a single string, `*` (default, every role except Mutation), `none` (the soft rollback: no
  new leases, releases continue) or exact comma-separated role names (`Plan,Investigate,TestDesign,Docs`;
  canonical case, no spaces). Anything else, including an array such as `[]` or `["Plan"]`, fails the
  host at startup; an invalid hot reload makes `WorkspaceSlotRoleGate` lease nothing (one warning) until
  it is fixed, and a task then gets its legacy `task-<id>` mirror, never a hold. Mutation and SourceLanding
  never lease. An unlisted role's request is the exact legacy shape. The first decision for a preparation is
  saved as a `WorkspaceSlotDecision` task event (`workspace_slot_decision: slot|legacy preparation=<id>
  reason=<reason>`) before its first send, and every resend of that preparation reuses it, so a role flip
  between a lost reply and its resend never strands a slot or puts a `task-<id>` beside one; only a
  definitive runner refusal records `cleared` and lets the next send decide again. The flag stays
  restart-only (the hard rollback); the role value is read from the options monitor at each decision. Change
  it only in the server's reloadable JSON (`appsettings.Development.json` under the desktop AppHost), never
  through `Delegation__WorkspaceSlotRoles`: environment variables are not reloaded and shadow the file. The
  next task's `WorkspaceSlotDecision` event (`reason=roles_none`) confirms a rollback.
- Windows slot allow-list (CARD-0824 S3). A Windows runner leases only when `Delegation:WindowsSlotRunnerIds` contains its id and `Delegation:WindowsSlotRoles` admits the role. The id list defaults to empty and the role string defaults to `none` (decision reason `windows_roles_none`). The catalogue id `desktop` never leases, even when it is listed. server2 ignores both keys and keeps `Delegation:WorkspaceSlotRoles`. Clearing `WindowsSlotRunnerIds` is the soft rollback: no new Windows leases, and releases continue. The Windows slot root is the short path `C:/Antiphon/slots` (`C:/Antiphon/slots/worktrees/ws-NN`). `PhoneHome:WorkspaceSlots:RcFencePath` defaults empty, so cold and scheduled wipes are not fenced; the desktop environment sets the qualification lock in S4.

### Desktop direct runner slots (CARD-2140)

The desktop's direct runner (17204, session `RunnerId` null) serves the same pool over its loopback slot route behind the
transport secret, with its own clone and store under a host-local slot root. Both halves are off by default:
`Delegation:DesktopWorkspaceSlotsEnabled` (server, read live at admission) and the runner settings file
`C:\Antiphon\direct-slots.json`, which the supervisor checks before every runner launch; any wrong value starts the
runner without slots and logs why. Direct slots are never trimmed, the CARD-2689 check quarantines unpushed work, and a
task never runs in a slot it does not hold. Provision, switch on, canary, switch off and stuck slots:
[apphost runbook](apphost-runbook.md#desktop-direct-workspace-slots-card-2140).

## Workspace admission contention

PostgreSQL transaction advisory key `(1017,459)` serializes workspace consumers with retirement
and CardDone cleanup intent. Background callers use the PostgreSQL advisory wait with the
existing command and cancellation budgets. HTTP handlers that can return a retryable response
opt in to a shorter wait. `WorkspaceAdmission__LockTimeoutMilliseconds` defaults to 2,000 ms and
accepts 100 through 10,000 ms. For an interactive wait, the transaction uses the shorter of this
bound and an existing nonzero PostgreSQL `lock_timeout`, then restores the previous value.
A lock timeout aborts the waiting transaction and its owner rolls it back.

The HTTP retry response is `503` with problem code `workspace_admission_busy` and
`Retry-After: 2` in seconds. The delegate and card CLIs and the web client surface the
server detail. Retry the operation manually after that interval. A contended live
Reply leaves the question answerable. For a released-seat answer, retry with the same answer so
the server can continue the durable acceptance. A session waiting for an answer keeps its seat
under the default parking configuration.

The dispatch claim, launches, reviewer and other helper creation, settlement, park
publication, residue sweep and cleanup all use background admission. A durable complete
removal record lets a later sweep finish retirement without issuing another removal.

Settlement starts one workspace admission and repository lease wait budget per task attempt.
An admission timeout before expiry leaves the report open for the next sweep. A sweep that starts
after expiry checks the lock without waiting. If admission is still busy, use the
[settlement sync debt outcomes](#settlement-sync-debt) to decide whether to Reply.
Git operations after admission use their per-sweep deadline.

Direct card resume owns its exact generation before publishing `Starting`. Card reconciliation
defers to that owner and checks the observed generation and status when it records an absent
runtime. Cancellation before publication releases the claim for the canceled generation.
Resume publishes `Running` with one conditional update of the same `Starting` generation.
If the update affects zero rows, resume tears down the process it started and releases that
attempt's workspace reservation.

| Path reaching `(1017,459)` | Lock order |
|---|---|
| Card-bound Create | `Cards FOR NO KEY UPDATE` → optional handoff or verification-owner row locks → advisory lock in a separate journal transaction. |
| Dispatch claim | Optional capacity and owner locks → `AgentTasks FOR UPDATE` → advisory lock in the journal transaction. |
| Desktop CardDone intent | `Cards FOR UPDATE` → `AgentTasks FOR UPDATE` → advisory lock → retirement, reservation, target and endpoint writes. |
| Mirror CardDone intent | `Cards FOR UPDATE` → cleanup endpoint `FOR UPDATE` → `AgentTasks FOR UPDATE` → advisory lock → fence and intent writes. Recorded-intent replay bypasses admission. |
| Journal consumer and retirement claim | Advisory lock → reservation reads and writes. Task and session lookups are plain reads. Reservation inserts have no task or session foreign key. |
| Reply, refine, requeue, land, attach, launch, sync and park publication | The journal transaction owns the advisory lock. Live Reply takes the recipient semaphore first. Released-seat answer acceptance and park intent commit their row locks before journal admission. |
| Outbound conversion Create | Delivery advisory lock and delivery-row fence → Create admission. |

Both CardDone intent paths take their row locks first so a Create waiting for admission can
finish while holding its card row. Git inspection, artifact I/O and runner calls run outside
the advisory critical sections. The incident's original idle holder has no confirmed application
path.

The normal hold-time p99 under shared-disk load is unmeasured. After activation, collect
`WaitMilliseconds` and `HoldMilliseconds` from the Debug log `Workspace admission lock released`.
Waits over one second emit a Warning with the wait duration and acquisition outcome.
CARD-2118 owns `idle_in_transaction_session_timeout` and PostgreSQL keepalive settings.

## Stops after failure (CARD-2857)

A Failed session alone still permits re-adoption. An explicit stop of that desktop
generation, or an unconfirmed stop after a late launch failure, records a warning
in the existing slot intent ledger. The slot job retries that generation, including
on a desktop without phone-home. Pending and confirmed stops fence a late healthy
probe. The stop leaves the Failed reason and original end intact.

For a Failed worker without a failure code or progress evaluation, the pool janitor
can release its fresh remote Worktree seat. A Blocked report followed by a reply
and a deadline still qualifies. When the delegate itself reports failure to a
caller session, release waits for that report's confirmed submission or the
caller's authenticated read of that settlement. An earlier receipt cannot cover it.

The runner must prove the dispatch generation, captured delivery and two stable
minutes of idle. Probes are at least 30 seconds apart. Under the recipient gate,
recent activity or replies, open children, pending supervision notices to this
session and undelivered input hold the seat. An unavailable or busy runner keeps
the seat. Only a matching conditional exit receipt retires it. The task stays
Failed. The runner retains the checkout. One task event and one durable line to
the caller record the session, idle time and checkout. Unpushed work is marked
as not inspected. A recorded progress evaluation follows CARD-1719 below.

## Dormant terminal runner seat integration (CARD-0667 S4b)

`TerminalRunnerSeatRelease:AutomaticEnabled` remains false. When explicitly enabled,
the existing slot reconciliation job and dispatcher discover release debt with a shared,
bounded traversal cursor. Settlement first commits its result and caller obligation;
remote release then uses a fresh scope and the conditional coordinator, including Shared
tasks that did not enter the intentional warm pool. Settlement and the pool-release sweep
preserve intentional Shared pooling before intercepting the destructive arm.
Completed Blocked reports can release physical seats while retaining their logical reply
and workspace. The remote janitor cannot override a conditional hold at its TTL; intentional
warm Shared ownership remains a veto on the conditional path.
Cancellation retains its explicit requested stop; its post-commit hook only reconciles.
Unsupported peers, Working, unknown evidence and pending delivery never fall back to force.
The existing job still reconciles legacy intents and attention while automatic release is off.

CARD-1065 S4b adds runner operation 37 (`workspaceRepositoryIdentityV1`) and
`POST /sessions/{id}/workspace-repository-identity`. The identity read requires
`terminalSeatReleaseV1`, runs under the session launch gate, and fences the retained
checkout and accepted generation before/after read-only Git. Only a Read answer has
identity evidence; its endpoint repository is normalized and credential-free.

Typed source receipts use `ParkVersion = 2` and `workspaceParkSourceModesV1`; peers
never downgrade or drop the receipt. Published requires a real remote SHA;
NoSourceChanges requires a null remote SHA and clean HEAD equal to the baseline.
The desktop verifier uses the session's retained checkout and never pushes. The
phone-home verifier keeps its strict owned-mirror policy. Live, exited and absent
release paths all recheck source. Confirmed slot removal retains the checkout with
the runner store and accepted generation in `SessionLogPath/released-checkouts/`;
an absent version-2 release after restart requires that record. Missing legacy
records fail closed. These contracts add no automatic parking caller or enablement.

CARD-1065 S4c captures source identity through the session's bound runner before
publication. The server admits the runner's normalized endpoint repository against
the captured desktop origin, then persists the runner's common-directory identity
and exact push-endpoint fingerprint as the Requested intent. Prepare uses those
persisted values; it no longer accepts a caller-supplied remote identity. Local
capture uses the desktop identity without a runner call. Owner/store/generation,
capability, read and persistence failures grant no publication or release authority.
Typed server evidence maps NoSourceChanges to a null remote SHA and release version
2; HTTP and phone-home clients refuse peers missing workspaceParkSourceModesV1.

CARD-1065 S5 composes the dormant server parking path. A Blocked report commits its
caller completion obligation before park registration; nonreport blocks bind their
existing transcript checkpoint without inventing Result or CompletedAt. Every
Blocked coordinator entry requires current source proof, reserves with the park's
action ID, and sends the typed version-2 receipt. Ambiguous release recovery checks
source again, including the runner's retained checkout before confirming absence.
Confirmed parking stops the exact session and retains the stopped agent, with both
warm-pool fields null. The still-Blocked attempt reserves that identity against pool
reuse and retirement. Neither parking nor terminal automatic release is enabled by
default; Working, unknown evidence and independent standing owners retain custody.

CARD-1065 S6 persists desktop sync debt with a Published runner receipt and its
exact source SHA. A NoSourceChanges receipt (null remote SHA) stores NotRequired
and is not recovered (CARD-1088). The dispatcher recovers at most 32 due items
per pass, one attempt per item, with persisted 1/2/4/5-minute capped backoff.
Busy repository leases return immediately on this recovery path; ordinary
settlement's existing budget is unchanged.
Recovery uses the captured desktop endpoint and checkout guards, refuses an advanced
remote tip, and only fast-forwards to the published SHA. It never republishes a mirror,
resets a checkout, promotes the task verdict, or creates approval/completion evidence.
Accepted debt survives disabling new parking. Task detail exposes `parkSync`; the
existing release attention row retains pending/held sync debt after physical release.
Readiness commits before invalidation and remains visible after a missed event.
With parking disabled, a known local session stays Owned without an idle observation;
the enabled park path still requires every identity and publication fence. S7/S8 own
new-park answer continuation; this slice does not enable it.

CARD-1065 S7 through S10 keep that path dormant and describe the code that shipped.
A Blocked session keeps its runner seat until parking releases it.
BlockedTaskParking:Enabled defaults to false. ReclaimExisting defaults to false.
TerminalRunnerSeatRelease:AutomaticEnabled defaults to false.
New publication and Blocked release require Enabled plus automatic release.
Legacy discovery additionally requires ReclaimExisting.
Disabling does not delete a publication receipt, does not abandon an accepted answer, and does not stop release reconciliation or sync-debt recovery.
Parking never stops a Working session.
Ordinary warm-pool retirement does not kill a Working session, a session whose idle state is unproved, or a Failed task whose session has not authoritatively exited. Unproved idle includes Created, Stopping, a missing generation, a remote inventory that has not answered, a transcript that has rows but no turn boundary, and a transcript with no rows. A transcript with no rows is absent evidence and is retained on the TTL pass, the cap pass, and the pre-kill recheck. Without a turn boundary, only the separate unused-session proof below or operator action can release that seat. Only the current Failed task on that unfinished session and on its agent holds the seat, and the session generation is proved only by StartedAt != default (a Failed attempt from before a restart still holds; there is no DispatchedAt >= StartedAt comparison). A later task on the session or the agent releases the hold, including a Canceled never-dispatched task with no session. A pooled Working session with no open task past the pool TTL is recorded as PooledSessionWorkingPastTtl (detection only; the session is never killed). A later sweep of the same generation and turn does not rewrite that incident. A Failed task with a live or unconfirmed session is FailedTaskSessionHeld: a fresh listed Running seat of the same generation reads "Failed, session still Running: seat held", and an unavailable, stale, or unmatched sample reads "session state unknown: release unconfirmed". Those rows suppress duplicate SeatIdle and SlotOrphan items for the same session. A positively idle warm session still retires on the pool TTL and the per-directory cap. CARD-0079 remains the only automatic stop of a Working session.

CARD-2767. The pool sweep may stop the exact fresh generation of a Failed or Canceled worker when it proves the seat was never used.
It verifies idle ownership and runner identity, catches up the transcript and requires no prompt of either kind, no pending terminal text and an empty queue or one untouched dispatch brief.
The sweep retries until a stop is recorded. Persisted remote stop intents survive restart and retry until confirmed.
An inconclusive proof leaves CARD-1719's checks in place for Failed tasks. Used Canceled seats retain ordinary pool retirement.

CARD-2808. The same janitor can close an unreserved desktop Worktree delegate more than 24 hours
after the latest completion, reply and session activity, including a Failed delegate with no remote mirror.
The latest worker must match the runner's task, attempt and launch generation. Open work on the
agent or session, an open child, pending delivery except the task's own boot brief, adoption,
a question, a draft or unknown custody holds the seat. Each tick probes at most one such seat,
with at least 30 minutes between probes of that seat.
The runner must read the native transcript and qualify a stable idle turn. A server restart loses
the observation hint and restarts discovery. Only a conditional exit receipt for this launch records
a SystemRequest stop. An inconclusive check cannot fall through to TTL or capacity retirement.
This preserves a window for manual recovery. Retry starts another attempt.

Prove the checkout clean and the local task tip reachable on origin. A missing or empty folder
still needs the local branch ref in the main repository and proof on origin. A never-pushed
no-progress branch can use the published target. Unpublished work, an unreadable checkout or a
missing local branch keeps one Attention item for the generation, adding evidence to an existing
Failed hold where possible. A temporary origin failure defers release without adding an item.
External writes to the owned checkout during this check are unsupported.

CARD-1719. For a Failed task with a recorded progress evaluation, a dirty, unpushed or unknown mirror prevents clean-mirror release. A fresh remote seat without that evaluation can qualify separately under CARD-2857 above. FailedTaskSessionHeld names the fact once (`mirror=dirty`, `mirror=unpushed`, or `mirror=unknown`) and is the same derived row, not a new alert. When the recorded relation is exactly `equal`, MirrorDirty is false, and inspection is null or `ok`, the warm-pool janitor releases the seat through RunnerSlotService.ReleaseAsync after GhostSeatRelease.IdleMinutes (10), measured from the latest of CompletedAt (otherwise PoolIdleSince), transcript activity, session LastSeenAt and CodexTokenCountAt (CARD-1721). Before release the janitor pulls transcript catch-up and re-reads current custody, generation, activity and the persisted clean/equal mirror record. Each sweep makes at most GhostSeatRelease.MaxReleaseAttemptsPerSweep (5) release attempts, including runner refusals. The delegate must be Idle with PoolIdleSince set, the session Running, the turn proved idle, and the task not standing, Blocked, mid-turn, or SourceLanding. Succeeded and Canceled warm sessions stay on the pool TTL. MirrorPushed false does not block an equal clean mirror. TerminalRunnerSeatRelease:AutomaticEnabled stays default false. Off means the qualified coordinator does not own disposition; this janitor is the fail-safe and it does not call KillAsync. When the switch is on and OwnsAutomaticPath is true, the coordinator owns the task and this pass does not force-release it.
CARD-2078. The ghost sweep resolves the runner before creating an intent. For a release that
could have reached the runner, repeat attempts reuse the open direct-release intent for that
runner and session. Deferred kill retries reuse the open intent for the same runner, session
and accepted generation. The first attempt's creation time remains the age used by Attention.
With Enabled and ReclaimExisting set, physical release still requires AutomaticEnabled.
The park bound is this release path (CARD-1083). It is dormant while BlockedTaskParking:Enabled is false, and while it is dormant nothing automatically releases a session that waits for input.
Do not infer a release deadline from the 120-second idle proof, the 120-second reclaim interval, or the 600-second Held backoff. For a Blocked input wait, parking supplies no automatic release deadline while disabled; with its gates enabled, publication and conditional release evidence still control release.

CARD-1322: a card-launch adapter result with exact `StopReason=cancelled` retains its
Running session and moves the unfinished run attempt to nonterminal `AwaitingInput`.
It runs no after-run hook and records no completion, failure, kill or disposal.
`RunAttemptStallDetector` selects only `StreamingTurn`, so later idle scans cannot
turn this interrupted input wait into an automatic release. A one-time refresh of
LastEventAt would only defer that kill. Card/worktree ownership stays attached;
the phase does not enable parking or add an input-wait deadline.
CARD-1382 re-arms that same attempt when a later UserPrompt cannot be a command echo.
That prompt calls Transition to StreamingTurn, so the existing scanner can kill it after StallTimeoutMs.
A trimmed slash prompt arms StreamingTurn without Transition and keeps PhaseStartedAt.
The same-window command wrapper, or an echo that already sees that wrapper, restores AwaitingInput and sets LastEventAt back to PhaseStartedAt.
Echo-before-wrapper and wrapper-before-echo both end on that unscanned input wait.
An older wrapper outside this wait does not suppress a later slash-prefixed prompt.
A TurnEnd of the current re-armed attempt, for any stop reason, and a later interrupt marker, Transition back to AwaitingInput. Stored sequences only increase per session and one session's actions run in that order, so a TurnEnd or marker saved before the re-arming prompt is applied before that prompt. A comparison of Sequence with the re-arming prompt cannot observe the reverse order. Rewriting CreatedAt and reinserting an action at an old Sequence is not a state the store can produce (CARD-1395). CreatedAt is when the row was saved and PhaseStartedAt is when the phase was entered. A TurnEnd saved in the same burst as its prompt still ends the turn, because its action runs after the prompt.
StartAsync records the launch ceiling when a cancelled launch enters AwaitingInput: the stored sequence of the cancelled TurnEnd that ended the launch turn, the session's highest TurnEnd row with the cancelled stop reason at that moment (CARD-1402). A follow-up stored after that TurnEnd is above the ceiling and still re-arms, even when it was stored before the ceiling was read; the Codex adapter sees the TurnEnd every 250 ms and a cancelled TurnEnd is also an idle boundary at which a queued message flushes, so that window is real. When no cancelled TurnEnd row is stored yet, nothing after it is stored either, and the ceiling is the highest stored sequence, which is then at or before that TurnEnd. A UserPrompt at or below the ceiling does not re-arm. That is the launch prompt, persisted during StartAsync and drained after the attempt is already AwaitingInput. A follow-up saved in the same burst as the interrupt or TurnEnd that ends a provisional slash arm still re-arms. Provisional arm does not remember a re-arm sequence, and ending that turn moves PhaseStartedAt to the processing clock, which can be at or after the follow-up's CreatedAt. The follow-up's sequence is above the launch ceiling, so that save-clock comparison is not the launch prompt. A follow-up saved in the same burst as a TurnEnd after a remembered real re-arm still re-arms too: its sequence is after that prompt, and once a re-arm sequence is remembered the save-clock drop stays off. An attempt that entered AwaitingInput without a recorded ceiling still uses that save-clock drop until a real re-arm is remembered.
StartAsync still completes the launch turn, including Finishing and Succeeded. The launch StreamingTurn is not re-armed, so its TurnEnd does not take this path.
If a later prompt is processed while a re-armed turn is still StreamingTurn and that turn's TurnEnd is stored after the later prompt, the later TurnEnd returns the attempt to AwaitingInput and the later prompt is not the tracked turn. That fail-open matches master. Binding the TurnEnd to the prompt it closes needs a turn identity this path does not store (CARD-1395).
Each entry to AwaitingInput opens a per-wait marker. A real Transition to StreamingTurn closes it. Provisional arm leaves it open, and writes it when a wait that predates the marker has none, so the echo window applies again after a later interrupt, including when an earlier wait already recorded an AwaitingInput duration.
Echo-looking transcript rows after a real prompt do not move LastEventAt, so the scanner still measures StallTimeoutMs from that prompt.
Parking stays disabled. Re-arm does not release the seat, stop the process, or add an input-wait deadline.
The only kill remains the StreamingTurn scanner.

OccupiesCapacity is true for any non-empty runner status other than Exited or Failed.
OpenTaskId is the owner task: the latest Queued, Dispatched, Working or Blocked task bound to the session, so a live Blocked or Queued owner reads orphan=false (CARD-1124).
A warm pool delegate is excluded from that orphan flag unless its latest task Failed (CARD-2584).
The orphan flag alone never authorizes a kill.
The slot DTO carries park: null, or the owner's current-attempt park id, state, reason code, release id and sync state. It is display-only and never release authority.
An unavailable runner inventory records inventoryState unavailable and does not zero desktop in-flight sessions.
A confirmed Exited or Failed status, or absence from a listed catalogue, drops that seat.
Task detail exposes parkSync when the sync state is not NotRequired.
Attention SessionDisagreement keyed runner-seat-release:{releaseId} carries the park id, sync state, source SHA and reason, and omits report and answer text.

<a id="settlement-sync-debt"></a>

CARD-1082. Delegation:RunnerSyncDebtOnSettlement defaults to true. Pending is never Confirmed. A settled lease-contention report keeps desktop-sync=pending in the workspace note and tells the caller synced later. Dirty, diverged and rewound Code stay Blocked, and the Blocked warning says then reply; an unfetched tip under lease contention settles with a debt row and the sweep fetches it. Lease contention alone never leaves Pending evidence of a correlated complete report without a debt row (CARD-1802). With sync debt enabled, a correlated complete report can settle with Pending debt on admission expiry only when the server sees a full tip on the task's own ref that differs from the baseline. The tip must descend from the baseline or await fetch because the repository lease is busy. A Succeeded or Failed settlement with that debt needs no Reply. For a `done` report, check whether admission was still busy. At expiry, a missing, unchanged or unreadable ref leaves an otherwise successful task Blocked on `workspace_admission_busy` without debt. If admission is still busy at expiry, a marked runner Review with an evidence block repairing an active unbound Delegate finding also stays Blocked without debt. Wait for workspace admission to clear, then Reply for a fresh full completion report. Binding that repair, including from stored evidence, requires a successful inspection of a clean mirror at the confirmed reviewed SHA. If desktop sync succeeds despite a refused inspection, the Review can settle with `next=decide` and the finding stays unbound. Bind-refusal recovery has no correlated report, so its lease-contention result stays Blocked on runner_sync_lease_busy with no debt row, and its handoff asks for the correlated completion report that settles it (CARD-1805). An unfetched owned tip settles with the report's claimed commit unverified: the sweep fetches S and fast-forwards but never re-checks the claim, so a claimed commit that is not on S is not caught after settlement; CARD-1109's attestation upgrade would close it (CARD-1805). The sweep's backoff is 1, 2, 4, then 5 minutes. `land` does not read RemoteSync. Task detail exposes syncDebt for the current attempt. A Held debt is re-checked hourly. An exhausted debt becomes Ready when the desktop worktree HEAD is the recorded source.

CARD-2855 checks due debt in the existing sweep. A matching confirmed origin/master landing covers its original source, including a rewrite. Otherwise one batched ancestry walk per repository uses its origin/master tracking ref. A known publication with a readable source and no desktop-only changes becomes Superseded (settlement_sync_published_on_master). Unknown evidence and desktop-only changes keep the debt visible. The sweep records publication on the debt row without writing to the desktop checkout.

Resume reads the desktop checkout, not runner operation 37.
park_resume_refused is written once per refusal reason for the current park episode; a tick that refuses again for the same reason adds no event, a changed reason is written again, and a new park episode writes that reason again (CARD-1097).
The inspection lease ends before the dispatch claim.
A missing mirror is recreated with worktree add only when the branch tip equals the parked SHA, and HEAD is never reset.
git worktree prune prunes the whole repository.
It clears stale worktree registrations for that repository and does not delete checkout contents.
Refusals stay park_source_missing, park_ref_changed, park_dirty, park_source_changed, and park_endpoint_changed.
A reply that arrives before reserve holds the unreleased park as park_reply_before_reserve.

CARD-0824 S5b-2 adds a separate arm for already recorded RefOnly tasks; admission
remains off. Their park stores an immutable workspace snapshot with the original
mode, binding revision, baseline and runner coordinates. Publication and debt
recovery require that snapshot in addition to the existing receipt and episode
checks. Resume inspects the owned ref in the object repository and never creates,
prunes or resets a desktop checkout. A contradictory Checkout mode cannot use a
RefOnly park's snapshot to enter the legacy checkout arm. Disablement preserves
accepted debt and recorded mode. Drain recorded RefOnly parks, continuations and
debts before a binary or schema downgrade that cannot read this representation.
Remote exact-file decision grants currently hold with
ref_only_remote_path_verification_required because the runner protocol has no
containment proof; a desktop identity or repository directory supplies no grant.
RefOnly reservations retain task-unique identities and also fence an exact
repository/full-ref overlap across identities when either owner is recorded
RefOnly. Existing reservation liveness and grace checks still apply.

The 422 follow_up_remote_pool_unsupported fires before the Blocked branch and names that task and Reply only when the Blocked task's current attempt has a confirmed published park whose seat release matches Reply admission, including the settlement revision (CARD-1103).
When no candidate park of the task is admitted, a confirmed published park whose seat release does not match that admission does not name Reply; that parked answer cannot be continued (CARD-1103).
HasConfirmedPublishedParkAsync is scoped to the task's current attempt and accepts Parked or ResumePending only (CARD-1103).
Follow-up Create guidance no longer calls HasConfirmedPublishedParkAsync; that detector, which does not compare release identity, remains the CARD-1144 stale-answer veto and the task-detail confirmed-park input (CARD-1154).
Mark-read records the first ReadAt without changing the task's ConcurrencyToken, the settlement revision a seat release records; a matching confirmed-park Reply after a read still queues one new attempt (CARD-1144).
Reply to a confirmed published park whose release identity no longer matches, with no accepted answer pending, returns 409 park_release_identity_mismatch before any old-session input is queued (CARD-1144).
The remote-pool 422 guidance and confirmed-park Reply continuation use the same EF queries, RunnerSeatReleaseQueries.ForAttempt for release identity and RunnerSeatReleaseQueries.Confirmed for the confirmed receipt; that guidance remains one database read (CARD-1146).
Local 409 follow_up_agent_blocked guidance gives the published-seat Reply advice (the seat was released; reply and do not cancel) only when the shared admission query that Reply uses admits the linked release of a candidate park of the Blocked task, a current-attempt published park in Parked or ResumePending (CARD-1154).
Across all candidate parks of that task, any admitted park gives the published-seat Reply advice; otherwise, if some candidate has a linked release in state Confirmed with a non-null ConfirmedAt that fails admission, the 409 gives the mismatch text, which says that parked answer cannot be continued and names neither Reply nor cancel; otherwise the ordinary live/dead advice applies (CARD-1154).
Confirmed-park guidance performs one database read per blocked follow-up, independent of the number of candidate parks; the existing session-liveness read is separate (CARD-1154).
A candidate park whose linked release that query admits uses that 409 and says the published seat was released, whether or not the session row still reads Starting or Running; published-seat Reply advice requires that admission.
When no candidate park gives the Reply or mismatch advice, a live Blocked session refuses a follow-up with 409 follow_up_agent_blocked and names Reply or cancel, and a dead session names cancel and re-send.
Continue requires question classification plus standing authority, then the accepted-answer path.
Only an explicit Reply after confirmed prerequisite publication continues a parked prerequisite.
Report prose and a card moving to Done start nothing.
An old session TurnEnd cannot settle the new attempt.
The caller UserPrompt receipt is proven inline at completionSingleWriteBytes 86400, and for a local parent with Cwd set and no RunnerCwd at the production PtySingleChunkBytes 1024, where the transcript line is the pointer, the inbox file under that cwd is present, and the retained spill carries review-evidence and reviewed-sha (CARD-1104). A remote parent with RunnerCwd is not covered by that parked-receipt arm.

ReclaimScheduledAsync runs from the dispatcher pool-release sweep and from RunnerSlotReconcileJob and calls ReclaimLegacyAsync(32, 3).
The reclaim cursor is the singleton BlockedTaskParkReclaimCursors row Id 1 and advances after every visit, including failure.
A short tail wraps. ReclaimScheduledAsync shares one overlap gate and, unless ReclaimIntervalSeconds is 0, runs at most once per ReclaimIntervalSeconds. One run visits each eligible Blocked row at most once and stops at the smaller of the eligible count and page size times the pass budget.
The reconcile job's released total counts confirmed releases only and does not include visit counts.
A sweep's Released counts only confirmations produced by this run; a row Parked before the run is visited and counted in Visited and Registered but not in Released, and a run stops at the first row it has already visited (CARD-1129).
A failed or rolled-back confirmation contributes nothing to that sweep's Released count, even if a separate recovery confirms the same release before the sweep reads it (CARD-1147).
FreshLegacyWindow uses StableFor only as a duration and requires the server-clock interval since park.CreatedAt to reach 120 seconds; the runner's FirstObservedAt is ignored. An old CompletedAt is not the idle window.
A Held episode is not prepared again until its NextAttemptAt, stamped at now plus ReclaimHeldBackoffSeconds (default 600; 0 disables; a negative value is treated as 0), except park_workspace_reserved which stays immediate.
A refusal routed through HoldAsync on a Held row re-stamps NextAttemptAt from the same backoff and records the refusal reason (CARD-1135).
When PrepareAsync or CaptureSourceIdentityAsync loads a due Held park but cannot load its episode, it records park_episode_changed and the same configured Held backoff without changing the park state, revision, publication receipt or release ledger (CARD-1143).
With a positive Held backoff, a repeated or concurrent unloadable-episode refusal does not move an already future NextAttemptAt; zero or negative backoff still disables the delay.
Disabled or busy entry, intent-CAS and receipt refusals keep their existing behavior; proof verification stays read-only on an unloadable episode.
Known limits stay on CARD-1097 item 2 (resume reads the desktop checkout, not the runner mirror) and CARD-1104 for a remote parent with RunnerCwd.

CARD-0519 S10: a terminal session status alone does not close outbound recovery
windows. The optional transcript snapshot `TerminalComplete` is reader-owned EOF
evidence after the existing child-exit grace, with no pending partial line,
malformed JSON or changed file identity; Grok's pending output is flushed first.
`AcceptedStartedAt` binds that evidence to the session generation. The server
persists and checks every snapshot identity/payload and requires the original
owning prompt in that snapshot before closing its root or classifying machine
silence. Legacy/unreachable runners and incomplete persistence leave windows open.
Retention shares discovery eligibility and rechecks outbound protections under
the transcript mutation gate. Activation requires both server and runner support;
`ChannelOutbound:UnifiedRecoveryEnabled` remains false by default.

CARD-1610 S3 uses a bounded no-growth alternative for Failed-task report watches.
An ended generation stays watchable until a post-exit scan and a later scan prove
at least 15 minutes with no growth in its stored transcript sequence frontier.
`ScanFrontier` records that frontier; nullable `ReportTranscriptStableSince` records
the first stable post-exit observation and resets on growth. The clock must also
be at least 15 minutes beyond `EndedAt`. Scan backoff can extend this interval.
A complete late report forwards immediately and closes as `report_forwarded`;
absence of a report closes only after the drain bound. Uploads arriving after a
durably closed drain window are not forwarded and do not reopen it. Unknown
identity and superseded-attempt closures retain their existing fences. Recovery
isolates each item and reports errors after processing the remaining batch.

- **CARD-1022 release A uses one runtime backend decision.** Windows defaults to modern;
  Unix uses Porta and reports UnixPty without Windows discovery. The daemon composes nonempty
  environment before config; explicit direct-runtime requests, including empty, override ambient
  input. Local/phone-home capabilities, Windows custody and host argv agree. Legacy selectors and
  missing-pair fallback remain deprecated with warnings. Nullable wire deprecation preserves old
  peers; it grants no delivery authority. Conservative limits, spill, separate Enter and complete
  native UserPrompt confirmation remain required. Historical default-off statements below describe
  their original releases; B/C separately own refusal/removal.

- **Echo-gated SendLine keeps a minimum post-evidence pause (CARD-0977).**
  `EchoGatedLineSender` waits for composer evidence (or its bounded fallback), then
  waits at least `PreSubmitPause` on a monotonic clock before its one separate CR.
  Timer-resolution undershoot is topped up; the pause is an elapsed floor rather
  than an approximate delay. This does not grant submission confirmation or retry
  authority: the transcript and provider-specific post-Enter evidence still own
  those decisions.

- **Task input spills follow the bound session (CARD-0888).** An oversized refinement or
  blocked-task reply for a runner-bound session is staged as an immutable, queue-owned
  `.antiphon/inbox/<message-id>.md` body and written by that runner before its pointer is
  typed. A runner binding without RunnerCwd uses the exact authenticated input API pointer;
  it does not write to the desktop task directory. The input event retains the full logical
  body after queue spill bytes are released on complete UserPrompt evidence. Only the
  runner's explicit `spill_write_failed_before_input` result on the initial write can
  replace that queued row with the API pointer and a Warning in one transaction. Generic
  transport errors retain uncertain delivery evidence. A matching assistant complaint
  about an unreadable pointer projects Attention; silence is insufficient.

- **Grok startup readiness is a current-screen input gate (CARD-0778/0861).** At
  the captured Grok Build 1.0.41 layouts (80x24, 100x30, 120x30, 160x50 and
  200x60), the empty boxed composer, enabled
  hint and blank status row must settle for one second despite decorative
  header/MCP redraws. `Starting session…` queues work and is not ready. This
  gate authorizes only the first write; the queue's baseline and complete
  normalized `UserPrompt` remain the delivery verdict. Grok 1.0.41 drops the
  LF of a bracketed-paste body, so a single-line nonce or the production
  whitespace-insensitive whole-body matcher is required. Failed startup
  captures are local diagnostics, not transcript receipts. New size captures
  qualify Linux; the existing 120x30 Windows fixtures remain unchanged. Width is
  inferred from the composer border because snapshots do not carry dimensions.
  Other width/height pairs, including the clipped 40x20 layout, stay Unknown;
  trust and sign-in detection still take precedence at any size.
  At the default 60-second boundary, a Working screen extends observation in
  30-second steps up to 180 seconds total. An Unknown screen after MCP appeared
  earns one additional observation window on the same process, with no writes
  during that window. The gate still requires a settled positive composer.
  A failed retry records both windows in one bounded local capture.

  **Grok can replace a cold start once (CARD-2925).** A deadline on
  `Starting session…` records `GrokStartingSessionDeadline`. After the normal
  dead-session grace, the dispatcher may replace that failed pool worker only
  when the runner confirms the old process ended, its final transcript is empty
  and no input was attempted. The initial rules read can already be queued.
  A missing runner listing alone cannot authorize a launch. The same task and
  attempt keep their workspace and runner. A new session consumes the one
  relaunch and goes through readiness and the rules acknowledgement before the
  queue submits the brief. A second deadline follows ordinary failure handling.
  See `GrokStartupReadyOrderingTests`.

  **One brief after the Grok rules read (CARD-2948).** Initialization and recovery first look for
  the current task marker and dispatch window without taking a lock. If the brief appears missing,
  they take the Grok advisory lock, then the session queue gate, then the task row. The released-answer
  sweep takes the same advisory lock before the gate, and warm dispatch the gate before the task row. The active task and its brief are read again under the task
  lock, and the insert commits on that same connection before delivery or queue notification.
  See `GrokRulesMidTurnReachTests`.

- **Runner branch publication (CARD-0779).** A runner task's owned branch is published only as a
  fast-forward of its dispatch baseline. Settlement may publish the runner mirror's fast-forward
  tip on the task's behalf, then re-observes origin before moving the desktop checkout. A mirror
  with unpublished commits is never removed without `Force`; diverged work remains for recovery.

- **Host budget changes gate new dispatch only (CARD-0654).** The local limit and each runner's
  effective limit are evaluated when claiming new work. Lowering a budget or a runner's declared
  capacity below current occupancy leaves existing Working tasks and sessions running; it never
  authorizes a stop, kill, release or rebind. A held task remains Queued until a later tick finds
  capacity. Retained capacity-wait returns take a slot on their bound host before newly queued
  tasks, even on a tick with no queued tasks. They use the local limit or that runner's effective
  limit and do not count while retained.

- **A draining runner takes no new work and still serves its sessions (CARD-0727).**
  `ResolveForNewWork` refuses a draining or retired runner (`phone_home_runner_draining`,
  `phone_home_runner_retired`). `Resolve` is unchanged, so input, transcript, kill, release
  and every other call for a session already on that runner keep working. `acceptingNewWork`
  is false while `dispatchEligible` can stay true. A standing start on a draining runner is
  refused. Clearing the drain restores new work.

- **A drain redirect moves unlaunched work, never a session (CARD-0727).** A drain with an
  eligible `redirectTo` rebinds queued tasks that have not launched, including an explicit
  pin, and leaves a running session on the draining runner. SourceLanding tasks stay on the
  drained runner and are held. Callers do not edit `--runner` by hand. An ineligible redirect
  (unknown, disabled, desktop, self, or itself draining or retired) is
  `phone_home_redirect_invalid` and moves nothing. Kind-default placement falls through to
  the global default when the redirect cannot take work.

- **Completion recovery is event driven (CARD-0699).** Committed sourced settlement, completion
  publication and delivery failures wake the completion worker. Its durable backstop runs at
  startup, after failures, and every fifteen minutes. It walks bounded ID pages of unstamped
  sourced terminal results using a partial index; stamped history never enters recovery or
  legacy stamp repair. Queue insertion and the task stamp still commit together, and the
  existing digest/session lock prevents replay. Pending completion holds wake at their recorded
  deadline or distillation release, including after startup; caller turn-end remains the normal
  busy-session delivery trigger. Wakeup overflow requests a sweep, and repeated failures back
  off to sixty seconds. These wakeups are hints, never transcript-confirmed delivery receipts.
  The direct completion wakeup (`completion`) and the queue-side scheduled flush
  (`completion-schedule`) are both droppable through `LandDeliveryBoundary.DropWakeup` for tests;
  the boundary production registers drops nothing, and the fifteen-minute sweep is what recovers a
  row whose hints were lost (CARD-1360).

- **Runner and child-journal alarms use two clocks (CARD-0726).** A runner outage raises only
  after `Alarms:RunnerGraceSeconds`; a startup pass, event wakes and the
  `Alarms:SweepMinutes` backstop inspect runner eligibility and registered journals.
  The alarm state projects into attention; caller notes still use the ordinary queued
  `WhenIdle` path and require a complete `UserPrompt` for delivery evidence.

- **Working state is a committed projection (CARD-0701, Round 1).** Production queue gates/DTOs
  and agent list/detail read the DI-owned `SessionStateStore`. Each read, runtime ingest and
  synthetic restart boundary shares a per-session gate. PostgreSQL remains the record: publish
  only after the append's own commit, fold actual stored rows (including clipped stubs), and
  reseed after duplicate conflicts or ambiguous outcomes. A failed reseed is unavailable, never
  idle. Source `SessionTranscript` events retain their existing live-event meaning; they are
  not committed-state notifications. Existing queue/channel/task actions run after publication
  and outside the state gate. Queue lock -> state gate is permitted; the inverse is forbidden.
  Ingestion and retention refuse ambient/shared transactions that would publish before commit.
  Retention holds the gate through deletion and reseed; session deletion yields Missing.
  Board and project cascade deletion acquires session gates in id order before opening the
  transaction. It locks cards, then board columns, then boards, each in id order, with
  `FOR UPDATE` so foreign-key checks for new sessions and cards wait (CARD-0720). A card
  move takes its card before its target column, and a card insert checks its column before
  its board. A new card or a changed session set releases the transaction and gates before
  retry. The gates stay held across commit and reseed. A commit that does not land
  leaves the cached snapshot untouched. A commit whose outcome is unknown reloads, so a landed
  delete cannot stay Ready.

  The server fold keeps independent end-sequence/end-timestamp maxima and only post-end activity,
  using the exact SQL prefix rules without whitespace trimming. The runner's file-order classifier
  is unchanged. Working state grants no liveness, kill, delivery receipt or settlement authority;
  CARD-0679 live/unknown/gone and complete prompt matching still gate those actions.

  The land-note receipt reconciler (CARD-1121) may omit its receipt SELECT for one note only on
  a process-local negative proof bound to this committed state: server epoch, revision, reset
  epoch, accepted generation (equal to the scanned session's `StartedAt`), count and last sequence
  must be identical before and after a scan that read every candidate without a match, and the
  note save after it must have committed. The proof also binds the note, keyed row, attempt
  count, sequence floor, delivery start and generation, kind, legacy mode, note and queue state,
  verdict, exact ordinary body (at most 16,384 characters) and a Stopped or Failed scanned session.
  The catch-up pull still runs every pass; its failure is the expected answer only for a Stopped
  or Failed scanned session. Any committed append or retention reseed, restart, changed attempt or
  payload, other destination status, profiled, spilled or pointer body, `LegacyCheckNote`,
  timestamp-only floor, missing or disabled store, retained persist failure, catch-up persist that
  needed a reload (a recovered unique conflict), commit between the catch-up and the scan, or proof
  older than five minutes keeps the full scan from the keyed row's original floor. A proof never confirms,
  moves the floor, delays a pass or stops a session. A lookup, publication or clock fault
  refuses reuse; a metrics fault is swallowed and a valid hit stays a hit. Proofs are capped at
  256 and dropped when the note confirms or is reconciled as `Confirmed`, `NotRequired` or
  `LegacyUnverified`.

  The scanned session is the keyed row's AgentSessionId when ReceiptScanTarget.FollowsQueueDestination is
  true and that session row exists; otherwise it is the note's ParentSessionId (CARD-1157).
  A row typed as its own spill pointer is followed only when it carries the note's id and digest (CARD-2880).

  If Fresh moved a committed Outcome before its notification link was saved, the next due
  reconcile recovers the keyed row only for the same standing agent's current successor
  with the original digest (CARD-2944). The parent stays fixed. The restored link puts
  the outcome back under seven-day expiry before wakeup. Confirmation still requires the
  ordinary matching transcript evidence on the selected destination.

  Caller inbox collection and acknowledgement require a Running session under the queue
  and session locks. A standing token binds the request to its authenticated generation.
  On a never-typed row, `HoldUntil` and `LastDeliveryGeneration` identify the leased page
  and its reader. An old or unstamped page stays pending for collection after the lease
  expires. Acknowledgement reads the leased rows' source task IDs without locking the
  page, reserves those tasks in ascending order, then reserves the caller session.
  Both reservations use `FOR NO KEY UPDATE`. It checks the live generation and reads
  the lease again before committing the page and eligible settled report receipts together.
  On failure the page can be retried. Collection alone grants no receipt.

  An acknowledged page settles the land note of each message on it, as a receipt of its own kind
  (CARD-2955, which replaces the earlier rule that acknowledgement never confirms a land outcome).
  The next reconcile recognises the message by what only an acknowledgement leaves: Sent and
  Delivered with no delivery attempt and no start of one. It requires this note's id and text, and
  as reader the note's session or another conversation of the same standing agent, with or without a
  saved link to the message. A `ProviderInputWait` note is never settled by a page. The note becomes Confirmed at the time of the
  acknowledgement, with the reader in `CollectedBySessionId` and no `ConfirmingPromptSequence`.
  Readers that need proof by transcript require that sequence, so they do not accept it.

  Startup warms active sessions and sessions referenced by open tasks, queues or notes before
  hosted consumers start. A land note in `NotRequired`, `Canceled` or `LegacyUnverified` pins
  nothing. Warmup loads each cold session with its own statement under only its own gate, live sessions
  first, at most four at once, and never touches a ready session. The snapshot's row count is
  exact up to 100,000 and a floor beyond it; no reader needs more. A session that cannot be loaded stays
  unavailable (never Ready, never idle), is logged by id, does not stop the server from starting
  and is left out of the following passes for 2, 4, 8, 16, then 30 minutes. Three failed loads end a
  pass; sessions it did not reach load on first use or in the next pass. A multi-session read
  issues one statement for its cold sessions (at most 512); if that fails it asks one session at a
  time, so only the culprit is faulted. A canceled reader cancels its
  wait, not the shared seed. Missing/fault retries are throttled for five seconds after completion.
  A relaunch's restart boundary ignores that throttle, because nothing asks for it again.
  Defaults: 4,096 admitted sessions, terminal idle eviction after 15 minutes. Active entries and
  held/awaited gates cannot be evicted. The idle time of a pinned session starts when its pin ends. Over-capacity sessions use serialized uncached SQL loads;
  pressure is measured. A minute pin-maintenance pass reads session/ownership metadata and warms
  newly discovered IDs; it does not reload ready transcript summaries. Settings use `SessionState`.

  This is one server process with multiple runners, not a multi-writer cache. Out-of-process SQL
  transcript changes require a server restart before reads/actions resume. A new process seeds
  from PostgreSQL under a new epoch. `SessionState:Enabled=false` restores SQL-backed queue/agent
  reads while retaining ingestion serialization and restart-boundary publication. Settings are
  read at process startup. Roll back with this switch or the previous build and restart the
  canonical checkout, verifying `/api/version`; no migration or pool-setting change is needed.
  This work does not change Npgsql pool settings. Observe the effective sanitized flags and
  resolved driver/provider versions; do not infer the deployed reset setting from this document.
  Matched `noResetOnClose=true` and matched `false` are both valid attribution inputs. This
  comparison does not newly qualify either pool setting.
  Remaining metadata readers, binding/UUID caches, revision waiters and UI invalidation belong to
  Rounds 2/3. `GET /api/diagnostics/session-state` exposes metadata-only process/cache counters,
  live/unknown counts and sanitized provider/pool flags. `Antiphon.SessionState` meters and SQL tags
  `session-state.seed`, `.pins`, `.fallback`, `.identity` distinguish cold loads from residual reads.
  Diagnostics `efReadAttempts` and the `Antiphon.SessionState.Commands` meter count tagged EF
  read attempts (including retries), separately from durable rows and PostgreSQL statement calls.
  The binding counter remains zero until Round 2 tags/migrates that path. No SQL/parameters are retained.
  Use `scripts\antiphon.cmd measure-session-state-cache --mode Capture --phase Before|After --round R1 --evidence-root <dir>`
  on the desktop with an immutable evidence root and sanitized `--context-path`; the plan owns matched
  windows and final acceptance. Context includes `openClients`, `workloadKey`, `siblingShas`; a
  pre-feature baseline also needs `runtime` identity/live/unknown/version/pool observations.
  Compare works offline. CARD-0701 S0 writes schema-2 evidence with runtime/statistics/context
  observations every 30 seconds; gaps over 60 seconds, fewer than ten live sessions at any sample,
  changed population, settings, versions, sibling SHAs or workload observations make attribution
  inconclusive. Context is reread at every sample: keep its `openClients`, `workloadKey` and
  `siblingShas` observations current. Idle/activity labels come from completed transcript inserts,
  not window order; a matched pair needs an observed idle and activity window. Natural activity
  may require another capture. Schema-1 evidence remains readable; endpoints alone cannot certify
  sampled population and missing provenance is reported as inconclusive. Tagged binding SQL is
  recognized before generic classification; unmatched transcript SELECTs are counted explicitly
  and prevent complete attribution. Query/workload and CPU gates remain separate, and the collector
  never sets `accepted=true`. Desktop AC-1 is still owed before the first R2 activation; AC-2/AC-3,
  ordinary Review and landed-source Mutation remain separate. No reset, settings mutation, restart
  or synthetic prompt is performed.

- **Bound channel inbound survives a failed wake (CARD-0593).** The complete normalized envelope,
  native provider/conversation/message identity and recipient binding commit before Kafka offset
  acknowledgement. The bridge's wake loop may time out or meet a deliberate hold; the accepted
  envelope remains pending. Startup and periodic drains can hand it to one marked Channel queue
  owner, with durable mapping for every coalesced member. A failed flush retains the source for
  recovery, and a non-AlwaysOn recipient needs a direct flush when Running. The existing queue
  attempt floor, cap and complete matching recipient `UserPrompt` decide delivery. A
  `QueuedUserPrompt` or assistant row is not that receipt, even with matching bytes; a later
  complete `UserPrompt` can confirm an earlier uncertain attempt. Offset commit, queue insertion,
  SentAt, screen redraw and Running status do not decide it.

- **Channel journal payload retention follows a committed receipt (CARD-0768).** The retention
  sweep clears `ChannelInbound.EnvelopeJson` only after a complete recipient `UserPrompt` past
  the original attempt floor and 24 hours from that transcript row's server `CreatedAt`
  (configurable; nonpositive disables). It runs before ordinary session, transcript and queue
  pruning; direct prune calls preserve the last evidence while an inbound payload remains.
  The provider/conversation/native identity row and queue mapping survive for broker replay.
  An orphaned historical payload without proof stays intact and is counted without its content
  being logged. Agent-inbox attachment files have a separate lifecycle. An unowned inbound held
  by continuity, suspension or liveness gains one Critical pending-message incident per reason
  at ten minutes from acceptance, with durable reason-specific stamps. The hold still refuses
  session start and leaves the envelope pending.

- **Accepted @mentions are durable queued input (CARD-0696).** The router allocates an occurrence
  ID; acceptance commits one `WhenIdle` row with origin `Mention` and freezes its target and body.
  Replaying that ID validates the destination/body and never resets an attempt. Separate identical
  mentions stay separate turns. Queue startup, turn-end and stranded recovery deliver the row,
  including to a non-AlwaysOn session after a runner outage. `ChannelMessage` activity and `queued`
  diagnostics mean accepted, not submitted; only complete matching UserPrompt evidence confirms
  delivery. The debounce buffer before acceptance is still in memory. Explicit channel sends keep
  their immediate contract.

- **Immediate phone-home refusals preserve state (CARD-0696).** Mode Now, send-now and durable
  immediate enqueue check the current connection's recovery, socket and lease before mutating
  input state. A definitely unsent body returns 503 `phone_home_unavailable`: Now creates no row,
  send-now retains the entire prior row/attempt, and durable immediate enqueue removes only its
  own provisional row. This includes a refusal of the proactive overlay Esc before the first body
  write; the same exact restoration applies. Body-written or in-flight uncertainty retains attempt
  evidence for normal recovery; an unavailable Enter is never a refundable body attempt. Local
  readiness/Herdr/modal refusals and confirmed-gone sessions retain their own contracts.

- **Pending inventory has a five-second freshness bound (CARD-0696).** Before the accepted
  runner's first successful List, one single-flight bootstrap projection caches its active bound
  IDs, including an empty result, for five seconds after load completion. Failures are throttled
  for five seconds: previous successful knowledge survives; a cold failure propagates. The
  connection gate is never held over database I/O, and authoritative recovery wins a concurrent
  load. After recovery the directory uses connection inventory and tombstones, never this cache.
  A cached negative is not proof of death: callers with a session row use its active status and
  accepted RunnerId. Terminal rows stay terminal. The TTL never limits how long an outage's
  sessions remain unknown. CARD-0701 may replace this membership loader; it holds no transcript
  or working-state cache.

- **Channel replies require complete attempt-scoped identity (CARD-0584).** Every newly
  persisted Channel row carries a server-owned `[antiphon-channel:<queue-id:N>]` outer marker
  before input. User prose cannot select it. Main routing, TTL and machine follow-up gate 2
  use the same row-aware matcher: matching session, a submitted UserPrompt/QueuedUserPrompt,
  literal full marker and complete body, never a 120/200-character head alone. Normalized
  whitespace and whitespace deletion are permitted only for marked rows. Sequence must be
  above LastDeliveryBaselineSequence; without that baseline, original native Timestamp must
  meet LastDeliveryStartedAt minus the configured queue clock tolerance. CreatedAt is not
  native time. A native timestamp before the recorded LastDeliveryGeneration is rejected;
  a later standing resume does not invalidate an already completed prior-generation turn.
  Late-confirm's later SentAt never replaces the original attempt floor.
  Inline batches retain all member markers. Oversized batches persist the head's same complete
  marked pointer on every member, preserving the chat envelope, owned file and retry bytes.
  Marker bytes count toward transport ceilings. Only untouched legacy Pending rows may be
  wrapped; attempted legacy rows keep full LF-normalized ordinal matching, with original
  SentAt as a fallback only when attempt metadata is absent. Short raw legacy bodies need
  whole-prompt equality, and multiple legacy candidates need common delivered-batch evidence.
  Legacy matching refuses receipts containing a complete channel marker, including wrapped
  and batched prompts, even when the marked owner is stale or already settled. It cannot
  settle alongside a marked request. Machine fallback rejects channel framing only at the
  prompt opening or immediately after the batch context heading; quoted markers in genuine
  task/Check report content do not suppress their text or attachments. A complete earlier
  channel body quoted inside a machine report also remains report content when the machine
  row has its own complete opening receipt and eligible delivery-attempt floor. The same
  ownership decision applies to main routing, TTL and machine gate 2; a channel substring
  cannot settle an owed channel row or suppress that report. Machine batch context headings
  are recognized, settled machine rows retain ownership on restart, and absent/stale machine
  attempt evidence cannot override channel ownership. A real opening channel frame retains
  its clipped/stale refusal even when its content quotes a complete machine report.
  An ambiguous or unmarked newline-elided answer stays owed for existing loss handling.
  TTL requires a matching turn's own completed boundary and usable assistant text; later
  unrelated turns cannot supply either. Machine header/task/check identity, specialist exact
  equality, queue weak-body confirmation and input encoding remain separate contracts.

- **A queued runner spill is owned by its message row (CARD-0647 follow-up).** The row
  persists the exact file body and a runner-relative path derived from its Id before
  the first Input, including SendNow. The bytes stay until a complete matching UserPrompt
  is recorded, then the body column is cleared. A screen-only Delivered or LateConfirmed
  verdict is not that receipt. A pointer with no stored bytes is re-spilled from the source
  message when that text is still available, or the message is canceled as undeliverable. A
  null-body batched Completion is rebuilt from every member's frozen logical note before it
  is stored or sent; if that composition cannot be rebuilt, every member of the batch is
  canceled. The runner resolves the mirror and refuses a symlink that leaves it,
  including an unresolved link at any path component: Exists is false for a dangling
  symlink, and writing through that link follows it. An
  Input frame carries that Id with the body. The runner checks the path against the Id and
  writes the same bytes to the same file on retries. A fresh server process reads the row;
  another spill for the same busy session cannot replace it.

- **Screen-delivered spills retain a receipt obligation (CARD-1056).** An attempted
  Sent/Delivered row with retained bytes is reconciled under its session queue lock,
  separately from retry discovery. Only a committed, complete UserPrompt from that
  session can release it: sequence must exceed the original baseline, or, with no
  baseline, native timestamp must meet the original attempt start minus the configured
  nonnegative clock tolerance. No floor means no automatic release; CreatedAt and a
  later session generation never replace the floor. One commit clears the bytes and
  stamps LateConfirmed, preserving the row, wire pointer, path, attempt metadata and
  SentAt. A failed save leaves the obligation for the next pass. Direct flushes and
  the periodic stranded sweep converge even without TurnEnd, while working, stopped,
  absent or without input transport, independent of origin, AlwaysOn, retry cap and
  age. Reconciliation sends no input, charges no attempt and contributes zero newly
  delivered messages to the sweep count. CatchUp remains free of queue callbacks;
  queue-change publication follows commit. Pinned by
  [SessionMessageQueueDeliveredSpillTests](../tests/Antiphon.Tests/Application/SessionMessageQueueDeliveredSpillTests.cs)
  and [SessionMessageQueueDeliveredSpillRecoveryTests](../tests/Antiphon.Tests/Application/SessionMessageQueueDeliveredSpillRecoveryTests.cs).

- **Phone-home Grok (CARD-0490) is transcript-confirmed.** Registration, heartbeat and screen PONG
  are not delivery. The complete matching UserPrompt past the attempt floor is the receipt. Local
  HTTP/SSE is unchanged; remote sessions persist `RunnerId`/`RunnerStoreId`/`RunnerCwd` and never
  fall back to the local runner.

- **A planned server stop closes the phone-home socket with 1001 `server_stopping` (CARD-0716).**
  The shutdown drains in-flight launches for a bounded interval, then the host stops. A remote
  Starting row the runner still holds is re-attached by the restart reconciler. A row the runner
  never received is failed with the restart reason and carries the shutdown's task event.

- **A runner is dispatch-eligible only after a successful catch-up List (CARD-0633).** A failed or
  timed-out List leaves the runner ineligible and the pump waits `PhoneHomeRunner:CatchUpRetrySeconds`
  (default 5) before asking again. One session's transcript failure is a warning and does not fence
  the runner.

- **A reconnect fails in-flight phone-home requests with a typed error, never a cancellation
  (CARD-0679 D-5/D-6).** A request whose frame was written fails with
  `phone_home_connection_closed_in_flight` (the runner may have acted); one never written fails with
  `phone_home_connection_closed_before_send`. A remote adapter routes every call to the current
  connection, and `Resolve` refuses a connection whose socket closed. A remote launch failure
  or stop commits its non-resumable state and `pending:kill-generation:` intent together
  before the first kill RPC (CARD-2584). The first attempt and the slot job lock the same
  intent. Cancellation, admission refusal, a 429 or loss of the reply leaves that obligation
  pending. An explicit stop of any remote Starting launch, including a cardless
  standing resume, persists the launch fence in the Stopping row. Cancellation of a
  remote card resume uses the same fence. A missing process can still be in provider
  preflight. Even if the launch caller receives a rejection, the generation, runner
  store, workspace and any card stay bound while the fence is pending. After ten minutes since
  `LastSeenAt`, if no launch here owns the generation, reconciliation records a deferred kill
  even without inventory (CARD-2144). Time and an empty list release nothing. The retry accepts
  an ordinary generation kill on a connection advertising `killStopsLaunchV1` (CARD-0683).
  Older connections still require `LaunchFenced` from the original store. An operator can
  [close the intent with evidence](ops-http.md#close-a-runner-slot-release-intent-card-2078).
  Recovery refuses attachment to a generation with a pending kill. Provider readiness
  can type probes before any queue call and promote a legacy Starting session. The queue checks
  the exact runner, session and generation before any automatic input or attempt charge,
  including dispatch, watchdog and turn-end delivery to a legacy Running session.
  The expectation watchdog checks the same predicate before claiming its one attempt.
  Reattaching to a remote process preserves a working turn until its actual end.
  Startup, reconnect and scheduled sweeps share a two-minute retry deadline after an
  unconfirmed attempt. The job reads and updates the deadline on the locked intent. A
  transport loss before any kill attempt still permits immediate cleanup on reconnect.
  The pending generation holds the workspace even after the launch is marked Failed.
  An expired exit wait returns `exit-unconfirmed`. For compatibility the phone-home client
  verifies a kill acknowledgement against a fresh List before removing the generation
  from inventory. A live process or inconclusive read leaves cleanup pending.

- **A remote launch request the server's phone-home gate refuses before send is retried (CARD-2618).**
  Inside the Start-to-ready segment a `phone_home_request_limit` refusal from the server's own
  in-flight gate is retried up to three times at 1, 2 and 4 s on the service clock: re-sent before
  acknowledgement, readiness re-awaited after it. Each retry saves a task Warning before its delay, and a
  stop or revoked generation during the delay wins. A runner 429 is not retried. Exhaustion fails the
  launch through the CARD-2584 cleanup.

- **A live phone-home session is live to every `ListLiveSessions()` caller (CARD-0679 D-10).**
  `AgentSessionRuntime.ListLiveSessions()` unions the local runner's List, the in-process test
  adapters and `ISessionRunnerDirectory.LiveRemoteSessionIds()`: the recovered connection's cached
  inventory, replaced by each catch-up List and by a List every `PhoneHomeRunner:InventoryRefreshSeconds`
  (default 30), added to by a launch ack and removed from by `SessionExited` or a kill. It is never an
  RPC, and a connection that is recovering, lease-expired or closed contributes nothing. Without it the
  stranded-queue sweep, deliver-if-idle and send-now treated every phone-home session as dead.
  An exit or kill leaves a tombstone for that session generation: a launch ack or a List naming a
  generation already seen to end is ignored (the exit event can be pumped before the ack's
  continuation runs), a newer generation is not, and a List sent before a later ack or exit does
  not undo it. A tombstone lasts as long as its connection, never a timed window, so no reply
  continuation is too late for it. Each entry keeps when a List, ack or event last confirmed it; one
  unconfirmed for `PhoneHomeRunner:InventoryStaleAfterRefreshes` (default 3) refresh intervals stops
  counting as live even while heartbeats hold the lease, and that many failed refreshes in a row log
  a Warning.

- **Live, unknown, gone: only a confirmed absence is gone (CARD-0679, review 87af1bf6).** A
  phone-home session past the stale bound, or on a connection that is recovering, lease-expired or
  closed before a newer connection's catch-up List has answered, is *unknown*
  (`ISessionRunnerDirectory.UnknownRemoteSessionIds()`, `AgentSessionRuntime.ListUnknownSessions()`).
  Before the runner's first catch-up List in this process (a desktop restart) every session bound to
  it is unknown (`RemoteInventoryPending`, read with the session's `RunnerId` through
  `AgentSessionRuntime.IsLiveOrUnknown`), and with no inventory yet `UnknownRemoteSessionIds()`
  names them from the desktop's own record (bound to that runner, Starting/Running/Stopping), so a
  gate that tests list membership sees them too (review f87b49a7); send-now in that window is a
  retryable 503 `phone_home_unavailable` with the message kept queued. It is gone only after an exit, a kill, or a List from a
  connected runner that does not name it. Destructive "not live" decisions read
  `ListLiveOrUnknownSessions()` / `IsLiveOrUnknown`, so an unknown session is not
  failed, its attempt is not canceled and its card keeps its claim (card reconciliation, the manual
  turn wait, resume's already-running guard); queued delivery reads it too (stranded sweep,
  deliver-if-idle, send-now, schedule fires, channel targets), and an unreachable runner leaves the
  row Pending. Probes that act only on a confirmed live session (usage polls, compaction, watchdog
  answers, API-error retries, local-command polls, expectation nudges, policy relaunch) read
  `ListLiveSessions()` and skip it. A runner that never returns leaves its sessions unknown; an
  operator kill or the runner's return settles them.

- **A never-created session is held only on the runner's certificate (CARD-1153).** When the
  dead-session reconciler decides a Dispatched task whose session failed with the runner-unknown
  reason, CARD-1149 holds it Blocked (`dispatch_launch_absent`) only when the owning runner's
  inventory positively lacks the session, `AbsentLaunchPolicy` passes and the native history is
  proven empty. The code is `AgentTaskDispatcher.DecideAbsentLaunchAsync`.
  The decision leaves the task untouched in exactly these shapes: the owning runner lists the session or its inventory is unavailable; the task or its transcript is Working; the session row is gone; the task or session row changed before the hold commits; the certificate no longer holds under the lock; or the hold does not commit. Any other shape is decided by the existing failure rules.
  Pinned by `DelegationDispatchRecoveryBoundaryTests.C1149_Listed_or_unknown_runner_is_never_absence`,
  `DelegationDispatchRecoveryBoundaryTests.C1149_Changed_or_working_attempt_is_untouched`,
  `DelegationDispatchRecoveryBoundaryTests.C1153_Working_or_unknown_inventory_withholds`,
  `DelegationDispatchRecoveryBoundaryTests.C1149_Failed_hold_does_not_persist_on_a_later_save` and
  `DelegationDispatchRecoveryBoundaryTests.C1153_Final_certificate_is_revalidated_under_lock`; the gone session row and the failed
  commit are unpinned.
  CARD-1153 accepts native-empty evidence only from a fresh, authenticated never-created certificate for the same session, generation and owning runner store; a 404 or an empty transcript is not that certificate.
  Pinned by `RunnerAbsenceEvidenceContractTests.C1153_Real_unknown_transcript_has_a_separate_certificate`,
  `SessionRunnerAbsenceEvidenceClientTests.C1153_Rejects_noncertificate_wire_shapes`,
  `DelegationDispatchRecoveryBoundaryTests.C1153_Real_client_certificate_holds_original_input`,
  `DelegationDispatchRecoveryBoundaryTests.C1153_Real_client_bad_evidence_keeps_failure` and
  `DelegationDispatchRecoveryBoundaryTests.C1153_Final_certificate_is_revalidated_under_lock`.
  A fresh cold dispatch sends at most one prepare for the session id it just allocated, after the claim commits and before the launch is enqueued; warm reuse, boot-wedge relaunch and interrupted-launch resume send none, and a failed prepare does not stop the launch.
  Pinned by `DelegationDispatchRecoveryBoundaryTests.C1153_Only_new_cold_dispatch_prepares_evidence`.
  The certificate is requested only after the database pre-screen passes, under one deadline that
  also covers capability discovery.
  Pinned by `DelegationDispatchRecoveryBoundaryTests.C1153_Nonpristine_brief_never_closes_identity` and
  `SessionRunnerAbsenceEvidenceClientTests.C1153_Deadline_covers_capability_discovery`.
  Under the task-row lock the hold re-checks the first read's certificate against the locked row's session, generation and store, a monotonic age of 0 to 5 s since before the request, and the wall deadline taken then; a certificate that fails any of these withholds.
  Pinned by `DelegationDispatchRecoveryBoundaryTests.C1153_Final_certificate_is_revalidated_under_lock`
  and `DelegationDispatchRecoveryBoundaryTests.C1153_Certificate_age_is_monotonic`.
  Certification closes an unused session identity against a delayed start or attach; a record prepared or closed in an earlier runner epoch, or under another store, is never renewed.
  A later start or attach of a closed id is refused with `session_identity_closed` (phone-home
  `phone_home_session_identity_closed`).
  Pinned by `RunnerAbsenceEvidenceTests.C1153_Restart_or_store_change_never_renews_proof`,
  `RunnerAbsenceEvidenceRuntimeTests.C1153_Certificate_and_launch_race_is_serialized`,
  `RunnerAbsenceEvidenceRuntimeTests.C1153_Closed_identity_refuses_delayed_creation` and
  `RunnerAbsenceEvidencePhoneHomeTests.C1153_Authenticated_operation_preserves_binding`.
  The runner writes an Attempted marker before the first provider effect; when that write fails, the launch may still proceed and absence evidence is unavailable for the rest of that runner epoch, so no certificate can be formed.
  Pinned by `RunnerAbsenceEvidenceRuntimeTests.C1153_Creation_consumes_proof_before_effects`
  and `RunnerAbsenceEvidenceRuntimeTests.C1153_Store_failure_disables_proof_without_stopping_work`.
  The runner admits each evidence request once and only when its signed issue time is within 30 s of the runner's clock.
  Pinned by `RunnerAbsenceEvidenceTests.C1153_Certify_requires_every_fact` and
  `RunnerAbsenceEvidenceContractTests.C1153_Replayed_request_is_rejected`.
  CARD-1153 adds no automatic relaunch, and CARD-1151 owns the boot-stall behavior, which neither stops nor retries a session.
  Pinned by `DelegationDispatchRecoveryBoundaryTests.C1149_Hold_is_once_and_automatic_relaunch_bound_is_zero`,
  `DelegationDispatchRecoveryBoundaryTests.C1153_Real_client_certificate_holds_original_input` and
  `BootStallWorkingTickCharacterizationTests.Aged_prompt_only_Working_tick_detects_without_stopping_or_requeueing`.
  A server whose runner does not advertise `sessionAbsenceEvidenceV1` sends it no prepare, and that task's absent launch keeps the existing failure.
  Pinned by `DelegationDispatchRecoveryBoundaryTests.C1153_Only_new_cold_dispatch_prepares_evidence`
  and `DelegationDispatchRecoveryBoundaryTests.C1153_Real_client_bad_evidence_keeps_failure`.
  Routes: [ops-http.md](ops-http.md#two-processes-two-prefixes); key custody:
  [agent-credentials.md](agent-credentials.md#runner-absence-evidence-key-card-1153).

- **The dead-session grace is monotonic elapsed time (CARD-1161).**
  For Dispatched and Working tasks, `FailDeadSessionTasksAsync` continues while `TimeProvider.GetElapsedTime` from the
  `DeadSessionFirstSeenState` stamp is negative or shorter than `DeadSessionFailGraceMinutes`.
  A negative elapsed time withholds the failure and the hold and keeps the stamp. A wall-clock
  jump does not act while that elapsed time is inside the grace. A wall rollback does not keep
  the gate shut once the elapsed time has reached the grace. A server restart leaves the
  in-memory map empty, and the next observation stores a new stamp and waits again. The wall
  `UtcNow` taken beside the stamp is the argument to `CommitRecoveryObligations.ShouldHold`
  and is not the grace decision. Past the grace, a certified unattempted launch is held
  Blocked (CARD-1149/1153); a shape that is not that hold keeps the existing failure path.
  The sweep does not stop the session.
  Pinned by `DelegationDispatchRecoveryBoundaryTests.C1161_Dead_session_grace_is_monotonic`,
  `DelegationDispatchRecoveryBoundaryTests.C1161_Owner_names_the_monotonic_grace`,
  and `DelegationDispatchRecoveryBoundaryTests.C1161_Failed_caller_note_has_one_complete_user_prompt`.

- **A remote session is judged by the runner that owns it (CARD-2792).**
  The dead-session sweep and the delivery watchdog ask that runner, never the local list. A runner that is
  silent or unknown is no proof of death: the task stays open and the grace starts again. A process that the
  runner still lists keeps the task too. A row that records its end (exit code, signal, `SessionEndProof.Runner`,
  retired by an operator) is settled without a question. A Dispatched task with a dead remote row is left to
  the dead-session sweep by the watchdog.
  All remote runners of a pass are asked together, with one limit of 5 s, and one that lets the limit pass is
  not asked again for a minute. Nothing is asked while a task is inside its grace.
  A report that is already in the transcript settles a task that is held for either reason.
  Who learns of the wait: the `DeadSession` or `NeverStarted` attention row at once; the `DeadSession` row says
  whether the runner still runs the process or does not answer. The caller gets one note per start of the session and reason,
  with the task, the runner and the cancel. It comes at once when the process still runs, or when the runner is
  retired, disabled or not configured, and otherwise after ten minutes of silence. That note does not depend on
  the runner alarm, which sees neither a runner that is connected but slow nor outages shorter than its own grace.
  A note that could not be stored is tried again. A server restart starts the silence anew and can repeat a note.
  A row that ended as "Session runner does not know this session" is closed by a later answer of its runner that
  lists exactly this generation as exited (CARD-2796). The last records are pulled first, with a limit of 5 s, so a
  report still settles the task. If they do not arrive, the task is not failed: the hold and the ten-minute note above
  apply, for the desktop runner too, with a text of its own (CARD-2807). A row that records its end pulls too, and
  it is the ordinary case, because reconciliation writes a listed exit code within seconds. It waits as well, with one
  pull per grace, but fails ten minutes after the first failed pull. The attention row names the wait for the records.
  A report in the native transcript file still settles the task meanwhile. After one failed pull no other session
  of that runner is pulled in the same pass; those tasks stay due for the next one. A task or a session that changed
  during the pull is judged anew.
  The task then fails by the ordinary rule and is not dispatched again, because its brief may have been delivered.
  The failure says "No report is coming" only if the runner returned records. Another generation, a process that runs,
  or a silent runner closes nothing.
  The grace and the ten minutes belong to one start of the session: when it was started again and died between two
  sweeps, both start anew, and the caller can get a new note (CARD-2814). Each sweep forgets the tasks that are no longer Dispatched or Working (CARD-2807).
  Pinned by `DelegationDispatchRecoveryBoundaryTests.C2792_*`, `C2796_*`, `C2807_*` and `C2814_*`.

- **One conditional Ctrl+C can interrupt a working Grok turn (CARD-0491).** The request is opt-in (`interruptCurrentTurn`) and fail-closed: the server writes one `\x03` only when the mid-turn whitelist admits it, after the marked WhenIdle refinement row is stored, fenced on the session generation and the runner sequence. An uncertain write is not repeated. The one exception is `stale-observation` (CARD-2824): the runner then wrote nothing, and a working Grok repaints about twenty times a second, so the server reads and judges everything again, at most ten times and ten seconds. The transcript alone does not prove a running turn, because the record of its end can be missing. When the runner's records cannot be pulled, or it returns none, the refusal is `transcript-unread`. The same screen has to show an empty composer (its mark is `>` on Windows and `❯` on Linux) and, directly above the box or its task list, the row with a running time that ends in `[stop]`; after three looks without them the refusals are `composer-unreadable` and `turn-not-shown`. Two Ctrl+C can end Grok, so a second request sends no key until the transcript has a TurnEnd or a SessionRestartBoundary after the first key (`interrupt-unanswered`). For that the stamp in the `Detail` of the Refined event is saved before the key as `not-confirmed:unknown` with `after=`, the last transcript sequence, and gets the real outcome afterwards, also when the caller has gone away. A refusal leaves the refinement on the queue and names the reason. A Grok rules read that is typed and not acknowledged refuses with `rules-read-running`, because the key would cancel the read and fail the session (CARD-2823). `interruptWritten` records the key (`written`, `already-sent`, `refused:<reason>`, `not-confirmed:<outcome>`). `refinementDelivered` stays pending until the queue row's `DeliveryVerdict` is confirmed from a complete UserPrompt (`LateConfirmed`, or `Delivered` confirmed by that prompt). A newly stored live UserPrompt confirms that row in `ObserveTranscriptAsync`; `SyncTranscriptAsync` remains the catch-up when the live event was missed (CARD-1170). That confirm waits on the per-session queue lock only when a Sent `refine:` row still has a null verdict; with none outstanding, the observe path does not take the lock (CARD-1188). A cancelled TurnEnd flushes the row and is not a report boundary, so the task stays in its open status. A head-only prompt does not confirm the row. Ctrl+C stops the current turn or tool. It does not stop the session, and it can leave partial tool output or files. `refine` without `--interrupt` remains the non-interruptive path. Pinned by `AgentTaskMidTurnRefineTests.C0491_InterruptWritesOneConditionalCtrlCAfterTheMarkedRow`, `C0491_RefusalKeepsTheRowPendingAndSendsNoKey`, `C2824_*`, `C0491_CancelledBoundaryKeepsWorkingFlushesTheRowAndConfirmsFromTheUserPrompt`, `C1170_LiveUserPromptConfirmsSentRefinementWithoutASyncPump`, `C1188_UserPromptDoesNotWaitOnTheQueueLockWithoutASentRefinement` and `C1188_SentRefinementStillWaitsOnTheQueueLockBeforeConfirming`.

- **A transport loss during a remote launch re-attaches after the ack and re-queues before it,
  bounded (CARD-0679 D-8; lands with R5).** Inside the launch, a transport-class loss before the
  Launch ack re-sends the Launch with the same accepted generation (the runner answers a
  same-generation duplicate with the existing session and a different one with a typed 409,
  `phone_home_session_already_running`); a loss after the ack attaches a fresh adapter to the
  runner's session. Each retry first waits up to `PhoneHomeRunner:LaunchReattachWaitSeconds`
  (default 90) for the runner to be dispatch-eligible again, at most
  `PhoneHomeRunner:LaunchTransportRetries` (default 2) times, with the row still `Starting` and only
  before anything is typed. Exhausted, the session fails with a transport `FailureReason` naming the
  runner, phase, attempts and wait (never "A task was canceled."), and a post-ack failure records the
  generation-conditional kill intent above. Until R5 lands, such a launch still fails at once.
  A loss before the ack records that intent too when the Launch frame had left.

- **A remote launch belongs to the runner, not to the connection that asked for it (CARD-0683).** Once
  the runner has accepted a Launch, the end of its phone-home connection ends only the wait for the
  answer: the launch goes on, the reconnect does not wait for it, `Get` shows it as `Starting`, and a
  re-send of the same generation waits for it and is answered with its session. A connection that ends
  before that leaves the launch unaccepted. Under the mutation lock, admission reserves the session,
  workspace and capacity through publication or failed-start cleanup (CARD-2924). Writing the session's
  generation and starting the runtime happen outside the lock. Ordinary launches in disjoint folders
  can then proceed together if seats are free. A kill or session release waits only for its own ordinary
  start. A mirror waits for overlapping workspaces or the task whose slot it could replay. Workspace
  slot release waits for starts in that slot. Both pool operations wait for a start covering the entire
  pool or an uncertain path. Resets and custody placement keep their wider ordering. The runner logs the step times when
  admission holds the lock or the subsequent start takes over five seconds. A request waiting for its
  turn leaves with its connection,
  not executed and not answered: the server sees a transport loss, and a lost `KillGeneration` stays
  owed by its intent and is sent again. Only these end an accepted
  launch: `KillGeneration` for its generation or `ReleaseSlot` for its session, on any connection, from
  the launch's arrival on, so also during its sign-in probes; the runner's own stop or a forced
  `Retire`, which wait until the launch has cleaned up; and `PhoneHomeProtocol.LaunchTimeout` (two
  minutes, also the server's wait for the answer). A Linux custody placement is the exception to the
  first: once it is under way, a stop waits for it and then ends the session. The accepted generation is
  recorded before the process and is withdrawn only when the launch failed before any process could
  exist, so that launch may be sent again; a stop records the generation of the launch it ends at once,
  so a stop lost with its connection still fences it; in every other case a re-send of a generation whose session
  the runner no longer holds is a typed 409, `phone_home_session_generation_already_accepted`, which is
  also the answer to a launch that a stop ended. From the moment a session is published as `Running`,
  cancelling its caller does not end it, over HTTP as well.
  Pinned by `PhoneHomeLaunchConnectionLossTests`, `PhoneHomeSessionReconnectTests` and the `C0683_`
  cases of `PhoneHomeCommandDispatcherTests`.

- **No runner RPC inside a claim transaction (CARD-0633).** Branch push and the runner mirror run
  on `RemoteWorkspacePreparer` after the claim commits with the task still Queued, so a silent
  mirror cannot hold the row lock or the rest of the tick. The Claude credential probe
  (`GetProviderAuthAsync`) runs before that claim opens, on a 5-second budget; a timeout does not
  fail the task and does not hold `FOR UPDATE`.

- **A runner mirror belongs to the task's repository (CARD-0812).** The desktop worktree's
  `origin`, normalized to a repository identity, travels with the mirror request. The runner
  creates the mirror through the checkout at that origin. An unadmitted identity, an existing
  checkout at another origin, or a secondary repository whose push URL refuses the receive-pack
  dry-run is a typed refusal before mirror creation, never a fetch into the wrong checkout.

- **A runner session never writes the desktop checkout (CARD-0672 I-A).** The session writes its
  runner mirror; only the leased settlement sync moves the desktop worktree. That is why a
  prepared runner task (worktree cut, mirror recorded) launches without the repository mutation
  lease, while its first crossing, the worktree cut, keeps it.

- **A delegate's branch is the task's recorded `WorktreeBranch` (CARD-1213).** Two forms exist:
  `feat/card-task-<id>` and `feat/card-<n>-<stage>-<id>`. Selection rules:
  [Delegate branch names](orchestration-loop.md#delegate-branch-names-card-1213).

  | Behaviour | Test (TUnit, file) | What it asserts |
  |---|---|---|
  | Both forms parse to one 8-hex id | `DelegateBranchNameTests.C1213_ParseBothForms` (Antiphon.Tests, `Application/DelegateBranchNameTests.cs`) | legacy and card forms, bare and `refs/heads/`, upper- or lower-case hex, give `ShortId` `deadbeef` |
  | The worktree directory stays `card-task-<id>` | `WorktreeManagerGitIntegrationTests.C1213_ExplicitBranchKeepsDirectoryIdentity` (Antiphon.Tests, `Infrastructure/WorktreeManagerTests.cs`) | for both forms: symbolic HEAD is the requested branch, directory `card-task-deadbeef`, metadata `task-deadbeef` |
  | The runner mirror stays `task-<id>` | `RunnerWorkspaceBindingTests.C1213_BindingBothBranchForms` (Antiphon.SessionRunner.Tests, `RunnerWorkspaceBindingTests.cs`) | for both forms: mirror leaf `task-deadbeef`, symbolic HEAD and binding `SourceFullRef` are the requested branch |
  | A brief recovered into a session launched before git-common keeps the branch prohibitions | `DelegationDispatchRecoveryBoundaryTests.C1213_Recovered_brief_keeps_branch_protections_without_git_common` (Antiphon.Tests, `Application/DelegationDispatchRecoveryBoundaryTests.BranchProtections.cs`) | for both forms: the queue ensure path inserts a brief whose stored payload (read through its spill) holds the rebase/amend/reset/force-push sentence and exact push refspec; the session records one UserPrompt that completely matches the queued message body, which in this fixture is a spill pointer |

- **Workspace-use reservation (CARD-0459).** Create, requeue, dispatch (including ReadOnly),
  Answer/Continue/Refine, Land, card reopen, Start/Attach/Resume and Herdr attach consult a
  persisted workspace reservation. A claimed retirement excludes new use of that exact path and
  branch. Checking only a launch spec is not enough: the final adapter Start/Attach path
  revalidates. Cleanup never stops an owner. Completed retirement keeps a historical fence against
  stale resume; new work gets new coordinates.
  The dispatcher commits its `Launch` row before it knows whether the claim launches. A claim that is
  held, or a server that stops, leaves that row to the still-queued task. The next claim renews
  the task's newest row with the same path, ref and repository (`ReplacesTaskLaunches`): it raises
  `Generation` and `CreatedAt` and, in the same transaction, ends any other such row in one statement.
  Only without such a row does it insert one, so a queued task keeps one row however often it is retried.
  A release names the generation it was decided on and does nothing to a row renewed since. Rows of a session, of another task or at another key stay. Other callers must not set the
  flag: they release their own row by id, which would leave the task without one.

- **Herdr label following is generation-bound metadata (CARD-0462).** The shared durable
  admission consumes an hour even on refusal/failure; restart never resets it. File replacement
  precedes publication, and retirement/deletion share the snapshot path lock. The observer holds
  the pane lease through publication and never discovers a replacement pane. Current positive
  process/binding verification is required for each actionable GET. The server commits pins and
  watermark atomically under the manual writer's row lock, with pointer/generation/token fences.
  Explicit manual placement intent wins until a new accepted launch. See
  [Herdr label following](herdr-sessions.md#following-live-placement-labels-card-0462).

- **Queue discovery must be a superset of queue action (CARD-0501 re-review R2).**
  Every query that asks "what needs recovery/discovery/reconciliation" reads
  `QueueAttention`, not its own filter. The attempts cap gates the `Pending` arms — a parked row
  is at REST, and a session holding only parked rows is not woken — and deliberately does NOT
  gate the interrupted-`Sent` arm, because a crashed `Sent` row at the cap has not parked yet: it
  still owes a late-confirm and a revert to the visible parked shape. Excluding it from discovery
  stranded it `Sent` past the stranded sweep, past `ParkedMessageSweepService` (which reads
  `Pending`-at-the-cap), past everything but an unrelated direct flush. Widening discovery types
  nothing and charges nothing on its own — the flush path's own gates still decide — and a row it
  brings to rest stops being discovered, so the cost is one pass, not a standing one. Pinned by
  `SessionMessageQueueWedgedHeadTests.The_sweep_reaches_the_same_resting_state_as_a_direct_flush`
  compares six lone-row outcomes. Independent candidate assertions in
  `A_parked_row_stops_being_discovered_once_it_is_at_rest` pin exclusion after parking;
  `Fresh_NoSubmitOutput_is_discovered_before_stranded_age_and_delivered_whole` and
  `Fresh_ordinary_Pending_is_excluded_until_stranded_age` isolate the fresh-row recovery arm.

- **Specialist brief deadlines release the seat (CARD-2946).** At `dispatch_brief_recovery_held`, Check, Distill
  and Diagnose fail under the same task and queue locks. Ordinary tasks stay Blocked with the original input.
  The queue still owns all typing and composer protection. Nothing stops the standing session. Attention names
  the task after more than ten minutes Blocked or three consecutive checks without a reading. The latter uses
  the latest three results across both interpreter paths, excluding archived superseded notes and expectation
  audits. The next reading clears that alert. Independent specialist health rows remain visible throughout.

- **Abandoned work must not stay dispatchable (CARD-0501 re-review R2).**
  A failed `SaveChangesAsync` does not untrack what it tried to insert, so a caller that reports
  the failure through the same scoped context republishes it. `SpecialistTaskRunner` detaches the
  abandoned run task and its event where the write is given up on; otherwise a `Queued`
  interpretation nobody waits on reaches the dispatcher, occupies the standing specialist's seat
  against the next real run, and bills a result nobody reads. Pinned by
  `CheckNoteDeliveryHandoffTests.An_abandoned_interpretation_is_never_dispatched_after_its_write_failed`.

- **A queue retry must belong to the composer that took the typing (CARD-0501).**
  `LastDeliveryGeneration` records the normalized accepted generation before each typed attempt.
  Both Pending retry and interrupted Sent recovery require that generation, then the same
  composer reading as the F1 hold, before pressing Enter only (CARD-1505). A readable Claude
  box that is not empty, including a collapsed `[Pasted text #N]` placeholder whose body head
  is off screen, is Enter-only and is not retyped. For Claude a refunded attempt is still a typed
  attempt: a CARD-0103 refund after the body went out keeps `LastDeliveryStartedAt`, and the retry
  reads the composer before any re-type (CARD-2742). An empty box on two settled reads, or a
  kind with no readable box whose normalized head is absent, may retype. A missing snapshot
  or an unreadable Claude box defers and does not retype. A changed generation bypasses screen history;
  legacy null generations use a launch-after-typing clock check. Transcript late-confirm still
  precedes retry. Successful Enter-only recovery finishes the original attempt; failed recovery
  charges an attempt without moving the typing timestamp, baseline or generation. Parking bounds
  recovery, and any kill uses the generation captured before Enter. Backend-unreachable deferral
  remains uncharged when the body write never left (even if an overlay Esc preceded it): once the
  body or an earlier Enter left, the loss keeps the attempt and its floor so the next flush late-confirms
  before it types (CARD-0693; `SessionMessageQueuePhoneHomeDropTests`). A terminal task's Pending brief is canceled when never typed or when its
  generation changed; a possibly held body stays in recovery. Human SendNow retains expiry-only
  cancellation. Pinned by `SessionMessageQueueWedgedHeadTests`.

- **Skipping a queue row does not empty its composer (CARD-0501 review F1).**
  A Pending row a flush declines to deliver — a park at the attempts cap is the reachable case,
  and parking deliberately does not restart the session — may still be standing unsubmitted in
  the composer. Nothing may be typed on top of it: the terminal would receive both bodies as one
  prompt and the containment matcher would mark the innocent row `Delivered`. The flush therefore
  holds while any held-back row was typed in the current generation and the CARD-0650 composer
  reading says that composer is not clear — the same reading Enter-only recovery uses, so the
  two cannot disagree (CARD-1505). For Claude a non-empty box holds even when the body's head
  is off screen, which is what a collapsed paste looks like, and an unreadable box holds too.
  Kinds with no readable box keep the whole normalized head. An unreadable snapshot holds too. Release is a late-confirm (the ordinary exit), a demonstrably cleared
  composer, or a new generation. Cancellation is bookkeeping and never a release: a canceled
  typed row of this generation with no `SentAt` holds the queue flush and expectation direct
  send until any later `UserPrompt` above its typing floor, a composer shown empty, or a new
  generation (CARD-0266). It reuses CARD-0650's screen judgement, including two empty Claude
  composer readings and a hold for unreadable or collapsed-paste boxes. Human Send-now retains
  its operator-intent semantics. Pinned by `SessionMessageQueueWedgedHeadTests.C0266_*` and
  `AgentTaskCheckSweepTests.C0266_flush_types_the_completion_note_once_the_caller_composer_is_shown_empty`.
  The hold charges no attempt, parks
  nothing and kills nothing. A produced check note's whole journey — interpretation produced by
  `SpecialistTaskRunner`, placed by the real dispatcher, received as the interpreter's own whole
  `UserPrompt`, then the note's own enqueue, recovery and recipient `UserPrompt` — is pinned end
  to end by `CheckNoteDeliveryHandoffTests`.

- **The delivery attempts cap is durable, so interrupted recovery obeys it too (CARD-0501
  re-review F3).** Interrupted-`Sent` recovery selects on status, verdict and attempt age, and it
  runs before the Pending `DeliveryAttempts < MaxAttempts` filter — so the cap has to be enforced
  on that path in its own right. A crash between the Enter-only attempt charge and its failure
  handler leaves a row `Sent` with a null verdict already at the cap; recovery must not press
  Enter for it. Such a run is reverted to `Pending` with attempts kept — the parked shape every
  cap predicate reads — so the row stays visible, stays late-confirmable, and is held behind the
  F1 composer gate. No verdict is invented, because the crash lost that observation. The check is
  all-or-nothing across a recovered run: it is one composed body under one Enter, so one capped
  row parks the whole run. Late-confirm still runs first, a row below the cap still gets the
  Enter-only rescue, and nothing kills. Pinned by `SessionMessageQueueWedgedHeadTests`.

- **Tracked root exit is not descendant-exit authority (CARD-0478, incomplete Code checkpoint).**
  The opt-in modern PtyHost path retains its original job observer after root exit.
  Its irreversible seal precedes successful zero accounting and output drain;
  the host persists exact producer receipt bytes before replying, and the runner
  validates and persists accepted bytes before exposing a terminal custody result.
  An explicit kill request remains possible after root exit, including kill-all,
  but neither its acknowledgment nor session terminal state is a receipt.
  Ordinary custody reads do not seal a running generation. Store loss, crossed
  identities and unresolved session reuse refuse rather than inventing a new job.
  The application now persists the immutable generation binding before launch,
  imports exact receipts and seals the full attempt set before guarded cleanup.
  All ordinary acceptance and delivery/crash scenarios are not yet complete:
  **do not land or deploy this checkpoint**. See the
  [application continuation](investigations/2026-09-11-card-0478-application-custody-checkpoint.md)
  and [inherited runtime evidence](investigations/2026-09-11-card-0478-host-runner-custody-checkpoint.md).

- **Linux containment termination is not Windows job release (CARD-1614).** Terminal-task
  CleanupVerification can terminate a Linux cgroup tree. A Windows seal does not terminate
  the job; the existing 24-hour tracked linger and kill-on-close close remain that fallback.
  The task orchestrator invokes that cleanup after Succeeded, Failed, or Canceled settlement
  and retries unresolved residue. It is not periodic and it has no age deadline. Dead-host
  recovery kills only the recorded container and stays Unknown. A live host that adoption
  could not take stays alive for the operator to stop through an owned handle, after checking
  the exact binding, namespace, container, and host pid plus start identity. Missing or
  unreadable accounting is never zero. Prolonged Draining and unresolved Unknown are warnings
  only. Linux custody stays unadvertised until native qualification. A successful kill is not a
  receipt and is not a source-clean verdict. The host issues the kill helper at most once
  after a success, and after failures on a 1 s doubling backoff capped at 60 s; every explicit
  read still re-reads accounting (CARD-1617).

- **Linux tracked placement is decided at the shim boundary (CARD-2060).** The
  runner stamps a sixteen-second monotonic budget on the private launch frame, subject
  to the remaining request window and one-second reply reserve (CARD-2080). The
  original PtyHost binds an abstract Unix listener before spawn and authenticates
  the placed shim's kernel PID and UID. The shim proves its live generation and
  singleton membership in both v1 trees before it receives GO. The host commits
  the acknowledgement in memory after the required running manifest publishes.
  An uncertain release keeps the tracked attempt available for reconciliation.
  The first serialized ordinary observation publishes the committed revision-2
  proof. Natural completion requires that proof, root exit from the original
  PTY connection, fenced zero accounting and drained output. Ordinary reads
  leave processes running. Historical accepted receipt bytes remain replayable.
  Phone-home admission checks capacity, reserves the launch and records recent workspace use
  under the mutation lock. The generation is durable before process creation. Pending Linux placement releases that lock so
  a `ReleaseSlot` for another session can progress through its own runtime gate.
  The pending launch still orders other launches, workspace mutations and releases
  of its own session until registration or failed-start cleanup finishes (CARD-2084).

- **Queued standing launches retain their accepted generation (CARD-0466).** Start holds
  the source and chosen target's delivery locks through reservation commit and launch
  enqueue, including a Fresh target whose row did not exist before the reservation.
  The queue carries the accepted `StartedAt` at PostgreSQL microsecond precision;
  workers validate that immutable generation before adapter creation, later launch
  side effects, and failure evidence writes. They must never borrow a newer row's
  generation after Stop and resume. Locks release on rollback, and runner I/O stays
  outside the reservation transaction.

- **An exit from launch A must never close launch B of the same standing conversation
  (CARD-0502).** Identity is `(SessionId, AcceptedStartedAt)` — the UTC microsecond-normalized
  value committed to `AgentSession.StartedAt` at reservation, echoed by the runner as an
  opaque equality token. Every exit producer reads its own object's immutable generation.
  `CloseSessionOnExitAsync` and reconciliation's Exited / Failed-to-Running / list-absence
  arms compare that token with the locked row before any mutation. A missing token is not a
  match: legacy unbound exits and DTOs are declined (no implicit Failed, no re-adoption)
  and reported once per session per server uptime. The direct `ObserveExitAsync(Guid, …)`
  overload must not fill a missing token from the current row's `StartedAt`. A runner restart cannot retroactively
  bind an old host's metadata; such a session keeps stale DB status until explicitly
  recovered and launched with a bound generation. Delivery-failure cleanup and launch-tail
  teardown kill only via `POST /sessions/{id}/kill-generation`; a mismatch or 404 is never
  retried as an unconditional kill. Re-adoption counts committed Failed-to-Running
  restorations (cap 3, restart-reset) and latches one Critical escalation on the first
  subsequent eligible mismatch. A new server refuses generation-bearing launch/attach
  unless the runner advertises `sessionGenerationV1`. The first desktop stop (active or finished), the stalled-attempt scanner and the local stop retry send
  `kill-generation` with the snapshotted `StartedAt`, and a mismatch or a missing
  `sessionGenerationV1` advertisement skips the kill and never posts `/sessions/{id}/kill`.
  CARD-2834: the first stop and stall scan hold the matching session row through status writes
  and runtime removal, outside runner calls. A new scan ignores silence from before a resume.
  A missing feature raises one warning per session per server uptime, shared with the retry.
  A failed capability read propagates to the operator and leaves the warning available.
  Herdr attach sends the saved start, advancing the generation on same-pane reattach.
  Only an active operator stop on Herdr opts into legacy detach on the generation route.
  Under the launch lock the runner must see both a null generation and the explicit
  attached origin restored from the sidecar. It detaches without closing the pane and
  reports a separate detach outcome. An unbound launched session stays protected.

- **Startup diagnostics do not relax readiness (CARD-0420).** The runner restores
  transcript claims, completes the existing Herdr pass (including Pending/terminal
  representations), then completes the serial pty-host manifest pass before HTTP
  starts. Both health and session lists remain unavailable during that sweep.
  Milestone sink failures do not change adoption fate, cancellation or disposal.
  The returned adopted count still counts successful pty-host adoptions, not the
  fleet total or completed transcript catch-up. Restart-script wait expiry ends
  only observation; it never cancels adoption or changes session desired state.

- **A delivered boot prompt with no assistant row is a PROVIDER STALL, never a delivery
  re-attempt** (CARD-0353/CARD-0312). Once a prompt is transcript-confirmed, our bytes arrived —
  re-typing it, pressing Enter again or resending the brief can only double-submit. The next
  expected event is the model's first token, and its absence is the boot-turn deadline's business
  (`Delegation:BootModelWaitDeadlineMinutes`, 8, measured). The evidence ladder has five rungs,
  and only the fifth is about the MODEL: ready → composer → submit → transcript confirm → **a
  reply**. Screen movement is wedge evidence at rung 3, never reply evidence at rung 5.

- **A boot stall is detection, never a stop** (CARD-1151, decision Q-1 option B).
  A transcript-confirmed boot prompt with no model reply is detection only while the session is Working, runner-listed, or safety evidence is unknown. At eight minutes it records BootStallDetected; at the bounded operator threshold (20 minutes with defaults) it asks for an operator decision without failure, retry, input, stop or seat release.
  Pinned by `BootStallWorkingTickCharacterizationTests.Aged_prompt_only_Working_tick_detects_without_stopping_or_requeueing`
  and `BootStallDetectionTests.C1151_Operator_escalation_preserves_the_attempt`.
  The general and role deadlines do not terminalize that unresolved boot episode; positive model progress returns it to ordinary deadline policy.
  Pinned by `BootStallDetectionTests.C1151_Boot_protection_survives_all_deadlines`.
  No boot evidence permits an automatic failure or retry: under option B the narrow automatic boot failure/retry is retired, a terminal or missing session row stays with the dead-session reconciler's existing policy, a Pending brief stays with the delivery watchdog, a human Retry is the only retry, and S1's pristine absent-launch hold still takes precedence.
  Pinned by `BootStallDetectionTests.C1151_Listed_or_unknown_session_is_untouched`,
  `BootStallDetectionTests.C1151_Explicit_retry_retains_operator_semantics` and
  `DelegationDispatchRecoveryBoundaryTests.C1149_Absent_launch_is_blocked_with_original_input`.
  CARD-0079 is the only automatic Working stop authorization; boot-stall detection does not call it. Parking is default-off and provides no release deadline for an input-waiting session.
  Pinned by `CheckCompactionRecoveryFlowTests` (the compaction regression) and
  `BootStallDetectionTests.C1151_Detection_does_not_release_or_park`.
  The episode is keyed by task, attempt, session, accepted generation, launch clock and the
  accepted prompt's sequence; each stage is one `Warning` event whose Detail starts with the
  token and never carries prompt text, and the Overdue attention row is derived from the current
  boot facts (Warning from the 80% preview, Error from the operator threshold), so a model reply
  removes it. A queued-only prompt opens no episode. The operator threshold bounds visibility,
  not the task's lifetime: absent a reply or an explicit action the session stays Working.
  The operator threshold is `prompt + max(positive boot wait, operator wait)`: the boot wait is `Delegation:BootModelWaitDeadlineMinutes` (zero when `<= 0`), and the operator wait is `Delegation:ModelWaitDeadlineMinutes`, or 20 minutes when that is `<= 0`, so a disabled model-wait deadline still waits for a boot wait above 20 minutes.
  Computed by `BootStallPolicy.OperatorWait` and `BootStallPolicy.Facts`.
  This bullet is a delegate task's boot episode; a taskless AlwaysOn session's is the next bullet (CARD-1156).

- **A hung taskless AlwaysOn boot is reported, not recovered** (CARD-1156).
  A taskless AlwaysOn boot stall is detection, never a stop (CARD-1156, operator decision option A): the boot reply watchdog records at most one Warning receipt per episode (accepted generation, launch clock and boot prompt sequence) from the boot due (`Delegation:BootModelWaitDeadlineMinutes`, 8 minutes) and at most one Error receipt from the operator threshold (20 minutes with defaults), each in its own context and transaction, keeps the watch armed, and never stops, kills, fails, restarts, latches or types into the session or writes its supervision state.
  Pinned by `StandingBootWatchdogTests.C1156_Working_boot_keeps_its_session_and_supervisor_custody`,
  `StandingBootWatchdogTests.C1156_Episodes_deduplicate_and_reopen_only_for_new_identity`,
  `StandingBootWatchdogTests.C1156_Telemetry_faults_preserve_custody_and_future_writes` and
  `BootReplyWatchdogTests.boot_silence_preserves_existing_failure_history_without_creating_a_latch`.
  Its attention row is projected from the current boot facts: Warning from the boot due, Error from the operator threshold, and gone once the model replies, the session ends or a new launch or prompt opens a new episode.
  Pinned by `StandingBootAttentionTests.C1156_Current_boot_attention_survives_optional_history`,
  `StandingBootAttentionTests.C1156_Positive_resolution_clears_only_the_current_episode` and
  `StandingBootAttentionTests.C1156_Recorded_operator_stage_survives_clock_rollback`.
  Unknown evidence keeps the session: a policy input that cannot be read positively (provider delivery support, Grok rules, session row, generation, owner, task, prompt or reply) records nothing, an open task on the session (Queued, Dispatched, Working or Blocked) records nothing, a boot wait `<= 0` turns the watch off, and a missing runtime, a failed transcript pull or an absent runner listing still records from the stored transcript.
  Pinned by `StandingBootWatchPolicyTests.C1156_Emission_requires_each_positive_condition`,
  `StandingBootWatchdogTests.C1156_Fresh_evidence_revokes_stale_emission` and
  `StandingBootWatchdogTests.C1156_Evidence_variants_never_authorize_recovery`.
  A live session that no AlwaysOn agent points at and no Dispatched or Working task owns keeps the generic `bootSeq=` diagnostic: one Warning incident per boot prompt, then the watch is disarmed; it stops nothing and writes no supervision state either.
  Pinned by `StandingBootWatchdogTests.C1156_Evidence_variants_never_authorize_recovery` (`non-alwayson-legacy-diagnostic`).
  A hung taskless AlwaysOn boot is reported, not recovered: the session keeps running and keeps its seat until the model replies, an operator acts or the process exits; CARD-0079 remains the only automatic stop of a Working session, and no deadline releases the seat.
  Pinned by `CheckCompactionRecoveryFlowTests` (the compaction regression) and
  `StandingBootWatchdogTests.C1156_Working_boot_keeps_its_session_and_supervisor_custody`.
  The receipts are `LivenessProbeFailed` incidents keyed `standingBoot:v1;g=<generation>;l=<launch clock>;p=<prompt sequence>;stage=<detected|operator>`;
  they never carry prompt or composer text, and incident pruning keeps the current episode's
  receipts (`StandingBootAttentionTests.C1156_Prune_preserves_active_dedup_and_releases_resolved_history`). The operator decides: inspect the session or its transcript, then keep waiting, reply
  through the session, or explicitly Stop and Start/resume the agent.
- **The runner's herdr snapshot read is async on both lanes and bounded** (CARD-1365): `GET /sessions/{id}/snapshot`
  and the phone-home `Snapshot` operation await one `pane.read` under `SessionRunner:Herdr:PaneReadTimeoutMs`
  (default 3 000 ms, floor 250) on the runtime's injected clock, so a stalled herdr never pins a serving
  thread. A deadline is the unreachable class, 503 `herdr_unreachable`, which the server defers on; it is
  never an empty screen from the unfed mirror. A cancelled caller token rethrows unchanged; the pty-host
  snapshot stays the same in-memory read. Pinned by `HerdrSnapshotBoundedReadTests` and `HerdrRunnerSessionTests`.


<!-- CARD-0254 preserved source begins -->

## CARD-0254 preserved operational detail

### Preserved Gotcha #76

- **Usage-limit walls pause that model on that kind, not the fleet** (CARD-0022/CARD-0719): `ModelAvailabilityHold` is keyed `(Kind, ModelAlias)` and automatic rows use source `AutoDetected`. Manual source and deadline remain authoritative. A parsed reset is stored separately on `ApiErrorRecovery.ResetAtUtc`; the hold deadline is reset + 2 minutes. A dated reset without provider-host timezone evidence uses a finite estimated fallback and reports the missing zone. Delegated quota tasks become Blocked and require explicit re-dispatch; their session is retained and no retry prompt is sent. Taskless standing sessions retain paced reset-time resume. `/usage-credits` is not a remaining-quota readout.
- **Quota sweep and turn-end settlement converge** (CARD-0719 D-1c): a quota-blocked task still owns its refusal after it leaves Dispatched/Working, so a later sweep never re-arms `NextAttemptAt` as a taskless `SessionLimit`. The recovery row uses PostgreSQL `xmin` as an optimistic concurrency token; a stale repair cannot overwrite the settlement's `QuotaBlocked` resolution. A sweep revisits normal task settlement for a current delegated quota stub, including after a logged turn-end error; the next sweep can retry if storage remains unavailable.
- **Capacity auto-resume is paced and transcript-confirmed (CARD-0412).** Supervisor reconciliation is the sole granter (one outstanding grant per execution kind, oldest BlockedAt then Id for fresh waits; revoked handoffs rejoin at their re-arm DueAt so dead consumers cannot monopolize FIFO). Queue, standing start and dispatcher redeem that grant at the execution boundary with 60s spacing. An unredeemed grant expires after two configured admission intervals measured from `GrantedAt`; reconciliation re-arms its wait with DueAt at least two admission intervals in the future and grants the next eligible consumer. Wave revocation uses the same re-arm instead of leaving a Reheld dead end. Expiry spends no admission: only redemption increments AdmissionCount, and unsuccessful admissions still reach Exhausted. Re-arming a new action updates queue redemption keys atomically, while the session launch-dedupe stamp stays on the last launched action so the supervisor can start the next attempt; receipt-backed revalidation retains its action identity and admission count. This also bounds receipt-backed revalidation when its consumer has disappeared. Stalled-admission re-arming rechecks the wait under the provider advisory lock and commits before releasing it. A retained CapacityWait task stays Working on its lease, is excluded from MaxConcurrentTasks while waiting, and returns to a freed slot ahead of newly queued work. Confirmation is a matching UserPrompt, never enqueue or screen-only Delivered. Exhausted Attention (`CapacityRecoveryExhausted`) is derived from the durable wait. A task's prior waits end when its candidate changes (wall requeue, dispatch-time rewalk, routing-blocked resume) or it is cancelled (`Superseded`, reason `requeued:*` / `rerouted-at-dispatch` / `resumed-routing-blocked` / `task-canceled`); the dispatch gate matches a wait only on the task's current kind; a redeemed dispatch receipts its wait (`StartAccepted`) so the transcript progresses it; reconciliation cancels waits whose session or task has ended (CARD-0481).

### Preserved Gotcha #3

- **A parked message whose session has no open task is discarded by a sweep, never retried** (CARD-0091): after `ParkedMessages:MinParkedMinutes` (10 by default), a machine-origin parked row is marked `Canceled` on purpose and leaves attention; Ui/Channel rows, completion notes, and rows on sessions with open tasks stay parked for a human decision. `ParkedMessages:DryRun` logs candidates without writing them.

### Preserved Gotcha #22

- **17204 is the canonical production session-runner port.** AppHost, the Scheduled Task daemon, `scripts/antiphon restart-session-runner`, and `server/appsettings.json` target `http://localhost:17204`. Storybook is **17209** (`db7696d`) — it used to squat 17283. The E2E fixture starts and owns a dedicated runner on a random loopback port, with manifests and logs under `tests/Antiphon.E2E/TestOutput/runner/`; session-dependent tests never use the always-on daemon. `AntiphonAppFixture` probes its child runner's `{BaseUrl}/sessions` at startup and `EnsureSessionRunnerReachable()` fails those tests immediately only if that child failed (URL + status or exception), instead of burning a 30–60s "did not reach Running status" timeout. Historical context: on 2026-08-08 a stray `node.exe` was squatting **17283** (the leftover simple-mode runner port the fixture then inherited from appsettings), so launches got **404** instead of connection-refused and failed 30–60s later with no hint as to why.

### Preserved Gotcha #23

- **Transcript-format runner mismatch:** a session-runner that predates a transcript-format change now refuses the launch instead of silently tailing the wrong file; the fix is `scripts/antiphon restart-session-runner`.

### Preserved Gotcha #25

- **A stale API-error stub cannot settle a resumed task (CARD-0492).** After recovery adoption,
  settlement checks for a real typed or queued prompt after the stub, excluding compaction and
  other housekeeping records. A later prompt keeps the task Working for every error class.
  Recovery prompts carry the open task marker so the resumed report can settle normally.
  Shared release still pools a live session and warns if it is mid-turn. Unpinned reuse skips
  working sessions; TTL and cap retirement defer recently active turns and restart the idle
  clock. A working verdict with no transcript activity for a full idle TTL can still retire.

- **A task row that says Succeeded does not end a process, and a process nobody owns is a zombie
  by construction** (CARD-0221): `RecoverFromBindRefusalAsync` (CARD-0085) released a Worktree
  delegate with neither a kill nor a pool mark, so the janitor never saw it, reconciliation saw
  DB-Running/runner-Running, and `claude.exe 17088` burned a core for seven days while the runner
  listed it Running the whole time. Any new release path must leave the session in exactly one of
  three states — killed, pooled warm (`Idle` + `PoolIdleSince`), or owned by a standing agent —
  never "alive with no owner". `scripts\antiphon.cmd reap-zombie-agents` is the census
  (dry-run; `--execute --class PoolExpired` acts on the pool's own contract); the Failed/Stopped
  runner-claimed shapes belong to `SessionReconciliationService`, not the command.

- **Pool release needs confirmed exit (CARD-0691 R1 repair).** A failed kill keeps the session
  Stopping, its adapter and attempt owned, and no SessionExited event is emitted. Pool release,
  stale retirement and agent delete retain the owner when the session row is missing or runtime
  liveness is live/unknown, even if the DB says Failed/Stopped. AlwaysOn, board-owned and standing
  specialist agents are excluded from both pool sweeps and settlement release. Once Stopping is
  saved, a remote kill interrupted by caller cancellation still records its generation-conditional
  deferred kill with an uncancelled persistence token; reconciliation can retry when the runner returns.

- **Pool release is enforced by state (CARD-0691).** A reported `failed` releases like success;
  `Blocked` retains its conversation. The dispatcher revisits unowned pool delegates after
  `Delegation:PoolReleaseGraceSeconds` (default 120; zero disables the sweep), deferring mid-turn
  sessions. `SessionReconciliation:StoppingRetryAfterSeconds` (default 60) governs stop retries.
  Agent deletion stops first and refuses with 409 `agent_delete_session_live` when exit cannot
  be confirmed. The attention feed reports `PoolDelegateUnreleased` past twice the grace,
  `SessionStopStuck` for stops or pending deferred kills older than five minutes, and
  `SessionUnowned` for a session older than ten minutes with no current agent pointer, card
  or open task. The threshold is session age, not time since ownership was lost; a historical
  `StandingAgentId` supplies evidence, not current ownership. This projection never kills,
  stops or mutates a session or agent. Remote leak rows need confirmed live
  inventory; CARD-0679 unknown/pending inventory is not leak evidence. A pending stop intent
  remains visible as unresolved intent, explicitly naming unknown liveness.

- **A bind-refusal recovery needs zero ingested rows and a `done` report** (CARD-0551): all three sweeps (delivery watchdog, dead-session reconciler, overdue Gate 3) attempt `RecoverFromBindRefusalAsync` only for a session with no ingested transcript row; the JSONL arm accepts a file only when a later assistant record ends with the task's `[antiphon-report:<id> done]` line; a file with the brief and no report withholds the watchdog's kill and fails the task with the file path. Live miss 2026-09-18: two mid-turn Reviews with 46 and 59 rows were written Succeeded at exactly the phase-clock boundary.

### Preserved Gotcha #27

- **Never report a DB failure without the DB's own message.** `AgentService` used to catch `DbUpdateException` and rethrow "another operation changed agent data" with the exception discarded, so a duplicate-key error was indistinguishable from a real concurrency conflict — an intermittent test failure looked like a race on a row it had just created. `ConflictException` now takes an inner exception and `AgentService.DescribeDbFailure` names the constraint (`duplicate value on IX_Agents_Slug`). `ExceptionMiddleware.BuildStackTrace` already walks inner exceptions, so attaching one surfaces it in both the log and the problem-details response.

### Preserved Gotcha #29

- **Sessions survive runner restarts (pty-host split)**: Since the pty-host split (spec: `docs/superpowers/specs/2026-07-19-pty-host-split.md`), each agent session's ConPTY child lives in a detached per-session `Antiphon.PtyHost` process, NOT in the session-runner. `scripts/antiphon restart-session-runner` no longer kills sessions — the restarted runner re-adopts live hosts from `<SessionLogPath>/pty-hosts/manifests/*.json`. Scorched earth: `--kill-sessions` flag or `POST :17204/sessions/kill-all`. An orchestrator may use that path only for a session older than 24 hours that is idle (no Working turn, no live Blocked question awaiting an answer inside that window, and no unpublished work). A younger session, one with unpublished or dirty work, or one mid-turn, still needs the operator. Never use `-AllowWorktree`. The stops `RecycleUnpublishedWork`, `RecycleWorktreeDirty` and `RecycleGitAuditUnknown` are unchanged. Hosts run from shadow-copied binaries under `pty-hosts/bin/<yyyyMMdd-HHmmss>-<sha8>/` (never from `bin/` — running exes there would break builds); unreferenced version dirs are pruned automatically. A session-stop slot release acks the exited host (`EnsureExitedHostGoneAsync`, bounded by the release timeout) before it forgets the session and deletes the manifest. Otherwise the host lingers for 24 h with no manifest (CARD-2626). Its wait and kill act only on a pid whose start time equals the recorded host start, on every OS; an unknown start time never waits or kills.

### Preserved Gotcha #32

- **Multi-line input to an agent TUI: normalize line endings to LF, wrap in bracketed paste, submit with a separate `\r`** (REQUIREMENT; live miss 2026-07-29, mechanism nailed down by probe runs against real Claude 2026-07-31): in written PTY input, **`\n` is always a literal newline** to Claude (multi-line LF bodies land intact even unwrapped and gap-split), but **a `\r` mid-body acts as Enter and SUBMITS the fragment before it** — CR/CRLF line endings are the real fragmentation hazard. The **inbox** conhost (`%SystemRoot%\System32\conhost.exe`, 10.0.19041.1 here — the one `CreatePseudoConsole` in kernel32 launches, i.e. every pty we create) **strips `\e[200~`/`\e[201~` from written input before ANY client sees them**, so the wrap alone cannot be relied on to protect CR bodies. Corrected 2026-08-12 (CARD-0030): this is a property of that BINARY, not of ConPTY — a modern `conpty.dll`+`OpenConsole.exe` delivers the markers byte for byte, and real Claude does **not** "receive our pastes intact" today, it receives them as typing, which is exactly why it clips them (`PtyBracketedPasteContractTests`; `docs/investigations/2026-08-12-bracketed-paste-conhost-CARD-0030.md`). `SessionMessageQueueService.DeliverAsync` does all three (ReplaceLineEndings("\n") → wrap → separate `\r`); any new code path that types into a session must too. Pinned by `FakeClaudeContractTests` (CR-endings fragment, LF-endings intact — fakeclaude models the measured behavior) and `SessionMessageQueuePtyIntegrationTests.Large_multiline_channel_body_submits_as_one_intact_turn` (CRLF body through the queue lands as ONE turn; red without the normalization).

- **Runner brief pointers must fit the runner's single-write ceiling** (CARD-0649): fitting a brief to the inbox 900-byte inline ceiling is insufficient if the resulting pointer itself exceeds the runner's 1,024-byte write ceiling. The dispatcher stages a relative brief path; the queue replaces it with a longer message-owned inbox path before delivery. The pointer size check projects that final path, so a near-limit pointer becomes compact before the queue can spill it a second time. The CARD-0647 task-marker repetition remains on the explanatory pointer as a correlation safeguard; the original aff1b9c6 prompt loss was already fixed on master by 7851254ea, and this change does not assign a new root cause to it. `PtyDeliveryCeilingsTests.A_runner_pointer_is_measured_after_the_queue_expands_its_spill_path` pins the boundary, and `DurableRunnerSpillReceiptTests.Dispatcher_pointer_survives_queue_binding_and_reaches_a_complete_UserPrompt` pins the recorded receipt. Composer echo and a successful runner input frame do not prove a submitted UserPrompt is complete.

### Preserved Gotcha #33

- **Local slash-commands strand working/idle — and `/clear` FORKS the conversation file** (REQUIREMENT, live miss 2026-07-31): `/model`, `/clear`, `/status` … write `<command-name>`/`<local-command-stdout>` USER records to the JSONL with NO TurnEnd (no API call). Anything computing working/idle must exclude them from activity (`TranscriptKinds.IsLocalCommandRecord` — used by server `IsWorkingAsync`, client `isWorking()`, kept in lockstep) or the session reads "working" forever and WhenIdle deliveries strand. `/clear` additionally writes its record into a FRESH self-chosen conversation file (the original gains nothing) — the TranscriptTailer must FOLLOW mid-session forks (`TryFindNewerFork`, 10s scan) or ingestion, working/idle, and channel reply dispatch silently die for the rest of the session (an AZ Care reply after a /clear never reached Telegram). Real shapes pinned by `ClaudeLocalCommandCanaryTests` (headed); fakeclaude mirrors them (`FakeClaudeContractTests`); fork-follow pinned by `TranscriptTailerCompactionTests`. A bound tailer polls at 300 ms while bytes or input arrive and backs off to 2 s when quiet, opens the identity handle on a length or mtime change or every 4 s (a same-stat replacement is stale for at most 6 s), and keeps an exited child on the 300 ms poll until completion settles (CARD-1756).

### Preserved Gotcha #34

- **A compaction strands working/idle too — and the two records that do it carry no marker** (REQUIREMENT, live miss 2026-08-11, CARD-0041: a delegate badged Working for two days with a dead session, its brief Pending behind it): a manual `/compact` writes SIX records and no TurnEnd ever follows (compaction makes no API call). Four are already excluded; the two that were not are **the RAW typed `/compact …` prompt** — Claude records the literal typed text as a plain user record *in addition to* the `<command-name>` wrapper, so the 2026-07-31 fix caught only half the shape — and **the synthetic continuation prompt** ("This session is being continued from a previous conversation…", `isCompactSummary: true`). Both fixes are needed and neither may lean on the backfill timestamp override: the real timestamps are non-monotonic against sequence (the boundary is stamped *later* than the continuation that follows it). The rule is now: **a `(manual)` CompactBoundary is a turn END** (`TranscriptKinds.IsManualCompactBoundary`, keyed on the trigger `TranscriptNormalizer.FromSystem` writes into the text) and **the continuation prompt is not activity** (`IsCompactionContinuationPrompt`), in all three lockstep implementations. A newer CLI may write `<system-reminder>` or `<artifact-content-authored-by-others/>` before that sentence; it is still the continuation when the sentence starts within 512 characters, and normalize-time prepends the sentence when `isCompactSummary` is set. An **auto** boundary must stay housekeeping — auto-compaction fires when a request starts over the context threshold, i.e. MID-turn, so ending the turn there would type into a working composer and hand the runner's CPU watchdog a false "proven idle". Matching raw `/`-prefixed text stays REJECTED (a real prompt may begin with a slash; the boundary outranks it instead). Because reading idle is not enough on a session that will never take another turn, a manual boundary also fires a **narrow** flush (`SessionMessageQueueService.FlushIfIdleAsync`) — deliver-if-idle only, never `IsTurnBoundary`: the turn-end path would publish a spurious "Agent finished" on every idle `/compact` and attempt task settlement against the STALE pre-compaction report. The fix is retroactive by construction (all three rules recompute over stored rows; no migration). Pinned by `SessionMessageQueueDeliveryVerificationTests` (the real stored shape + auto/raw-slash negatives + the flush), `TranscriptWorkingStateTests` (file order, no override to lean on), the client `isWorking` tests, `TranscriptNormalizerTests`, `FakeClaudeContractTests` (fakeclaude emits the full measured set) and `ClaudeCompactionCanaryTests` (headed; `Fixtures/compact-full-manual.jsonl`).

### Preserved Gotcha #35

- **An HttpClient timeout is an OperationCanceledException — check the token before treating it as shutdown** (REQUIREMENT, live miss 2026-07-31): `HttpClient` throws `TaskCanceledException` (an OCE subclass) on its 100s default timeout. A bare `catch (OperationCanceledException)` that exits a polling/receive loop turns one transient network stall into a silent, permanent death of that loop — the Telegram gateway's ingress stream ended this way and the service ran on deaf for 19h with ZERO log output. Rule: `catch (OperationCanceledException) when (ct.IsCancellationRequested)` for shutdown; everything else is a transient transport failure to log + back off + retry. Background pumps must also log-and-restart if their inner stream ever ends (`TelegramIngressService.PumpAsync`). Pinned by `TelegramResilienceTests` timeout tests (FakeTelegramServer `EnqueueGetUpdatesHang`/`EnqueueSendHang`). The same rule holds after a dispatch commits (CARD-1679, live miss 2026-11-03: a desktop runner restart failed a server2 dispatch as "before a session existed"): the post-launch brief probe rethrows only on the dispatcher's own token and otherwise logs and leaves the brief Pending, and a session bound to another runner reads its liveness from that runner's phone-home inventory without a local List. Pinned by `CapacityAdmissionLifecycleTests` `C1679_*` and `AgentSessionRuntimeBoundedReadTests` `C1679_*`.

### Preserved Gotcha #39

- **A stale sidecar claim must never beat the session the file is named for** (CARD-0181): C1 is no longer first-wins forever. A claim carries a strength derived from the basename — **Exact** iff the file is named `<this-session-id>.jsonl`, **Heuristic** otherwise. Exact displaces heuristic (the displaced tailer drops the file, resumes discovery, and the server records `TranscriptClaimRevoked`, Warning / Critical when channel-bound, never a `TranscriptBindStuck` escalation); nothing displaces Exact; heuristic-vs-heuristic stays first-wins. Restore from sidecars derives the same way, so a sidecar pointing at `<X>.jsonl` for session `Y ≠ X` is restored as heuristic and yields the moment `X`'s exact-id step runs. **C0** (strictly narrowing): a GUID-named file whose namesake has a sidecar under `<SessionLogPath>/transcripts/` is refused for everyone else, including fork-follow — Claude's self-chosen fork ids are GUIDs too, so "GUID-shaped" is not the gate, "this runner launched that session" is. The 2026-08-09 migration shim (`same cwd, written in the last 20s, unique, no C4`) is **deleted**; a restart-adopted session that never bound stays unbound until new input satisfies C4. C2/C2b/C3/C4 and the fork-follow rules are untouched. Pinned by `TranscriptClaimRegistryTests`, `TranscriptAdoptionSafetyTests` CARD-0181 cases, `TranscriptBindingIncidentTests` ClaimRevoked trio.

- **An exited session holds little and polls nothing** (CARD-2738): the runner keeps it until its slot is released, often for days. Its live buffer is compressed at exit and reads back unchanged (`PackedText`). Its Claude transcript loop sleeps once the session has been over and the file quiet for 30 s, and drops its fork-scan candidates. A revoked claim wakes it, and so does a transcript read that finds the file different from what the loop last saw; that read answers `TerminalComplete=false` until the loop has read the file again. A line written after the loop fell asleep is therefore published when somebody next reads the transcript, not on its own.

- **A sleeping transcript loop holds no parsed entries** (CARD-2745): when the loop of an exited session falls asleep on a complete current file it drops the entries parsed from it and keeps a SHA-256 of the bytes it read. A read that wants any of them parses those bytes again, so entries and sequence numbers come back identical; a read past the last sequence parses nothing. Later reads share that parse for 30 s (`ReleasedReadHold`), so a page walk or several readers at once cost one parse and nobody keeps it longer; within those 30 s a read answers from the shared entries, exactly as every read did before this card. A terminal snapshot of an exited session never reads the transcript: it takes no input, so it needs no submitted-input proof. Only a missing file, a short read or a different hash means lost: the read returns none of the entries and answers `Unknown`, `TerminalComplete=false`, and once the woken loop confirms it that answer is permanent for the session. Any other IO error (a sharing violation, too many open files) keeps them released; that read answers `Unknown` and the woken loop tries again every poll, appending nothing until they are back. The new risk: entries live only in the file, so a file rewritten, shortened or deleted while the server is not reading (a server outage) loses them for good, where before this card the runner still held them. Claude only appends to its transcript and its own cleanup takes about 30 days, so this needs an outside writer. Herdr pane exits are unchanged: a `Detached` or failed-close exit does not prove the child is gone, so it neither packs the buffer nor lets the loop sleep. Pinned by `ExitedTranscriptReleaseTests`.

### Preserved Gotcha #40

- **A session must PROVE a transcript is its own before tailing it — cwd+recency binds a stranger's conversation** (REQUIREMENT, live miss 2026-08-09, CARD-0006): Claude's transcript root is per-cwd (`~/.claude/projects/<enc-cwd>/`), and several agents plus the human operator share `C:/src/Antiphon`. When an agent's own `<session-id>.jsonl` never appeared, the old discovery fallback took "the most recently written cwd-matching file" — **the operator's own live Claude conversation**. The agent then reported 65 of the operator's file edits as its own work, computed working/idle from a stranger's turns, and a channel-bound agent in that state would have relayed a private conversation to Telegram. `TranscriptTailer` now requires positive evidence for every non-exact bind: **C1** unclaimed (`TranscriptClaimRegistry`, one transcript ⇄ one session, restored from sidecars before `AdoptOrphanedHostsAsync` adopts anything), **C2** cwd match, **C2b** no conflicting `agentName` record (absence stays neutral), **C3** first *timestamped* record not older than the child process (waived on `--resume`, whose copied history legitimately predates the relaunch), **C4** a user prompt matching text this session was actually sent (`SessionInputLog`, fed from `RunnerSession.WriteAsync`) — the only positive id available, since **no transcript record carries a pid**. Restart re-adoption reads `<SessionLogPath>/transcripts/<sessionId:N>.json` and re-tails that exact path; the old "pre-existing but actively written, after 30s" arm is **deleted**, not tightened. Nothing qualifying ⇒ run with NO transcript (which correctly reads **idle** — the launch note is queued WhenIdle before any transcript exists, so "empty ⇒ working" would deadlock every launch) and raise a `TranscriptBindFailed` incident, **Critical when the agent is channel-bound**. Any new code path that picks a transcript file must go through these rules. Pinned by `TranscriptAdoptionSafetyTests` (14) and `TranscriptBindingIncidentTests` (4).
  Remote (phone-home) runners deliver `SessionTranscriptFault` and `SessionTranscriptBound` through `RunnerContractMapper` and `PhoneHomeRecoveryPump` to the same service after the owner check and the in-memory per-runner `TranscriptIncidentReplayGuard`, which refuses an equal record only while the guard still holds its key within `PhoneHomeRunner:TranscriptIncidentReplayWindowSeconds`; expiry, eviction and a new pump instance admit again (CARD-1219; `RunnerContractMapperTranscriptEventTests`, `TranscriptIncidentReplayGuardTests`, `PhoneHomeTranscriptIncidentTests`).

### Preserved Gotcha #41

- **The receiving TUI drops all but one ~1024-byte read chunk per event-loop turn — fakeclaude models it, OPT-IN** (CARD-0027 root cause, CARD-0028 model): our transport is lossless; the loss is in Claude's composer, which keeps ONE read chunk of a turn and discards the rest, cut on a 1024-byte boundary of the body, counted in UTF-8 BYTES. `ANTIPHON_FAKE_STDIN_CLIP=1` arms the deterministic worst case in fakeclaude (`=random` + `ANTIPHON_FAKE_STDIN_CLIP_SEED` for the live non-determinism, replayable; the fake prints `CLIP:mode=... seed=...` at startup). **Default OFF and it must stay that way** — `PtyLargeWriteTests` pins that OUR stack delivers 43 KB whole, which is true. Two transport facts any new test here must respect, both measured: ConPTY hands a single write to the child as SEVERAL reads up to ~14ms apart (so a "turn" window must exceed that jitter — the clip tests set `ANTIPHON_FAKE_BURST_MS=80`, well above the queue's 20ms body→CR gap), and it NARROWS non-ASCII input to one byte per char for a .NET peer regardless of codepage (so byte-vs-char chunking cannot be tested through the pty — `StdinClipModelTests` drives the model directly). Pinned by `FakeClaudeContractTests` (through ConPTY), `StdinClipModelTests` (arithmetic), `DelegationBriefCeilingPtyTests` (the brief ceiling end to end) and kept honest against real Claude by `FakeVsRealClipParityTests` (headed, `[Explicit]`, costs no model turns). **Scope, established 2026-08-12 (CARD-0030): all of this is true of TYPED input, which is all our pty can currently deliver.** Given a real bracketed paste — which needs a modern `conpty.dll`+`OpenConsole.exe` instead of the inbox conhost — the composer takes a different path and real Claude accepted **86 400 bytes in one write with zero loss**, while the same body unwrapped on the same binary still clipped. The ceilings are therefore correct *for the pty we create* and are coupled to it: do not raise them without shipping the binary.

The UnixPty envelope was measured with the fake-agent oracle (`card-1224-unixpty`). Markers survived. The recorded ceilings are single write 86400 bytes, brief inline 43200 bytes, and reply inline 14400 characters. A UnixPty body over the recorded single-write ceiling is still sent and raises OversizedTerminalDelivery.

### Preserved Gotcha #47

- **An interrupted turn ends with a marker, not a TurnEnd** (REQUIREMENT, live miss 2026-07-29): rejecting a tool call / Esc-interrupting mid-turn makes Claude write a `[Request interrupted...` USER message to its JSONL and NO TurnEnd. Anything computing working/idle from the transcript must treat that marker as the turn's end (`TranscriptKinds.IsInterruptPrompt` — used by `IsWorkingAsync` server-side, `isWorking()` client-side, and the queue-flush trigger in `AgentSessionRuntime`), or the session reads "working" forever and WhenIdle deliveries strand. Real-Claude behavior pinned by `ClaudeInterruptCanaryTests` (headed): a rejected permission dialog persists the marker; a plain Esc during a pure text stream instead UNWINDS the turn (prompt restored to composer, nothing persisted — no marker to see, and nothing strands because no prompt was recorded).

### Preserved Gotcha #48

- **A brand-new working directory opens Claude on the TRUST DIALOG, and everything downstream reads that as a healthy, idle session** (REQUIREMENT, live miss 2026-08-16, CARD-0047's standing check interpreter): Claude's trust prompt ("Is this a project you created or one you trust?") is per-cwd in `~/.claude.json`, so the FIRST launch into any directory nobody has run Claude in — a purpose-built scratch dir, a fresh worktree — parks the TUI on a modal and waits. That state is invisible to every signal we have: a modal makes NO output, so the quiet-period ready detector calls it READY; the composer then swallows every write; delivery verification correctly reports `NoComposerEvidence`; and the always-on kill restarts the session **into the same directory, onto the same dialog**. The specialist died this way on all seven of its launches, interpreting zero checks, with the deterministic-digest fallback covering for it the whole time. `ClaudeBlockingPromptDetector.ClearStartupTrustPromptAsync` now runs in BOTH Claude adapters' `WaitForReadyAsync`, after the quiet wait (the modal has rendered by then) and before ready is reported. **The trust helper answers only the trust dialog**: choosing the working directory IS the trust decision and the operator already made it, but keying "1" into a tool-permission modal would approve a tool call nobody authorised, and the generic numbered-menu arm is too weak a shape-match to type into a live session on — those are logged and left standing. Answering persists in `~/.claude.json`, so it fires once per directory, ever. The deny-all PreToolUse hook was NOT the cause and did not need narrowing (spec §4.2's open question, settled). Pinned by `ClaudeStartupTrustPromptTests` (unit) and `RunnerClaudeAdapterTrustPromptTests` (through the production adapter); the real-Claude shape stays in `ClaudeTrustPromptCanaryTests`. **CARD-0390 / CARD-0391:** Claude 2.1.258 paints an unnumbered highlighted list whose default is **No, exit** (ASCII `>`, not a numbered `1.`/`2.`). The answerer moves the highlight (`j`, then Down, then Ctrl+N) and sends Enter **only after the screen shows "Yes, I trust this folder" highlighted** — never Enter while No is highlighted. Measured 2026-09-05: `j` then Enter clears the dialog on modern ConPTY; inbox conhost delivers the bytes but the Select binding never fires. Linked worktrees are trusted through the canonical (main) repo root, so most `C:\Antiphon\worktrees\card-task-*` seats never see the dialog; non-git scratch dirs such as `C:\logs\antiphon\diagnose` do. `StandingSpecialistProvisioner` seeds `projects[<forward-slash key>].hasTrustDialogAccepted` at provision so those seats skip it. A dialog that still will not clear fails the launch as `LaunchBlock: TrustDialogNotCleared` (cwd, layout, and the seed-key remedy in `FailureReason`), not the generic "Agent process did not become ready."

**CARD-0449:** Both Claude adapters also resolve the narrowly parsed startup effort-default
picker through `ClaudeStartupReadiness`. The resolved `--effort` selects the matching row;
absent intent preserves Keep, and invalid or unmatched explicit intent withholds input.
Selection requires a fresh matching identity/highlight before each key. The 15-second
`ClaudeEffortPromptSettleMs` budget includes the initial 1.5-second settle, at most three
Enters spaced at least 1.5 seconds apart, and clearance on **two consecutive settled,
remnant-free, non-parsing frames** (`ClaudeScreen.IsSettled` — not the composer's hint-bar
wording, and not a "next modal" alternative: a modal that appears and holds still is accepted by
the same rule). Blank redraws and malformed remnants are not clearance; a lone dialog title still
blocks; a contradictory visible current effort fails. Every resolution appends
` [polls=P clear=C last=<gate> composer=live|absent]` to its detail, where `last` is `parse`,
`remnant:"<row>"`, `unsettled` or `none` — so `EffortDialogNotCleared` names the gate, and for a
remnant the offending row, without a diagnostic build (CARD-0449 D-4).
`EffortDialogNotCleared` preserves the bounded diagnosis through existing launch cleanup.
The gate remains active after the startup floor and throughout composer probing. Late
modals discard old probe proof without renewing its deadline or token-write allowance.
Disabling the probe still runs the gate. Other permission/choice modals retain their
no-input, probe-skipped pass-through. Scripted checks prove the control flow and local
ConPTY wiring; real-provider picker acceptance is recorded separately in CARD-0449's
verification report.

**CARD-0453:** the picker's copy is served per cohort (Claude Code 2.1.327: optional title and
labels with `{model}`/`{from}`/`{to}` substituted, a `cancelFirst` row order, built-in fallback
"Switch your default effort to {to}?" / "Yes, use {to} effort by default" / "No, keep {from}"),
so `ClaudeEffortPrompt.Parse` matches structure, not a sentence: a question row naming effort,
then exactly one block of exactly two option rows before the next rule, each naming one distinct
level, exactly one saying "keep" (that level is current, the other suggested). The question may
name no third level and a name in a label must appear elsewhere in the dialog. Anything else is
not the picker and gets no keys. The runner's key gate (`ClaudeDialogActions.AllowsEffortKey`,
via `ClaudeDialogObservation`) uses the same parse: the screen is a blocking effort dialog only
when its last non-blank row is one of the parsed option labels (or a label's wrapped end), with
no wording of its own. Remnants include the parsed dialog's own title and labels. A failed
composer probe (`ProbeFailed`) appends `; screen: <first 10 non-blank rows>`, each capped, to its
detail; every unbroken run of 16 or more characters is redacted, and a run ending a full-width
row also redacts the run that starts the next row (a wrapped secret).

**CARD-2735:** the composer probe token (`ComposerInputProbe.TokenFor`) is `zz` plus the session
id's first eight hex digits, each mapped to one of sixteen lowercase letters that no agent CLI
binds as a single dialog key: no digits (numbered options, the 0-3 feedback survey), no j/k
(Select navigation), no y/n (confirm prompts, Grok trust), no a (Codex approve-for-session), and
none of h, l, i, q or x. An unknown dialog standing when the token is typed therefore cannot take
any of its characters as a choice. Only Claude types a probe token; Codex and Grok readiness type
only their trust keys.

### Preserved Gotcha #49

- **Never kill a session on "the transcript does not contain X" without PULLING the transcript first** (REQUIREMENT, live miss 2026-08-16, same run): the live transcript stream is not a reliable clock. On session `e809ce65` Claude wrote the confirming `UserPrompt` **0.9s** after the submit and the server did not store it for **45 seconds** — six records landed in one burst at the exact instant the session was killed, because the flush is triggered by the session ENDING. So the kill produced the evidence that the kill was wrong, and the existing `LateConfirmAttemptedMessagesAsync` then marked the message Sent on the corpse. Worse, `IsWorkingAsync` reads the same rows, so the CARD-0055 working-kill guard reported `working=false` about a session that was visibly mid-turn on screen — **both brakes fail together because they share one dependency**. Waiting cannot win this race: a 90-second grace was tried on session `5536ae88` and still lost by the same 1.2s. `HandleDeliveryFailureAsync` now runs `GraceConfirmAsync` before anything destructive, which calls **`AgentSessionRuntime.CatchUpTranscriptAsync`** — the fetch-and-persist half of `SyncTranscriptAsync` with NO queue side effects, because `SyncTranscriptAsync`'s turn-boundary flush re-enters the queue and the caller holds the per-session lock. Confirmation is the same text match over the same stored baseline, so this can only ever turn a failure into a success on positive evidence; a body too short to identify by text (an auto-continue) is never grace-confirmed. `working` is recomputed after the window, so the pull fixes the working guard too. `PostFailureConfirmGraceSeconds` (20s) is a bound on the pull loop, not a waiting period. Pinned by `SessionMessageQueueDeliveryVerificationTests.A_record_that_lands_just_after_the_deadline_confirms_instead_of_killing`. Because that pull runs no turn-end routing, the exact Channel source ids the grace late-confirms are handed to `ChannelReplyDispatcher.OnLateConfirmedAsync` (the CARD-0313 re-dispatch, now also on this path; CARD-1247): the reply goes out without waiting for a later live event, a reply the live path already captured or settled is not sent again, and a grace that confirms no Channel row dispatches nothing. That dispatch is handed off, never awaited under the per-session queue lock every `HandleDeliveryFailureAsync` caller holds, because direct publication and loss notices await the outbound broker (Review d0f3fd63 F1): a held broker must not stall the session's next enqueue, send-now, cancel or flush. The lock owner's part ends at the committed Sent row; a dispatch failure is logged and leaves the reply owed to the next trigger. Delivery verdict semantics are unchanged. Pinned by `ChannelReplyLateConfirmDispatchTests`, including a held-producer entry through the real enqueue.

### Preserved Gotcha #50

- **A delivery is Sent only when its `UserPrompt` transcript record exists — never because the screen merely redrew** (CARD-0055, shipped `4bb65fb`/`0134964`/`8410d9a`/`165da34`): `SessionMessageQueueService.DeliverAsync`'s old verdict was "the output sequence advanced after Enter" (`WaitForSequenceAdvanceAsync`), and any redraw satisfies that — including the composer re-rendering the text it is STILL HOLDING. Measured on session `cefed08a` (task `817682e9`): a completion note (`ea2feb92`) was marked Sent at 15:16:20Z and sat unsubmitted in the composer for **104 minutes**, only reaching the transcript when the NEXT delivery's Enter pushed it in; the note behind it (`15c9150e`) was lost outright — its own Enter instead submitted `ea2feb92`'s stale body, a new `UserPrompt` record DID appear, the sequence DID advance, and it was marked Sent while its own text died with the composer. The fix (`WaitForTranscriptConfirmAsync`, `server/Application/Services/SessionMessageQueueService.cs:898`) polls `TranscriptEntries` for a `Kind == UserPrompt` row past a pre-write sequence baseline, re-pressing Enter every `ReEnterIntervalSeconds` (7s, default) up to `SubmitAttempts` (3) total, giving up after `TranscriptConfirmTimeoutSeconds` (30s) with the new verdict `NoTranscriptRecord` (`DeliveryVerificationSettings`, `server/Application/Settings/SupervisionSettings.cs`). **A record arriving is not enough — the 15c9150e shape proves the record's TEXT must match**: confirmation is `PromptSubmissionMatch.IsConfirmedBy` (`src/Antiphon.SessionRunner.Contracts/PromptSubmissionMatch.cs:163`, called from `TryFindConfirmingRecordAsync` at `SessionMessageQueueService.cs:967`), which contains-matches the normalized body's **HEAD** window (`MatchWindowChars` = 200 chars) against the normalized record — head, not tail, because the pty's known loss mode (CARD-0027) keeps tails, and a tail match could certify a clipped body as delivered whole. A body under `MinMatchChars` (12 — e.g. an auto-continue "Continue.") is unidentifiable by text and takes a weak-match arm (any new row past the baseline counts) — weaker than a text match, still strictly stronger than the redraw signal it replaces. Retries are **Enter-only, never a re-type**: if the first Enter really did submit, the composer is empty and a re-press is a no-op (the same contract `VerifiedPromptSubmitter` has relied on at boot since 2026-08-08); the per-session queue lock guarantees nothing else can be standing in the composer for a re-press to submit into. **Late-confirm runs before any redelivery** (`LateConfirmAttemptedMessagesAsync`, `SessionMessageQueueService.cs:596`): a message that was already typed once gets the matcher re-run over everything that arrived since ITS OWN stored baseline before it is ever typed again — so a false-negative confirmation (matcher blind, ingestion stall) resolves itself on the next flush instead of double-typing; this is what makes automatic retry safe. A `NoTranscriptRecord` verdict also gets a **working-kill guard** (`HandleDeliveryFailureAsync`, `SessionMessageQueueService.cs:1069`): if the session is mid-turn, the submit may have succeeded with the matcher blind, so the always-on kill is withheld and the message stays Pending for the next turn-end's late-confirm; not-working always-on still gets killed as before, for a fresh composer. At `MaxDeliveryAttempts` (3) a message PARKS instead — stays Pending, visible in the queue UI, excluded from every automatic redelivery path — and the parking incident is Critical when the agent is channel-bound (a parked channel reply is a human waiting on a dead line). When the session has zero `TranscriptEntries` at baseline time (unbound, or pre-first-turn), a queued or Mode:Now delivery — a queued first brief included — still attempts confirmation: the loop polls for a matching, timestamped, complete `UserPrompt` from the attempt-time floor (`TryFindUnobservableConfirmingRecordAsync`) and pulls the runner transcript while it waits. Only when the verification window closes with no such record and the screen showed a submit signal (for Claude, a readable box that still holds the draft is not a submit signal: Enter is re-pressed up to `SubmitAttempts` and a draft still standing at the deadline is `NoSubmitOutput`, CARD-2742) does it degrade to the screen-only verdict (`ConfirmedBy = Screen`, never a failure) and record `DeliveryUnverified`. That incident and the degraded receipt describe a bounded observation at the attempt — no matching record within the window, unverified until a later matching `UserPrompt` proves it — not an impossibility, and a redraw is not proof (CARD-1475; the incident is append-only history and is not rewritten when the record arrives later). **Boot/card-launch prompts (`VerifiedPromptSubmitter`) are the separate initial-submit exception**: at boot the transcript file does not exist yet — it is CREATED by the first submit — so waiting for a record before that submit would deadlock; durable proof of that prompt is still its transcript `UserPrompt`, read afterwards. Two assumptions this design bears its full weight on — Enter-on-an-already-empty-composer is a no-op, and a COLLAPSED paste's JSONL record carries the full body rather than the `[Pasted text #N +M lines]` placeholder (CARD-0037) — went unpinned until headed canaries measured them against real Claude; both held, so the spec's planned contingency (a weak-match arm for bodies above the paste-collapse threshold) was never built. Pinned by `SessionMessageQueueDeliveryVerificationTests`, `PromptSubmissionMatchTests`, `SessionMessageQueuePtyIntegrationTests` (through fakeclaude's `ANTIPHON_FAKE_SWALLOW_ENTER`), `ClaudeSubmitConfirmCanaryTests` (headed, `[Explicit]`), and their `FakeClaudeContractTests` CI mirrors (`Enter_on_an_empty_composer_submits_nothing`, `A_swallowed_enter_redraws_holds_the_body_and_the_next_enter_submits_it_once`, `A_collapsed_pastes_transcript_record_carries_the_full_body`).
- **The mark for unfinished terminal text follows what is known about each write** (CARD-2813): `AgentSessionRuntime.HasPendingTerminalInput` keeps the warm-pool retirement, the ghost-seat release, the missing-brief relaunch and the unsafe-delete answer away from a session. A write that was sent counts, and one that certainly never left changes nothing. After an unknown result the text it carried counts, and an Enter, Ctrl-C, Ctrl-U or backspace does not remove any. Writes count in the order in which they began, and one without an answer holds the mark. Only text that a person typed (`SendInteractiveInputAsync`) is a draft: text of an automatic step (`SendInputAsync`) counts from its arrival to its Enter, and a lost automatic Enter ends the mark unless text of a person is there too, because no other key may ever come and the seat would be held for good. A person's lost Enter is settled by a later Enter, Ctrl-C or Ctrl-U that arrives, or by the transcript record of exactly that text with a time not before the Enter; there is no time limit, and a warning in the server log names the session. Pinned by `C2813TerminalInputMarkTests`.

- **A screen that could not be read never ends a session** (CARD-2488, CARD-2821). When Claude's screen, or the runner's reading of it, fails after the text was typed (while waiting for the text to appear, at the first Enter or at a repeated one), or a dialog covers the box, the Enter is withheld and the attempt stays `Sent` without a verdict. "Send now" of a message without a row adds that row, and its caller hears `input_delivery_unknown`. Later passes find the record or press Enter only. A terminal of an always-on agent that really takes no Enter is still found and restarted: the sweep takes the attempt up 80 s after the typing (at most 60 s later), then follow 30 s for the record and 20 s of grace, so about 190 s after the typing, counted from when the screen can be read again. The picture comes from the runner and not from the program, so a hung program stays readable; while nothing can be read, the queue raises one Error at 80 s and ends nothing. A session that is not always-on is never restarted, and a person's message there is taken up again only at its next turn end or by "Send now". Codex and Grok have no box that can be read later: for them 15 s without one readable screen is still a failed delivery.
- **The queue does not repeat its Enter on a person's unfinished text, for up to 10 minutes after their last key** (CARD-2822, `PersonsTextLimit`). The first Enter behind a draft that already stands is as before: it sends both. The Enter that is repeated 7 s and 14 s after the first one is held back while text that a person typed stands in the terminal, and so are the Enter of a later pass and a first Enter that a key overtook. The message is `Pending` then, its attempt counted, the session is not restarted, and one incident for the attempt names the limit, as does the 409 of "Send now". When the text is submitted or cleared, a later pass asks the transcript first, then presses Enter if the message still stands in the box. Ten minutes after the last key the draft counts as abandoned, because one forgotten letter would otherwise shut the agent off and protect a terminal that hangs: Enter is pressed, what stands there goes out with the message, and a terminal that takes no Enter is restarted under the rule above. If the box did not show the message for certain at that moment (only the draft stood there, or a placeholder of Codex or Grok with a draft behind it), it may have arrived without a record: that Enter is repeated only while the box certainly still holds text, because the turn of the draft may have opened a dialog. Without a confirmation the message is parked and paged, and never typed again by the queue, also not into a restarted session. Only a terminal that still shows text took no Enter. An attempted message for Codex or Grok is typed again only into a box that twice reads empty. Into a box that certainly holds text only Enter goes. Without a readable box a dialog may be open, where an Enter would choose: then neither goes, and 10 minutes after the attempt, after a later key of a person or after the start of the server, whichever came last, the message is parked and paged (once the attempt is older than an hour, 2 minutes after the start of the server are enough, CARD-2850). (A known overlay of Grok is closed first, as before.) The source is the server's record of a person's keys (`AgentSessionRuntime.PersonsTextAge`; the mouse and the focus are no keys), because the screen is not enough: a stuck message is recognisable for certain only in Claude's box (captured frames), in Codex only as a single paragraph (captured frames of 0.160 and 0.177; none of a pasted one, which Codex shows as a chip) and not at all in Grok, of which no frame with a message in the box was captured. The screen adds two things. A box that twice reads empty (or, for Claude, as exactly the message), 3 s or more after the last key, ends the wait, because Esc or a deleted word leaves no trace in the record. And Claude's box shows a text that the server does not know, typed directly into a Herdr pane or before a restart of the server; its limit runs from the last change that the queue saw. For Codex and Grok such a text stays unknown. A correction gets a repeated Enter only while the box holds the whole of it and nothing else, and after the limit one Enter; a Codex pointer keeps its own rule without a limit. Pinned by `C2822PersonsDraftTests`.
- **An hour of typing in front of a message pages the operator once** (CARD-2832, `HeldByDraftPageAfter`). Every key makes the message wait ten minutes more (CARD-2822), so a key every few minutes holds it back all day. The hour runs from the first `held-by-draft` incident since the message was created, and a new attempt does not start it again. The page names the session and the age, never the message or the text in the terminal. The stored alert (`supervisor:HeldByDraft:<session>`) is the memory: it covers every message that existed when it was raised, also after a restart of the server. A message that already has a lost-delivery page gets no second one. Pinned by `C2832HeldMessagePageTests`.
- **A `Sent` row that nobody settled within the hour is parked and paged** (CARD-2850, `ParkForgottenAsync`). The recovery of an interrupted attempt ends at `InterruptedAttemptWindowMinutes`; after that an Enter or a second copy is no longer safe. The sweep reads the transcript a last time, also for a person's message in a session that is not always-on. A record confirms the row. Otherwise it becomes `Pending` with all its tries used, is never typed by itself again, and gets the page of a lost delivery. It waits while a turn runs, while the transcript cannot be read (a runner that is not connected yet) and while the session is not running. An empty transcript counts only ten minutes after the start of the server, because a runner that restarted with it answers before it has found the file. Rows that were parked in a session at the same moment share one page (`supervisor:DeliveriesLost:<session>:<moment>`), which covers the rest of them also after some were deleted, and no row that was parked at another moment. A brief of a task that is over is canceled after the look at the transcript. An attempt that got the `input-delivery-unknown` alert within its hour (a dialog in Claude) is parked without a page. Rows older than 24 hours, maintenance and rules rows, resume notes, supervision compacts and the rows of kinds without a composer reader (Grok, which has the `input-delivery-unknown` alert) are left alone. Pinned by `C2850ForgottenAttemptTests`.
- **A file brief that a running Codex may have got is paged after ten minutes** (CARD-2844, `Reason.NoSecondCopy`). CARD-1521 gives a process one copy of such a brief, and two empty screens do not release a second one. When neither a record nor the whole brief in the box appears, only a new process gets it again. The page says so, once, and does not propose "Send now", which would be held as well. A brief of a task that is over gets no page. Pinned by `C2844_A_file_brief_that_gets_no_second_copy_pages_once`.
- **Reconcile a late brief before paging** (CARD-2949). Even a busy or ended session can have a complete stored UserPrompt after a failed composer check. The brief must match in that session, past its attempt floor and in its recorded generation. Specialist input requires the exact prompt. A short text cannot identify a prompt, and Claude’s `/compact` needs a CompactBoundary. Only a valid receipt can mark the brief LateConfirmed, without another write to the terminal. When a task settles, exclude its delegate briefs (`ExecutionTaskId`), checks (`SourceTaskId`), task-specific system messages and the delegate's own FailureDelegate notices from individual and grouped pages. Completion and land notes use `SourceTaskId` to name the reported task. The caller still needs those notes and LateFailedParent notices. Each missed caller note, human message or open task's brief still pages once when no retry is owed.

- **The page of a lost message advises only what works** (CARD-2837, `DeliveryFailurePage`). Several ways to park a row fill up its `DeliveryAttempts`, so the page names a count only for verdicts that no such way writes, and otherwise the reason: typed and not confirmed, arrived in part, never typed into this agent. `AskSendNowAsync` asks at the time of the page what `SendNowAsync` would refuse the row for: a dialog, a Grok turn, a person's text, a box that cannot be read, a session that does not run, a resume that is not confirmed, a supervision note during a turn. A truncated or forbidden body and a typed `/compact` are never sent again, so their page names only the delete. A new refusal in `SendNowAsync` belongs in both. Pinned by `C2837ParkedPageTests`.
- **The queue and the attention list say the same about a parked message** (CARD-2837, `ParkedMessageText`). One sentence, written from the same `AskSendNowAsync`, is `parkedText` in the queue and the headline in the attention list. While "Send now" would be refused, the row offers "Open agent" in its place, if there is an agent to open. It names no number of tries, because no row proves how often it was typed: parking fills the count up, a cycle that only presses Enter is counted, and an attempt that failed before the first byte keeps its charge. Only `GET .../messages`, the attention list and the fleet group of Needs me look at a terminal, and only for parked rows. All these readers share the looks (`DescribeParkedAsync`): one at a time for a session, two screens for all its parked rows, eight sessions at once, the longest not looked at first. A look has 1.5 s, and a reader waits no longer than that. The look belongs to no reader, so one that goes away stops it for nobody. Its answer stands for three seconds or until the queue of the session changes, and a terminal that did not answer is left alone for a minute, in which any advice of that look still ends after the three seconds. A reader whose session has no place waits for one within its 1.5 s. A delivery never uses the screens of a look. Without a look the sentence says "Look at the session first" and advises nothing else. A pushed `SessionQueueChanged` is built without a look, partly under the queue lock, so the client reads the queue again when a push holds a parked row, and drops an answer that is older than what it shows. A look also asks the stored transcript, one question for the prompts that no earlier look has read: if the whole text is there as a prompt, the sentence is "It arrived after all", because no sweep confirms a parked row. A person deletes the message on that, so the prompt must have a time of its own after the start of the attempt, in the process that the message was typed into. If any other message of the session has the same text, the sentence is "Look at the session first". Not covered: a row without a baseline sequence, a message whose process was replaced before a look found it, a session that is not running, and a resume note that has its verdict while the runner serves the history again; there "Send now" works, and the text says to look first. Pinned by `C2837ParkedTextTests`.
- **The queue leaves a running Grok turn alone** (CARD-2825). Measured with the real program: text and one Enter during a turn wait in Grok as a row `#1` and leave no record before the end of the turn (headed probe of 2026-09-05, CARD-0355, whose log is quoted in the plan; a recorded frame of such a row exists only from the start of a session). Grok then offers `Enter:send now`: another Enter on the empty box sends the row at once. A submit on 2026-08-23 ended the turn as `cancelled` 43 ms before the new prompt (CARD-0159), and Esc cancelled a turn in 1.0.5. That the second Enter ends the turn follows from these two; no recording shows it. The queue repeats its Enter after 7 s without a record, so it did exactly that. Now "Now" and "Send now" type nothing while the transcript says working or the screen shows Grok busy (`GrokComposerScreen.IsBusy`: the running-turn row of CARD-2824, or `Ctrl+;:queue` in the last line). "Now" is refused with a 409 and nothing is stored; "Send now" is refused and the row goes out at the end of the turn. A `WhenIdle` message is still typed as soon as the transcript says idle, because a screen that is a moment late must not hold it back until the next turn. If a turn runs all the same, or begins between the look and the Enter, the message waits in Grok: no further Enter goes to an empty box, no Esc is sent, an always-on session is not restarted, and the message is not typed again. Its record confirms it after the turn. A "Now" sender hears that the message waits in Grok only if the screen is busy and the box is empty; a text that never appeared or still stands in the box is a failed delivery. A Grok that hangs but still draws looks like a long turn, so after `WaitInGrokLimit` (60 minutes) the message is parked and pages, without a second typing and without a restart (without output, see CARD-2835 below). The answer to an open `ask_user_question` still goes through at once, because it is asked for. Pinned by `C2825GrokRunningTurnTests`.
- **A Grok that shows a running turn and prints nothing for five minutes is restarted** (CARD-2835, `FrozenGrokAfter`). Grok draws its spinner several times a second, also during a silent command (1.0.41 on Linux: 25 snapshots in 10 s of `sleep 600`, `lastSequence` moved between every two). The rule needs a message that was typed and has no record, an idle transcript, a busy picture without the message in the box, and one value of the runner's `LastSequence` over readings that span five minutes. A moved counter, a failed reading, `Pending` (the runner then serves the last picture and counter of a terminal it cannot reach), another picture, a new process, or more than half of that time between two readings starts the count again. It is kept in memory, so a restart of the server does too. Then the message is parked and paged, never typed again, and the always-on session gets the ordinary restart, unless its counter moved during the last look for the record. Herdr sessions and agents that are not always on keep the 60 minutes. Not measured: Grok on Windows. Pinned by `C2835FrozenGrokTests`.
- **A repeated Enter goes only to a message that still stands in the box** (CARD-2836). The message's own turn can open an approval before its record arrives, and an Enter would choose there. For Codex and Grok the Enter after 7 s and 14 s is pressed only if the screen reads from the message to its end as it did before the first Enter, or if the box is known for certain: Codex' box holds text in one paragraph or exactly this message with its blank lines, Grok's box begins with the message. A box that reads empty gets no Enter, whatever stands above it: Grok shows a waiting prompt as `#1` directly there. What moves above the box (a clock, `Starting MCP servers`) does not matter. A later pass knows no earlier screen, so for it only the box counts; the message in the conversation above a dialog does not. It looks once more as the last thing before its Enter. Without a box the attempt ends as `Pending`, with an incident that says so. The always-on session is not restarted, because a terminal that hangs still shows the message in its box and is found as before. The message is not typed again before the box is back; after 10 minutes it is parked and paged. Its record confirms it at any time. Claude needs no such rule: the runner refuses every automatic write while its dialog observation is not `Clear`. Raw and OpenCode sessions get exactly one Enter, because nothing confirms their messages. Pinned by `C2836RepeatedEnterTests`.
- **Text that a person types while the queue waits for the record keeps the session** (CARD-2849). The queue looks for it before a repeated Enter, once more when the 30 s are over, and once more after the 20 s grace, before the always-on session would be restarted. Then the message waits as behind any draft (CARD-2822): at most ten minutes after the last key, so a terminal that hangs is still found. In Codex and Grok any key of a person after the first Enter, also an arrow or Ctrl-C, holds the repeated Enter back until a later pass, because it can have opened a dialog that is not drawn yet. Claude's runner refuses such an Enter itself. After the grace only keys that the server knows count: text typed past it (Herdr) in those 20 s is not protected. A cycle that a key ended is not counted against the terminal, so when it goes on for an hour the page of CARD-2832 goes out. A message sent with "Now" that is too short to be found in the transcript ("yes") does not wait in such a case: it is parked and paged, because its Enter may have gone out and a later pass could then only send it a second time. Pinned by the `C2849` tests in `C2822PersonsDraftTests`.
- **A Claude `/compact` is the exception: its receipt is the manual `CompactBoundary`** (CARD-1529, CARD-2809). It takes up to about two minutes and records no prompt, so after the confirm window its attempt stays `Sent` without a verdict, following messages wait, and the always-on kill is withheld. `CompactReceiptWindow` (five minutes from the write, a constant) ends the wait: the command parks, and the next ordinary message finds a real hang under the rule above. Only the command itself still standing in Claude's box (its head, its last lines, or a paste placeholder for a command of several lines) is a failed submit; a person's draft there is not, and the queue does not press Enter again on it. A `/compact` sent with Mode:Now that ends without a receipt is kept as a `Sent` row too, also when its caller has disconnected. Like a queued one it is therefore typed again when the session was restarted meanwhile, for up to `InterruptedAttemptWindowMinutes` (60) after the write.

### Preserved Gotcha #51

- **CARD-0055's Sent now also requires completeness, not just a matching head** (CARD-0024): `PromptSubmissionMatch.IsConfirmedBy` is identity (head window, 200 chars) and is UNCHANGED — C4 still uses it. After identity, `IsCompleteIn` requires the normalized `UserPrompt` row to contain the full normalized body (whitespace-free arm included, same as identity, so a Grok newline-join is not a splice). Identity without completeness is a new `DeliveryVerdict.Truncated`: park immediately (`DeliveryAttempts = MaxDeliveryAttempts`), raise `AgentIncidentKind.TruncatedTerminalDelivery` (25; Warning, Critical when channel-bound), do **not** kill, do **not** re-type (that would double-send). Late-confirm uses the same completeness check — a splice that lands after the confirm window must not be promoted to Sent. Distinct from `OversizedTerminalDelivery` (size-before-send). Boot/`VerifiedPromptSubmitter` stays out of scope. Pinned by `PromptSubmissionMatchTests` completeness cases and `SessionMessageQueueDeliveryVerificationTests` CARD-0024 tests.

**Claude paste receipts (CARD-2889).** Claude Code 2.1.354 can surround a busy
session's input with a pair of `pasted_content` lines. `ClaudePaste` removes
one frame with the same four-character hexadecimal ID at the two ends. The user
record of an idle session has two line breaks before that frame and one after it.
Claude writes a quoted `<pasted_content` tag as `<\pasted_content`, so a body
with such a tag is held as Mismatched. The queue operations
remain housekeeping. Only the drained attachment supplies a QueuedUserPrompt.
The queue also compares older stored records this way and keeps the existing
attempt floor, provider and prompt-kind requirements. A matching full refinement
can therefore clear a parked attempt before another write. Literal user records,
sent bodies, file bytes, note digests and spill ownership stay intact.

After identity, a failed completeness check with fewer normalized characters
is Truncated. An equal or larger count is Mismatched. Both park immediately,
retain the attempt for late confirmation and leave the session running.

### Preserved Gotcha #52

- **A failed launch must kill what it started, and reconciliation must see both directions** (CARD-0056, shipped `1793d6f`/`e9643f5`/`8458961`/`77065c3`): a 15-character `/remote-control` was typed into a healthy, resuming orchestrator (`cefed08a`) mid-resume-render, never reached its composer, and `VerifiedPromptSubmitter` correctly gave up after its 15s `EvidenceTimeoutSeconds` poll and threw `PromptDeliveryException`. The catch in `LaunchInteractiveProcessAsync` (`AgentSessionService.cs`) called only `adapter.DisposeAsync()` — on `RunnerClaudeAdapter` that is literally `=> ValueTask.CompletedTask` (`RunnerClaudeAdapter.cs:170`), because the agent lives in a detached pty-host that deliberately outlives the server. The process **leaked** while the row was marked Failed; the AlwaysOn supervisor then correctly restarted a replacement against that false signal; and `SessionReconciliationService.ReconcileSessionsAsync` only ever queried `LiveStatuses`, so DB-dead-but-runner-alive was invisible to it forever. Two leaked sessions were found live on 2026-08-16 — `cefed08a`, three days old, and `e12439ee` — and the leaked session was the **operator's own working conversation**, marked Failed while healthy. **The knock-on that made it worse than a leak**: `AgentTaskDispatcher.CallerIsListeningAsync` (`server/Application/Services/AgentTaskDispatcher.cs:624`) requires the parent session to be `Created`/`Starting`/`Running` before it will deliver a scheduled check-in, so the false Failed row **silently disabled CARD-0047 check-ins** for about four hours until the row was hand-patched. Four fixes, landed as four independently-testable slices: (1) **`KillAndDisposeAsync`** (`AgentSessionService.cs:427`) — kill with `KillGraceMs` on `CancellationToken.None`, then dispose — now runs first in all **three** leaking catches: `LaunchInteractiveProcessAsync`'s (`:398`), `StartAsync`'s outer catch (`:242`), and **`ResumeAsync`'s** (`:774`) — the third catch was not in the original plan and was found only while implementing; a kill failure is swallowed so it never replaces the launch failure being rethrown, since an `HttpClient` timeout arrives as a `TaskCanceledException` with nothing actually cancelled. (2) `SendRemoteControlCommandsAsync` now degrades instead of failing a healthy launch: a `PromptDeliveryException` on `/remote-control` (interactive AND card paths — it is monitoring, not the session's purpose, on both) is caught, `/rename` is skipped (nothing appends to a composer that may still be holding the first body), and an `RcDegraded` incident (Warning, `AgentIncidentKind.RcDegraded = 7`) is raised instead — the armed-marker timeout got the same incident, upgraded from a log line. (3) **`SendBootPromptWithRetryAsync`** (`AgentSessionService.cs:482`) wraps every launch-time write (`/remote-control`, `/rename`, a card's work prompt) and retries the WHOLE verified submit — type, evidence-poll, Enter — up to `BootPromptAttempts` (3, `SupervisionSettings.cs:180`) with `BootPromptRetryDelaySeconds` (2s) between attempts; re-typing is safe here specifically because the exception means no composer evidence appeared, i.e. the same check that would gate an Enter says the composer does not hold the body, so a retry cannot double-submit — CARD-0055's never-re-type rule governs the phase *after* evidence, this is the phase *before* it. If all attempts still throw, `TryLateConfirmBootPromptAsync` (`:556`) pulls the transcript (`CatchUpTranscriptAsync`, not trusted to have streamed) looking for a `UserPrompt` row past a pre-first-keystroke baseline that either names the command (`TranscriptKinds.TryReadLocalCommandName`) or satisfies `PromptSubmissionMatch.IsConfirmedBy` — proving the submit landed while the screen reads were blind. This is gated to resume-mode relaunches only (a fresh boot has no transcript file yet — CARD-0055's boot scope-out still stands there) and carries a **`BootConfirmClockTolerance` of 30 seconds** (`:461`) on the confirming record's own timestamp: a `--resume` re-ingests the conversation's copied history, which contains the *previous* boot's own `/remote-control` record, and backfill rebases unseen entries past the baseline, so sequence alone cannot tell the old record from a genuinely-late new one — only the wall-clock timestamp can. (4) `SessionReconciliationService` grows a third pass that fetches the runner's session list **once per sweep, unconditionally** (previously fetched only when a DB-live row needed checking) and, for each runner session reporting `Running`, looks up the DB row: no row at all ⇒ alert only, never kill (something nobody claims is still somebody's work); `Failed` ⇒ **re-adopt** (the default, `SessionReconciliationSettings.ReAdoptEnabled`); `Stopped` ⇒ **the only auto-kill arm**, because an operator already expressed stop intent and the kill evidently didn't take. Re-adoption demands *positive* evidence — a `Pid` or `HostPid` naming a real process **and** a per-session buffer probe actually answering (sequence advancement is deliberately NOT required: an idle session's sequence doesn't move, and "quiet therefore dead" is the exact shape of false positive that started this) — writes `Status = Running`, restores the owning agent only if its `PersistentSessionId` still points at this session (otherwise the row goes back to Running **unclaimed but visible**, for the operator to decide), and is capped at 3 re-adoptions per session per server uptime before the 4th flap escalates Critical instead of looping. **The constraint that outranks everything here: unclaimed never implies kill** — the false positive fired on a perfectly healthy session, and a reconciliation pass that resolved the mismatch by killing would have killed the operator mid-sentence. Pinned by `AgentSessionLaunchFailureTests` (11), `SessionReconciliationServiceTests` (14), and `PromptSubmissionMatchTests` (the `<command-name>` wrapper's match on `/remote-control` pinned directly).

### Preserved Gotcha #53

- **A mid-turn `QueuedUserPrompt` must not become the channel-reply turn's identity** (CARD-0233): `ChannelReplyDispatcher.DispatchAsync` used to take the latest `UserPrompt|QueuedUserPrompt` before the latest `TurnEnd` (CARD-0154's queued-only widen). A fresh-session bootstrap typed Mode.Now into a composer that was already answering a Telegram message landed as `QueuedUserPrompt` inside that turn; dispatch attributed the `Hi Phil` answer to `ChannelPreamble.BootstrapBody`, `PromptsMatch` failed, and 30 minutes later `ChannelReplyLost` claimed "no turn matching the message completed". Owning prompt is now the latest **UserPrompt** in `(prevTurnEnd, thisTurnEnd)`, falling back to `QueuedUserPrompt` only when that window has none; an in-turn queued prompt does not cap `QueryTurnWindowAsync`. `DeliverLaunchNoteAsync` yields to an owed Channel row (WhenIdle) instead of racing it. The TTL sweep distinguishes `StaleTtl` / `TurnIncomplete` / `TurnUnmatched`, and a lost reply is a targeted `ChatChannelService.SendAsync` to the originating conversation (not `ChannelAlertRouter`).

### Preserved Gotcha #54

- **A channel reply's route OUT must be as durable as the message's route IN — and a lost reply must never be a silent `return`** (REQUIREMENT, live miss 2026-08-17, CARD-0067, shipped `c4df66b`): `ChannelBridgeService` used to call `_dispatcher.Track(...)` into `ChannelReplyDispatcher._pending` — a `ConcurrentDictionary`, the ONLY store — immediately before `_queue.EnqueueAsync(...)` committed the inbound half to Postgres. Two stores for the two halves of one round trip, one durable and one not. A hard restart at 09:05:01Z killed four live correlations mid-conversation; the Family agent then wrote a wedding guest list **twice** (1 849 and 2 487 chars) and neither reply was ever published — Kafka shows nothing produced for that chat for 47 minutes — and `OnTurnEndAsync` returned SILENTLY on the resulting miss, so no log line, no incident and no surface anywhere recorded it. There is now **no correlation map**: `Track`/`PendingChannelReply` are deleted, the bridge no longer knows the dispatcher exists, and the reply target is resolved at dispatch time from the `SessionQueuedMessages` row (`Body` = the prompt to match, `ConversationKey` = `{provider}:{conversationId}`, handle from the channel catalog). **Any new code path that routes a channel message into a session must persist a Channel-origin row with a `ConversationKey`, or its reply is unroutable.** The one new column, `SessionQueuedMessage.ChannelReplySettledAt`, is the IDEMPOTENCY half, not the target half, and zero columns was genuinely insufficient: dispatch is re-triggered for the same turn constantly (a late `AssistantText`, the closing `TurnEnd`, a reconnect's backfilled boundary), so a durable target with no durable consume marker would **re-answer the last turn on every restart** — a duplicate into a live family chat. It is claimed BEFORE the produce and un-claimed if the produce throws, the same shape as the queue stamping `Sent` before it types; the migration backfills every pre-existing Channel row as settled, without which the first turn after deploy could answer a days-old prompt. Every channel correlation now ends in exactly one of two states: a published reply, or a **Critical `AgentIncidentKind.ChannelReplyLost` (21)** incident — raised when it ages past `PendingReplyTtlMinutes` unanswered (clock from `SentAt`, never enqueue) or its conversation key routes nowhere — swept both per-session on turn end and **globally once a minute** from `AgentSupervisorHostedService`, because the 2026-08-17 shape is a session that answers into a void and may never end another turn to be swept on. A turn-end MISS logs a Warning and deliberately leaves the correlation owed (a turn the operator started is normal; the TTL is the backstop). Same defect class as CARD-0055 in the opposite direction. CARD-0068 closed the remaining follow-up drop: `DispatchFollowUpAsync` used to bail when `turn.PromptSeq` was no longer the latest `UserPrompt` in the session, so seq 469 (the guest list) was discarded because seq 471 (a newer prompt) landed in the SAME `PersistTranscriptAsync` batch as the text it concerns — there is no window in which the trailing text exists and the next prompt does not. Follow-up now uses the same sequence window `ExtractTurnResponseAsync` already uses (`PromptSeq < seq < nextPromptSeq`, lower bound `MaxTextSeq`); a newer prompt is the window's upper bound, not a reason to throw in-window text away. Pinned by `ChannelReplyDurabilityTests` (6 — restart survival, no double-answer after restart, the Critical incident, no re-raise, unroutable, and owed-not-settled on a miss) and `ChannelBridgeTests.Trailing_text_still_follow_ups_when_the_next_prompt_landed_in_the_same_batch`.

### Preserved Gotcha #56

CARD-1247 (Reviews d0f3fd63 and 4457e553): grace and runtime late-confirm redispatch carry
the confirmed source ids, resolve their original complete prompt windows in sequence order,
and never select a newer completed turn in place of those sources. Direct publication uses
the same durable source-member locks and conditional ownership predicate as outbound capture:
the existing settlement marker is claimed only while both it and the delivery linkage are
empty. A concurrent dispatcher, capture or loss sweep cannot replace that claim. The producer
is awaited outside the queue lock, without an expiring claim; only a completed failed send
clears its own marker. Caller cancellation is checked before producer entry; once started,
the producer wait is not canceled independently of its actual send. Losing dispatchers cannot
register a trailing watermark for text they did not publish. The winner drains text that
arrived during its send. This repairs concurrency and preserves the direct path's existing
failure retry behavior; it does not give catalog-less/default-off publication the captured
journal's crash/uncertain-publication guarantees. No schema migration is needed.

- **A working session that makes no progress is a stall row, not a kill** (CARD-0153): `TaskProgressStalled` is detection only — Warning at 30 minutes of looping rows, Error at 90, Critical only if channel-bound. Never auto-kills, never auto-compacts, never retypes. Recover uncommitted work with `scripts/antiphon checkpoint-task --task-id <id> [--push]` (WIP commit, no kill), then decide: dismiss, cancel (`POST /api/agent-tasks/<id>/cancel`), or re-dispatch naming the checkpoint SHA. Grok's `contextFullness` badge is Grok's own numbers (single-call `turn_completed.usage.inputTokens` / `auto_compact_completed.tokens_after`) against the measured 500K window (CARD-0157); a multi-call turn does not move it. The idle-compaction sweep never types `/compact` into Grok (`RefocusCompact` is Unknown). CARD-0079 is the narrow exception for one Working shape only: an AlwaysOn Claude Check seat, an explicit `(auto)` CompactBoundary, its synthetic continuation, and silence of at least `Delegation:CheckCompactionContinuationWaitMinutes` (default 10; zero disables the next stop or resume). The coordinator confirms a fresh tail, commits the attempt, calls `POST /sessions/{id}/stop-compaction-continuation`, then strict-resumes that same conversation. The episode stays open until a new useful Check and the whole caller UserPrompt; it does not authorize a stop of any other turn. An unresolved legacy Check publication keeps its interpreter task, session and transcript, and a confirmed publication keeps its identity so a later capture cannot mint a second note.
<!-- CARD-0254 preserved source ends -->

### Gotcha #57

- **`/remote-control` is not idempotent — a live bridge opens a blocking management menu, and enqueue is not a prompt** (CARD-0292, CARD-0514): Armed/Unarmed/Unknown is classified immediately before any automatic write, on every launch mode. Armed or a current menu suppresses arming; Unknown withholds automatic RC and records monitoring degradation. Automatic arm is a typed maintenance row (System at boot, Supervision from health) with accepted generation, at most one Enter, never a `DeliveryVerdict.Delivered` or synthetic UserPrompt. Health no longer re-arms or kills an armed/zero-connection bridge. Exact-menu observation is independent of working/idle and of RC connection-watch; automatic Esc is idle-gated, one per episode, and verified by two clear grids. Open `RemoteControlModalEpisode` rows are the Attention source (`AttentionKind.RemoteControlModal`); they block ordinary queue bytes until proven clear. Automatic body/Enter/Esc use `POST /sessions/{id}/conditional-input` when the runner advertises `conditionalMaintenanceInputV1`; there is no fallback to raw `/input`. `queue-operation` JSONL is still never confirmation. CARD-0354: Claude's `/remote-control` is a declared local command (`WritesUserPrompt: false`). Claude RC connection count is a supported omission off Windows. A missing count is not zero connections.

### Gotcha #76

- **Antiphon's `remoteControlEnabled` flag and `/remote-control` preamble do not decide whether claude.ai lists a session** (CARD-0306): Claude Code auto-connects when `remoteControlAtStartup` is unset (org default `true` on this machine). Antiphon forces `false` on every `AgentKind.ClaudeCode` launch via `--settings <file>` in `BuildRuntimeLaunchSpecAsync` — including pool delegates with `remoteControlName: null`. The preamble is then a real opt-in. Do not put this overlay in `AgentSessionLaunchComposer` (pool delegates never call it). Do not write `~/.claude/settings.json`. Live pool sessions already bridged retire with `PoolIdleRetireMinutes`; they are not disconnected by this overlay.

### Gotcha #77

- **A ConPTY `Kill()` that only signals the TUI leaves MCP children holding the worktree** (CARD-0308): Claude/Grok MCP servers are typically `cmd.exe` wrapping `node.exe` with cwd = the session working directory. `ModernConPtyConnection` already assigned them to a kill-on-close job at spawn, but `Kill()` used to call `_process.Kill()` on the top-level pid only. The job closed when PtyHost `Dispose`d, which is after a Shutdown ack — and `PtyHostLingerHours` default 24 keeps the host if that ack never arrives. Settlement then reports the tree gone while `todoist-mcp` still has `.worktrees/card-task-*` open; `git worktree remove` leaves a dir whose `.git` gitdir later goes stale (`card-task-2935a868`). `Kill()` now `TerminateJobObject`s the spawn job (and `PtyAgentRunner.KillAsync` also terminates the nested memory job), then `Process.Kill(entireProcessTree: true)`. Do not dispose the job in `Kill()` — Dispose still closes it last. Do not shorten linger on the back of this (it exists so a runner restart can re-adopt a live host). CARD-0221's three-state rule is unchanged: a pooled Worktree delegate is supposed to keep its cwd until retire. Pinned by `PtyKillProcessTreeTests`.

### Gotcha #78

- **Codex unobservable submit evidence is Working or emptied-composer sustained `PostEvidenceSettleMs` (500 ms)** (CARD-0299): a single empty/ghost/MCP-spinner snapshot is not a submit. At the unobservable deadline, a body still visible in the composer (and no Working latched) is `NoSubmitOutput`, not degraded Sent. **CARD-0574 supersedes the CARD-0299 S3 ready gate:** absence of the MCP line, quiet, or `CodexBootStatusMaxWaitMs` expiry must not authorize work. Ready requires a positively identified loaded-model empty-composer model/effort/cwd-footer layout, settled for `CodexReadyQuietPeriodMs`, fail-closed at `CodexReadyMaxWaitMs`. `CodexBootStatusMaxWaitMs` is now a diagnostic threshold only. A cold Codex first-delivery `NoSubmitOutput` (null baseline, origin Delegation, attempts 1, Dispatched task) still records `BootWedged` (44) *after typing*; a startup that never received work must not consume that relaunch. The named/card-launch boot prompt (`CodexSubmitConfirmation`) degrades to the same Working / body-still-visible look when no transcript ever binds.

### Gotcha #79

- **A brand-new working directory opens Grok Build on a directory-trust dialog, and quiet-period ready detection calls that a healthy session** (CARD-0315): Grok 1.0.13 paints `Do you trust the contents of this directory?` / `Yes, proceed y` / `No, quit n` on the first launch into any unseen cwd. `~/.grok/trusted_folders.toml` is not a directory-prefix store: `grok inspect --json` `projectTrusted` is true for a subdirectory of a trusted *git repository* (`C:\src\Antiphon\server` under trusted `C:\src\Antiphon`), and true for an exact seeded worktree path (backslash or forward slash), but **false** for `C:\Antiphon\worktrees\card-task-*` even when the parent `C:\Antiphon\worktrees` is the only trusted entry (measured 1.0.13). Nested git worktrees are separate workspaces; pre-seeding the parent will not cover them. `--always-approve` is already on the shipped Grok `ArgsTemplate` and is a different gate (tool-execution approval); the three CARD-0315 repros launched with it and still sat on the dialog. There is no `--trust` on `grok` / `grok agent`. The modal is quiet, so `RunnerGrokAdapter.WaitForReadyAsync` used to return true and the spilled brief was typed into the dialog; the task then died `StoppedBeforeFirstPrompt`. The catalog previously claimed (measured 1.0.5) that a fresh cwd with existing auth does not block — that is false on 1.0.13. `GrokTrustPromptDetector` now answers `y` after the quiet wait and refuses ready if the rendered screen still shows the dialog. Do not send Enter: both options render bold. Do not reuse `CodexTrustPromptDetector` (`yes,continue` vs `yes,proceed`). Sign-in gates trust and is a different modal (CARD-0324). Pinned by `GrokTrustPromptDetectorTests` and `RunnerGrokAdapterTrustPromptTests`.

### Gotcha #80

- **Every platform-initiated closer records a `TerminationSource` with its terminal status** (CARD-0256, CARD-0316): first writer wins (`SessionTermination.Record`); an exit event never erases a request. `ProcessExit` is the exit observer's fallback and backfills a source-less already-terminal row (race C.1). Runner watchdog kills (`CpuSpinKilled` / `MemoryKilled`) are `SystemRequest` because Antiphon decided, not the process leaving. `Unknown` means a legacy row or a missed writer — a post-ship `Unknown` on a newly closed row is a bug to file. The dead-session classifier names the recorded source and says "not recorded" only for `Unknown`; `StoppedBeforeFirstPrompt` still keys the repeat-dispatch guard. The reconciler's runner-unknown arm is `SystemRequest` because no process was observed. Pinned by `AgentTaskLivenessTests`, `AgentTaskDeadSessionReconciliationTests`, `SessionTerminationSourcePersistenceTests`, `AgentSessionRuntimeTests`, `SessionReconciliationServiceTests`, plus the per-writer asserts on the thirteen platform closers.

### Gotcha #81

- **An unauthenticated `GROK_HOME` parks Grok 1.0.13 on its OAuth device-approval / welcome screen, and quiet-period ready detection used to call that a healthy session** (CARD-0324): measured screen is `Approve in your browser to finish signing in` / `Waiting for approval...` / a device code / `ctrl+q quit` (welcome sibling: `Paste your token here`). The only bound key is `ctrl+q`. Ready was reported true, the brief was typed into a screen with no composer, Grok exited 0 when its 300 s sign-in ceiling lapsed, and the sweep could only say `StoppedBeforeFirstPrompt`. `GrokSignInPromptDetector` runs *before* the trust check inside `WaitForReadyAsync`, types nothing, and fails the launch with `AgentSession.LaunchBlock = ProviderSignInRequired` mapped to `AuthenticationRequired`. A missing `auth.json` with `auth.json.lock` still present is Grok clearing credentials after a permanent refresh failure — the lock file is never deleted. Registry-path pool launches also probe the store before spawn (`Agents:GrokCredentialProbeEnabled`, default true) and refuse create with **409 `provider_sign_in_required`**. Profiles (the standing `gkp` API-key path) are not probed. For a host-less create refusal (CARD-1018), the message names the supplied `GROK_HOME` and says to run `grok login` as the user that runs the session-runner, using that `GROK_HOME`; it makes no Windows assumption. The Problem Details extensions are `code: provider_sign_in_required`, `agentKind: Grok`, `grokHome: <supplied home>` and `remedy: grok login`, with no `runnerId`. A runner-bound refusal names the runner and its `GROK_HOME`, includes `runnerId`, and directs login inside that runner. Either refusal also offers another `agentKind` or explicit `allowUnauthenticatedProvider=true` to queue anyway. Do not put `XAI_API_KEY` on the registry `grok` definition by default (metered billing). `ANTIPHON_FAKE_SIGN_IN=1` paints the measured screen in fakegrok. The headed canary `GrokSignInCanaryTests` opens a browser tab to `auth.x.ai` and must be killed, never approved. Pinned by `GrokSignInPromptDetectorTests`, `RunnerGrokAdapterSignInPromptTests`, `GrokCredentialStoreTests`.

### Gotcha #82

CARD-0540 reduces dispatch sibling warnings before CARD-0508's durable claim capture.
Equal full commit tips share one representative (newest task creation, ordinal branch,
then full task GUID); strict ancestors are covered by a surviving descendant. Forked
tips remain separate, and unresolved relationships stay visible. Every original eligible
landing hold still blocks dispatch. The saved identities, full observed tip, covered count,
body and original route survive recovery without consulting current branches. Commit
containment changes warning cardinality only; it grants no publication or dirty-worktree
cleanup authority. The observation remains before the repository lease.

- **Same-card worktree continuation selects a validated committed sibling tip** (CARD-0442). Create previews the selection; dispatch checks again before making a new checkout. One clean, quiescent, unlanded Succeeded tip is selected automatically, while divergent tips require `--base-task` or `--fresh-worktree`. An explicit `--base-task` can also select quiescent Blocked, Failed or Canceled committed work. Active writers, dirty checkouts and pending lands cannot be inherited. A task's existing worktree is adopted before source reselection, preserving its commits and recorded base. Land a Plan first when it must be published to the destination; a same-card task can continue its committed branch before land. The guard still holds active lands and captures warnings for omitted siblings. A `Landed` outcome carrying `unlanded-sibling=<id>:<branch>` identifies proven stranded committed work; an inspection-unknown Warning requires investigation without asserting omission. `mergeTargetRef` remains the merge-back target. Pinned by `AgentTaskDispatchBaseGuardTests`, `AgentTaskWorktreeBaseResolverTests`, `WorktreeBaseSelectionTests`, `AgentTaskLandStageOutcomeTests` and `DelegationWorktreeTests`.

### Gotcha #87

- **A land request is a row; the channel is a hand-off** (CARD-0331): `AgentTasks.LandRequestedAt` is the durable queue. The in-process channel only hands the id to the drain. A sweep at boot and every `LandSweepSeconds` re-runs anything pending that this process does not hold. Three interrupted attempts (`LandAttempt >= LandMaxAttempts`, default 3) refuse; `land` again starts a new request. One admission may also rebase again after `remote_changed_before_push`, up to `Delegation:LandTargetRaceRetries` (default 2, 0 disables, valid 0 through 5). A 409 means running in this server now. CARD-0448 replaces the old abort/ancestry shortcuts: an interrupted rebase without a durable Prepared checkpoint requires inspection and preserves manual resolution. Local target containment is not publication proof. Restart resumes the recorded operation, and cleanup requires committed publication plus fresh remote containment and current source identity. Pinned by `AgentTaskLandRequestTests`, `AgentTaskLandSweepTests`, `DelegationWorktreeTests`.

### Gotcha #83

- **Launch ownership is in-process and exact.** A session's launch (`Task.Run` in `AgentSessionLaunchQueue`) dies with the server; the runner session does not. A `Starting` row that the runner serves and that no launch in this process owns is an interrupted launch. It is resumed on the existing process for delegate sessions (ready re-verified, then flushed) and failed loudly with a kill for sessions whose launch extras are not durable. It is never left `Starting` (CARD-0340; live misses 2026-09-03, sessions `0ece8181` Codex and, by a different mechanism, `4d8712fa` Grok).

### Gotcha #84

- **A `Sent` queue row with a null `DeliveryVerdict` is an interrupted attempt, not proof of delivery** (CARD-0340 S3 / CARD-0342). `DeliverNextLockedAsync` stamps `Sent` before typing (crash-safe for graceful shutdown, which reverts). A hard kill in the ≤80s confirm window leaves `Sent` plus a null verdict. The stranded sweep recovers it: transcript identity first (`LateConfirmed`), then Enter-only if the whole body head is on a live idle screen in the attempt's generation (CARD-0501), else revert to `Pending` with attempts kept so the same pass may re-type. A Claude row held behind a dialog withhold past the 80 s deadline records one `input-delivery-unknown` Error per attempt that names the withhold, and nothing is written (CARD-2742). A missing snapshot is not an empty composer. Grok's unobservable deadline no longer treats sequence advance as submit evidence — a body still visible is `NoSubmitOutput` and stays retryable; a sustained composer departure (head gone for `PostEvidenceSettleMs`, still gone at the deadline) is the degraded screen result. Pinned by `SessionMessageQueueInterruptedAttemptTests`, `SessionMessageQueueDeliveryVerificationTests` Grok unobservable cases, `SubmitEvidenceTests`, and `SessionMessageQueueGrokPtyIntegrationTests.Swallowed_enter_redraw_is_NoSubmitOutput_then_Enter_only_recovery`.

### Gotcha #86

- **A machine-triggered turn's plain text is a follow-up, gated by origin and opted out with `NO_REPLY`** (CARD-0338, family of #54). After the Channel-origin match/settle path has had first claim, `DispatchMachineTurnFollowUpAsync` publishes the turn as a follow-up `ChannelReply` to the session's newest Channel conversation when the owning prompt matches a **Sent** injection row of origin Delegation / Check / Scheduled (the default `ChannelBridge:MachineTurnTextOrigins`; empty = attachments only). Exact `NO_REPLY` with no attach markers is silence and does not claim. System stays marker-only unless explicitly listed. An unmatched human-shaped prompt never sends and raises no incident (the Warning incident stays marker-only). Do not read catalog `LastMessageAt` / chat silence as agent idleness — that column is inbound only; `LastReplyAt` is the last outbound reply, and `working` is transcript-derived. Pinned by `ChannelMachineTurnTextTests`, `ChannelBridgeTests` LastReplyAt stamp, `ChatChannelServiceTests`.
- **Follow-up match is task id plus the queued body's first line, not 120-char body containment** (CARD-0397). Grok/PtyHost records `UserPrompt` with newlines joined out (`"header\n\nbody"` → `"headerbody"`), so a 120-char probe that crossed `\n\n` missed every short `[task done]` header. Delegation rows match `SourceTaskId`; Check rows match `SourceTaskId` or `ConversationKey` (`check:{guid:N}`); otherwise the first line of `Body` is the probe. Gate 2 does not silent-return on an injection-shaped owning prompt (`[task ` / `[check ` / `[antiphon-` / `[scheduled:` / `[System note from Antiphon:` / `[session `). An injection-shaped attach-marker miss is Error `UnmatchedInjection`, not Warning `UnmatchedHuman`. CARD-0584 replaces Channel attribution with its attempt-scoped whole-body rule; the machine header probe remains separate. Marked channel input is recognized before injection heuristics, including when it quotes task/check prose. Pinned by `ChannelMachineTurnMatchTests`, `ChannelFollowUpAttachmentTests` flatten/Gate 2/`UnmatchedInjection` pins, `ChannelMachineTurnTextTests` flatten pin.

### Gotcha #85

- **A reply to a Blocked task records `AgentTask.RepliedAtSequence`; settlement refuses any turn whose prompt is at or below it** (REQUIREMENT, CARD-0348; live miss 2026-09-02/03, tasks `a571d6c1`, `42bb5ffb`, `fbd37f59`). `AnswerAsync`'s Blocked→Working branch stamps `MAX(TranscriptEntries.Sequence)` for the delegate session onto the row in the same `SaveChanges` as the `Replied` event. `ExtractMarkedTurnAsync` then refuses a turn whose **prompt** (not the `TurnEnd` boundary) is at or below that watermark, and arm 0 of `SettleDeferredReportsAsync` skips a boundary at or below it so it stops re-invoking settlement every 5 s while the delegate answers. The gate is on the prompt because a promptless restart-marker boundary after the reply would still walk back to the old marked brief. The CARD-0241 in-turn overlay reply stamps `RepliedAt` only — that turn's prompt legitimately predates the reply, and stamping the sequence would refuse the brief's own settlement. `OnTurnEndAsync` stays closed to `Blocked`. Cleared on requeue (sequences are per session). Pinned by `AgentTaskSettlementRaceTests` (answered blocked task is not re-blocked; answer turn settles; stale done after a conflict reply does not re-Succeed) and `AgentTaskDeliveryWatchdogTests.arm_0_skips_a_boundary_at_or_below_the_reply_watermark`.

### Gotcha #88

- **A resume rebuilds Antiphon's args, bundles and stamps; provider adoption still needs evidence** (CARD-0334/CARD-0395). `PolicyRefreshService`'s relaunch and every other resume path (`AgentControlService.StartAsync(Fresh: false)`) recompose current bundle/attachment/file state and rewrite `AgentSession.ComposedBundleStamp` / `InstructionFileStamp` — a stale stamp is a bug. Those stamps prove composition, not that every provider accepted the replacement. CARD-0395 measured that Grok 1.0.13's native `--resume` keeps the previous system `--rules` value even when a new value is passed. Its initial [file/reread implementation](superpowers/plans/2026-09-06-card-0395-grok-rules-file-plan.md) persists the receipt, generation, rules barrier and unique refresh triggers. Ordinary queued work waits for a confirmed owning UserPrompt, matching assistant acknowledgement and successful TurnEnd. Internal rules turns are excluded from task settlement and boot-reply evidence. Real-model and two-compaction acceptance remain open. Do not certify Grok policy refresh from new stamps or a healthy launch alone. Grok compaction enters this runtime as `auto_compact_completed` -> `CompactBoundary`; the `compacted` / `event_msg/context_compacted` pair belongs to Codex.

### Gotcha #89

- **Card-only policy: a Grok `--resume` is typed only when `GROK_HOME/sessions/*/{id}/` exists; a row id is not a conversation** (CARD-0383). Absent ⇒ same row launches `--session-id <id>` (create), which makes the row id the native id from then on. The runner refuses a dead resume with 409 `herdr_grok_native_session_missing` before touching herdr; a detect timeout on an idle shell retires the pane to last-pane instead of closing it. That keep-pane exit is `HerdrLaunchDetectTimeout` (Failed row, Warning log, no incident) — never `HerdrPaneLeftOpen`, whose "tidy the pane by hand" badge would recreate the original split-into-a-stranger's-tab bug. Pinned by `GrokNativeSessionResumeTests`, `NativeResumeGuardTests`, `HerdrLaunchShapeTests`, `AgentSessionRuntimeTests`, `GrokNativeSessionCanaryTests`, `HerdrGrokNativeSessionLiveTests`.

### Gotcha #90

- **A terminal that consumes ConPTY output MUST implement deferred (last-column) wrap, and a clean hint bar is not a clean screen** (CARD-0449, live miss 2026-09-09). `TerminalScreen` wrapped as soon as a printable filled the last column. xterm, Windows Terminal and ConPTY's own VT renderer all **delay** it: the cursor stays on that row with the wrap owed, and only the NEXT printable moves down. The renderer relies on that — after a full-width row it emits `\r` then a relative move (`\x1b[1B`) and expects the next text one row BELOW the row it just filled. Claude's 120-column rules are exactly full width, so our cursor sat one row low from the first paint, every row-relative move after a rule landed one row off, and the effort dialog's erase-and-repaint (`\x1b[2K\x1b[1A` ×5, then `\x1b[2K\x1b[G\x1b[1A\x1b[5A`) cleared rows the CLI never meant to clear and spared the ones it meant to erase. The dismissed dialog's title survived as a ghost row, `HasRemnant` stayed true on a **static** screen for ~13 s, and the launch failed with `settle deadline exhausted` — above a perfectly normal-looking hint bar, which is why the first investigation read the wrong signal. **Full-width rows are the tell, and the diagnosis is in the ROWS, never the hint bar: read them.** The owed wrap is cancelled by CR, LF, BS, TAB and every cursor-positioning CSI (`A B C D E F G H f d r`) and left armed by erase (`J K X`), insert/delete (`L M P @`), scroll (`S T`) and SGR; paying it goes through `LineFeed` so the scroll region still holds; and the tab loop must be bounded at `Cols - 1` or it never terminates once `WriteChar` stops advancing there. DECAWM off (`\x1b[?7l`) stays unmodelled — private modes are skipped and ConPTY has not been observed emitting it. This is a shared surface: every rendered-screen consumer (runner snapshots, the trust/effort/permission detectors, the composer probe, the Codex and Grok adapters) was reading a grid that was off by one row after any full-width line, so no consumer indexed rows and none could have. The usage-limit banner was incidental — a replay with its bytes excised ghosts identically, so the fix does not special-case it. Pinned by `TerminalScreenTests` and by `ClaudeEffortDismissalReplayTests`, which replays the real failing PTY stream and three real dialog-only paints from `tests/Antiphon.Agents.Pty.Tests/golden/card-0449/` in three chunkings (one write, per Ink frame, escape-safe 256-char pieces) and asserts chunk invariance. The live dismissal path's record before this fix was 0 successes / 1 failure; the next Frontier launch whose `Claude startup:` line reads `two settled clear observations` with `clear=2` is its first success.

### Gotcha #91

- **A poisoned transcript line must not blank the flush or authorize a delivery kill (CARD-0561).** Postgres `text` rejects U+0000 (SQLSTATE 22021). `PersistTranscriptAsync` maps every string member through `ColumnText.WithoutNul` (U+0000 → U+FFFD) before dedup and insert; the SignalR relay and runner JSONL stay verbatim. A batch `DbUpdateException` falls back to per-row saves: a unique violation (23505) is skipped as already present, any other row is retried once as a clipped metadata stub, and only then skipped with a Warning that names sequence/uuid/kind/SqlState, never the text. `PersistResult` reflects landed rows only. An in-memory per-session persist-failure mark withholds the AlwaysOn `NoTranscriptRecord` kill and refunds the attempt when the mark is at or after `SentAt − 30s`; capture `SentAt` before the revert nulls it. A later clean save, or `DisposeSessionAsync`, drops the mark.

### Grok rules refresh state (CARD-0395)

The runner owns `SessionLogPath/instructions/grok/{sessionId:N}/rules.md` independently of the
worktree and native home. The server persists the expected generation/hash/count and validates
the runner receipt without statting a remote path. PtyHost manifests and Herdr sidecars carry
metadata only. File text never belongs in adoption metadata or diagnostic messages.

`GrokRulesRefreshService` inserts compact triggers and queue coverage in one transaction under
the session row lock. `(AgentSessionId, RulesRefreshKey)` is unique. Sync-only catch-up and a
startup/periodic scan revisit persisted boundaries. Compaction remains a mid-turn boundary;
queued refresh waits for ordinary idle eligibility. Confirmed prompts are not retyped while
waiting for an answer, and delivery deadlines survive service recreation. One unresolved
follow-on read is allowed per refresh-caused compaction chain; another fails `refresh_loop`.
The `ANTIPHON_RULES_ACK` / `ANTIPHON_RULES_FAILED` lines are matched with `OrdinalIgnoreCase` because the id, generation and sha256 tokens are hex and the provider may render either case (CARD-0562); the receipt hash comparisons stay ordinal because both sides are `GrokRulesTransport.Hash` output.
Established-session refresh failure holds queued work and records an error incident for attention.
A read that is due after a compaction does not stop the deadlines of the task; only the first read of a
launch and a failed read do. When a running turn has held such a read back for 10 minutes, one error
incident with the id of its queue row reports it; attention shows it only while that row waits. The incident
and the refusal of a message sent now name the way out. A task waiting for an answer takes `delegate reply`.
An open question never offers an interrupt. Otherwise a task takes `delegate refine <task> "<message>" --interrupt`
and a standing Grok agent takes `delegate refine --session <session-guid> "<message>" --interrupt`.

Only an explicit request from a person or caller can interrupt a standing turn (CARD-2824).
The session must be the stamped owner's current running Grok session on the PTY backend, without a card,
worktree or live task. The standing path shares the task's settle gate, queue lock, policy and conditional
write. The queue row's `RuntimeActionKey` identifies a request within a session. Its `refine:standing:`
conversation key carries the session, generation and interrupt stamp in place of a task event. The stamp
keeps the prompt sequence across replay, including a write whose outcome is unknown. The answer names
the affected turn by session and prompt sequence without copying prompt text. A changed owner, launch
or prompt during a repaint prevents a retry. The ordinary queue still waits for the cancelled turn's end
and any due rules read. See `StandingGrokInterruptTests` and `GrokRulesMidTurnReachTests`.

The initial implementation still needs the full crash/ownership, native-wire and live endurance
verification specified by the plan. Do not infer acceptance from the FakeGrok E2E tests.

### Report attribution across housekeeping turns (CARD-0714)

Settlement and the deferred-report sweep share one selector. They walk `TurnEnd` rows from the newest. A Grok `<system-reminder>` background-completion envelope and a queue-backed rules refresh open their own turn: a marked brief does not take that boundary and waits for its own `TurnEnd`, because publishing it would treat the acknowledgement as the report. A Claude `<task-notification>` acknowledgement whose assistant text lacks this task's closing report token is skipped the same way when its in-turn owner is marked. Command and compaction records, including auto-compaction's continuation prompt with no command wrapper, sit inside the brief's turn, so an eligible marked owner settles on that boundary. The selected boundary keeps its own `ApiCallId`. A newer real prompt without this task's marker is a barrier, including a UserPrompt or QueuedUserPrompt that shares a skipped housekeeping turn (it sits after the next-older TurnEnd). An eligible unmarked owner of a Claude notification is that same barrier when the notification answer has no closing token. A prompt at or below `RepliedAtSequence`, or with a known native timestamp at or before dispatch, cannot own the current attempt. A Claude notification whose own assistant text carries this task's closing token can still settle when the walk back reaches the marked brief and subagent grace allows it. That same allowlist keeps a completion reminder from superseding an API-error wall. The delivery watchdog re-runs that verdict after catch-up. Arm 2 fails only when the fresh verdict is still uncorrelated and an eligible incident already exists. That failure commit compares status, concurrency token, session, dispatch time and reply watermark; zero rows leaves the current attempt alone. Pinned by `TaskReportHousekeepingTests`, `TranscriptPromptSpanTests` (`C714_Grok_completion_is_housekeeping`, `C714_Grok_housekeeping_does_not_count_as_started`), `AgentTaskReplyIntegrationTests` `C714_*`, `AgentTaskDeliveryWatchdogTests` `C714_*`, and `CodexTranscriptNormalizerTests.C714_Metadata_cannot_create_a_housekeeping_prompt`.

### Dispatch-brief evidence is read from one session

Before it inserts a task's brief, `SessionMessageQueueService.EnsureDispatchBriefAsync` reads the queue rows and prompts that carry the task's marker, while it holds the task row lock. `ListBriefRelatedAsync`, `ListBriefCustodyAsync` and `ListBriefPromptsAsync` read only the request's session, through the `AgentSessionId` indexes. That loses nothing: `DispatchBriefEvidence` ignores every row and prompt of another session, a retry or a new session is a new dispatch that needs its own brief, and rules coverage is written within one session. Do not add a time or session-state bound to these reads: a prompt can be ingested after its session ended (production has such briefs), and an undated prompt still holds the ensure. If the evidence ever counts another session, these reads must widen with it.

| Behaviour | Test (Antiphon.Tests, `DelegationDispatchRecoveryBoundaryTests`) | What it asserts |
|---|---|---|
| The reads stay in one session | `Brief_evidence_reads_only_its_own_session` | with 20,000 prompts and 20,000 queue rows in other sessions, no plan has a Seq Scan and at most one row is read and dropped |
| A counted prompt is found | `Brief_prompt_is_found_wherever_it_counts` | late storage, an ended session, an older session, an undated prompt and `QueuedUserPrompt` all give the expected verdict; another session's prompt gives Absent |
| A related queue row is found | `Brief_queue_row_is_found_by_each_relation` | each single relation (task ids, correlation key, marker in body or spill, rules coverage) stops a second brief |

### Prompt-span cache (CARD-1969 S2)

`TranscriptPromptSpan.LoadAsync` keeps a process-local cache of each session's unfiltered prompt rows (`UserPrompt` and `QueuedUserPrompt`, with their ids), keyed by connection string and session. The stamp of a cached entry (prompt count, first id, max sequence, top id) is derived from the cached rows, never read by a separate statement. A call reads the live stamp in one statement (`-- prompt-span.stamp`, no prompt text) and returns the cached rows only when it equals the cached stamp. Otherwise it opens one `REPEATABLE READ` transaction, proves the cached prefix (`-- prompt-span.proof`: same first id, same count at or below the cached max, same id at that max) and appends only the newer rows (`-- prompt-span.tail`); when the proof fails it reads the whole list in that snapshot (`-- prompt-span.read`). No entry, an ambient transaction, eviction, idle expiry and an entry over the per-entry ceiling all fall back to today's full read. The time window, housekeeping and allowlist filters still run on the complete list on every call. A transcript-confirmed `UserPrompt` remains the delivery verdict: a cached read never hides a prompt row that the stamp can see and never decides on a prefix it has not proven.

Accepted hole (CARD-1969 plan D-4): an in-place update of a stored prompt row's `Text` or `Timestamp`, or a swap between `UserPrompt` and `QueuedUserPrompt`, does not change the stamp. No production writer does that: transcript rows are inserted with sequences rebased above the stored max, and the only production delete is the whole-session retention delete, which the stamp sees. Any new `ExecuteUpdate`, tracked edit of a loaded `TranscriptEntry`, partial `ExecuteDelete`, raw `UPDATE`/`DELETE`/`INSERT` on `TranscriptEntries`, or insert below the stored max under `server/` must change this cache first. A test that edits a stored prompt row in place and then reads the span calls `TranscriptPromptSpan.PromptCache.Shared.Forget`.

Bounds are chosen, not measured: 256 entries, 4,000,000 characters per entry (text plus 48 per row), 32,000,000 in total, least-recently-used eviction, and a 120 s idle expiry. The idle expiry is what clears a session after its last open task ends. A process restart empties the cache. None of these is a setting.

## Standing conversation continuity (CARD-0466)

Infrastructure failures and unknown launch outcomes only pace retries. Neither failure
counter authorizes Fresh. `RestartBackoffFailures` drives the capped ladder;
`ConsecutiveFailures` counts confirmed launch/process failures. `ContinuityResumeFailures`
counts `Unknown` and `LaunchOrProcessFailure` only (never `Infrastructure` or
`ContinuityUnavailable`). At `Supervision:ResumeFailureHoldAttempts` (default 5; 0 disables)
the supervisor places the existing continuity hold with reason `RepeatedResumeFailure` —
an Error Attention row with Retry / Select / Fresh, not an automatic Fresh. Terminal evidence is
consumed once per persisted session/StartedAt generation. Completed interactive boot,
followed by healthy uptime, resets all three counts. A human-accepted Start (`!automatic`)
resets `ContinuityResumeFailures`; a supervised resume runs `Clear` but leaves the counter.
`FreshAfterResumeFailures` is deprecated
and ignored, with a startup warning when configured.

`Supervision:AutomaticFreshAfterResumeFailures` (default 3; 0 disables) is the one
bounded exception. After that many distinct admitted resume failures, an eligible
Claude or Grok standing agent reserves one new conversation. Untouched pending
ordinary input moves with its queue id, body and source order. Attempted or
producer-bound pending input stays on the source row: continuity is held with
reason `AutomaticFreshRefused`, the automatic schedule is cancelled, and the
unused allowance is kept. A consumed allowance that later holds for
`RepeatedResumeFailure` is the exhausted episode. The successful reservation
writes one Warning `StandingAutomaticFreshStarted` incident in that transaction
(agent, old and new session, qualifying count, threshold, reason and queue ids;
no message body). After commit, one Warning alert is raised through the existing
alert service. The acceptance copy is "fresh launch queued; prior conversation
retained". A refused or exhausted hold writes one Error
`StandingAutomaticFreshRefused` incident and sets `AutomaticFreshAlertedHoldAt`
equal to that `ContinuityHeldAt` before commit, then raises one Error alert.
Later ticks and a recreated process do not repeat that incident alert. A failed
alert or audit write is logged and does not kill or schedule another restart.
Fullness at or above 100% stays diagnostic and does not reserve a conversation.

`Supervision:FixedInstructionAgentIds` defaults to empty. Listing a fixed-instruction
Check owner by physical agent ID allows the same bounded automatic Fresh path.
Alternate seats remain excluded. All queue and ownership checks still apply.

For a supervised AlwaysOn agent on a continuity, Herdr or boot hold, the supervisor
also pages the operator once when it sees a waiting task and once per elapsed hold
day. A late sweep sends only the current day's reminder. Attention and
`scripts/antiphon status` show the standing wait and recovery action after the
dispatch warning threshold (300 seconds by default). A standing wait queues no
message to the caller's session. Creating the task returns `warning` when that
named agent is AlwaysOn and has no live session (Starting or Running, the same
statuses as dispatch and the standing wait) and is on a continuity, Herdr, or boot
hold, or when a person has suspended that agent. The suspension line has no hold
time, including when a boot hold is also latched. A named agent that is not
AlwaysOn, or that already has a live session, starts on the next tick and gets no
hold warning.

Standing Claude/Grok Start resumes the current conversation strictly. Missing native
history, an incompatible target, unproven ownership, or repeated resume failure preserves history and requires a
durable continuity decision. Attention survives incident pruning and AlwaysOn off.
A failed resume never creates a replacement under the same ID. Grok storage I/O failure
is unavailable infrastructure, not positive evidence of missing history. Card-only
native resume policy and interrupted-startup eligibility are unchanged.

A conversation stays on the runner that recorded it (CARD-2781). A resume is routed to the session's
`RunnerId` but carries the settings of the runner the agent is bound to now, so a stopped session on another
configured runner, or on the desktop when the agent is now on a runner and the reverse, is an incompatible target:
code `standing_resume_runner_changed`, hold reason `TargetIncompatible`, both runners named in the evidence. Nothing is
launched and the old row is kept. Start fresh on the current runner, or select an earlier conversation from it if there is one.
To use this one again, restore the agent's runner configuration (the `StandingAgentId` pin or the runner entry) and
retry; no API changes the runner of an existing agent. Policy refresh leaves such a live session running, since the
start after its kill would be refused. A recorded id
that is not configured any more is not judged here: its launch reaches no runner. Reattach follows the recorded
runner and sends no launch settings.

A new process waits for the old one to be gone on the remote runners too (CARD-2787). A Stopped or Failed row is not
proof, and the routing client's list is the local runner only. Before a start, a card start or a pane attach, each remote
runner that recorded a conversation of this agent without a recorded end is asked once, all within five seconds. The
conversation being resumed is left out: its own runner admits one live process per id. On the local runner a start
checks the current and the selected conversation only; an older local process does not hold the agent.

- Alive there: `standing_resume_target_active` names the conversation, the runner and the route that stops it. Nothing
  overrides it. The route is the kill of the session, or the operator's release of the slot when the runner holds
  another generation than the row, because a kill is bound to the generation of the row.
- The current conversation's runner does not answer, or a stop of it is still owed (a launch in its sign-in probes is
  in no list): 503 `standing_resume_runner_unavailable`.
- That runner left the configuration or is retired, so waiting cannot help: `standing_resume_runner_unverified`. An
  unselected start stores `TargetIncompatible`, a supervised fresh start `AutomaticFreshRefused`; neither retries.
- The first two are no failed resume: automatic recovery uses the infrastructure backoff, never adds them to the
  repeated-failure count, and starts by itself once the process is gone or the runner answers.
- `acceptUnverifiedRunner:true` on a start or attach accepts that both processes may work at the same time. It needs the
  operator token, so an agent cannot accept it for itself. The old generation is owed a deferred kill, saved together
  with the new session or pointer, which its runner receives when it is back. A refused start owes nothing.

The end is recorded on the session row, because the incidents of a stop are pruned and a runner can leave the
configuration. An exit code, a signal, or `SessionEndProof.Runner` at the end of `FailureReason` settles it for good: a
runner that releases a process forgets its exit code, so a confirmed kill, deferred kill, launch cancellation or slot
release of a remote session writes that sentence, for the generation it observed, and so does an exit that the
runner reports without code or signal (not for a pane that keeps a process). A slot release proves only the generation
that its answer names. A release finished later from the runner's list proves nothing. Both audits leave any
generation that started after the release request untouched. A runner that does not answer is
also settled by `SessionEndProof.Operator` (a kill intent that an operator closed with evidence), by "not known to the
runner", by an operator's forced retirement, and by a stored retirement (`SessionRunnerStates`) that is not older than
the conversation's start, unless the runner was retired while disconnected. A resume clears the reason.

A task follows the same rule (CARD-2798): a retry or an escalation of a task whose session row is Stopped or Failed on
a remote runner is refused with the same codes before anything changes, for every caller. Nobody is asked when the end
is recorded, when the seat was released with a confirmed receipt, or for a session on the desktop.
`acceptUnverifiedRunner:true` in the body works as above.
While the row is live, also as Stopping after a cancel, its runner must answer first, with the same codes and the same
override. The request then stops the session, and the task goes on only if the row has ended or the runner lists that
process as exited. Otherwise the answer is 503 `standing_resume_runner_unavailable`: the stop is on its way, and the
same request is to be sent again. The task is unchanged then. When the runner confirms the late stop, the slot
reconciliation ends the row with that proof, and the dead-session sweep then closes a Dispatched or Working task. An
ordinary Blocked task stays Blocked and its retry goes on. For Check, Distill and Diagnose, the first maintenance
pass after startup and later passes close Blocked tasks on dead sessions once the runner evidence agrees. A Check
with a reading still takes the existing success path (CARD-2946). A stop by Antiphon before the
first prompt is no launch failure, so that retry is no repeat of one.
A retry that is a repeat of a launch failure stops nothing, because it starts nothing and the session can belong to a
person or another task by now. With a proven end the task is Blocked and loses its session. With a live row, or an end
that is only accepted, the answer is 409 `launch_failure_repeat`, which names the session, and nothing changes.
A retry, an escalation or a cancel never stops a live session that goes on without the task (CARD-2805), and asks no
runner about it: another open task works in it, or it is the session of a standing agent and the task has settled or was
dispatched to an older generation. The new attempt is dispatched as usual: a pool task gets another delegate, and a task
for a standing agent waits for the agent's open task, then its brief is queued until the conversation is idle.
After such a cancel the Canceled event names the session, the reason and `POST /api/sessions/{id}/kill`, which stops it.
`TaskSessionOwnership` is the one definition of this rule and answers Owner, Others or Unknown. Unknown means that the
data does not decide it, for example because the agent row is deleted. A caller that looks for sessions to stop leaves
those alone. A retry, an escalation or a cancel ends its own attempt, so there only Others spares the session.
The automatic escalation of stalled tasks leaves a task with a dead session row to the dead-session sweep, and tries
again on the next tick when the guard refuses.
The reroute and the block after a usage wall (`RequeueOnWallAsync`, `BlockOnWallAsync`) have no caller that could read a
refusal (CARD-2806). Their event names the stopped session, and the dispatcher holds the queued task while that row is
live or its stop is still owed. The hold is visible as any other, asks no runner, and ends by itself with the proof.
After 30 minutes the task fails with its old session, so a retry asks about it first. A retry with
`acceptUnverifiedRunner:true` of the blocked task, or of the held task after its cancel, ends the hold for that session
only, and its Retried event names the session. It is refused as above while the runner reports the process alive.
Pinned by `AgentTaskRetryLivingSessionTests` and `AgentTaskStallEscalationTests`.

An older conversation than the current one refuses only when a runner lists it alive. The pointer moves on only with
proof or with that acceptance, so silence about an older one is no new question.

Inspect the agent/session and Stop active work before selecting history. Read
`GET /api/agents/{id}/sessions?take=25&before={session-guid}` for bounded metadata history;
`nextBefore` is the next cursor. GET never adopts ownership and Start revalidates it.
POST `/api/agents/{id}/start` with exactly one of `resumeSessionId`, `retryContinuity:true`,
or `fresh:true`. The first selects an owned Antiphon session GUID; retry uses the current
target after repair; Fresh explicitly creates a new ID and keeps the old row. Acceptance
means queued, not proven recovered. These options do not reset Herdr's independent hold.

Historical ownership is the immutable physical standing-agent ID, or unambiguous legacy
current-pointer, task execution or Crash/RestartScheduled/Recovered incident evidence.
ParentSessionId, cwd, name and knowledge of an ID never prove ownership. Missing or
contradictory evidence refuses `standing_resume_owner_unproven`; a different stamped
owner refuses `standing_resume_not_owned`. Deleting/recreating a name does not transfer
ownership. This cannot reconstruct native history overwritten by the former same-ID fallback.

Selecting older history refuses live/queued sessions, pending card work and open execution
assignments. Only never-attempted pending non-rules input moves, appended in source order
after the target queue. Any delivery baseline, timestamp, verdict or settlement evidence
refuses the switch (including manual Fresh) with `standing_resume_delivery_pending`.
Only the launch note of the source is excepted: the accepted switch cancels it (CARD-2800).
Resolve that input using existing queue controls. Transcript and task history stay separate.
CARD-2685 exception: a manual plain or Fresh Start whose locked hold is `NativeSessionMissing` on the
current pointer skips only this veto. Never-attempted rows move; unconfirmed Sent and attempted Pending
rows stay on the old session unchanged (not resent, not deleted) until ordinary queue retention.
Selection, automatic Fresh and Fresh on any other hold or none keep the veto.

Land outcome notifications use SourceLandNotificationId, separate from report identity.
The outbox owes delivery across terminal settlement and queue insertion. Receipt requires
a complete submitted prompt in the destination after LastDeliveryBaselineSequence, or within
the attempt timestamp floor when no sequence baseline exists, and an actual delivery attempt.
For a non-legacy Held, Aged, Conflict or Outcome note that prompt may be a UserPrompt or a
submitted QueuedUserPrompt (the TUI's attachment/queued_command record). DispatchBase,
DeliveryFailure, TaskCompletion, LegacyCheckNote and a legacy Outcome stay on the UserPrompt
contract. QueueEnqueue, QueueDequeue, QueueRemove, Sent, LateConfirmed and an assistant
acknowledgement are not receipt. Recovery catches up transcript evidence before declaring
absence and persists the confirming sequence; typing remains in the session queue.
Unresolved keyed rows and their destination transcript are retained by ordinary pruning.

CARD-0443 capture-bearing Outcomes are composed once into a 1,024-byte UTF-8 envelope,
including approval coordinates and bounded diagnostics; equal coordinates name the earlier
field. The full publication narrative remains on the terminal event and structured diagnostics
remain in the capture. Optional display text uses an explicit `~` truncation marker. Receipt
matches the immutable notification Body, including on inbox-conhost fallback. A legacy queue
row whose Body became a spill pointer stays unconfirmed until the complete original body is
observed after its attempt floor.

### Delivery-watchdog caller failures (CARD-0481 F2)

The delivery watchdog commits Failed, its event and a DeliveryFailure notification
outbox row together. Caller-note insertion cannot be the only surviving obligation.
The failure reminder pass recovers these rows even for already-Failed tasks and with
optional checks disabled; the notification boot/periodic scan is also a backstop.
Immediate and recovered enqueue use the same unique notification key. Only a complete
caller UserPrompt after the queue attempt floor confirms receipt; Sent or task failure
does not. Pinned by ReceiptFailureDeliveryTests busy/eligible persistence cuts.

### Pre-dispatch caller failures (CARD-1232)

New failures before `DispatchedAt` use the same DeliveryFailure outbox when they
reply to a Session with a parent. The shared failure writer saves Failed, its
Failed event and the immutable caller payload together, including direct preflight
refusals inside a claim transaction. Enqueue occurs only after that transaction
commits. The wrapper's immediate enqueue and both recovery owners use the same
notification key; retries replay the saved body and digest, including abandoned
commit guidance.

These obligations remain due with `CheckEnabled=false` or `CheckMaxCount=0`.
They clear `NextCheckAt` and do not arm the legacy failure reminder. Historical
no-outbox failures retain that reminder path; already-lost historical notes are
not reconstructed. A retry retains the earlier payload for inspection.
Before first delivery, an obsolete end closes as NotRequired. Another Failed event
owns a distinct notification. Board, None and missing-parent routes
create no caller obligation. Post-dispatch failures use this same obligation, including the dead-session sweep.
Only historical failures without an outbox row need reconstruction.
Canceled, missing and attempt-exhausted authoritative queue rows remain unconfirmed
and are never replaced. Only the complete matching caller UserPrompt above the
attempt floor confirms delivery. Pinned by PreDispatchFailureDeliveryTests and the
existing role-policy refusal, failure-reminder and watchdog integration checks.

### Task ends and caller replacement (CARD-2865)

Session reports, cancellation and dispatcher failure commit the end, its event
and its notification together. Cancel and reviewer retirement stop the runner
under the settle and queue gates before taking the task lock for the end save.
They check attempt, session and status under that lock. The interactive 500 ms
limit applies to acquiring it. A failed save returns an error even if the
session stopped. Repeat Cancel on the open task to record the end and its note.
A stopped caller can hold unattempted Pending work. Fresh moves that row.
The scan carries a late insert to the standing owner's current session too.
The original snapshot stays fixed. Before first enqueue and first submission,
check the event against the current attempt and settlement time. A land conflict
or its resolution keeps the Completed report. The land notice or the helper's
header conveys the update. Reopened tasks retire stale input. Once attempted,
the existing receipt rules apply. An unsent task completion can expire only
while the task is Succeeded, Failed or Canceled. The default deadline is seven
days from the note's creation. While the task is Blocked, its current question
or a Completed report followed by a land conflict stays pending until the
caller can receive it or the task changes and supersedes it.

### Profile-v1 completion obligation (CARD-0544 D-9)

A Code/Review task created with verification profile v1 that replies to a Session commits a
`TaskCompletion` notification (`AgentTaskLandNotification.Kind`) in the same settlement transaction
as its terminal status, result, retained event and StageOutcome, with an immutable
`CompletionSnapshotJson` (raw result and SHA-256, round/scope/pending-Final header, next stage,
report path, distillation request and deadline). The immediate path and the notification scanner
reconcile it through the CARD-0481 outbox under the `task:<root>` key; recovery renders only the
snapshot, regenerates a lost report from the snapshot raw result, keeps the settlement's
distillation deadline and never commissions a second distiller call. The queue freezes the
typed rendering (`CompletionDeliveryJson`: logical note, wire text and hash, batch member row IDs,
spill path and hash) in the same transaction as the first attempt claim; retries replay that wire
text and a late distillation cannot replace it. Receipt is the complete wire text (or pointer plus
matching spill-file hash) in one caller UserPrompt above the attempt floor; enqueue, Sent, a
sibling's completion stamp or an ID/header-only prompt is not receipt. Every other keyed row keeps
the immutable-Body rule, including a snapshot-less `TaskCompletion` (CARD-0527's Shared commit-outcome
note). One settlement event owns one `TaskCompletion`: when the profile-v1 obligation applies,
CARD-0527's mint stands down; otherwise CARD-0527's rule is unchanged. Pinned by
VerificationRoundDeliveryTests, AgentTaskReplyIntegrationTests.C544_shared_commit_on_settle_mints_one_task_completion
and DataRetentionServiceTests.C544_CompletionObligationRetention.

### Expectation-watchdog composer hold (CARD-0650 S4)

An expectation-watchdog prompt that was typed but not confirmed (Attempting, Uncertain or
Unconfirmed in the current generation, with no submitted-prompt record past its floor) holds every
ordinary input path to that session: WhenIdle flush, Now, SendNow, the local-command poll and a
second nudge. The hold is released only by evidence, never by time: a submitted-prompt record, an
empty composer, a new generation, or an operator release. For Claude the composer is read from its
bottom box (`ClaudeScreen.TryReadComposer`): the rows between the last two rules, both the same
width, the first carrying the prompt glyph, with one to three rows under the lower rule that are all
Claude's hint bar (permission mode, shortcuts, auto-compact, effort, usage). An empty box (or only
the idle `Try "..."` hint) releases only when a second snapshot `PostEvidenceSettleMs` later reads
empty too: a stale ghost frame (the body's tail, then an empty box over the hint bar) reads empty on
its own while the body still stands in the real composer, and one empty snapshot is not evidence
(CARD-0299, review 97ea55ef). Anything in the box holds, and an echo in the conversation above it
counts for nothing. A Claude frame whose box cannot be read (a composer taller than the screen
showing only its tail, a narrow pane whose hint bar wraps, a scrolled view, a permission dialog, a
ghost frame mid-redraw) holds: the body's head being off screen is not evidence that it left
(review 8adb4cd6). Only kinds with no readable composer keep the whole-screen rule: the body's head
visible whole anywhere holds. A submitted prompt whose record never arrives holds until the operator
uses `POST /api/sessions/{id}/expectation-hold/release` with `{ "reason": "..." }` (reason
required). The route is an operator surface: it needs the CARD-0658 `X-Antiphon-Operator-Token`
(403 `operator_token_required` otherwise, whatever the client address), and the audit names the
operator it authenticated. The release marks the attempts Released, writes an
`[expectation-hold-released:<nudge>]` comment on the nudge's audit card and a Check note on its
subject tasks, keeps the operator page due, and types nothing. It takes the session lock, and a
watchdog send records its outcome before letting go of that lock, so a release never marks a send
in flight Released. The hold's own Check note, audit comment and every 409
`expectation_prompt_unconfirmed` refusal name that route. Pinned by ExpectationDirectDeliveryTests
(C650_Submitted_echo_above_a_readable_composer_does_not_hold,
C650_Swallowed_enter_keeps_holding_while_the_composer_shows_the_body,
C650_Operator_release_clears_a_whole_screen_hold_with_an_audit_and_no_input,
C650_Unreadable_Claude_composer_keeps_holding_until_it_is_proved_empty,
C650_Ghost_empty_composer_on_one_snapshot_keeps_holding_while_the_next_shows_the_body) and
ExpectationHoldReleaseEndpointTests.

The CARD-0650 continuation treats a complete `QueuedUserPrompt` as submission only. A matching
complete `UserPrompt` in the frozen session generation, beyond the committed sequence floor,
confirms delivery. A later non-error assistant turn must include a whole-line
`[expectation-ack:<nudge-guid>]` and an action or reason to count as an answer. A release, screen
redraw, queued submission or answer in a newer session never supplies that evidence. The
attempt and answer deadline are committed before input; an uncertain attempt is reconciled from
transcript and never typed again. An unanswered prompt becomes operator debt at its original
deadline, while an ACK can suppress only an unpublished page. The underlying condition clears
only after fresh positive observations, independently of the answer.

### Gotcha #92

- **A reviewed source recovery is an explicit landing operation, not a runner settlement retry** (CARD-0753). The runner still compares its dispatch baseline with the pushed task tip before inspecting the desktop mirror; resetting the mirror cannot make a force-pushed baseline descendant. A Code task that only re-verifies its own dispatch tip has no new attributed progress. For landing, `--recover-reviewed-source` or `--from-task` binds a Clean Final/Full Review to the source task's exact current pushed ref and SHA. The owner branch may change only under the land lease, with the old local/remote identities pinned and the remote replacement guarded by `--force-with-lease`. The target push remains ordinary and unforced. A Failed or Blocked owner's status is historical; the persisted recovery request and receipt carry authority across restart. Cleanup owns only the original owner worktree and branch, never the adopted source task's worktree.

## Dispatch concurrency admission (CARD-0505)

Durable global and per-project limits live in the revisioned dispatch-concurrency store, not in host budgets and not in a process restart. Startup imports `Delegation:MaxOpenTasks` and `Delegation:RolePolicy` once as the seed. `LegacyOpen` (the import) counts Queued with Dispatched and Working. `SeparateQueues` is an explicit opt-in: `maxParallel` bounds Dispatched and Working, including a retained capacity wait, and `maxQueued` bounds fresh Queued admission. Check, Distill, and Diagnose stay outside those counts. `GET /api/agent-tasks/pipeline` projects the stored policy and does not import, clear a pin, or write a task. A missing store leaves the older advisory `recommendedInFlight` in place until import. Lowering a limit holds new work; it does not cancel work that was already accepted. `--ignore-concurrency-limit` bypasses only a LegacyOpen open cap when the refusal says `population=open` and `canOverride=true`.

CARD-2130 claims queued task rows with PostgreSQL `FOR UPDATE SKIP LOCKED`. A
skipped claim can be retried on the next pass. A transient database fault
spends one of three attempts for that queued revision. The next two attempts
are due after 5 and 10 seconds. The retry record is writable while the task
row is locked, so the pass can continue admitting later tasks. A permanent
fault or exhausted retry budget records a terminal reason. Attention shows
that reason while the failure write is waiting for the row. The failure,
caller outbox and release of the observed capacity grant commit together only
for the expected status and revision.

An ordinary worktree task can be Queued with a recorded checkout and no progress
baseline (CARD-2848). The dispatcher commits the checkout before releasing the
repository lease. It reads and pins the Git baseline outside the task transaction,
then claims the same queued revision and checks card closure before applying the
result. A correction or cancellation during capture wins. The checkout remains
owned by the task for reuse or cleanup. A correction that loses the short claim
gets HTTP 409 `task_being_prepared` with no saved message.

Checkout warnings survive a correction or remote preparation (CARD-2852).
The checkout commits a sessionless Created event with pending warning drafts
in InputBody. The task's CreatedAt starts its first queue wait. Creating a
checkout leaves that wait and any existing hold intact. The first successful
launch commits the session's Dispatched event, captures the warning intents
against it and clears the checkout payload in one transaction.
Cancellation before launch leaves no warning or caller notification. Only
Refined and Replied events can supply caller input.

The full and lease-ready passes share `Delegation:AdmissionPassBudgetSeconds`
and log examined, dispatched, failed and skipped counts. The deadline stops
preflight and new claims. An in-flight claim finishes its launch and brief
handoff under the shutdown token. A committed launch accepted by the queue
counts as dispatched as the pass ends.

With `Delegation:StallDetection:Enabled`, the server raises a
`dispatcher-admission` alert after `AdmissionFailurePasses` consecutive
unsuccessful full passes or when a task has been queued for `QueuedMinutes`
with capacity on an eligible host. A successful full pass resets the streak,
and an unsuccessful streak retries its alert until persistence succeeds. The
aged-queue alert commits with a receipt for the current queue entry. Alert
retention preserves that receipt until later entries can raise their own
alerts.

## Bounded phone-home observation (CARD-1523 / CARD-1524)

Phone-home event credits are negotiated on registration and owned by that ticket's
epoch. Only completed observation, including the established per-event failure
path, returns cumulative count/UTF-8-payload-byte credit. A frame's reservation
travels across ingress, per-session queues and active workers; an idempotent lease
releases it once. Closed-group unread cleanup releases memory without inventing
observation credit. CARD-2891 allows the server to consume redundant SessionOutput
at ingress during initial recovery, crediting both count and bytes. At most one
screen delta waits for a session that is not replayed yet, and pressure leaves
headroom for durable frames. The screen snapshot restores paints, but those
transient deltas can be missed. A replayed session keeps all its output, because
agent mentions exist only there.

CARD-2909. The hub serializes each record once as UTF-8. The runner offers the
`antiphon.transcripts.v1` WebSocket subprotocol. On acceptance a SessionTranscript
payload may be an array of consecutive ready records. Collection ends at the first
other event, empty queue or unavailable credit, after 10 ms of gathering, or at
64 records or 32 KiB including framing JSON, whichever comes first. A single record
goes immediately as an object under the existing message limit, even if larger than
the bundle limit. No timer waits for a second record. Socket and credit waits
remain subject to the existing backpressure rules. The receiver splits before
admission. Each record keeps its own count, raw payload bytes, FIFO place and
observation lease. A disconnect still recovers from the transcript, including
a UserPrompt that reached the server before its neighbours.

Roll either endpoint first. Without subprotocol acceptance the runner sends single
objects and the server continues to accept them. Both new endpoints negotiate
per-message deflate without context takeover for transcript sends and successful
Snapshot and Buffer replies of at least 1 KiB of JSON. A paint changes the PTY
validator, so the next read can repeat most of the previous raw screen tail.
Compression preserves that complete reply and the uncompressed size limit.
Other messages stay uncompressed. A proxy declining compression leaves the same JSON protocol.
After the rollout no older peer is required. There is no change to local SSE,
the tailers, the replay cursor or the receipt decision.

CARD-2926. A screen reader may ask for `screenOnly=true` on Snapshot when the
connection advertises `screenOnlySnapshotV1`. The desktop snapshot GET accepts
the same query parameter. Older HTTP runners ignore it. An omitted flag keeps
the full reply. A screen reply leaves `RawOutput` empty and preserves the rendered
screen, generation, sequence and dialog evidence from the same read. Each form
has its own validator and held body. The watchdog still reads the separate ANSI
tail on an empty screen. Startup checks that use raw text and output waits keep
the full snapshot.

The runner connection line reports the accepted subprotocol (`single` for no
selection) and deflate separately. The first completed data send at or after
each hour, including a heartbeat, logs the interval's logical event count,
frame count, JSON and WebSocket bytes, both maxima and events/frames/JSON/wire by kind.
Counts cover runner sends on that connection, including results. WebSocket bytes
include the mask and header before TLS. No session content is recorded. Compare
SessionOutput with List LastSequence and use SessionTranscript for transcript traffic.

After the successful List, each listed session waits for its own bounded replay
before its FIFO becomes ready. Held keys occupy no workers. Active sessions, and
ended ones whose database row is still open, go first and establish dispatch
eligibility: reconciliation and the dead-session sweep judge such a row from then
on without another read. Changed exits, interrupted history and
unverified reads follow alongside live observation within the remaining budget.
The existing failure and timeout rules still count failed or unverified reads.
Across connections the pump remembers persisted TerminalComplete proof only for
an unchanged exit on the same runner, store, session and accepted generation.
List LastSequence measures screen output, so a match alone cannot prove completion.
An older runner without proof or a server restart costs another historical read.
Two consecutive epochs lost before eligibility expose the disconnect reason in
the existing runner outage row during caller grace. Recovery clears the streak.

Four fixed workers (configurable 1–16) observe at most one event for a session at
a time and return a nonempty session to the tail of the ready queue. Output,
transcript, exit and transcript-incident events admitted for observation retain session FIFO, original
contents, ownership/generation checks and per-event failure isolation. Empty queue
metadata is removed. A replacement observer group cannot start until its prior
group joins; an uncooperative observer is reported and remains owned while the
supervision loop continues. Host stop joins every tracked group.

The runner waits for event credit before the socket write gate, keeping RPC replies
and heartbeats responsive. A connection-owned server writer coalesces cumulative
releases in one pending slot; a release during a send causes another update. Epoch
mismatches cannot release current credit. Both mixed-version directions use the
legacy bounded overflow/reconnect path. A negotiated event larger than the byte
window fails explicitly instead of waiting forever.

These bounds protect finite stalls only while the runner's additional subscriber
budget suffices. Sustained overload retains explicit overflow and durable
transcript catch-up; it does not promise recovery of every transient event. This
changes neither session parking nor delivery semantics: a transcript-confirmed
UserPrompt remains the prompt receipt, and no credit acknowledgement is delivery.

## Claude automated-input dialog guard (CARD-0680)

Automated Claude bodies, Enter, retries and maintenance keys use a fresh runner
snapshot and `claudeDialogGuardV1`. The conditional backend boundary compares the
accepted generation, session object, runtime epoch, output sequence and input
revision under the launch gate and screen monitor, after asynchronous reads.
Visible dialogs refuse; absent, unsupported, adopted or uncertain input history
holds as Unknown. Each backend write attempt advances input revision before I/O,
including explicit interactive input and a failed write. No raw-input fallback is
permitted for an unsupported guarded peer.

Queue and expectation admission still refuse the write when the veto precedes
typing. A real blocking dialog, a remote-control menu, and a missing snapshot
retain the pending row with no attempt and no withhold record. A durable
observation withhold (adopted session, uncertain input, stale accepted
generation, unreadable screen, or other unavailable evidence) records
`WithholdCount`, `FirstWithheldAt`, `LastWithheldAt`, and `LastWithholdReason`
and does not set `DeliveryAttempts`, `LastDeliveryStartedAt`, or
`LastDeliveryBaselineSequence`. The same reason does not write again. A later
durable withhold whose reason differs advances the count and `LastWithheldAt`
once and keeps `FirstWithheldAt`. Expiry, standing recovery, resume receipt,
late-confirm, land receipt, and the absent-launch never-attempted hold do not
read the record as a delivery attempt. Moving a pending note onto another
session clears the record. The record is not cleared when the withhold ends, so
`PendingNotesAged` can still name a withhold after the session is no longer
withheld if the note stays pending for another reason. `PendingNotesAged` also
counts a never-attempted pending note older than
`Supervision:DeliveryVerification:PendingNoteAlertAgeSeconds` on a Running session
that is not Working, because an idle adopted session is never flushed and so never
charged a withhold (CARD-2693). When the runner reports such a Claude session adopted,
the supervisor raises one Error alert per session generation (`AgentSession.StartedAt`)
and the item turns Error. Sessions found in one tick share one dedup key, so the
digest sends one combined line. Each question to a runner is bounded to 2 seconds and
all of them to 5 seconds per tick, in random order; an unanswered session is asked
again on a later tick. A runner timeout never ends the tick: only the caller's own
cancellation does. The alert outlives retention while that generation is
live. Recovery is the stop-and-start recipe in
[incident-runbook-standing-agent-recovery.md](incident-runbook-standing-agent-recovery.md#7-adopted-sessions).
Detection only: nothing is flushed, typed or relaunched. A sibling loop records
one Critical `ChannelReplyLost` / `ChannelInputWithheld` per queued channel inbound
after its durable withhold ages past `ChannelBridge:AgedHoldIncidentMinutes`. It
requires a never-attempted pending row and a Running, idle recipient without a
current supervision/compaction hold or an earlier continuity/suspension/liveness
incident stamp for that inbound. Queue then inbound row claims use SKIP LOCKED in
one transaction with the stamp and incident. Each pass inspects at most 64 indexed
queue heads using a wrapping, transient cursor, with short database deadlines. The
loop logs and retries non-shutdown scan failures; it never takes the session queue
semaphore and does not flush. Adopted
idle, an operator draft, a dialog, and a Working screen on an adopted session
still write no bytes. A body already written retains its existing composer hold
when Enter/retry is refused. Time, an empty-looking unreadable screen, and a redraw
cannot clear that hold. The complete correlated UserPrompt remains the receipt.
Explicit authenticated terminal input uses the named interactive entry point.
Startup trust/effort, exact unsafe-delete `2` without Enter, and RC dismissal have
finite typed intents and fresh matching-layout checks; none accepts task text.

Optional submitted-input evidence requires two settled readable empty composers
500 ms apart, one whole body, a separate Enter, one complete native UserPrompt
past the captured floor, the same native binding/generation, and no later input.
Binding changes, adoption, incomplete input or failure invalidate it. This is
factual evidence only: it grants neither interruption nor terminal-seat release.
Herdr lacks complete input custody and reports Unknown for this guard. Native
permission/question nudge witnesses remain qualification gates per backend;
CARD-1517/1518 alone owns subsequent intervention policy. No release deadline,
automatic key, deployment, or parking setting is introduced here.

## Provider input diagnostics (CARD-1518)

The dispatcher reads current Claude dialog observations at a 60-second cadence,
with at most four reads in flight and the existing two-second read bound. Task
attempt, dispatch, session generation and runner binding fence the read; missing
identity/history or a failed refresh is Unknown. Display facts expire after 90
seconds from completion. Attention reads the store; Check shares the read cadence.
Warnings are historical episodes, never evidence that a dialog is current.

An opening Warning and ProviderInputWait caller note commit together under the
task lock. The existing WhenIdle outbox delivers to the captured caller; only a
complete UserPrompt above the recorded floor in the recorded current generation
confirms it. It is not a completion note. Unknown does not resolve an episode.
Verified Clear or a changed turn, call or binding resolves it. Output animation
does not create a new episode.

The deadline still runs from its original clock. A current dialog changes the
diagnosis, and a ToolCall retains the local-execution budget. Every actual failure
uses a new bounded read after transcript catch-up. No diagnostic sends approval,
cancellation, restart, stop or retry. Failed remains Failed; its session, seat,
source and pending queue can remain. Preserve them before explicit recovery.

## Runner repository gc (CARD-1817)

CARD-1441 sets `gc.auto=0` and `maintenance.auto=false` on a non-inspection runner
git child, so those children do not pack the runner repositories. CARD-1432 S3,
the server Hangfire `RepositoryMaintenance` job (plan D-6 step 4), never landed.
This pass is the owner. It is not that job, and it does not sweep refs or raise
attention items.

When phone-home and `PhoneHome:RepositoryMaintenance:Enabled` are both on, the
runner waits five minutes after start, then checks every `CheckIntervalMinutes`
(60). A repository directly under the runner repository root is due when its loose
objects reach `LooseObjectThreshold` (6700, git's own `gc.auto`) or the last armed
or completed pass was at least `IntervalDays` (7) ago. The first pass below the
threshold only records that week. A skip while the lease is held does not start it.

The child runs `git gc --prune=2.weeks.ago` in a full clone. In a repository with
promisor packs it runs `git gc --prune=never`, even before the first mirror request
(CARD-2917). On first preparation of each such phone-home repository the runner
also sets the local `gc.pruneExpire=never` for Git commands launched by delegates.
Git 2.47.3 can expire a reachable commit in an old ordinary pack when its child
arrived in a promisor pack. This setting keeps pack consolidation and retains
unreachable objects too, so disk use can grow until the volume is recycled.

The unpublished-commit and slot preservation walks disable lazy fetch. When local
Git names a missing commit, the runner logs its full ID. In a promisor clone it
checks for absence and requests that ID from origin once with `--depth=1` and
`--filter=tree:0`. A temporary bare repository keeps the shallow boundary and
refs out of the shared repository. Only a successful repeat of the original walk
can establish publication. A failed recovery or another missing commit keeps
the history unverified.

`BudgetSeconds` (600, at most 10800) kills a slow gc. The child drops
inherited `GIT_CONFIG_*` so a bad count cannot block the owner. The pass skips
while the slot-pool repository lease is held, a worktree add or a land is in
flight, or a git call on the dispatcher workspace, the retention workspace, or the park workspace is in flight.
Git an agent runs itself inside a worktree is not counted. A git call on one of
those workspaces that starts during gc is not blocked. The pass never enters
`antiphon_pgdata`, never follows a symlink out of the root, and never follows a
symlinked .git. One repository that throws does not stop the pass or the owner;
the next check retries that repository. A budget or shutdown kill can leave
`packed-refs.lock`. The pass does not delete it. Mtime shows when the lock was
written, not which git holds it, and another git in this repository may be
using the file. A lock written during the pass is left in place. The row reason is `packed_refs_lock_left` and the log names the repository and the lock age
in seconds. A lock that already existed is left, and that row keeps the budget
reason. The last-run stamp stays in `repository-maintenance.json` beside
`PhoneHome:StoreIdPath`, not inside a repository.

One log line per repository names the outcome and the before/after loose-object
and pack counts. The last result is the runner's `GET /repository-maintenance` and
the phone-home heartbeat, which the server copies onto
`GET /api/session-runners/{runnerId}/status`. A null result is omitted.

An invalid `GIT_CONFIG_COUNT` still fails the existing helper with
`git_config_count_invalid`. That throw happens only after an in-process read has
had its chance, and the caller receives `PhoneHomeAdmissionException` with that
code and status 409. The helper's reject set is unchanged.

### Ref-only initial preparation and recovery (CARD-0824 F1-F4)

New remote Worktree tasks enter ref-only preparation only when Enabled, runner and role
all admit them. The shipped defaults remain disabled, with no runners and no roles.
Recorded Checkout coordinates remain Checkout; recorded RefOnly tasks resume their binding
even after admission closes. The identity string grants no filesystem authority.

The claim freezes the full base SHA, provenance, repository/common directory, owned ref and
binding before committing queued preparation. Only the owned preparer subsequently creates
the local ref with expected absence and publishes to the exact pinned origin with an absence
lease. Planned, RefCreated and Published transitions compare the binding revision. Recovery
requires the same creation/publication intent; a foreign equal tip is insufficient.
Publication replay never rewinds a progressed runner branch. A selected failure holds
without creating a checkout or a directory. Schema-2 baselines bind the published ref.

Execution and brief spill use the recorded runner cwd/store; missing remote custody refuses
launch or boot-wedge relaunch. Repair resolves a published owner binding and the exact owned
ref under the repository lease, retaining existing remote currency checks. It does not inspect
the identity as a checkout. Reviewed-source reset/adoption remains unsupported for RefOnly;
use an isolated repair and ordinary exact-SHA land. Settlement ancestry, endpoint checks,
expected-old CAS, debt and release guards retain their existing authority.
