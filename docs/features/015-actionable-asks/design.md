# Asks: actionable updates out of Antiphon (design draft)

Status: phases 1 to 4 built (GitHub #183). The grill on this feature's card (CARD-2339, grill-with-ui #182) settled the open
questions on 2026-12-08; its decisions are below ("Decisions") and are built ("Decisions: what is built").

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
- **Review finding:** the PR author, mapped from the code host login to an Antiphon user (#97). Phase 3 made it default on
  for posted findings at or above major, with a per-repo override and a per-author opt-out (the owner's steer).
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

## Decisions (grill on CARD-2339, 2026-12-08)

The owner settled the open questions of this design in a grill-with-ui session on the feature's card (#182's first
end-to-end use). These replace the "Provisional decisions" the phases were built on; where the built phases differ, the
"Changes to make" list says what moves. Mock-ups: `asks-visual.html`, the grill's visual on the card (not in this repository).

### Terms

- **Ask**: one request for a person's input or decision about one subject, versioned. _Avoid_: notification, alert.
- **Subject**: what an ask is about (review gate, review finding, card question, agent task input, spend approval). _Avoid_: target, item.
- **Action**: a predefined response an ask offers, with an id, a label and a command form such as `/accept`. _Avoid_: button.
- **Prompt**: free text about an ask, answered by an agent in the ask's thread. _Avoid_: comment, reply.
- **Recipient**: a person (or group) an ask is sent to, with the reason. _Avoid_: assignee, subscriber.
- **Trusted identity**: a chat account linked to an Antiphon user through a verified link. _Avoid_: chat user, handle.

### Locked decisions

**Q2. Risky actions from chat: everything the API allows, except merge gates, spend approvals above a configured amount,
and actions an admin marks UI-only; those reply with a link to confirm in Antiphon.**

| Option | User experience | Correctness | Risk | Cost |
|---|---|---|---|---|
| None: anything the API allows, chat allows | good | good | poor | good |
| **All but merge gates, large spend and UI-only actions (confirm in Antiphon)** | **mixed** | **good** | **good** | **good** |
| Chat is read-only plus /explain and prompts | poor | good | good | good |

Rejected: allowing everything (a lost phone or shared workspace could merge or spend); read-only chat (gives up the
one-tap value for the low-impact majority). Weakest axis of the pick: one more step for the few risky actions.

**Q3. Identity linking: a one-time code shown in Antiphon, sent as `/link <code>` from the chat account; links stored,
listed, revocable.**

| Option | User experience | Correctness | Risk | Cost |
|---|---|---|---|---|
| **One-time code** | **mixed** | **good** | **good** | **good** |
| Workspace SSO by email claim (Telegram still a code) | good | mixed | mixed | good |
| An admin maps accounts by hand | poor | mixed | mixed | poor |

Rejected: SSO (email claims can collide across workspaces; can follow later for Slack/Teams org apps); admin mapping
(manual, error-prone). Note: the code lives in Inbox > Chat accounts (Antiphon has no Profile page); chat texts must say so.

**Q6. Author replies from chat: `/wontfix <reason>` dismisses the finding and becomes a learn signal; `/dispute <reason>`
still goes to a reviewer.**

| Option | User experience | Correctness | Risk | Cost |
|---|---|---|---|---|
| Both record a dispute for a reviewer | mixed | good | good | good |
| **/wontfix with a reason dismisses + learn signal; /dispute to a reviewer** | **good** | **good** | **mixed** | **good** |
| Both close the finding; the learn loop decides | good | mixed | poor | good |

Rejected: disputes for both (a reasoned won't-fix is the author's call on their own PR); closing on dispute (a dispute
claims the finding is wrong and deserves a second look). Weakest axis: a careless won't-fix closes a real problem; the
reason is recorded and the learn loop's A/B guards the check itself.

### Routine choices

- **Q1. Kinds sent to chat:** review gates, card questions (grill) AND agent task inputs. (Built phase 2 kept card
  questions inbox-only: change it.)
- **Q4. Immediate vs digest:** gates and agent questions always immediate; card questions and findings respect quiet
  hours and are batched into a digest.
- **Q5. Findings to PR authors (owner's own answer):** every posted finding, including Minor, with the same per-round cap
  by default; each author controls how they receive them (digest only or one message per finding, their own per-round
  cap, their own minimum severity). (Built phase 3 defaults to Major and above with no per-author cap or severity: change it.)
- **Q7. Unanswered asks:** gates and agent questions remind after 4h, widen to the gate's code owners or team after 24h,
  never act on their own; card questions and findings remind once, then expire.
- **Q8. Channels (owner's own answer):** Teams stays a library for now. Slack comes first, deployed on another instance
  we cannot access, so Slack must be deployable by others without our help: a step-by-step setup guide (Slack app
  manifest, scopes, interactivity URL, Slack request signing-secret verification, gateway and Kafka settings, trusted
  gateway id, linking), a startup self-check that names any missing setting, and a smoke-test command.

### Verified facts

- #182 works end to end on the deployed build (rc24): page and adapter path mapping, per-person answers recorded and
  settled, queued sends replayed through `/pending`, agent patches, and the sandboxed visual served at `/visual`.
- A page Send can arrive twice a second apart (seq 2 and 3 were identical); handling is idempotent.

### Risks

- Card questions in chat add volume during grills; mitigated by Q4's digest.
- Every finding including Minor can be noisy for some authors; mitigated by the per-author controls and the cap.
- `/wontfix` from chat lowers the bar for closing a finding; the reason is kept and feeds the learn loop.

### Deferred

- Hosting the Teams gateway (needs Bot Framework token validation): reopen when a Teams tenant needs it.
- Workspace SSO linking: reopen with an org-wide Slack or Teams app.

### Changes to make (from the built phases)

1. Router: card questions go to chat (Q1), batched per Q4.
2. Findings: default all posted findings incl. Minor; per-author preferences for digest-only, cap and minimum severity (Q5).
3. `/wontfix <reason>` dismisses the finding (author on their own PR) and records a learn signal; `/dispute` unchanged (Q6).
4. Escalation per Q7 (4h remind, 24h widen for gates/agent questions; remind once then expire for the rest).
5. Slack readiness for an external instance (Q8); link-code texts say "Inbox > Chat accounts".

## Decisions: what is built

Every item of "Changes to make" is built. Where the phase sections below describe the earlier behaviour, this section wins.

1. **Card questions in chat (Q1, Q4).**
   - `Asks:Chat:Kinds` now defaults to `review-gate`, `agent-question`, `review-finding` and `card-question`.
   - A card question is low urgency (not in `Asks:Digest:ImmediateKinds`). During the person's quiet hours, or within their digest
     interval, it waits in the inbox. It is then released with the digest, followed by its own message.
   - The message has one button per option (`q1:A`, ...; text answers and `/defer` as commands) and the grill page (`Grill page: ...`).
     Once the person answers a question, the copy is edited to drop that question's buttons.
   - A press is `AskService.ActAsync` as the linked login, so the answer is `CardGrillService.AnswerAsync`: the person's own
     grill answer, exactly as from the inbox.
2. **Findings to PR authors (Q5).**
   - `Asks:Findings:MinSeverity` defaults to `Minor`. The per-round cap is still `MaxPerPullRequestRound` (3).
   - Per-author preferences (`AskPreferences`, migration `AddAskGrillDecisions`) are set with `PUT /api/asks/preferences` and on the
     inbox page:
     - `findingDelivery`: `each` (default) or `digest`;
     - `findingMaxPerRound`: 1 to 50, or 0 back to the default;
     - `findingMinSeverity`: `Nit`, `Minor`, `Major` or `Blocker`, or empty back to the default.
     A bad value is a 422. The author's own value replaces the repository's (`Asks:Findings:Repos`) and the default.
   - `GET` returns the values in effect (`findingMinSeverity`, `findingMaxPerRound`, `findingDelivery`). It also returns the
     person's own values (`ownFindingMinSeverity`, `ownFindingMaxPerRound`) and the defaults (`defaultFindingMinSeverity`,
     `defaultFindingMaxPerRound`).
   - Digest-only: the finding's ask carries `delivery: digest` in its data. The router lists it in the person's next digest (even
     with no quiet hours or digest interval) and sends no message of its own. The copy is recorded as `AskDeliveries.DigestOnly`, so
     it is never edited or relayed. The person answers in the inbox.
3. **`/wontfix <reason>` (Q6).**
   - Only the ask's `author` (the PR author) may use it. Anyone else gets 403 `ask_wontfix_not_author`, which points to
     `/dispute`. The refusal is in the thread.
   - From the author, it is the finding response path (`ReviewService.RespondFromAskAsync`): `Dismiss`, reason category `ByDesign`,
     scope `Instance`, text `Won't fix: <reason>`, as the author. So the finding is `Dismissed`, and the PR thread sync reports the
     dismissal.
   - The event is stamped `ByDesign` and writes a `reply-intent` learn signal (classifier `ask`). The ask is answered `wontfix`.
   - A blocker cannot be dismissed this way (409, as on the review page); the author can `/dispute` it.
   - `/dispute <reason>` is unchanged: a dispute that a reviewer settles.
4. **Escalation (Q7)** (`Asks:Kinds:<kind>`, migration `AddAskGrillDecisions`: `Asks.RemindedAt`, `Asks.NextDueAt`).
   - Each kind has `RemindAfterMinutes`, `WidenAfterMinutes` and `ExpiresAfterMinutes`, counted from opening. 0 turns a step off,
     and a field left out keeps the kind's default:
     | Kind | Remind | Widen | Expire |
     |---|---|---|---|
     | `review-gate`, `agent-question` | 4h | 24h | never |
     | `card-question` | 24h | never | 3 days |
     | `review-finding` (and any other) | 24h | never | 2 days |
   - The sweep looks at an ask when its `NextDueAt` (the next step still to come, not before a deferral ends) has passed.
   - The reminder is a thread line of kind `reminder`, and the chat router posts it in each copy's thread.
   - Widening adds the gate's code owners and team members (synced memberships and `Review:Viewers`, service accounts left out; kept on the ask as `widenTo` when it opens)
     and `WidenTo`. It never adds the PR author. Their linked chats then get the ask.
     The gate ask records reverse login matches in `loginIdentities`, while recipients and `widenTo` use the existing logins.
   - Nothing acts on its own. `Escalation` is what happens at expiry: `expire`, or `default:<action>` for agent questions only (opt
     in). The phase 1 values `remind`, `widen` and `none` read as `expire`. A `/defer` still comes back with a reminder.
5. **Slack for an external instance (Q8).**
   - [docs/messaging/slack-setup.md](../../messaging/slack-setup.md) is the step-by-step guide: the app manifest (Socket Mode or
     HTTP), scopes, the Events and Interactivity URL, signing-secret verification, gateway and Kafka settings, the trusted gateway
     id and secret on the Antiphon side, and linking.
   - The Slack adapter has an HTTP mode (`Slack:Mode` `Http`). The messaging service maps `POST /slack/events`, and every request is
     verified first (`SlackRequestSignature`: `X-Slack-Signature` v0 HMAC-SHA256 over `v0:<timestamp>:<body>` with
     `Slack:SigningSecret`, `X-Slack-Request-Timestamp` within 5 minutes, constant-time compare). A request that fails gets 401.
     Socket Mode (the default) needs no URL.
   - Startup self-checks name every missing or inconsistent setting:
     - the gateway logs `Gateway self-check:` lines (`AntiphonGatewayOptions.SelfCheck`, `SlackSettings.SelfCheck`);
     - Antiphon logs `Asks self-check:` lines (`AskSettings.SelfCheck`, from the ask sweep's start).
   - The smoke test: `scripts/antiphon asks smoke-test [--wait N]`, behind `POST /api/asks/smoke-test`. It opens a test ask to the
     caller's linked accounts and reports each hop: settings, link, gateway, open, outbound, the gateway's delivery receipt, and
     inbound (a manual press).
   - Teams stays a library ([src/Antiphon.Messaging.Teams/README.md](../../../src/Antiphon.Messaging.Teams/README.md)).
6. **Link-code texts.** Every chat text that says where the code is names "Inbox > Chat accounts": the code's instructions, the
   unlinked refusal, the unknown-code reply and the linked confirmation.
7. **Acceptance.**
   - `ReviewEndToEndApiTests.AskGrill`, through the real review steps:
     - an author's own delivery, severity and cap (digest-only, Major), and validation;
     - `/wontfix` refused for a non-author, and from the author it dismisses with the intent and the learn signal;
     - a gate reminds after 4h (also in the chat thread), widens after 24h to a new linked recipient, and never acts;
     - card questions and findings remind once and then expire;
     - the smoke test, hop by hop, with the gateway's receipt.
   - `CardGrillApiTests`: a grill round reaches the linked Slack in the digest after quiet hours, and a button press records the
     grill answer.
   - `SlackHttpModeTests`: signature verification, HTTP mode and the self-checks.
   - `AskActionsTests`: defaults and the Antiphon self-check.
   - `AskGrillDecisionsSchemaTests`: the migration.
   - `AsksCommandTests`: the smoke-test verb.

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
    (not dry) run. The recipients are the gate's assignee, else its code owners and the members of its team and owner teams
    (GitHub #360: the synced team memberships with manual includes and excludes, as `author:@org/team` reads them, plus the
    `Review:Viewers` logins that list the team), else the person who started the run. The PR author is never asked, and nor is a
    service account (`Review:RunsList:ServiceAccounts`), as a code owner or a team member.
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
  - Client page `/inbox`: the "Needs you" list opened on questions, with the ask's actions as buttons and a box for a reason or a
    question to the agent. Folded below it: the answered asks with their thread, and how questions reach you (chat accounts, quiet
    hours, digests). The #182 notifications are in the list under "Good to know".
  - API: `GET /api/asks`, `GET /api/asks/{id}`, `POST /api/asks/{id}/act`, `POST /api/asks/{id}/reply` and
    `POST /api/asks`, with BYOA scopes `cards.read` and `cards.write`.
  - CLI: `scripts/antiphon asks list|show|act|reply`.

Settings: `Asks:Enabled` (default true; it turns the producers and the sweep on), `Asks:SweepSeconds` (15),
`Asks:ExplainChain`, and `Asks:Kinds`.

## Phase 2: what is built

Chat: contract v1.1, the router, identity linking, inbound actions, trusted gateways, and Slack and Telegram. The decisions are
still the provisional ones above, pending the grill. `AskChatService` holds the server side; settings are under `Asks:Chat`.

- **Contract v1.1** (additive, [docs/messaging/contract/v1/CONTRACT.md](../../messaging/contract/v1/CONTRACT.md)):
  - `ChannelReply` gains `ask { id, version }`, `actions[] { id, label, command, style, needsReason }` and `editMessageId`.
  - `ChannelMessage` gains `action { askId, version, actionId, reason }` and `sender { providerUserId, displayName, workspace,
    gatewayId, signature }`.
  - The new fields are left out of the JSON when null, so a v1 payload is byte-identical and v1 readers ignore them.
  - A gateway stamps its `AntiphonGateway:GatewayId` on ingress and, with `AntiphonGateway:SigningSecret`, signs the message
    (`ChannelSignature`: HMAC-SHA256 over the fields Antiphon acts on).
  - The reply text always lists the commands, so a gateway that does not render actions still works.
- **Router** (in process, so it does not need review Kafka events to be on). The ask sweep runs it, and so does every inbound
  action.
  - It sends each open ask of a chat kind (`Asks:Chat:Kinds`, default `review-gate` and `agent-question`; card questions stay in
    the inbox with their link) to every enabled linked account of its recipients. A conversation gets one copy, however many
    links lead to it.
  - Each copy is recorded (`AskDeliveries`), with the version it shows and a hash of its text and actions.
  - A newer version with different text or actions is sent with the same `ask` and the earlier message's id. The gateway edits
    that message in place: Slack `chat.update`, Telegram `editMessageText`. A gateway that cannot edit posts a new message.
  - An answered ask's copy loses its buttons and says "Answered by X at T: Accept".
  - The agent's replies to prompts are posted in each copy's thread. A copy whose person asked from that chat already got the
    reply inline, so it is not posted there again.
  - Answering anywhere (the inbox, the CLI, another chat) updates every copy.
- **Identity linking**:
  - `POST /api/asks/links/code` returns a one-time code: 8 characters, kept as a SHA-256, single use, alive for
    `Asks:Chat:LinkCodeMinutes` (10).
  - The person sends `/link <code>` to the bot from the chat account. The account (provider, workspace, provider user id) is
    linked to their login. Asks are delivered to the direct conversation the code came from, else to the user id.
  - A new link of the same account revokes the old one, so an account has one active link.
  - Links are listed (`GET /api/asks/links`), paused or resumed per account (`PUT /api/asks/links/{id}`, the per-recipient
    channel preference), and revoked (`DELETE`), from the inbox page, the API and `scripts/antiphon asks links|link-code|unlink`.
  - A BYOA key cannot make a link code.
  - GitHub #225: an instance administrator can link an account directly with `POST /api/asks/links` (provider, workspace,
    provider user id, conversation id, a trusted gateway id, login), for a host where nobody can message the bot. It is recorded
    like a `/link` link (an inbound receipt with outcome `admin-link`, a log line naming the administrator).
- **Inbound** (`ChannelBridgeService` hands each inbound message to `AskChatService.HandleInboundAsync` first). GitHub #225: a
  host with no channel bridge (review-only mode, or `ChannelBridge:Enabled` false) reads `channels.inbound` with
  `AskInboundHostedService` instead (`Asks:Chat:Inbound:Enabled`, on by default, with `Asks:Enabled`, `Asks:Chat:Enabled` and
  messaging on). It passes every message to the asks, commits the offset after, and drops anything else (no `ChatChannel` row, no
  journal row, no agent routing). It uses its own consumer group (`AntiphonMessaging:ConsumerGroup` + `-asks`), so it never commits
  the bridge's offsets. In review-only mode the agent chat services (the bridge, the outbound pump, the unconsumed-event consumer) are
  never started, even with messaging on. Ask traffic is
  a button press (`action`), `/link`, a command or reply to an ask's message, or a typed command that is one of the actions of
  the newest open ask in that conversation. Anything else goes to the bound agent as before. For ask traffic:
  - It is dropped unless its gateway id is in `Asks:Chat:Gateways`. When that gateway has a `Secret`, the signature must also
    match. This fails closed: with no gateways configured, nothing from chat is applied.
  - It is de-duplicated by provider message id (`AskInboundReceipts`), so a redelivered press does nothing.
  - An unlinked sender is told how to link, and nothing is applied.
  - A linked sender's action runs `AskService.ActAsync` in a `ReviewSystemViewer.CreateScope` whose viewer is the linked login,
    with its `Review:Viewers` teams. So the recipient check (who can act), the subject's own check, and "already answered by X at
    T" are the same as the API's.
  - **Risky actions** reply with a link to confirm in Antiphon instead of applying: a merge gate's accept (`uiOnly`), actions an
    admin lists in `Asks:Chat:UiOnlyActions` (`<kind>:<actionId>`), and an ask whose data carries an `amount` above
    `Asks:Chat:MaxChatSpend` (50).
  - Every refusal (unlinked, not asked, risky, already answered) is in the ask's thread, with the chat as its channel. The first
    press on a copy records that message's id, so later versions edit it.
  - Replies: "Gate approved by X; the run continues.", "Explanation (helper): ...", "Already answered by X at T.".
- **Slack and Telegram** (the existing adapters):
  - Slack renders the actions as Block Kit buttons, with the commands that need a reason in a context line. It turns
    `block_actions` presses (Socket Mode `interactive` envelopes) into `action` messages with the team as the workspace.
  - Telegram renders an inline keyboard and turns `callback_query` into `action` messages, then answers the callback.
  - Both remember the message they posted for an ask, so they can edit it.
  - Both are tested against the fake Slack and Telegram servers. No real token is used.
- **Acceptance** (`ReviewEndToEndApiTests.AskChat`, real review steps, the real Slack adapter and a fake Slack):
  1. A gate's ask reaches lee's linked Slack account with the gate's buttons.
  2. Presses from an unlinked account, from a linked account that is not asked, through an untrusted gateway, and with a bad
     signature are refused or dropped, and nothing changes.
  3. The explain button answers in the thread.
  4. Accept opens the gate, the run continues, and the Slack message is edited in place.
  5. A redelivered press is ignored, and a second press gets "already answered by lee at T".

Not built in phase 2:

- **AskUserQuestion:** agent task inputs from a running session's `AskUserQuestion` tool. Antiphon does not track a session's
  open question popup today; the Grok `ask_user_question` tool is only matched when confirming answers. Two things are needed:
  - a transcript watcher that opens an `agent-question` ask for an unanswered `AskUserQuestion` tool call, with its options;
  - a way to answer the popup in the session (choose the option in the TUI, as `-Reply` does for Grok).
  Until then, agents ask through `POST /api/asks`, and those asks do go to chat.
- **Edit by stored message id after a gateway restart:** the gateway's ask-to-message map is in memory. Antiphon learns a copy's
  message id from the first press on it. A copy nobody pressed, after a gateway restart, is posted again instead of edited.
  Phase 4 added delivery receipts for this (below).
- **Per-repository access:** the chat viewer has every repository (as the system actor does). With GitHub sign-in on, a person's
  repository list comes from their sign-in session. Chat relies on the recipient check and the gate's own decider rules.
- **Kafka ACLs per gateway principal:** these are broker configuration. Antiphon enforces the gateway id and the signature.
- **Workspace SSO linking for Slack and Teams.**

## Phase 3: what is built

Findings sent to PR authors. The decisions are provisional, pending the grill; the owner's steer was autonomy by default.

- **Kind** `review-finding` (`AskActions.ReviewFinding`): `/fixed`, `/wontfix <reason>`, `/dispute <reason>`, `/explain`, `/help`. It is
  a chat kind by default (`Asks:Chat:Kinds` now includes it).
- **Default on:** `Asks:Findings` (`AskFindingSettings`).
  - `Enabled` (true) and `MinSeverity` (`Major`): posted findings at or above the severity are sent, for every repository.
  - `Repos:<owner/name>` turns a repository off or changes its severity.
  - `LookbackHours` (24): only findings posted that recently are sent, so turning it on does not send old ones.
- **Recipient:** the PR author (`run.Subject.AuthorLogin`). With #97 an Antiphon login is the code-host login, so no further mapping
  is needed.
  - An author with no active chat link gets nothing: no ask, not even in the inbox. The PR thread stays their channel, and a link is
    the proof that the login is an Antiphon user.
  - A link with delivery paused still gets the ask, in the inbox only.
- **Per-author opt-out:** `AskPreferences` (migration `AddAskPreferences`). `GET`/`PUT /api/asks/preferences` `{ findingAsks }`, and a
  checkbox under the chat accounts on the inbox page. With no row, the default is on.
- **Throttle:** at most `MaxPerPullRequestRound` (3) asks per run and round, most severe first.
  - The last ask's body has a digest line naming the rest ("not sent here: 2 more (F4 minor: ...)").
  - The rest are never sent. Once a round has a finding ask (its dedupe key is `review-finding:<run>:<round>:<finding>`), the
    producer leaves the round alone.
- **Producer:** the ask sweep (`AskService.OpenFindingAsksAsync`) picks up the findings a publish posted.
  - A finding qualifies when it is open, posted, raised by Antiphon (not an imported external thread), and on a real run that is not
    closed or merged.
  - The ask's body has the finding, its file and line, the PR thread link and the finding's page.
- **Answers:** a finding response as the author (`ReviewService.RespondFromAskAsync`), with the same checks as
  `POST /api/review-findings/{id}/responses`. A BYOA key also needs `reviews.write`.
  - `/fixed` is `Fixed`; the next round's fix check verifies it.
  - `/wontfix <reason>` and `/dispute <reason>` are `Dispute`, with the reason (as "won't fix" on the PR thread is), and a reviewer
    settles them. A chat answer never dismisses the author's own finding.
  - Each response is stamped with its intent (`FixedOrWillFix`, `ByDesign`, `FalsePositive`) and writes a `reply-intent` learn
    signal with classifier `ask`, as a classified PR thread reply does (#190).
- **Closing:** the sweep closes a finding's ask when the finding is settled another way: a PR thread reply, the fix check, a
  dismissal, or a response on the review page.
  - When the last response was a person's, the ask is answered as theirs (`fixed`, `dispute` or `wontfix`). Otherwise it is
    cancelled with the status.
  - The ask is cancelled when the review is closed or merged.
  - The chat copies are edited as for any ask.
- **Prompts:** `/explain` and free text go to the run helper (`Asks:ExplainChain`), told that the PR author is asking about a finding.
- **Acceptance** (`ReviewEndToEndApiTests.AskFindings`, real review steps, a fake Slack conversation):
  1. A posted major finding reaches the author's linked chat. An unlinked or opted-out author gets nothing.
  2. With the throttle at one, the second finding is only in the digest line.
  3. `/fixed` from the author's account records the response and the learn signal, answers the ask and edits the copy.
  4. A dispute made on the review page closes the ask as answered by the author.

## Phase 4: what is built

The integrator topic, Teams, quiet hours and digests, and delivery receipts. The decisions are still provisional, pending the
grill.

- **The `antiphon.asks` topic** ([docs/messaging/asks-topic.md](../../messaging/asks-topic.md)):
  - `Asks:Topic:Enabled` (off by default) and `Asks:Topic:Name` (`antiphon.asks`).
  - The review event publisher (`ReviewKafkaEventPublisher`) also produces every `ask.*` outbox event to the topic, so review
    Kafka events must be on. The review topic's filters do not apply to it.
  - Each message is a CloudEvent (`urn:antiphon.asks.v1`) keyed `ask:<id>`. Its data is `{ ask, added }`: the full ask (subject,
    actions, recipients, state, answer, expiry and the whole thread) and the thread lines the change added.
  - The outbox's ask events now also carry the whole thread (`history`, texts capped at 4096) for this.
- **Teams** (`src/Antiphon.Messaging.Teams`, `TeamsChannelAdapter`), behind contract v1.1:
  - An ask is an Adaptive Card. Each action is an `Action.Submit`, and the card has a reason input when an action needs one.
  - A newer version updates the card in place (`PUT .../activities/{id}`), by `editMessageId` or the card the adapter posted.
  - A card press becomes an `action` message. The sender is the Azure AD object id, and the workspace is the tenant. Text has
    the bot's mention stripped, and `Teams:AllowedTenantIds` fails closed.
  - Tokens come from the client-credentials flow and are never logged.
  - It is tested against a fake Bot Framework (`FakeTeamsServer`); no real tenant was used.
  - Teams chat accounts link with `/link <code>` like the others; links are per provider.
- **Quiet hours and digests** in the router (`AskChatService.DigestAsync`):
  - `Asks:Digest:ImmediateKinds` (`review-gate`, `agent-question`) are urgent and always sent at once. Every other chat kind
    (today `review-finding`) is low urgency.
  - Per person (`AskPreferences`, migration `AddAskQuietHours`): `quietHours` (`22:00-07:00`, in `timeZone`, UTC by default) and
    `digestMinutes`. They are set through `PUT /api/asks/preferences` and the inbox page.
  - While a person is in quiet hours, or within `digestMinutes` of their last digest, their low-urgency asks are held (they wait
    in the inbox, and `heldSince` is recorded).
  - When that ends, the sweep sends one digest message per linked conversation listing what waited, then each ask as its own
    message with its actions. Each ask keeps its own message so it stays actionable and editable in place: contract v1.1 carries
    one ask per message.
  - With quiet hours alone, an ask that comes in outside them is sent at once, without a digest.
- **Delivery receipts** (contract v1.1, additive):
  - After the gateway library's outbound posts or edits an ask's message, it puts a `ChannelMessage` from itself on
    `channels.inbound`, carrying `receipt { askId, version, channelMessageId }`. It is stamped and signed, and the receipt's
    fields are signed too.
  - Antiphon takes receipts only from trusted gateways. It records the id on that conversation's copy, so later versions carry it
    as `editMessageId` and edit in place even after a gateway restart.
  - The channel bridge passes a gateway's own receipt to the asks and routes nothing else from the gateway.
- **Acceptance** (`ReviewEndToEndApiTests.AskFindings`, `AskTopicPublisherTests`, `TeamsChannelAdapterTests`, `GatewayTests`):
  - the asks topic carries the ask events in full (against a fake Kafka producer);
  - a Teams fake receives the finding's card. The receipt from the trusted gateway is recorded (an untrusted one is dropped), and
    a restarted adapter updates the card in place by the receipted id;
  - a quiet-hours author gets a digest followed by the ask instead of an immediate message;
  - the gateway signs its receipts.

Not built in phase 4:

- **Teams hosting:** JWT validation of inbound Bot Framework activities (the host's messaging endpoint), and wiring the Teams
  adapter into `Antiphon.Messaging.Service`. The adapter is a library until a host validates the token, because an unvalidated
  endpoint would let anyone act as a linked user.
- **Escalation through digests:** a reminder or widened recipients during quiet hours waits like any low-urgency change. Gates
  are immediate anyway.
- **Workspace SSO linking** for Slack and Teams, and Kafka ACLs per gateway principal (broker configuration).

### Phase 2 plan (as planned before it was built)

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

## Open questions (settled by the grill on 2026-12-08; see "Decisions")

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
