# Review event stream v1

Set `Review:Events:Kafka:Enabled` to `true` with `BootstrapServers` and `Topic` to capture and deliver review events. Capture and delivery default to off. The producer supports `ClientId`, `SecurityProtocol`, `SaslMechanism`, `SaslUsernameConfigKey`, `SaslSecretConfigKey` and `SslCaLocation`. Allowlist exact event types with `EventTypes` and case-insensitive owner/repository names with `Repos`. Empty lists admit all events. Filters apply when the publisher drains the outbox.

The value uses a CloudEvents 1.0 envelope. The Kafka key and CloudEvents subject are the run UUID for run events. Runless events use the scope keys below. Headers are UTF-8 strings named `content-type`, `ce_type`, `ce_id`, `schema_version` (currently `1`), `repo` and `pr`. The PR header is empty when the event has no PR. The schema identifier is `urn:antiphon.review.v1`.

`Topic` is the default destination. Set `FamilyTopics` entries such as
`Review:Events:Kafka:FamilyTopics:finding` to route a family to a dedicated topic.
Family names are case-insensitive and come from the second segment of the event
type. Keep all families on the default topic if consumers require Kafka
partition ordering across event types for a run. With dedicated topics Kafka
partition ordering applies within each topic.

`Format` defaults to `json`. Set it to `msgpack` to encode the envelope as a
MessagePack map, or set a per-topic override such as
`Review:Events:Kafka:TopicFormats:review-compact=msgpack`. The `content-type`
header and the envelope's `datacontenttype` carry `application/json` or
`application/msgpack`. With older messages, an absent header means JSON.
Outbox rows store the canonical change as PostgreSQL JSONB, so replay uses the
current wire format even for older rows.

`IncludeBodies` defaults to false. When enabled, captured finding events can
include `body`, reply events can include `text`, and gate events can include
`steerPrompt`. Each field is capped at 4,096 UTF-16 code units without splitting
a surrogate pair. The default captures null for those fields. This setting
affects new captures. Previously persisted payloads retain their captured text,
including on replay.

```json
{
  "specversion": "1.0",
  "id": "8cd6ac90-6087-4a9f-bf6d-93dacdc9eb0e",
  "source": "/antiphon/review",
  "type": "review.run.status_changed",
  "time": "2026-12-03T12:00:00Z",
  "subject": "31601183-ce97-4398-ae40-eb060bcb6b95",
  "datacontenttype": "application/json",
  "dataschema": "urn:antiphon.review.v1",
  "data": {
    "repo": "octo/widget",
    "pr": 42,
    "url": "https://github.example/octo/widget/pull/42",
    "change": { "status": "Running", "stage": "Intake", "round": 1, "dryRun": false }
  }
}
```

The outbox records these persisted changes:

Each node execution emits `review.node.started` on its first transition to
Running. Internal requeue and reclaim transitions while a fan-out waits for
reviewers are omitted from `review.run.status_changed`. Stage changes still
emit an event.

