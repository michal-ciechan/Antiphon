# Asks: actionable updates out of Antiphon (design draft)

Status: draft for discussion (GitHub #183). Open questions at the end are to be settled by grilling
this feature's card with grill-with-ui once #182 is ready; that session is also #182's end-to-end check.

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
