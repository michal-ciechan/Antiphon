# CARD-2227 · Review events are already published to Kafka

**Already met on master.** Every acceptance point in CARD-2227 (GitHub #106) is present at `06d0378ad0e666143dc58b9ee6f07f88174c3f8b`. The card can close Done. No code gap remains, and the work does not touch `RunnerTerminalSession.cs`, `AgentSessionService.cs`, `AgentTaskDispatcher*.cs`, `PhoneHome*`, `HostStats*`, `ReviewLayer*`, or `CliProfile*`.

Evidence is the card body, the public issue page, and the source and tests on that master commit. No build, test, or live Kafka publish was run.

## Board and issue

`scripts/antiphon card get CARD-2227 --board Antiphon` returned card `44f73b77-4ee2-43a7-8d2a-6590e4fe9c47`, column InProgress, importance High, urgency Normal, rank 7, revision count 1, token `caba334d-7c95-4443-9ce2-dd69f456eb3c`, external `#106`. The description is the #106 body: one stable event type per state change, a CloudEvents envelope, a transactional outbox, `Review:Events:Kafka` (default off, Confluent.Kafka), a replay endpoint, and a versioned schema document.

The public issue https://github.com/michal-ciechan/Antiphon/issues/106 is still open. Its body matches the card. The timeline shows the implementing commits and the label `status:review`. It was not closed when this page was read on 2026-12-10.

The implementing commits are ancestors of `06d0378ad0e666143dc58b9ee6f07f88174c3f8b`:

| Commit | What it landed |
|---|---|
| `1a31efe38bf53496d6bdbd64e546c9728c2f7e4a` | Kafka outbox and publisher |
| `32df8c92b689bf388bdb9b1535f1b19438f6b9ff` | Publisher layering |
| `2f0860029581322a5cbe1cbb2a85445622527fc0` | Wider event coverage |
| `dcdff47bdefdc72118240e375409ce48e15e540b` | Replay and topic routing |
| `672fa011cf63094f7ce45d029992fae294c73454` | Bulk transitions and thread events |
| `c6097fe9cf652a467e19be4fc19955ec588aa638` | Code-host audit and config events |
| `a7a48b76de86d8b37f89dfeb27fde683da5ec8f1` | Host-write reconciliation |
| `7cd36cf4a6835a571086759dcde6e6e6331d1d1c` | Suppress fan-out polling requeue noise |
| `3de76aa911433de28d4b58c78adbcb5fef895f92` | Finished events on terminal inserts |

Later commits add fields (eval labels, cache reasons, reply intent, learn signals, reviewer activity). They do not remove the #106 types.

## Acceptance

| Point | Verdict | Evidence at `06d0378ad0` |
|---|---|---|
| Run events, including the nine statuses | met | Status enum `server/Domain/Enums/ReviewEngineEnums.cs:13-24`. Capture emits `review.run.created`, `review.run.status_changed`, `review.run.finished`, `review.run.dry_run_recorded` in `server/Infrastructure/Data/ReviewOutboxCapture.cs:51-76`. `review.run.round_started` is `ReviewOutboxCapture.cs:88-90`. |
| Node started, completed, failed, with usage and #104 escalation | met | Type selection and payload `ReviewOutboxCapture.cs:227-254`. Escalation history is stored as `decisionAnswers` (`server/Application/Review/Decisions/DecisionChain.cs:96-105`, `server/Application/Review/NodeDecisionFields.cs:30-63`) and copied onto the event when the transition saves output (`ReviewOutboxCapture.cs:242`). |
| Simple-change match/reject and needs-human | met | `server/Application/Review/ReviewWorkflowExecutor.cs:480-493` (rule, path, key, value, reasons). Run-level needs-human is `ReviewOutboxCapture.cs:66-69`. |
| Findings: raised, posted, dropped, status, reply, thread | met | `ReviewOutboxCapture.cs:99-146`. Posting modes `inline`, `proxy_thread`, `summary` are assigned in `server/Application/Review/Execution/ReviewReviewSteps.cs:1392-1399` and asserted in `tests/Antiphon.Tests/Review/ReviewOutboxNodeEffectsTests.cs:210-228`. Dropped findings are `ReviewWorkflowExecutor.cs:495-502`. Status enum includes Fixed, Disputed, Dismissed (`ReviewEngineEnums.cs:83-93`). A host thread reopening emits `review.finding.thread_reopened` and sets the finding back to Open (`ReviewOutboxNodeEffectsTests.cs:200-208`). |
| Gates: opened, assigned, decided, superseded | met | `ReviewOutboxCapture.cs:160-174`. Decisions are Approve, AnotherRound, Close, with `DecidedBy` (`ReviewEngineEnums.cs:185-190`, `ReviewOutboxCapture.cs:161-172`). |
| Code-host writes and result | met | Operations `status_set`, `review_posted`, `approved`, `comment_posted`, `thread_reply_posted`, `thread_resolved`, `branch_updated`, `merged` in `server/Application/Review/ReviewAuditedCodeHost.cs:70-103`. Outcome type is `review.codehost.` plus the operation (`server/Application/Interfaces/ICodeHost.cs:208-213`). Payload includes repo, PR, SHA, `result` `ok` or `refused`, and `httpStatus` on a definitive refusal (`ReviewAuditedCodeHost.cs:136-148`). |
| Config events | met | Workflow revision `ReviewOutboxCapture.cs:70-81`. Catalogue `server/Application/Review/Checks/ReviewCheckCatalogue.cs:92-98`. Pin move `ReviewOutboxCapture.cs:83-86`. Fingerprinted observation `server/Application/Review/ReviewConfigEvents.cs:15-23`. |
| CloudEvents JSON envelope | met | `server/Infrastructure/Review/ReviewKafkaEventPublisher.cs:118-141`: `specversion` 1.0, `id`, `source` `/antiphon/review`, `type`, `time`, `subject`, `datacontenttype`, `dataschema` `urn:antiphon.review.v1`, `data`. Example in `docs/features/012-review-engine/kafka-events.md:29-46`. |
| MessagePack per topic, JSON default | met | `Format` defaults to `json` (`server/Application/Settings/ReviewKafkaEventSettings.cs:11-20`). Per-topic override is `TopicFormats`. Codec `src/Antiphon.Review.Events.MessagePack/ReviewEventMessagePack.cs:6-13`, registered when enabled (`server/Composition/AntiphonComposition.cs:94-96`). |
| Key is the run id | met | Run events leave `PartitionKey` null and the producer key and subject are the run id (`ReviewKafkaEventPublisher.cs:120-137`, `ReviewOutboxCapture.cs:329-342`). |
| Headers `ce_type`, `ce_id`, `schema_version`, `repo`, `pr` | met | `ReviewKafkaEventPublisher.cs:121-129`. `schema_version` is `1`. |
| IncludeBodies, capped; ids and links always present | met | Default false (`ReviewKafkaEventSettings.cs:31`). Finding `body`, reply `text`, and gate `steerPrompt` are included only then, each cut at 4,096 UTF-16 code units (`ReviewOutboxCapture.cs:105,142,165,277-283`). Ids and external thread or comment links are on the same objects unconditionally. |
| Transactional outbox, at-least-once, dedupe by id | met | The save interceptor enqueues into the same `DbContext` before `SaveChanges` (`ReviewOutboxCapture.cs:13-22,338-342`) and is attached only while events are enabled (`AntiphonComposition.cs:114-115`). The hosted drainer is `AntiphonComposition.cs:1742`. A failed publish leaves `PublishedAt` null (`server/Infrastructure/Data/ReviewOutboxDispatcher.cs:129-151`). The wire `id` is the outbox row id (`ReviewKafkaEventPublisher.cs:125-133`). The schema doc tells consumers to dedupe by `id` (`kafka-events.md:112`). |
| Retry, dead letter, lag and backlog | met | Backoff `1 << min(attempts, 6)` seconds, dead letter at `MaxPublishAttempts` (default 20) in `ReviewOutboxDispatcher.cs:136-147` and `ReviewKafkaEventSettings.cs:33`. Gauges `review.outbox.pending`, `review.outbox.dead_letters`, `review.outbox.oldest_unpublished_age` and counter `review.outbox.publish_failures` (`ReviewKafkaEventPublisher.cs:31-37`), scraped via `server/Composition/ObservabilityComposition.cs:61`. |
| `Review:Events:Kafka` settings, filters, default off, Confluent.Kafka | met | Section, bootstrap, SASL/TLS, topic, `FamilyTopics`, format, client id, `EventTypes`, `Repos`, `IncludeBodies` in `ReviewKafkaEventSettings.cs:6-41`. `Enabled` is a default-false bool and `server/appsettings.json` has no `Review:Events` section. The publisher returns immediately when disabled (`ReviewKafkaEventPublisher.cs:27-29`). The same `Confluent.Kafka` package is what #100 uses (`ReviewKafkaTriggerConsumer.cs:3,12-13`). |
| Replay endpoint | met | `POST /api/review-runs/{id}/events/replay` returns 202 `{ requeued }` (`server/Api/Endpoints/ReviewRunEndpoints.cs:282-290`). Requeue clears `PublishedAt` and keeps the id (`ReviewOutboxDispatcher.cs:90-103`). Documented in `docs/features/012-review-engine/api.md` and `docs/antiphon-api.md`. |
| Versioned schema with examples | met | `docs/features/012-review-engine/kafka-events.md` is "Review event stream v1", `dataschema` `urn:antiphon.review.v1`, with JSON examples at lines 29-46 and 86-95. |

## Shipped rules that narrow the issue wording

These are in the schema document and tests. They do not leave an acceptance point open.

- A fan-out's internal Running-to-Queued poll does not emit `review.run.status_changed`. A stage change in that same save still does (`ReviewOutboxCapture.cs:53-62`, `ReviewOutboxNodeEffectsTests.cs:257-280`, `7cd36cf4a6835a571086759dcde6e6e6331d1d1c`).
- A definitive code-host refusal (not `Unavailable`, HTTP status below 500) is `result: refused` with `httpStatus`. A 5xx or unavailable write waits for reconciliation, which records `ok` or `unknown` and does not resend the mutation (`ReviewAuditedCodeHost.cs:134-140`, `kafka-events.md:80-82`).
- Runless config, pin, and instance events use a scope key (`repo:…`, `review:instance`, `review:source:…`) instead of a run id (`ReviewOutboxCapture.cs:78-86`). Run events stay keyed by run id. Optional `FamilyTopics` can place families on separate topics (`ReviewKafkaEventSettings.cs:35-40`); the schema doc says to keep one topic when cross-type order matters (`kafka-events.md:6-12`).
- Model-call prompt and response text is not an `IncludeBodies` field. `review.model.call_captured` carries artifact links and hashes only (`kafka-events.md:97`). Gate steer text is the prompt field the issue's cap covers.

Events added after #106 (`review.learn.signal_recorded`, `review.model.call_captured`, `review.settings.changed`, `review.trigger.decided`, `review.codehost.write_intended`, `review.codehost.reaction_added`, `review.node.transcript_partial`, and `ask.*`) are extra. They do not replace the types above.

## Remaining uncertainties

The GitHub issue is still open under `status:review`, and the board card is still InProgress. That is tracker state, not a missing implementation. This pass did not execute the outbox tests or publish to a broker. The cited tests are the committed witnesses for posting mode, thread reopen, and the polling suppression.

## Not done, noted

None. Closing CARD-2227 Done, and closing GitHub #106, is a tracker update.
