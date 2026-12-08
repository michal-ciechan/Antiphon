# Slack for Antiphon asks: setup on your own instance

This guide sets up Slack for Antiphon's asks (GitHub #183) on an instance we cannot see or help with. Follow it top to bottom. Each
step says what to set, where, and how to check it. When you finish, `antiphon asks smoke-test` sends a test ask through the
whole path and reports each hop.

What you get: review gates, card questions (grills), agent questions and findings on a person's own pull requests reach that person
in Slack. Each comes with buttons such as Accept, Reject and Explain, or one per option. A press acts in Antiphon as that person.
The design is in [docs/features/015-actionable-asks/design.md](../features/015-actionable-asks/design.md).

```
Slack  <--Socket Mode or HTTPS-->  gateway (Antiphon.Messaging.Service)  <--Kafka: channels.inbound / channels.outbound-->  Antiphon
```

- **The gateway** owns the Slack tokens. It turns Slack events and button presses into `ChannelMessage`s on `channels.inbound` and
  posts the `ChannelReply`s from `channels.outbound`. It stamps every inbound message with its gateway id and signs it.
- **Antiphon** never talks to Slack. It applies ask traffic only from a gateway id it trusts, and checks the signature when that
  gateway has a secret.

Teams stays a library for now (`src/Antiphon.Messaging.Teams`): it is not hosted in the gateway, because its inbound endpoint
needs Bot Framework token validation first. Use Slack or Telegram.

## 1. Create the Slack app from a manifest

In Slack, go to **api.slack.com/apps > Create New App > From an app manifest**, pick your workspace, and paste one of these. Replace
`antiphon-gateway.example.com` with your gateway's public host.

**Socket Mode (recommended: no public URL needed).**

```yaml
display_information:
  name: Antiphon
  description: Antiphon asks - review gates, questions and findings you can act on
features:
  bot_user:
    display_name: Antiphon
    always_online: true
  app_home:
    messages_tab_enabled: true
    messages_tab_read_only_enabled: false
oauth_config:
  scopes:
    bot:
      - chat:write
      - im:history
      - im:read
      - im:write
      - channels:history
      - groups:history
      - users:read
      - files:read
      - files:write
settings:
  event_subscriptions:
    bot_events:
      - message.im
      - message.channels
      - message.groups
  interactivity:
    is_enabled: true
  org_deploy_enabled: false
  socket_mode_enabled: true
  token_rotation_enabled: false
```

**HTTP (Events API and Interactivity URL).** Use this when Socket Mode is not allowed in your workspace. The gateway must be
reachable over HTTPS from Slack.

```yaml
display_information:
  name: Antiphon
  description: Antiphon asks - review gates, questions and findings you can act on
features:
  bot_user:
    display_name: Antiphon
    always_online: true
  app_home:
    messages_tab_enabled: true
    messages_tab_read_only_enabled: false
oauth_config:
  scopes:
    bot:
      - chat:write
      - im:history
      - im:read
      - im:write
      - channels:history
      - groups:history
      - users:read
      - files:read
      - files:write
settings:
  event_subscriptions:
    request_url: https://antiphon-gateway.example.com/slack/events
    bot_events:
      - message.im
      - message.channels
      - message.groups
  interactivity:
    is_enabled: true
    request_url: https://antiphon-gateway.example.com/slack/events
  org_deploy_enabled: false
  socket_mode_enabled: false
  token_rotation_enabled: false
```

The scopes, and why each is needed:

| Scope | Why |
|---|---|
| `chat:write` | Post asks and replies, and edit an ask's message in place (`chat.update`) when it changes or is answered. |
| `im:history`, `im:read`, `im:write` | Read `/link <code>` and typed commands in the bot's direct messages, and open the DM. |
| `channels:history`, `groups:history` | Read messages in channels the bot is invited to (only needed if people talk to agents there). |
| `users:read` | Show the person's name on links and replies. |
| `files:read`, `files:write` | Attachments to and from agents (optional for asks). |

