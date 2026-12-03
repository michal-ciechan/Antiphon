# Review event stream v1

Set `Review:Events:Kafka:Enabled` to `true` with `BootstrapServers` and `Topic` to capture and deliver review events. Capture and delivery default to off. The producer supports `ClientId`, `SecurityProtocol`, `SaslMechanism`, `SaslUsernameConfigKey`, `SaslSecretConfigKey` and `SslCaLocation`. Allowlist exact event types with `EventTypes` and case-insensitive owner/repository names with `Repos`. Empty lists admit all events. Filters apply when the publisher drains the outbox.

The JSON value uses CloudEvents 1.0. The Kafka key is the run UUID. Headers are UTF-8 strings named `ce_type`, `ce_id`, `schema_version` (currently `1`), `repo` and `pr`. The PR header is empty for local runs. The schema identifier is `urn:antiphon.review.v1`.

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

The first cut records these persisted changes:

| Type | Fields in `data.change` |
| --- | --- |
| `review.run.created`, `review.run.status_changed`, `review.run.finished` | Status, stage, round and dry-run flag. Finished covers Closed, Merged and Failed. |
| `review.run.round_started` | Iteration record ID, iteration, round, trigger and head SHA when available. |
| `review.run.dry_run_recorded` | Zero-based index into the run's recorded writes. |
| `review.node.started`, `review.node.completed`, `review.node.failed` | Execution ID, node ID, iteration, kind, status, outcome, provider, model, token counts, cost in USD and duration in milliseconds when available. |
| `review.needs_human.decided` | The persisted `needed` boolean. |
| `review.finding.raised`, `review.finding.posted`, `review.finding.status_changed` | Finding ID, key, check ID, severity, status and external comment/thread IDs and URL when available. |
| `review.gate.opened`, `review.gate.assigned`, `review.gate.decided` | Gate ID, node ID, iteration, kind, assignee login, decision and deciding login when available. |

Events are captured in the same PostgreSQL transaction as tracked changes and the executor's queued-to-running claim. Capture describes the final state written by each save. The drainer processes committed rows in outbox sequence order and retains them after acknowledgement or filtering. It resolves repository, PR and URL from the run at dispatch time. Missing subject metadata is null in the JSON and empty in headers. Kafka failures keep the head row pending and retry with exponential backoff. A successful send followed by an interrupted database acknowledgement can redeliver the same ID. Consumers should deduplicate by `id`.

Further coverage includes other bulk-update paths, decision reasons and escalation metadata, simple-change rules, verifier drops, finding replies and thread resolution, gate supersession, individual code-host writes and config events. MessagePack, per-family topics, optional capped bodies, replay, retention, dead-letter handling and backlog/lag metrics are follow-ups.