| Type | Fields in `data.change` |
| --- | --- |
| `review.run.created`, `review.run.status_changed`, `review.run.finished` | Status, stage, round and dry-run flag. Finished covers Closed, Merged and Failed. |
| `review.run.round_started` | Iteration record ID, iteration, round, trigger and head SHA when available. |
| `review.run.dry_run_recorded` | Zero-based index into the run's recorded writes. |
| `review.node.started`, `review.node.completed`, `review.node.failed` | Execution ID, node ID, iteration, kind, status, outcome, provider, model, token counts, cost in USD and duration in milliseconds when available. Agent, decision, completion and prompt nodes include a relative URL for the scoped artifact listing in the artifactsUrl field. The listing reports current availability. When a transition saves decision output, `decisionAnswers` carries the per-question confidence, refusal, provider, model, threshold and escalation history. When the model-call cache was in play (GitHub #118), `cache` carries `status` (`hit`, `miss`, `bypassed`), `key`, `savedUsd` and the one-line `reason` the step kept (GitHub #136), for example `miss: cli.version 2.1.327 → 2.1.330; everything else equal`; it is null otherwise. The field is optional and additive. GitHub #201: when a transition saves the output, a one-shot (`cli`) or `api` reviewer's `activity` carries its `turns`, `toolCalls` and `tools` (calls per tool name), and collate's `reviewerReads` carries each group's `reads`, `outsidePack` (reads of files its pack did not hold) and `filesOutsidePack` from the context ledger; both are null otherwise (optional, additive). |
| `review.needs_human.decided` | The `needed` boolean. A workflow policy decision also includes the node ID, iteration, reasons and policy source. |
| `review.simple_change.matched`, `review.simple_change.rejected` | Node ID, iteration, policy source, matched rule IDs and file/key/value details when available. Rejections include the first failure and any structured rule mismatches. |
| `review.finding.raised`, `review.finding.posted`, `review.finding.status_changed` | Finding ID, key, check ID, severity, status and external comment/thread IDs and URL when available. A posting also includes `postingMode`: `inline`, `proxy_thread`, `summary` or `external_thread` for an imported finding. GitHub #269: each also carries `title` (one line, capped at 500 characters; not gated by `IncludeBodies`), `filePath`, `lineStart`, `lineEnd` and `headSha`: on `raised` and `posted` the head of the round that raised the finding, on `status_changed` the head of the run's latest round with a pinned head. So a notifier can link `<repo>/blob/<headSha>/<filePath>#L<lineStart>` without the run API (`review.run.round_started` may carry `headSha: null`, because intake pins the head after the round starts). |
| `review.finding.dropped_by_verifier` | Execution ID, node ID, iteration, zero-based drop index, group, check, file, line, anchor and verifier probability when available. |
| `review.finding.reply_received` | Stored response ID, finding ID and key, action, actor login and external thread references. An imported reply includes `importedCommentId` and is captured even when classified as Fixed or Dispute. GitHub #190: a reply on Antiphon's own thread also carries its classification: `intent` (`Fixed` (GitHub #382: the reply names a commit of the PR that changes the finding's file), `FixClaimed` (says fixed, nothing backs it yet), `WillFix`, `Requested`, `Accepted`, `Deferred`, `FalsePositive`, `ByDesign`, `WrongDirection`, `StandingInstruction`, `Question`, `Other`), `intentConfidence` (the model's; null for the regexes), `intentSource` (`model`, `regex`, `regex-fallback`), `intentPick` and `intentNote` (GitHub #382: the classifier's own answer and why a rule recorded another), `requestedFrom` (GitHub #383: the account a request asks), `standingInstruction`, and with GitHub #388's settings `intentOption` (the outcome's name in the policy's own list), `intentOptionSet` (that list's hash) and `intentJudgement` (`bar`, `first`, `escalated`, `judge`, `decidedBy`, `reason`; each reading has `outcome`, `intent`, `confidence`, `provider`, `model`). `FixedOrWillFix` is only on rows from before GitHub #382. |
| `review.finding.reacted` | GitHub #335. A reaction was seen or removed on a finding's inline comment: `findingId`, `key`, `checkId`, `externalCommentId`, `externalThreadUrl`, `positive` and `negative` (the counted reactions still there), `added` (`login`, `content`, `meaning`, `reactedAt`) and `removed` (`login`, `content`, `meaning`). |
| `review.learn.signal_recorded` | GitHub #190 (learn loop #189). One durable learn signal: `id`, `kind` (`reply-intent`, or `reply-intent-correction` for a person's correction, with `correctsSignalId`; GitHub #335: `reaction`, with `confidence` the weight it counts toward a proposal), `runId`, `findingId`, `findingEventId`, `findingKey`, `repo`, `prNumber`, `checkId`, `outcome`, `standingInstruction`, `confidence`, `instruction` (only with bodies on), `scope` (`PullRequest`, `Path`, `Repo`, `Team`), `scopePath`, `sourceUrl`, `sourceCommentId`, `actorLogin`, `classifier` (`model`, `regex`, `regex-fallback`, `user`), `chain`, `provider`, `model`, `modelOutcome` (GitHub #382: the classifier's own answer, when a rule recorded another `outcome`), `option`, `optionSet` and `judgement` (GitHub #388: as `intentOption`, `intentOptionSet` and `intentJudgement` above) and `createdAt`. The same row is kept in `ReviewLearnSignals`. |
| `review.finding.thread_resolved`, `review.finding.thread_reopened` | Finding ID and key, thread ID and URL, and `source: "code_host"`. The host thread state is tracked independently of the finding's status. |
| `review.codehost.write_intended` | Idempotency key (also the intent event ID), reserved outcome ID, operation, host, repository identity when known, repo, PR, SHA and operation-specific resource identifiers. |
| `review.codehost.thread_reply_posted`, `review.codehost.thread_resolved` | Repo, PR, latest recorded head SHA when available, result, idempotency key, and finding and response references when available. A confirmed reply includes the parent comment ID and the new comment ID and URL. |
| `review.model.call_captured` | Execution ID, node ID, iteration, attempt, call kind, provider, transport, model, status, exclusion flag and retained artifacts. Each reference includes a run/execution/attempt/part ID, API URL, and SHA-256 of the retained UTF-8 content. |
| `review.codehost.status_set`, `review.codehost.review_posted`, `review.codehost.approved`, `review.codehost.comment_posted`, `review.codehost.reaction_added`, `review.codehost.branch_updated`, `review.codehost.merged` | Repo, PR, target SHA when known, and result. Success carries operation metadata such as an external ID or URL when available. Refusals carry the failure kind and HTTP status when the adapter supplies one. |
| `review.workflow.revision_activated` | Effective revision ID, hash, scope, and author or round when applicable. Scoped editor saves activate their saved revision for intake. A next-round revision emits on installation into the run. |
| `review.checks.catalogue_changed` | Check IDs, contributing layers, and base SHA of the observed effective catalogue. |
| `review.source.pin_moved` | Accepted decision ID, source name, previous and new pin, configured SHA and actor. |
| `review.settings.changed` | Configuration sections observed changing. Includes policy defaults, catalogue and overlay paths, reviewer instructions configuration, owners, workflow editors, runs-list settings and trigger rule or enrollment changes. |
| `review.trigger.decided` | Decision ID and time, host, immutable repository ID, repo, PR, head SHA, event, result, reason, deciding rule and per-field provenance in `details`. Includes `locks`, `conflicts`, `blocked` fields and `overrides`. File-policy decisions carry `decidingFile`, and `filesCutShort` marks a changed-file list truncated at 3,000 files. The `matchedSelectors` array lists matching rule origins, and `budgetReached` marks automatic starts denied by a daily run budget. Each override carries its ID, repository ID and name, optional PR or user login, overridden rule origin and revision, fields, reason, actor and creation time, plus removal actor and time when removed. Trigger events include `Skip`, `Unskip`, `Pause` and `Resume`. Partitioned by repository identity. |
| `review.gate.opened`, `review.gate.assigned`, `review.gate.decided`, `review.gate.superseded` | Gate ID, node ID, iteration, kind, assignee login, decision and deciding login when available. GitHub #227: `reasons`, why the gate waits for a person: `[{ kind, text, checkId?, title?, severity? }]` (`kind` is `check-requires-human`, `check-unverified` or `text`), so a consumer can print a check's title; a gate opened before #227 gives `{ kind: "text", text }` per reason. |
| `review.gate.superseded` | The same gate fields when an outstanding gate was retired without a decision. |

Tracked changes, bulk executor changes, workflow saves, and accepted source pins commit with their outbox rows. When auditing is enabled, every logical host write commits its intent in an independent transaction before dispatch. The synchronous receipt or the reconciler inserts one operation-specific outcome using the reserved outcome ID. Consumers join the two on `data.change.idempotencyKey`.

Every 30 seconds the reconciler looks for intents at least five minutes old with no outcome. GitHub comment, reply, review, approval and commit status lookups use a per-write marker. GitHub status descriptions display the marker and fit the remaining description into the existing 140-character limit. Thread resolution can be confirmed from current host state. Other writes, including branch updates, merges and reactions, may lack uniquely attributable evidence. The reconciler makes a bounded read and emits `result: "ok"` with evidence or `result: "unknown"` with a reason. Reconciliation never resends a mutation. The first receipt wins if the live writer and the reconciler race. The key correlates one attempt, while separate caller retries have their own keys. Acknowledged intents are retained until a receipt exists, and a receipt stays available while its intent is retained.

For example, after a review write is confirmed by reconciliation, the outcome type is `review.codehost.review_posted` and its change includes:

```json
{
  "idempotencyKey": "8cd6ac90-6087-4a9f-bf6d-93dacdc9eb0e",
  "repo": "octo/widget",
  "pr": 42,
  "result": "ok",
  "reconciled": true,
  "details": { "id": "1234", "url": "https://github.example/octo/widget/pull/42#pullrequestreview-1234" }
}
```

Model call events are emitted for retained decision and completion calls, one-shot reviewers and settled delegated reviewers. With PR-text exclusion enabled, the input reference covers the redacted retained input, and the output reference covers metadata only. The event carries no prompt or response text. Artifact URLs use the normal scoped authorization and expire with artifact retention.

Runless polling acknowledgements, reactions and repository configuration use `repo:<immutable repository key>` where known or `repo:<lowercase owner/name>` otherwise. Instance settings and instance workflow edits use `review:instance`, the effective built-in/overlay selection uses `review:default-workflow`, and pin decisions use `review:source:<source name>`. The partition key is also the subject for these events. Config changes outside Antiphon are captured when it subsequently observes an effective change, including the first observation. An identical observation does not emit again across restarts or retention. Configuration values and prompt/template bodies stay out of these events. Runless events without repository names have empty `repo` headers and are excluded when the repository allowlist is set.

For example, accepting a source pin publishes `review.source.pin_moved` with key and subject `review:source:shared-checks` and a change such as

```json
{
  "sourceName": "shared-checks",
  "fromSha": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
  "toSha": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
  "actor": "review-operator"
}
```

The drainer processes committed rows in outbox sequence order. Pending rows persist across Kafka outages. The first eligible row holds the queue during its durable exponential backoff, capped at 64 seconds. At `MaxPublishAttempts` (default 20), the drainer stores a dead-letter timestamp and a sanitized last error code and advances to the next row. Dead-lettered events remain unpublished and are retained until an operator retries them. Successful sends and filtered rows are acknowledged. A successful send followed by an interrupted database acknowledgement can redeliver the same ID. Consumers should deduplicate by `id`.

Acknowledged rows are pruned in batches after `RetentionDays` (default 30), measured from acknowledgement. Replay and pruning share the drainer's database lock. The `Antiphon.Review.Outbox` meter exposes `review.outbox.pending`, `review.outbox.dead_letters`, `review.outbox.oldest_unpublished_age` (seconds for the oldest pending event, zero for an empty queue), and `review.outbox.publish_failures`.

An instance-wide review operator can list dead letters at
`GET /api/review-events/dead-letters?after=0&limit=50`, using the last row's sequence as the next cursor.
`POST /api/review-events/dead-letters/{id}/retry` returns the event to pending with its original ID and sequence and a fresh attempt budget. The publisher applies current routing and filters. A retry after subsequent events have shipped can arrive later in Kafka than those events.

An instance-wide review operator can call
`POST /api/review-runs/{id}/events/replay` to return acknowledged events for
that run to the pending queue. A 202 response reports the number requeued.
The drainer sends them in their original sequence with their original event
IDs and timestamps. Current filters and topic routing apply, and existing
pending events participate in the same drain. A consumer intentionally
rebuilding state should account for its existing deduplication history.

Existing accepted findings with a host thread or comment ID carry their recorded resolution into the new column. Other findings establish their host thread state on the next observation. Reopening clears the persisted resolution and emits once per observed transition. It also reopens a finding whose Accepted status came from host resolution. Verified fixes and manually dismissed findings keep their disposition.