Then **Install to Workspace**.

## 2. Collect the credentials

Keep these in your secret store. Never commit them, and never paste them into a ticket.

| Setting | Where in the Slack app | Mode |
|---|---|---|
| `Slack:BotToken` (`xoxb-...`) | OAuth & Permissions > Bot User OAuth Token | both |
| `Slack:AppToken` (`xapp-...`, scope `connections:write`) | Basic Information > App-Level Tokens > Generate | Socket |
| `Slack:SigningSecret` | Basic Information > App Credentials > Signing Secret | HTTP |

## 3. Configure and run the gateway

The gateway is `src/Antiphon.Messaging.Service` (its `Dockerfile` builds the image). It needs a Postgres database for its own inbox
(`ConnectionStrings:Messaging`) and the same Kafka broker as Antiphon. Set these as environment variables (`__` for `:`):

| Setting | Value |
|---|---|
| `Slack__BotToken` | the bot token |
| `Slack__Mode` | `Socket` (default) or `Http` |
| `Slack__AppToken` | the app-level token (Socket mode) |
| `Slack__SigningSecret` | the signing secret (Http mode) |
| `Slack__AllowedConversationIds__0` | optional: only these conversations are heard (fail closed) |
| `Kafka__BootstrapServers` | your broker, for example `kafka:9092` |
| `Kafka__InboundTopic`, `Kafka__OutboundTopic` | `channels.inbound`, `channels.outbound` (the defaults) |
| `Kafka__ConsumerGroup` | the gateway's own group, for example `antiphon-messaging-service` |
| `Kafka__AntiphonConsumerGroup`, `Kafka__ExpectedAntiphonConsumerGroup` | Antiphon's consumer group (`AntiphonMessaging:ConsumerGroup` there), for example `antiphon-server-bridge` |
| `Kafka__GatewayId` | a name for this gateway, for example `gw-acme-slack`. Antiphon trusts ask traffic by this id. |
| `Kafka__SigningSecret` | a long random secret (32+ characters) shared with Antiphon; every inbound message is signed with it |
| `ConnectionStrings__Messaging` | the gateway's Postgres |

In Http mode, expose `POST /slack/events` on the gateway over HTTPS: the URL you put in the manifest. Every request to it is verified
before anything is read from it:

- the `X-Slack-Signature` header must be `v0=` + hex HMAC-SHA256 of `v0:<X-Slack-Request-Timestamp>:<raw body>`, keyed by
  `Slack:SigningSecret`, compared in constant time;
- `X-Slack-Request-Timestamp` must be within 5 minutes of the gateway's clock (`Slack:RequestToleranceSeconds`, 300), so a captured
  request cannot be replayed.

A request that fails either check gets 401 and is logged with the reason (never the secret). Slack's URL check
(`url_verification`) is answered with its challenge only when it is signed. Keep the gateway's clock in sync (NTP).

**Startup self-check.** On start the gateway logs one `Gateway self-check:` warning for each missing or inconsistent setting. For
example: no bot token, Socket mode without an app token, Http mode without a signing secret, no gateway id (ask traffic would be
dropped), or no signing secret. No warning means the gateway side is complete. It also logs `Messaging channel adapters registered:
slack`.

## 4. Configure Antiphon

In Antiphon's configuration:

| Setting | Value |
|---|---|
| `AntiphonMessaging:Enabled` | `true` |
| `AntiphonMessaging:BootstrapServers` | the same broker |
| `AntiphonMessaging:ConsumerGroup` | the group the gateway's `Kafka:AntiphonConsumerGroup` names |
| `Asks:Chat:Gateways:<gateway id>:Secret` | the gateway's `Kafka:SigningSecret`, for example `Asks__Chat__Gateways__gw-acme-slack__Secret` |
| `Review:PublicBaseUrl` | Antiphon's public URL, so links in Slack messages open (the inbox, the review, the grill page) |

These are optional and have sensible defaults:

