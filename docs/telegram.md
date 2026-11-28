# Telegram integration

How Antiphon talks to Telegram: the gateway service, message formatting (Markdown → Telegram
HTML), inbound normalization, and every knob. Companion docs:
[telegram-bot-ops.md](telegram-bot-ops.md) (standing up a bot + agent),
[messaging-standalone.md](messaging-standalone.md) (deploying gateway instances).

## Architecture in one paragraph

One `Antiphon.Messaging.Service` instance runs per bot token (bot = persona). It long-polls the
Bot API (`getUpdates`, `Telegram__LongPollTimeoutSeconds`, default 30 s — Telegram's documented
long-poll pattern), normalizes updates onto the `channels.inbound` Kafka topic, and consumes
`channels.outbound`, denormalizing each `ChannelReply` into a `sendMessage` call. The adapter is
`src/Antiphon.Messaging.Telegram/TelegramChannelAdapter.cs` — raw Bot API over `HttpClient`, no
third-party client.

CARD-0650 operator escalation publishes a durable `ChannelReply` directly to the explicitly
configured enabled `ChatChannel` provider and conversation. It has no inbound reply handle and
does not pass through an agent reply, digest timer or outbound preparation profile. The watchdog
records its page claim and audit before broker I/O, retries a frozen page after 1, 5 and then
15 minutes on failure, and may duplicate that same page after a lost broker answer. `Published`
means broker acceptance; it does not prove Telegram arrival or a human read.

## Gateway inbox identity (CARD-1248)

The gateway's PostgreSQL inbox identifies a native message by
`(Channel, ConversationId, ChannelMessageId)`: Telegram message IDs can repeat in
different chats. The EF lookup, unique index and fake gateway's in-memory store use
that same key. A true redelivery keeps the original receipt and broker offset; a
legacy receipt without an offset can acquire one only from the same chat.

Ingress publishes to Kafka before recording its receipt. Previously a cross-chat
collision could return the wrong receipt or swallow a unique violation, so the
inbox consumer's `stored` log did not prove that the second chat was persisted.
The already accepted broker publication was separate; the demonstrated loss is
the inbox receipt and its monitoring evidence, not a confirmed downstream drop.

The startup migration creates the replacement unique index before dropping the
old index in one transaction, preserving existing rows and monitoring stamps.
Index creation takes a table write lock. Downgrade recreates the old index first
and safely refuses when newer cross-chat rows collide under that old key; it does
not delete them. Deploy the gateway separately through the `deploy-am-service` command (`scripts\antiphon.cmd deploy-am-service`).
Historical receipts already suppressed by the old key are not reconstructed.

## Durable inbound handoff (CARD-0593)

The bridge records each non-self native message identity in `ChannelInbounds`. For an enabled,
bound, nonempty message it commits the complete normalized envelope and the agent/channel binding
with the catalog update before acknowledging its Kafka record. Kafka uses manual offset commits;
an acceptance failure leaves the record replayable. A replay of an older native ID uses the
journal identity even after newer messages have updated the catalog. Unbound, disabled, empty and
malformed records have explicit dispositions.

The wake worker reads pending envelopes on startup, after acceptance and on its periodic scan.
It keeps failed wakes pending and records a Critical `ChannelReplyLost` incident for a wake
timeout. A queue row owns the formatted prompt through its `SourceChannelInboundId`; every
debounced member records that same queue ID. Inbound attachments use the journal ID in their
inbox filenames so a retry targets the same path. The journal retains the full envelope after
handoff until retention finds a complete matching recipient `UserPrompt` beyond the original
attempt floor and waits `Retention:ChannelInboundPayloadGraceHours` (default 24) from that
transcript row's server `CreatedAt`. It then nulls only the serialized envelope, including inline
attachment bytes. Native identity and queue mapping survive, so broker replay cannot enqueue the
same message again. Separate agent-inbox attachment files remain for agent turns. A queue insert, Kafka acknowledgement, live screen or agent Running state is an
acceptance/attempt signal. Only a complete matching recipient `UserPrompt` beyond the original
attempt floor confirms delivery. The existing queue attempt cap and decision hold apply to
uncertain terminal writes.
Continuity, suspension and liveness wake refusals keep an unowned inbound pending. Once it has
waited `ChannelBridge:AgedHoldIncidentMinutes` (default 10) from acceptance, each known reason
raises one Critical `ChannelReplyLost` incident for that inbound; the reason-specific stamp
survives restarts and incident-history pruning. A queued channel withhold at least that old,
measured from `FirstWithheldAt`, raises one Critical `ChannelReplyLost` with reason
`ChannelInputWithheld`; its stamp is `InputWithheldIncidentAt`. This requires a durable
withhold on a never-attempted pending channel row and a Running, idle recipient.
Current supervision/compaction holds (including legacy latches) suppress it, as does
any prior continuity, suspension or liveness incident stamp on that inbound. The
scan inspects at most 64 indexed queue heads per pass and advances a wrapping cursor;
it never takes the session semaphore or writes input. No-charge dialog, remote-control
menu and missing-snapshot holds remain outside this incident. Herdr, capacity and wake-timeout
paths keep their existing incident policies.
The bridge pushes aged withheld incidents to operator attention through `AgentChanged` and the existing Critical `AlertRaised` toast and desktop notification.
Each incident includes the guarded retry and bound-session resume routes. For enabled,
agent-bound Telegram groups, `ChannelBridge:GroupReplyDeadlineMinutes` (10 by default,
zero disables) starts with the oldest accepted inbound still awaiting its own reply. Unrelated outbound traffic leaves that deadline running. A missed
deadline uses the same operator feed. The incident pager excludes both reasons from
digest-chat delivery. The wake worker retries withheld input after 10 seconds, then
at 30-second intervals after one minute and two-minute intervals after five minutes.

