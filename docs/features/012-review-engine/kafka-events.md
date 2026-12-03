# Review event stream v1

Set `Review:Events:Kafka:Enabled` to `true` with `BootstrapServers` and `Topic` to capture and deliver review events. Capture and delivery default to off. The producer supports `ClientId`, `SecurityProtocol`, `SaslMechanism`, `SaslUsernameConfigKey`, `SaslSecretConfigKey` and `SslCaLocation`. Allowlist exact event types with `EventTypes` and case-insensitive owner/repository names with `Repos`. Empty lists admit all events. Filters apply when the publisher drains the outbox.

The JSON value uses CloudEvents 1.0. The Kafka key and CloudEvents subject are the run UUID for run events. Runless events use the scope keys below. Headers are UTF-8 strings named `ce_type`, `ce_id`, `schema_version` (currently `1`), `repo` and `pr`. The PR header is empty when the event has no PR. The schema identifier is `urn:antiphon.review.v1`.

`Topic` is the default destination. Set `FamilyTopics` entries such as
`Review:Events:Kafka:FamilyTopics:finding` to route a family to a dedicated topic.
Family names are case-insensitive and come from the second segment of the event
type. Keep all families on the default topic if consumers require Kafka
partition ordering across event types for a run. With dedicated topics Kafka
partition ordering applies within each topic.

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

| Type | Fields in `data.change` |
| --- | --- |
| `review.run.created`, `review.run.status_changed`, `review.run.finished` | Status, stage, round and dry-run flag. Finished covers Closed, Merged and Failed. |
| `review.run.round_started` | Iteration record ID, iteration, round, trigger and head SHA when available. |
| `review.run.dry_run_recorded` | Zero-based index into the run's recorded writes. |
| `review.node.started`, `review.node.completed`, `review.node.failed` | Execution ID, node ID, iteration, kind, status, outcome, provider, model, token counts, cost in USD and duration in milliseconds when available. Agent, decision, completion and prompt nodes include a relative URL for the scoped artifact listing in the artifactsUrl field. The listing reports current availability. When a transition saves decision output, `decisionAnswers` carries the per-question confidence, refusal, provider, model, threshold and escalation history. |
| `review.needs_human.decided` | The `needed` boolean. A workflow policy decision also includes the node ID, iteration, reasons and policy source. |
| `review.simple_change.matched`, `review.simple_change.rejected` | Node ID, iteration, policy source, matched rule IDs and file/key/value details when available. Rejections include the first failure and any structured rule mismatches. |
| `review.finding.raised`, `review.finding.posted`, `review.finding.status_changed` | Finding ID, key, check ID, severity, status and external comment/thread IDs and URL when available. A posting also includes `postingMode`: `inline`, `proxy_thread`, `summary` or `external_thread` for an imported finding. |
| `review.finding.dropped_by_verifier` | Execution ID, node ID, iteration, zero-based drop index, group, check, file, line, anchor and verifier probability when available. |
| `review.finding.reply_received` | Stored response ID, finding ID and key, action, actor login and external thread references. An imported reply includes `importedCommentId` and is captured even when classified as Fixed or Dispute. |
| `review.finding.thread_resolved` | Finding ID and key, thread ID and URL. A resolution by the response synchronizer includes the response ID. A resolution recorded during thread import uses `source: "code_host"`, including for a blocker that stays open. |
| `review.codehost.thread_reply_posted`, `review.codehost.thread_resolved` | Repo, PR, latest recorded head SHA when available, finding and response IDs, thread references and `result` (`ok` or `refused`). Refusals include the failure kind and HTTP status when available. |
| `review.codehost.status_set`, `review.codehost.review_posted`, `review.codehost.approved`, `review.codehost.comment_posted`, `review.codehost.reaction_added`, `review.codehost.branch_updated`, `review.codehost.merged` | Repo, PR, target SHA when known, and result. Success carries operation metadata such as an external ID or URL when available. Refusals carry the failure kind and HTTP status when the adapter supplies one. |
| `review.workflow.revision_activated` | Effective revision ID, hash, scope, and author or round when applicable. Scoped editor saves activate their saved revision for intake. A next-round revision emits on installation into the run. |
| `review.checks.catalogue_changed` | Check IDs, contributing layers, and base SHA of the observed effective catalogue. |
| `review.source.pin_moved` | Accepted decision ID, source name, previous and new pin, configured SHA and actor. |
| `review.settings.changed` | Configuration sections observed changing. Includes policy defaults, catalogue and overlay paths, reviewer instructions configuration, owners, workflow editors and runs-list settings. |
| `review.gate.opened`, `review.gate.assigned`, `review.gate.decided` | Gate ID, node ID, iteration, kind, assignee login, decision and deciding login when available. |
| `review.gate.superseded` | The same gate fields when an outstanding gate was retired without a decision. |

Tracked changes, bulk executor changes, workflow saves, and accepted source pins commit with their outbox rows. Thread reply and resolution outcomes commit with the response sync state. Other remote write outcomes commit as dedicated audit records once the host call returns, even when the caller rolls back after a refusal. Antiphon cannot atomically commit a remote mutation and a PostgreSQL record. A process or database failure after the remote call can prevent recording its result. Each audit event describes a logical adapter call, including its final result after any adapter-side retry.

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

Host resolution capture covers findings whose state changes and blockers for which a resolution note is recorded. Repeated resolution after a host reopens a thread and resolutions of already-closed findings require persistent host thread state. MessagePack and model prompt capture remain follow-ups.