| Setting | Default |
|---|---|
| `Asks:Chat:Kinds` | `review-gate`, `agent-question`, `review-finding`, `card-question` |
| `Asks:Digest:ImmediateKinds` | `review-gate`, `agent-question`. The rest wait for a person's quiet hours and digests. |
| `Asks:Chat:UiOnlyActions` | none. Add `<kind>:<actionId>` to make an action confirm-in-Antiphon only. |
| `Asks:Chat:MaxChatSpend` | 50. Spend approvals above it are confirmed in Antiphon. |
| `Asks:Kinds:<kind>` | `RemindAfterMinutes`, `WidenAfterMinutes`, `ExpiresAfterMinutes`, `WidenTo` (see the design's Q7) |
| `Asks:Findings` | `MinSeverity` Minor, `MaxPerPullRequestRound` 3 |

Antiphon never applies ask traffic from a gateway that is not listed in `Asks:Chat:Gateways`. It fails closed: with no gateway
listed, every `/link` and button press from chat is dropped.

**Startup self-check.** On start Antiphon logs `Asks self-check:` warnings naming each missing or inconsistent setting. For example:
no trusted gateway, a gateway with no secret, the messaging bus off, no public base URL, an unknown kind, or a reminder set after
expiry. It logs `Asks self-check: the ask and chat settings are complete.` when nothing is missing.

## 5. Link people's Slack accounts

Each person links their own Slack account once:

1. In Antiphon, open **Inbox > Chat accounts** and choose **Link a chat account**. Antiphon has no profile page; the code is
   only here. `antiphon asks link-code` prints one too.
2. In Slack, open a direct message with the Antiphon app and send `/link <code>` (the code works once, for 10 minutes).
3. The bot answers "Linked to Antiphon as <login>". The link is listed under Inbox > Chat accounts, where delivery can be paused or
   the link revoked (`antiphon asks links`, `antiphon asks unlink <id>`).

A press from an unlinked Slack account is refused with these instructions, and nothing is applied.

## 6. Smoke test

Run it as a person who has linked their Slack account:

```
scripts/antiphon asks smoke-test --wait 30
```

It reports each hop:

| Hop | Passes when |
|---|---|
| `settings` | Antiphon's self-check finds nothing missing |
| `link` | you have a linked chat account with delivery on |
| `gateway` | the link's gateway id is trusted (`Asks:Chat:Gateways`), with a secret |
| `open` | a test ask (`Antiphon smoke test`, expires in 30 minutes) is opened for you |
| `outbound` | it was produced to `channels.outbound` for your conversation |
| `receipt` | the gateway posted it to Slack and its signed delivery receipt came back on `channels.inbound` within `--wait` seconds |
| `inbound` | manual: press **It works** on the test message in Slack; `antiphon asks show <id>` then shows it answered by you |

The API behind it is `POST /api/asks/smoke-test { waitSeconds }`. It needs a signed-in person or the operator token, not a BYOA key.

If a hop fails:

- **outbound:** check `AntiphonMessaging:*` and the broker, and look in Antiphon's log for the Kafka error.
- **receipt:** the gateway is not consuming `channels.outbound`, cannot post to Slack, or is not trusted. Check its log (`[slack]`
  lines and its self-check), its `Kafka:*` settings, and that `Kafka:GatewayId` and `Kafka:SigningSecret` match
  `Asks:Chat:Gateways` in Antiphon.
- **inbound:** a press that does nothing usually means the gateway id or signature does not match (Antiphon logs "Dropped ask
  traffic ... untrusted gateway" or "the signature does not match"). In Http mode, also check that Slack shows the interactivity
  request as delivered (Slack app > Interactivity) and that the gateway did not answer 401.

## Reference

- Contract v1.1 (actions, sender, receipts): [contract/v1/CONTRACT.md](contract/v1/CONTRACT.md)
- Building your own gateway: [build-your-own-gateway.md](build-your-own-gateway.md)
- Integrating through the `antiphon.asks` topic instead of chat: [asks-topic.md](asks-topic.md)