A delivered queue row and its matching complete UserPrompt close a withheld incident. The monitor appends a closure with the original incident, queue and transcript IDs and the prompt sequence. The operator can submit the same sequence through the close route in the API guide. Pending group replies retain their own deadline after input delivery.

A channel answer carries the native IDs it answers in `answeredMessageIds`, scoped to its channel and conversation. The gateway records provider acceptance before it marks those inbox receipts Answered. Early acceptance is retained until the inbound receipt arrives. The existing gateway `POST /api/channels/messages/{id}/ack` records manual handling of a legacy receipt after the operator verifies provider delivery.

## Coordinated Family receipt activation

Require a fresh snapshot and a successful scratch restore for each database. The messaging
gateway and Antiphon server use separate databases and separate EF migration histories.
Record both snapshot IDs and both scratch-restore receipts before the server restart and the
am-service deployment. A missing or unsuccessful restore is a stop condition.
Drain and stop the old outbound consumer and direct reply publishers before migrating. After
the migrations, record a fixed UTC time (ISO 8601 with a `Z` suffix) in
`ChannelBridge:ProviderReceiptActivationAtUtc` and preserve it across restarts. Use the same
setting in the desktop AppHost configuration or set
`CHANNEL_BRIDGE_PROVIDER_RECEIPT_ACTIVATION_AT_UTC` in the server2 compose environment.
Starting a bridge with group reply deadline alerts enabled requires this setting. Malformed,
non-UTC and future values fail startup.

The deadline scan exempts pre-cutover inbounds with a publication time before that cutover.
The server stamps `DirectReplyPublishedAt` when Kafka acknowledges the direct publication.
For older direct rows with a completed frontier and no pending frontier, the migration records
when it observed completion. Set the cutover strictly after that migration. Older unresolved
inbounds and new replies still require provider evidence.

1. Apply the migrations to both databases in their own EF order.
   - Gateway database, `MessagingDbContext`. Apply `20261127101000_AddInboxAnswerReceipts`,
     `20261127132852_JournalGatewayOutboundOperations`, `20261127133533_PublishProviderAnswerReceipts`,
     `20261128115900_TrackGatewayOutboundSendState` and
     `20261128170059_BindGatewayOutboundRetryAttempts`.
   - Server database, `AppDbContext`. Apply `20261127134154_TrackChannelProviderAnswersAndOperatorNotifications`
     before GH-56's `20261127142459_EnforceOneOpenReviewRunPerPullRequest`, then GH-61's
     `20261128054109_AddReviewNodeExecutionWarnings` when they are included, followed by
     `20261128172150_PersistDirectReplyPublications`.
2. Restart the server with the provider receipt consumer enabled and access to the receipt topic.
3. Deploy am-service after draining the old outbound consumer. Every active sender must journal the
   operation before calling the provider.

The gateway migration `Down` takes an exclusive lock and refuses a populated receipt or outbound
operation journal, including acceptance recorded before its inbound arrives. Publication stamps
also prevent downgrade of the receipt publisher. The attempt generation migration refuses
downgrade for a populated outbound journal. The server migrations refuse downgrade when they
would discard provider answers, deadline clocks, operator toast claims or direct publication
evidence. Keep the two verified snapshots
available for coordinated recovery and reconcile broker offsets and any send evidence recorded
after the snapshots before restarting consumers.

Current producers carry the outbound operation UUID in a Kafka header. A durable delivery reuses
its ID across publication attempts. Direct replies reserve their text range and save the prepared
payload and route before Kafka publication. A retry uses that saved UUID and payload. Later
transcript text becomes a new publication after the reserved range advances. Older broker records
use their topic, partition and offset. If a
headerless record could own an existing native answer receipt, the gateway holds it for
reconciliation. The journal keeps the original reply while an operation is unresolved so a proven
no-send can be retried after Kafka retention expires. Provider acceptance clears that payload and
commits the native ID and correlated receipt IDs together.

