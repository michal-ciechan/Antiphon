# The `antiphon.asks` topic (for Slack and Teams apps built by other teams)

GitHub #183 phase 4. Antiphon's asks are its requests for a person's input: a review gate to decide, a finding for the PR
author, an agent's question. The `antiphon.asks` Kafka topic carries every change to every ask, in full, so a team can build its
own Slack or Teams app (or a dashboard) without the chat contract (`channels.inbound` and `channels.outbound`). For the asks
themselves, see [docs/features/015-actionable-asks/design.md](../features/015-actionable-asks/design.md).

## Turning it on

The topic rides the review event publisher (the same outbox, broker and producer), so review Kafka events must be on.

| Setting | Default | Meaning |
|---|---|---|
| `Review:Events:Kafka:Enabled` | false | The review event publisher. The ask events are written to the outbox only while it is on. |
| `Asks:Topic:Enabled` | false | Also produce every `ask.*` event to the asks topic. |
| `Asks:Topic:Name` | `antiphon.asks` | The topic. |

The review topic's filters (`Review:Events:Kafka:EventTypes`, `Repos`) do not apply to the asks topic. The review topic keeps
carrying the `ask.*` events as before.

## Messages

- **Key:** `ask:<ask id>`. One ask's events stay in order on one partition.
- **Headers:**
  - `content-type: application/json`;
  - `ce_type`, the event type;
  - `ce_id`, the event id, unique per event (de-duplicate on it, since delivery is at least once);
  - `schema_version: 1`.
- **Value:** a CloudEvent (JSON, schema `urn:antiphon.asks.v1`, source `/antiphon/asks`).

| Event | When |
|---|---|
| `ask.opened` | A new ask. |
| `ask.updated` | A new version: a prompt or an agent's reply in the thread, a reminder, widened recipients, a deferral. |
| `ask.answered` | Someone answered it (`answeredBy`, `answer` is the action id, `answerText` the reason). |
| `ask.closed` | It expired, or it was cancelled (the subject was settled elsewhere or superseded). |

```json
{
  "specversion": "1.0",
  "id": "2b7c...",
  "source": "/antiphon/asks",
  "type": "ask.opened",
  "time": "2026-12-08T15:00:00Z",
  "subject": "ask:4f0e...",
  "datacontenttype": "application/json",
  "dataschema": "urn:antiphon.asks.v1",
  "data": {
    "ask": {
      "id": "4f0e...", "version": 1, "kind": "review-finding",
      "subject": { "kind": "review-finding", "id": "9a1b...", "link": "the finding's page in Antiphon" },
      "title": "acme/widgets#7 F1 (major): The lock is released before the flush completes",
      "body": "markdown with the context needed to decide",
      "actions": [
        { "id": "fixed", "label": "Fixed", "command": "/fixed", "style": "primary", "needsReason": false, "confirm": false,
          "answers": true, "uiOnly": false, "description": "Mark the finding fixed; the next round verifies it." }
      ],
      "allowsPrompt": true,
      "recipients": [ { "login": "fiona", "reason": "author of the pull request" } ],
      "state": "Open", "answeredBy": null, "answeredAt": null, "answer": null, "answerText": null,
      "expiresAt": "2026-12-09T15:00:00Z", "deferredUntil": null, "closedReason": null,
      "thread": [ { "seq": 1, "at": "...", "author": "antiphon", "channel": "antiphon", "kind": "note", "text": "Opened; asked fiona (author of the pull request)." } ]
    },
    "added": [ { "seq": 1, "...": "the thread lines this change added" } ]
  }
}
```

- `ask.thread` is the whole thread as the ask stood after the change. Each line's text is capped at 4096 characters.
- `added` holds only the lines this change added: actions, refusals, prompts, agent replies and notes.
- Kinds: `review-gate`, `review-finding`, `card-question` and `agent-question`. New kinds and fields may appear (additive), so
  ignore what you do not know.

## Acting on an ask from your app

The topic is read-only. To act as a person, use the asks API with that person's identity:

- `POST /api/asks/{id}/act` takes `{ "actionId": "fixed" }`, or `{ "text": "/dispute it is by design" }`, or free text for a
  prompt.
- `GET /api/asks/{id}` returns the ask with its thread.

Alternatively, run a gateway behind the chat contract ([build-your-own-gateway.md](build-your-own-gateway.md)). Antiphon then
applies actions from linked accounts, edits messages in place and takes delivery receipts.

An action is applied only for a recipient, with the same checks as the API. An ask is answered once, and a second answer gets
"already answered by X at T".
