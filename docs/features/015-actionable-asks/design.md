# Asks: actionable updates out of Antiphon (design draft)

Status: phase 1 built (GitHub #183), on the provisional decisions below. Open questions at the end are to be settled by
grilling this feature's card (CARD-2339) with grill-with-ui (#182); that session is also #182's end-to-end check.

## Goal

When Antiphon needs a person (a human gate, a question, an approval, a finding the PR author should look
at), it sends that person an update they can act on wherever they are: the Antiphon inbox today, and
later Slack, Teams or any other channel through the Kafka messaging bus. The person can:

- take a predefined action (`/accept`, `/explain`, `/reject <reason>`, ...), or
- send a free-text prompt that an agent looks into, with the answer coming back in the same place.

Antiphon applies the action only when it comes from a trusted, verified identity with permission for
that subject, then sends back the result and any further information.

## Terms

- **Ask**: one request for a person's input or decision, about one subject. _Avoid_: notification
  (an ask expects a response), alert.
- **Subject**: what the ask is about: a review gate, a review finding, a card question (#182), an agent
  task input (`AskUserQuestion`), a schedule or delegate approval, a runner alarm.
- **Action**: a predefined response the ask offers, with an id, a label and a command form
  (`/accept`). _Avoid_: button (a button is one way to render an action).
- **Prompt**: free text a person sends about an ask; an agent works on it and replies in the thread.
- **Recipient**: a person (or group) the ask is sent to.
- **Trusted identity**: a channel account (Slack user, Teams user, Telegram user, Antiphon session)
  linked to an Antiphon user through a verified link.

## What exists

- **Messaging bus** (`docs/messaging/`, `src/Antiphon.Messaging*`): gateways own provider tokens and
  talk to Antiphon over Kafka: `channels.inbound` (`ChannelMessage`), `channels.outbound`
  (`ChannelReply`). Telegram and Slack adapters exist. The v1 contract is text only: no actions, no
  callbacks, no verified sender identity beyond the provider's own ids.
- **Attention** (`AttentionService.*`): alarms, seats, task inputs and channel outbound routing for
  operator attention.
- **Review engine**: human gates (`human-review`, approval, merge), PR comment commands
  (`/antiphon review|recheck|skip|pause|resume`), the review event outbox to Kafka (#106), code host
  login mapping (#97).
- **Cards**: discussion threads; #182 adds questionnaires with per-person answers.

## Design

### 1. The ask record

One `Ask` per subject and request, stored in Antiphon (database), versioned:

| Field | Meaning |
|---|---|
| `id`, `version` | stable id; the version bumps on every update so channels can edit in place |
| `subject` | kind + id + link (review run/gate/finding, card/question, task, schedule) |
| `title`, `body` | short title; markdown body with the context needed to decide |
| `actions[]` | `{ id, label, command, style, needsReason, confirm }` from the kind's catalogue |
| `allowsPrompt` | whether free text goes to an agent |
| `recipients[]` | resolved people (see 4) with why each was chosen |
| `state` | open, answered, expired, cancelled; `answeredBy`, `answer` |
| `expiresAt`, `escalation` | what happens when nobody responds (remind, widen recipients, default) |
| `thread[]` | prompts, agent replies, action results, with author and channel |

Producers (review gates, findings, card questions, task inputs, approvals) create asks through one port
(`IAskService`), never by talking to channels.

### 2. Actions catalogue

Each ask kind declares its actions. First cut:

| Kind | Actions |
|---|---|
| Review human gate | `/accept` (approve and continue), `/reject <reason>`, `/explain`, `/defer <time>` |
| Review finding to the PR author | `/fixed`, `/wontfix <reason>`, `/dispute <reason>`, `/explain` |
| Card question (#182) | one action per option (`/a`, `/b`, ...), `/explain`, `/defer` |
| Agent task input | the agent's options, free text |
| Delegate / schedule spend approval (#98) | `/accept`, `/reject`, `/explain` |

`/explain` and free-text prompts go to an agent with the subject's context (the review run's helper,
the card's agent session) and the reply comes back in the ask's thread. `/help` lists an ask's actions.

Commands are parsed by Antiphon, not by gateways, so every channel gets the same behaviour. A channel
that supports buttons renders actions as buttons; one that does not shows the command forms.

### 3. Delivery

- **Outbox**: an ask change emits `ask.opened`, `ask.updated`, `ask.answered` or `ask.closed` through the
  existing outbox.
- **Router**: picks channels per recipient from their preferences: the Antiphon inbox is always on, plus
  Telegram, Slack, Teams or email. It handles quiet hours, digests for low-urgency kinds, and
  de-duplication across channels: answering in one place updates the others.
- **Chat channels**: each ask becomes a `ChannelReply` on `channels.outbound` that carries the ask id,
  version and actions. Responses arrive as `ChannelMessage` on `channels.inbound`, either as a command
  in text or as a structured action callback.
- **Integrators**: a dedicated `antiphon.asks` topic carries the ask events in full. This is the
  integration point for Slack or Teams apps built by other teams, which do not need the chat contract.
- **Contract change (additive, v1.1)**:
  - `ChannelReply` gains optional `ask { id, version }` and `actions[]`.
  - `ChannelMessage` gains optional `action { askId, version, actionId, reason? }` and a `sender`
    block with the provider's verified user id.
  - Readers ignore unknown fields (the contract already tolerates new enum values).
  - Gateways that don't render actions fall back to text.

### 4. Recipients

Resolved per kind, each with a reason:

- **Review gate:** the people the gate names (code owners, layer team), else the run's requester.
- **Review finding:** the PR author, mapped from the code host login to an Antiphon user (#97). Opt in
  per repo and per user, because sending findings to authors is new behaviour.
- **Card question:** the people named on the questionnaire (#182).
- **Task input:** the task's owner.

A recipient without a linked channel identity gets the ask in the Antiphon inbox only.

### 5. Trust and identity

- **Linking:** a person links a channel account to their Antiphon user once, with a one-time code
  shown in the Antiphon UI and sent from the channel. For a workspace app, SSO or OIDC claims can
  link it instead. Links are stored and revocable.
- **Trusted gateways:** only trusted gateways can produce to the inbound topics (Kafka ACLs per
  gateway principal). Each inbound message carries the gateway id. With the v1.1 contract, gateways
  can also sign messages.
- **Authorisation:** an action is applied only when all of these hold:
  - the sender's linked Antiphon user has permission for that subject (the same checks as the API:
    e.g. only an admin or a named approver can open a gate; the PR author can mark their finding);
  - the ask is still open;
  - the action's version is current, or the action is still valid on the newer version.
- **Replay and idempotency:** an ask is answered once. A second response gets "already answered by
  X at T". Every inbound message is de-duplicated by provider message id.
- **Audit:** every action, prompt, refusal and identity link is recorded on the subject and in the
  ask's thread.
- **Unlinked or unauthorised senders** get a reply saying how to link or who can act. Nothing is
  applied.

### 6. Round trip

After an action, Antiphon:

1. applies it to the subject (opens the gate, records the finding status, answers the question);
2. updates the ask everywhere it was sent, editing the message in place where the channel can;
3. replies with the result and any follow-up, e.g. "Gate opened by X; the run continues" or
   "Explanation: ...".

A prompt's answer is posted to the thread on every channel the ask was sent to.

## Phasing

1. **Antiphon only:** the ask model, inbox UI, actions and prompts; producers for review gates and
   card questions.
2. **Chat:** contract v1.1 (actions, callbacks, sender), Telegram commands, Slack interactive
   messages, identity linking, the trusted-gateway checks.
3. **Authors:** findings sent to PR authors (opt-in), with author actions.
4. **Integrators:** the `antiphon.asks` topic and its docs, a Teams gateway, digests and escalation.

## Provisional decisions (pending the grill)

The grill on this feature's card (CARD-2339, #182) has not been answered yet. Phase 1 was built on its round-1
recommendations, recorded here so they can be revisited once the grill settles them:

- **Phase 2 chat kinds:** review human gates and agent task inputs go to chat; card questions stay in the Antiphon
  inbox, with a link to the grill page.
- **Risky actions:** everything the API allows the linked user is allowed from chat, except merge gates, spend
  approvals above a configured amount, and actions an admin marks UI-only. Those reply with a link to confirm in
  Antiphon. Phase 1 marks them already: a merge gate's `accept` has `confirm: true` and `uiOnly: true`.
- **Identity linking:** a one-time code shown in Antiphon, sent as `/link <code>` from the chat account. Links are
  stored, listed and revocable.

## Phase 1: what is built

The Antiphon inbox, the ask model, actions and prompts, and the producers for review gates and card questions. No chat
channel yet.

- **The ask record** (`Asks`, `AskRecipients`, `AskThreadEntries`; migration `AddAsks`). It has the fields of section 1,
  plus `dedupeKey` (one ask per producer request), `dataJson` (what the kind's handler needs, such as the gate or the
  grill session) and `deferredUntil`. `version` is a concurrency token: every change bumps it, and of two racing
  answers one loses. Producers open and close asks through one port, `IAskService` (`OpenAsync`, `CloseAsync`), and
  never talk to channels.
- **Actions catalogue and parser** (`AskActions`). The same parser serves every channel.
  - Review gate: `/accept`, `/reject <reason>`, `/explain`, `/defer <time>`, `/help`.
  - Card question round: one action per option. A single question uses `/a`, `/b`; several use
    `/answer <q> <option>`; a question with no options takes a text answer with `/answer <q> <text>`.
  - Agent question: `/<option id>`, or `/answer <text>` when there are no options.
  - Free text is a prompt. `/defer` takes `30m`, `2h`, `1d` or `1w`, up to 30 days.
- **Applying an action:**
  - Only a recipient may act. Anyone else gets 403 `ask_not_recipient`, which names who can act.
  - The answer goes through the subject's own service with the API's checks, as the viewer. A gate's `/accept` is
    `ReviewService.DecideAsync(Approve)`, so the run continues; `/reject` is `Close` with the reason. A BYOA key also
    needs `reviews.approve`. A card question's option is `CardGrillService.AnswerAsync`, the person's own grill
    answer.
  - An ask is answered once. A second answer gets 409 "Already answered by X at T". A card-question ask is answered
    once all the questions of its round have the person's answer, and each question takes one answer through the ask.
  - Every refusal is recorded in the thread, and nothing else changes.
- **Prompts:** `/explain` and free text are handed at once to the subject's agent (`IAskAgent`, `AskSubjectAgent`).
  - A review gate's helper is the `Asks:ExplainChain` completion chain (default `completions-cheap`), given the gate's
    context and the thread so far. Its reply lands in the thread.
  - A card question's prompt goes to the card's agent session through the session queue. While no agent is attached,
    the prompt waits and the sweep retries it.
  - An agent's question goes to the asking session.
  - Agents answer with `POST /api/asks/{id}/reply` (`scripts/antiphon asks reply`).
- **Producers:**
  - The sweep (`AskSweepHostedService`, every `Asks:SweepSeconds`) opens an ask for each open review gate on a real
    (not dry) run. The recipients are the gate's assignee, else its code owners and owner-team members (from
    `Review:Viewers`), else the person who started the run; the PR author is never asked.
  - The sweep closes a gate's ask when the gate is decided on its own page (answered by the decider) or superseded
    (cancelled).
  - Each new round of grill questions opens one ask per named person (`CardGrillService`).
  - `POST /api/asks` lets an agent ask people a question (the cheap version of agent task inputs).
- **Events:** an ask's changes go through the review outbox as `ask.opened`, `ask.updated`, `ask.answered` and
  `ask.closed`.
  - The partition key is `ask:<id>` and the run id is empty.
  - The data is the full ask: actions, recipients and the thread lines that change added. Phase 2's router and an
    integrator need nothing else.
  - Like every outbox event, they are written only when review Kafka events are on.
  - An answer or expiry also raises the #185 `AskAnswered` and `AskExpired` triggers, now live. Their fields are
    `ask.id`, `ask.kind`, `ask.question`, `ask.subject`, `ask.link`, `ask.answer` and `ask.answeredBy`.
- **Expiry and escalation** (`Asks:Kinds:<kind>`):
  - By default an ask expires after `ExpiresAfterMinutes`: a day, or three days for card questions.
  - At expiry the escalation runs once: `remind` (the default) adds a reminder and one more window; `widen` adds
    `WidenTo`; `default:<action>` applies that action, for agent questions only. After that window the ask
    expires.
  - A `/defer` brings the ask back with a reminder.
- **Inbox:**
  - Client page `/inbox`: open and history tabs, action buttons (a reason box for the actions that need one, a confirm
    for merge), a command box and the thread. The #182 notifications are listed below.
  - API: `GET /api/asks`, `GET /api/asks/{id}`, `POST /api/asks/{id}/act`, `POST /api/asks/{id}/reply` and
    `POST /api/asks`, with BYOA scopes `cards.read` and `cards.write`.
  - CLI: `scripts/antiphon asks list|show|act|reply`.

Settings: `Asks:Enabled` (default true; it turns the producers and the sweep on), `Asks:SweepSeconds` (15),
`Asks:ExplainChain`, and `Asks:Kinds`.

### Next: phase 2 (chat)

Phase 2 builds on this:

- **Contract v1.1:**
  - `ChannelReply` gains `ask { id, version }` and `actions[]`, taken from `AskDto.actions`.
  - `ChannelMessage` gains `action { askId, version, actionId, reason? }` and a `sender` block.
  - A router consumes the `ask.*` outbox events, picks channels per recipient, and edits messages in place by
    `version`.
- **Identity linking:** `/link <code>` (a table of links with a one-time code, a list and a revoke). An inbound action
  from a linked account calls `AskService.ActAsync` in a scope whose `ReviewViewer` is the linked login (as
  `ReviewSystemViewer.CreateScope` does for the system actor), so the same recipient and subject checks apply. An
  unlinked sender is told how to link. `uiOnly` actions reply with a link to confirm in Antiphon.
- **Trusted gateways:** Kafka ACLs, a gateway id, optional signatures, and de-duplication by provider message id.
- **Channels:** Telegram commands, then Slack interactive messages.
- **Not yet built:** agent task inputs from the existing `AskUserQuestion` flow (task inputs), which only
  `POST /api/asks` covers today; digests and quiet hours; findings sent to PR authors (phase 3).

## Open questions (settle by grilling the card, #182)

- Which kinds go to chat in phase 2, and which stay inbox only.
- Immediate vs digest per kind; quiet hours and escalation defaults.
- The exact action set and wording per kind, and which need a reason or a confirmation.
- Who may act on each gate kind from chat. Is any action too risky to allow from chat at all (e.g.
  merge)?
- Identity linking: what the code flow looks like, and whether workspace SSO is required for
  Slack and Teams.
- Message layout per channel: mock-ups for Slack, Teams and Telegram, made with Visualize in the
  grill.
- Sending findings to authors: default on or off, per repo or per author, and throttling.
- Editing in place vs new messages on update; how a prompt thread looks in each channel.

## Verification

Once #182 is ready:

1. Start a grill-with-ui session on this feature's card.
2. Settle the open questions there, and produce mock-ups and examples with Visualize.
3. Record the decisions on the card, and fold them back into this document.

Then build phase 1, and test end to end:

1. A review run opens a human gate.
2. An ask reaches the approver's inbox (later, Slack).
3. `/explain` returns an agent answer.
4. `/accept` from the linked account opens the gate.
5. The same command from an unlinked account is refused.
6. The message updates in place.