The gateway commits a reply's Kafka offset after durable admission. If the send lock is busy,
the consumer seeks back to the same offset and retries. The gateway retries `Admitted` operations.
It increments the attempt generation and commits `Sending` before invoking the adapter and
holds a PostgreSQL advisory lock for the operation across the call. An interrupted `Sending`
operation becomes `Uncertain` when a gateway can acquire that lock. The gateway publishes the
uncertainty for server Attention. A valid native ID gives `Confirmed`. A definite rejection of
every part of a reply gives `Rejected`. Lost responses and partial multi-part sends stay uncertain.

Provision a separate owner-readable file containing 32 random bytes encoded as hex for each
operator. Mount the file read-only and set `OutboundRecovery:Operators:<name>:TokenPath` to its
absolute path inside am-service. Supply `X-Antiphon-Operator` with that name and
`X-Antiphon-Operator-Token` with its credential on the recovery endpoints. The audit records
the configured credential name, time, reason and supplied native ID. Keep message text and
credentials out of the reason.

Inspect `GET /api/channels/outbound-operations/unconfirmed` on the gateway. Pass the last
operation ID as `after` for the next page. After independently verifying full native acceptance,
post `operationId`, `channel`, `conversationId`, `providerMessageId` and `reason` to
`/api/channels/outbound-operations/confirm`. This requires `Uncertain` state. A repeated
confirmation or an active provider invocation returns 409. To retry a `Rejected` operation or
one verified to have sent nothing, post the same addressing fields, the observed
`attemptGeneration` from the unconfirmed operation and a reason to
`/api/channels/outbound-operations/retry-verified-no-send`. This requires a retained payload and
proof for the observed generation. The gateway records the generation with the decision. Repeating
the same operator's request returns the recorded 202. A stale generation without a matching
decision returns 409. A later provider invocation has a new generation and needs fresh proof.
Leave an uncertain operation on hold when provider evidence is unavailable.

The Telegram Bot API supplies a native message ID on a successful send. It offers no client
operation ID or send lookup for the gateway's Bot API calls. Verify an interrupted send in the
original chat. [Telegram Bot API](https://core.telegram.org/bots/api#sendmessage)

Slack text sends carry the operation UUID in message metadata when the caller leaves metadata
unset. Operators with conversation or thread history access can use that metadata to find the
native `ts`. An explicit Slack credential rejection of generated metadata permits sending the
reply without that metadata. Slack file completion and caller-supplied metadata need separate evidence for full
acceptance. [Slack history](https://docs.slack.dev/reference/methods/conversations.history/),
[Slack thread replies](https://docs.slack.dev/reference/methods/conversations.replies/),
[Slack file completion](https://docs.slack.dev/reference/methods/files.completeUploadExternal/)

The gateway publishes committed inbound answer receipts to the outbound topic with the suffix `.provider-acceptances`. The server records each provider, conversation and native message ID once, including receipts that precede its inbound row. Permit the gateway producer and server consumer to use that topic at activation. A broker-published reply still awaits provider acceptance. The group deadline uses elapsed time on the running bridge. After a restart it recovers prior inbound age from persisted UTC at startup.

Operator notifications retain the incident ID across the toast and attention invalidation.
The client reads open channel incidents on connection and window focus and deduplicates them by
incident ID in the tab. Server replay excludes closed withholds and inbounds with provider receipts.
Both live events stay on the operator bus.

The inbound wake worker (CARD-1716) waits at most 1 s for one session's queue lock; a busy session's rows
are skipped unchanged, in order, and retried 5 s later, so one held lock cannot stall every agent. Each
pass records its completion (`GET /api/channels/wake-worker`) and logs a summary at Information when it
queued or skipped work. An independent check raises one Critical `ChannelReplyLost` incident
(`ChannelWakeWorkerStalled`) when the worker has completed no pass for 5 minutes and a deliverable row
accepted at least 5 minutes ago is still unqueued; the next completed pass re-arms it. It needs no setting.
Capacity notices use the reply handle captured in that inbound envelope, even if the channel
catalog later points to a newer handle. A `QueuedUserPrompt` is not a delivery receipt.

## Recoverable agent replies (CARD-0519)

`ChannelOutbound:UnifiedRecoveryEnabled` defaults to **false** and remains disabled for
deployment. The following recovery contract applies when it is enabled. Activation is
caller-owned after the [plan's qualification and Mutation gates](superpowers/plans/2026-10-04-card-0519-unified-outbound-recovery-plan.md#s12-split-selection-plan-02c16198-2026-10-05),
including compatible server and runner transcript-completion support. With the switch off,
the existing direct agent path and optional CARD-0418 conversion journal remain in use.

When enabled, catalog-backed main answers, trailing text and eligible machine follow-ups enter the same
`ChannelOutboundDelivery` journal, including replies without a conversion profile or
attachments. Capture commits the original response, route, source membership and preparation
descriptors before reading files or calling the producer. A root's durable cursor reserves
each trailing interval with its fragment; a later prompt caps the old window without
discarding already owed text. Hosted recovery discovers historical unclaimed sources and
drains captured replies at startup and on bounded scans, without another user message or
turn end. Matching still requires the complete owning prompt and original attempt evidence.
Machine follow-ups use channel context established before the injection, never a later chat.
The retained catalog-less conversation-ID fallback still sends directly for either switch
value (the plan's S4 compatibility amendment); it has no durable channel owner and does not
gain this capture guarantee.

Direct main/machine replies still share capture's source-member claim (CARD-1247): a
conditional settlement update wins only if no settlement or durable delivery owns those
members. The loser skips publication. A failed producer invocation releases its own marker
after it has completed, so later triggers may retry; no timeout releases an in-flight send.
Caller cancellation is honored before producer entry; after entry the actual send owns the
claim until it finishes. Only an accepted direct publication or durable admission records
the trailing-text watermark, so a losing dispatcher cannot consume an unpublished tail.
Grace and runtime late-confirm dispatch bind to the confirmed source ids and original prompt
window, including when recovery is disabled. These changes need no migration and do not
change the direct path's existing crash/ambiguous-acceptance limitations.

Preparation freezes validated attachment bytes under `.antiphon/outbound/<delivery-id>/`.
Publication means **Kafka producer acceptance**, not Telegram/Slack receipt or a human read.
Published state, its timestamp and main/machine source settlement commit together. Channel
preview/`LastReplyAt` and eligible bundle delivery stamps are repaired separately from the
accepted frozen payload. `MetadataAppliedAt == null` on a Published row means projection
repair is owed; it never authorizes another send.

An expired Publishing lease, unknown producer error, send timeout or lost acceptance commit
becomes `PublishUncertain`. It never retries automatically, even if a crash happened before
producer entry. After inspecting the delivery, explicitly retry with
`POST /api/channels/outbound-deliveries/{id}/retry` and
`{"acknowledgePossibleDuplicate":true}`. That acknowledgement accepts possible duplication
and opens a fresh bounded budget while retaining the lifetime attempt count. Definite
`Local_QueueFull` refusal instead schedules persisted retries (defaults: three attempts,
30 seconds apart). Size refusal is terminal for unchanged bytes. Preparation has its own
three-attempt cap and the original obligation's `PendingReplyTtlMinutes` age bound.

A reply whose direct publication keeps failing is owed as channel debt per destination
(CARD-1434): replies to other chats flow, and replies to the same chat keep transcript order.
A machine-turn note takes that debt keyed by the chat it publishes to. The chat is
resolved once and stored on the debt row: unified recovery uses the channel context
from before the injection, and the default path uses the newest channel chat at
resolution, so a later retry publishes there (CARD-1454).
A late-confirmed source for a different chat can merge onto that row. The carried
key stays the note's chat (CARD-1826); the row still waits for the late source's
chat as well as its own.
A machine-turn debt row saved before CARD-1454 carries whatever chat was newest
then. Only when `ChannelOutbound:UnifiedRecoveryEnabled` is on, a retry of such a
row uses that stored key instead of the pre-injection chat, while the reply handle
still comes from the pre-injection chat. Rows still owed across that deploy are the
only ones affected, and the give-up bound is 10 minutes by default. Nothing
normalises them: they drain or expire on the key they already have. Rows saved
after the deploy carry the chat the note publishes to.
The debt is abandoned after `ChannelBridge:ReplyDebtGiveUpAttempts` (default 20; 0 disables)
failed attempts, or `ChannelBridge:ReplyDebtGiveUpMinutes` (default 10; 0 disables; at most
`PendingReplyTtlMinutes`) after the row was created once it has failed at least once. That
clock stays the creation time: a row that only waited is tried once before the bound can
abandon it, and the bound does not start again when the row becomes head (CARD-1455). Its open
correlations then settle with a Critical `ChannelReplyLost` (`PublishFailed`) incident and alert,
a best-effort notice goes to the originating chat, and later replies to that chat flow.
A row whose correlations are already settled is still removed, with a Warning that names the
sequence.
`PendingReplyTtlMinutes` (default 30) remains the backstop. A late-confirmed publication that
waits for an earlier owed reply to the same chat, or that fails, is the same debt (CARD-1433).

Failed and PublishUncertain outcomes commit a Critical `ChannelReplyLost` incident, Alert
and durable episode stamp with the delivery transition. TTL/unroutable loss commits source
settlement with its loss evidence, even when the owning agent is missing. Failed releases
channel ordering; Held and PublishUncertain block later replies. Chat notices follow the
commit and cannot replace its evidence. Intentional main `NO_REPLY` can retain a Suppressed
root for later text, with no publication timestamp. Machine silence and disallowed text
retain their existing no-publication policy. Previously settled legacy sources are not
replayed or given invented publication timestamps.

Retention protects potentially owed sources, their sessions/transcripts and referenced
task/bundle evidence, unresolved deliveries (including Failed), pending metadata repair and
open root windows. Published/Suppressed roots become ordinarily prunable only after their
whole prompt window is examined. Closing the last window of a terminal session also needs
complete, generation-bound transcript evidence; terminal status alone is insufficient.
Conclusive machine ineligibility closes discovery without claiming publication. Unresolved
frozen files and loss dedupe stamps survive incident-history pruning.

## Optional outbound agent preparation (CARD-0418)

Conversion is optional within the outbound path. A channel may select
one named `ChannelOutbound:Profiles` entry with `PATCH /api/channels/{id}`. Its worker belongs to
the same project, has its own workspace, and reads a frozen request under the server's durable
`.antiphon/outbound/<delivery-id>/` directory. `MarkdownSources` runs for an attached Markdown
source or source manifest; `EveryAgentReply` runs for every agent reply. Server-composed control
notices and proactive sends always publish directly and are outside CARD-0519's agent-reply
durability guarantee. Clearing the profile binding selects source passthrough for new replies;
with unified recovery enabled, passthrough still uses capture and the pump.

For a project-local PDF worker, put `channel-outbound-pdf.md` in that worker's workspace and
configure a named profile with placeholders replaced by the approved project and worker ids:

```json
{
  "ChannelOutbound": {
    "Profiles": {
      "project-pdf": {
        "ProjectId": "<project-guid>",
        "AgentId": "<dedicated-worker-guid>",
        "PromptFile": "channel-outbound-pdf.md",
        "Trigger": "MarkdownSources",
        "TimeoutSeconds": 120,
        "MaxPending": 8
      }
    }
  }
}
```

Then PATCH only the intended conversation with `{"outboundAgentProfile":"project-pdf"}`.
Keep other conversations unbound unless their owners explicitly select the profile.

Attachment bytes, text sources and retained-file hashing require an opened regular file
with exactly one link, in addition to the captured-root and symlink/junction checks.
Hard links are refused even when both names lie inside allowed roots; copy legitimate
hard-linked artifacts to independent regular files before attaching them. Zero or
unavailable link counts are also refused. This is a handle-time observation, not proof
of historical inode origin or continuous exclusivity: a local writer can copy bytes,
remove an alias before inspection, or change links/content afterward. Writable allowed
roots are not an inode sandbox.

The delivery record owns publication while conversion runs. A queued reply has not yet been
published; the normal correlation and source-delivery timestamps are saved only after Kafka
accepts the final `ChannelReply`. The payload retains the inbound conversation and native reply
handle, even if another message updates the catalog. A missing, invalid or late conversion sends
the original sources with an honest fallback note. Disabled or rebound channels hold the reply;
an ambiguous broker result is `PublishUncertain` and needs operator review in attention. Kafka
acceptance is publication evidence, not provider receipt.
Later agent replies for the same channel remain behind a Held or PublishUncertain head. After
repairing the original channel binding, an operator can explicitly resume a Held delivery through
`POST /api/channels/outbound-deliveries/{id}/resume`; it retains its frozen payload and is
revalidated before publication. An uncertain delivery instead uses the existing explicit retry
with possible-duplicate acknowledgement. Neither state automatically replays on restart.

The PDF renderer is an optional worker tool. See the
[sample PDF worker prompt](samples/channel-outbound-pdf-agent.md) and the
[incident migration record](investigations/2026-09-27-card-0418-code-evidence.md). The mav-ref
Slack destination needs a separately authorized deployment and live delivery check.

## What the chat sees

Channel input is correlated by a persisted `[antiphon-channel:<full-guid>]` marker,
the destination session and the original delivery attempt (CARD-0584). A real submitted
prompt must contain the literal marker and the entire stored body; whitespace changes,
including Grok's measured newline deletion, are tolerated only behind that identity.
The marker is transport metadata, carries no authority and is removed from human replies.
Addressing comes from the queue row, never from prompt text. Inline batches retain each
member's marker; a spilled batch retains one shared marked pointer and its original file.
Retries and process restarts reuse those persisted bytes.

Already-attempted unmarked rows keep full LF-normalized ordinal matching with their
original attempt floor (original SentAt only for old rows without attempt metadata).
Ambiguous matches remain owed unless a common delivered batch is evidenced. An old
unmarked Grok answer whose newlines were deleted cannot be recovered automatically.
Legacy rows never consume a receipt containing a complete channel marker, including
wrapped or batched receipts; a marked owner keeps its own marker and attempt requirements.
The normal loss handling remains responsible for it. TTL classification uses the same
receipt rule and the matching turn's own completion/text window; a later unrelated
answer cannot make an incomplete turn look answered. Queue confirmation and specialist
Check's exact-input contract are separate and unchanged.

The chat sees the turn that answers an inbound message, and the agent's reply to an Antiphon
note — a `[task … done|failed|blocked|canceled]` report, a `[check …]` note, or a scheduled
prompt — delivered as a follow-up to the most recent conversation, text and any `[[attach:]]`
files, unless the whole reply is exactly `NO_REPLY`. Follow-up matching is by task id (and the
note's first line), so a Grok transcript that joined the header onto the body still delivers.
Quoting a channel marker or a complete earlier channel body inside a task or Check report
does not suppress that follow-up. A complete outer machine receipt with its own persisted
delivery-attempt floor owns the report's turn; the quoted channel body supplies no channel
reply or TTL evidence. This also preserves attachments and duplicate suppression on restart.
The fallback guard recognizes the opening channel marker, or the marker immediately after
the batch context heading, including a clipped marker in that position.
A bootstrap, restart or compaction note is
never delivered unless it carries `[[attach:]]`. Server-composed pings (blocked-task, decision,
and `ChannelReplyLost` incident pages) also arrive through the same outbound topic when
`Digest:Enabled` and the catalog row is `DigestEnabled`. Catalog `lastMessageAt` is the last
*inbound* message; `lastReplyAt` is the last *outbound* reply — idle between notes is waiting,
not dead.

`ReplyStyle.Phone` opts an agent into minimal human Telegram/Slack replies; select it
explicitly in agent settings or setup. Its [embedded bundle](../server/Bundles/style-phone.md)
owns the wording. Channel preamble, NO_REPLY, attachment and renderer contracts remain
unchanged, and internal worker reports retain their full evidence. Support availability
does not mean live acceptance: [CARD-0417](superpowers/plans/2026-09-07-card-0417-channel-reply-conciseness-plan.md)
requires reviewed before/after replies from a real bound agent before wider rollout.

## Outbound formatting (Markdown → Telegram HTML)

Agents write standard Markdown. Since 2026-07-28 the gateway renders it to **Telegram HTML**
(`parse_mode=HTML`) via `TelegramMarkdownRenderer` before sending, so `**bold**` arrives as
**bold**, not as literal asterisks.

### Why HTML and not MarkdownV2

Telegram offers three parse modes: `HTML`, `MarkdownV2`, and legacy `Markdown` (deprecated).
MarkdownV2 requires escaping **18 punctuation characters** (`_ * [ ] ( ) ~ ` > # + - = | { } . !`)
in *all* prose — one unescaped `.` or `-` anywhere rejects the entire message with
`400: can't parse entities`. HTML needs only `& < >` escaped and is the mode Telegram's own docs
steer programmatic senders toward. The agent's Markdown is therefore *converted* to HTML rather
than escaped into MarkdownV2.

### Supported syntax — the full mapping

| Agent Markdown | Sent as | Telegram renders |
|---|---|---|
| `**bold**` | `<b>` | **bold** |
| `*italic*` or `_italic_` | `<i>` | *italic* |
| `__underline__` | `<u>` | underline (Telegram's own `__` convention — note this differs from CommonMark, where `__` is bold) |
| `~~strike~~` | `<s>` | ~~strikethrough~~ |
| `\|\|spoiler\|\|` | `<tg-spoiler>` | tap-to-reveal spoiler (Telegram's spoiler syntax) |
| `` `inline code` `` | `<code>` | monospace, content never formatted |
| ```` ```lang … ``` ```` | `<pre><code class="language-lang">` | code block with syntax highlighting |
| ```` ``` … ``` ```` (no lang) | `<pre>` | plain code block |
| `[text](url)` | `<a href="url">` | inline link |
| `# Heading` (any level) | `<b>` | bold line (Telegram has no heading entity) |
| `- item` / `* item` / `+ item` | `• item` | bullet (indent preserved for nesting) |
| `1. item` / `1) item` | `1. item` | numbered list (numbers kept as written) |
| `> quoted` (consecutive lines merge) | `<blockquote>` | quoted block |
| Markdown table | `<pre>` | monospace block (Telegram has no tables — keep them rare; phones are narrow) |
| `---` / `***` (horizontal rule) | `———` | visual divider |

Everything else is plain text with `& < > "` HTML-escaped. Guarantees:

- **Code is sacred**: inline/fenced code content gets escaping only — never formatting.
- **Prose survives**: `2*3*4`, `snake_case_names`, lone `*` or `_` are not mangled (the span
  regexes require non-space content and word boundaries).
- **Nothing is dropped**: input the renderer doesn't recognize passes through as readable text.

### Telegram entities we do NOT emit (available via RawOverrides)

Telegram HTML also supports `<tg-emoji emoji-id="…">` (custom emoji — requires a paid bot or
specific setup) and `<blockquote expandable>` (collapsed-by-default quote). The renderer never
emits these; a producer that wants them can bypass conversion entirely with `RawOverrides` (below).

### Fallback — formatting must never cost a delivery

If Telegram rejects the rendered HTML (`400 … can't parse entities …` — a renderer bug or an
edge case), the adapter logs a warning and **resends the original text plain** (no `parse_mode`),
with a fresh retry budget. Worst case is the pre-2026-07-28 behaviour: literal markdown, but
delivered. Transient failures (429/5xx/network) retry as before (`Telegram__SendRetryAttempts`,
honouring `retry_after`).

### Opting out / overriding

- **Per instance**: `Telegram__Formatting=Plain` restores raw-text sends (kill-switch; default is
  `Markdown`).
- **Per message**: a `ChannelReply.RawOverrides` object that sets `parse_mode` (or `text`) wins —
  the adapter skips conversion and passes the overrides straight into the `sendMessage` payload.
  This is the escape hatch for hand-authored MarkdownV2/HTML, custom emoji, expandable quotes,
  `disable_notification`, etc.
- The reply-kind markers (`⏳` progress, `❓` question) are prepended before conversion; they are
  plain emoji and render identically in both modes.

### Length limits

Telegram caps `sendMessage` text at **4096 characters _after_ entity parsing** — HTML tags do not
count. The server already truncates replies at `ChannelBridge:MaxReplyChars` (default 4000) before
they reach the gateway, so rendered messages stay under the cap.

## Inbound

`getUpdates` messages/edits/channel posts are normalized to `ChannelMessage`: text (or caption),
author (+ `IsSelf` when it's the bot), conversation kind (private/group/channel), `@mentions` and
`text_mention` entities, attachments (photo/document/video/audio/voice/sticker), reply-to excerpt,
and the complete native `Update` JSON preserved in `Raw`. Inbound *formatting entities* (bold etc.
in what users type) are not interpreted — agents see the plain text, which is what they want.

Chats not in `Telegram__AllowedChatIds` are dropped at ingress; an empty list accepts chats
the bot is in. Verify the selected gateway's effective list; set it to fail closed.

The real gateway round-trip check uses **Family** by the operator's CARD-1243 decision
(2026-10-14); the conversation binding is configured in the channel settings. A test message
to Family reaches a real family group, so this check is manual and operator-initiated.
An agent must not send test traffic there on its own. Follow the
[round-trip procedure](telegram-bot-ops.md#deploying-an-optional-remote-messaging-service).

### Inbound file size cap (CARD-1799)

The gateway downloads each attachment with `getFile` and sends its bytes inline, as base64,
inside the one `channels.inbound` Kafka record. That record is capped at **20 MiB** by the bus
(topic `max.message.bytes`, producer `MessageMaxBytes`, consumer fetch limits; see the
[messaging contract](messaging/contract/v1/CONTRACT.md)). Base64 grows bytes by 4/3, so
`Telegram:MaxInlineAttachmentBytes` defaults to **14 MiB** (14,680,064 bytes) raw. Do not raise
it to fit a bigger file: a 17.6 MiB file is about 24.6 MB of base64, so the failure only moves to
produce or broker rejection. Files between about 14.6 MiB and Telegram's own 20 MB `getFile`
limit cannot be delivered until out-of-band transfer exists (CARD-1799 slice 2).

A file over the cap (by its declared size, the size `getFile` reports, or the bytes actually
downloaded) is never inlined and the message still goes through:

- The attachment travels metadata-only with `InlineLimitBytes` set to the cap. The agent's
  prompt then names it, for example
  `[file attached — "Homework.pptx" (17.6 MiB) is over the 14 MiB limit and was not delivered]`.
  A failed download carries no `InlineLimitBytes` and keeps the
  `[file attached — could not be imported (no content relayed)]` note. The name shown is capped
  at 80 characters (ending `…`) with Unicode format characters (RTL overrides, zero-width spaces)
  removed, and a size that would round to the limit keeps one decimal (`14.0 MiB` against `14 MiB`).
- The gateway replies once to the sender in the same chat, as a reply to their message and in
  the same forum topic: `File too large (17.6 MiB): the limit is 14 MiB, so it was not delivered.
  Send a smaller file, compress it, or split it.` The notice is plain text and never repeats the
  file name or caption. It is one best-effort attempt (a 429 is not retried): a rejected notice is
  logged and never costs the inbound message. An edit of the same message sends no second notice,
  and an album (`media_group_id`) gets one notice, a reply to its first over-cap item.
- `message_thread_id` is sent only when the message has `is_topic_message: true` (a forum
  topic). A reply in a plain supergroup carries a `message_thread_id` too, but Telegram rejects
  that send parameter outside forums. If Telegram still answers `message thread not found`, the
  notice is resent once without the thread.
- `MaxInlineAttachmentBytes = 0` turns inbound downloads off; then no file is marked over a limit
  and no notice is sent.

## Settings reference (`Telegram` section / `Telegram__*` env)

| Setting | Default | Purpose |
|---|---|---|
| `BotToken` | — (required) | BotFather token; never commit — env/user-secrets only |
| `BotUsername` | — | Bot's @username (without `@`) so self-mentions are flagged |
| `ApiBaseUrl` | `https://api.telegram.org` | Override for tests (FakeTelegramServer) |
| `AllowedChatIds` | `[]` (allow all) | Inbound chat-id allowlist; non-empty = fail closed |
| `Formatting` | `Markdown` | `Markdown` = render to Telegram HTML; `Plain` = raw text |
| `LongPollTimeoutSeconds` | 30 | `getUpdates` long-poll window |
| `SendRetryAttempts` | 2 | Extra attempts for transient send failures |
| `ErrorBackoffSeconds` | 3 | Backoff when no `retry_after` is provided |
| `MaxRetryAfterSeconds` | 60 | Cap on honoured `retry_after` |
| `MaxInlineAttachmentBytes` | 14 MiB | Largest inbound file inlined on the bus; bigger files are named in the agent note and get an automatic notice ([cap](#inbound-file-size-cap-card-1799)) |

## Bot-side switches that matter (BotFather / group admin)

- **Group Privacy**: must be **off** (or the bot promoted to group admin) for the bot to see
  plain group messages rather than only commands/@-mentions. `/mybots` → Bot Settings → Group
  Privacy. Note: changing it requires re-adding the bot to existing groups, and **no bot can ever
  see messages sent before it joined** — that is a platform rule, not a setting.
- **One bot per group**: Antiphon keys channels on `(provider, chatId)`, so two Antiphon bots in
  the same group would collide on one channel row (see telegram-bot-ops.md).

## Digest channel

Away digests and their loud, one-per-state wake pings are provider-neutral sends, so a Telegram
channel receives them only when both switches are on: `Digest:Enabled=true` in server configuration
and that channel's `DigestEnabled=true`. The feature is intentionally inert until an operator sets
both; `WakeOnBlocked` and `WakeOnDecision` only control their respective pings after a digest
channel exists.

Blocked work pings start `❓ task <8hex> needs an answer — …`; decision pings start
`❓ CARD-nnnn needs a decision — …`. A decision stays in the digest's `❓ Decisions` section until
the card moves out of Needs decision. Set `Digest:PublicBaseUrl` to add the decisions-page link to
decision pings and the app-root footer to digests. Do not use a
family/group channel as the digest channel unless it is deliberately the recipient for every
blocked-task and decision prompt.

To send the digest now, run `scripts/antiphon digest [--channel <guid|title>] [--since <time>]`
(`scripts\antiphon.cmd digest ...` on Windows; `--base-url` defaults to `http://localhost:17202`). It posts
`POST /api/digest/send` and prints the server's answer, one result per channel, and exits 1 when a channel's result
is `send_failed`.

## Tests

- `tests/Antiphon.Messaging.Tests/TelegramMarkdownRendererTests.cs` — pins the full mapping
  table above, escaping, and the don't-mangle guarantees.
- `tests/Antiphon.Messaging.Tests/TelegramChannelAdapterTests.cs` — HTML payload shape,
  `Formatting=Plain`, the parse-error → plain fallback, and `RawOverrides` suppression, all
  against the conformance-verified `FakeTelegramServer`.

## Inbound lag notices and monitor readiness (CARD-0410)

The gateway watches the application's inbound consumer group through
`Kafka:AntiphonConsumerGroup`; `Kafka:ConsumerGroup` is its separate outbound group.
The standalone Antiphon profile watches and expects `antiphon-server-bridge`.
A notice requires a nonnegative committed-next offset at or before the receipt offset,
on that exact partition, and a receipt older than five minutes. Kafka consumption is
not evidence of answer completion. Health probes remain diagnostics only.

Absent groups, failed broker queries, missing partitions, and partitions with no commit
are unknown evidence. They produce no customer notice, operational lag event, retry, or
receipt watermark. A present group with zero members and retained commits can still prove
lag. Each pass uses fresh observations; it never substitutes zero or a cached commit.

`/health` is process liveness. `/health/inbound-unconsumed` returns 503 for Validating,
Degraded, or Stale, and 200 for Ready or explicitly Disabled. Ready requires a present group,
at least one committed partition, no failed partitions, and a successful inbox query.
Other partitions with NoCommit are listed and suppressed individually. A snapshot becomes
Stale after two poll intervals plus the observation budget (130 seconds by default).
Unknown evidence logs an Error on entering degradation, reminders at most every five
minutes, and an Information `monitor ready` on recovery. Ingress/outbound remain running.

The readiness payload contains only state/reason, expected and watched groups, topic,
observation time/age, and partition statuses/commits. It is an operator check, never an
automatic process-kill signal. Old acknowledged receipts are not reopened.
