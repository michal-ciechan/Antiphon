# Antiphon messaging contract v1 (v1.1)

Package version **1.0.0**; contract **v1.1** adds optional fields for actionable asks (GitHub #183, see
[v1.1: asks](#v11-asks-actions-callbacks-verified-sender)). Every v1 payload is still valid and unchanged on the wire. This is the document a gateway author — including a non-.NET one — reads instead of the
package source. Getting started (packages, `IChannelAdapter`, `AddAntiphonGateway`, the EchoGateway
sample): [`docs/messaging/build-your-own-gateway.md`](../../build-your-own-gateway.md).
The JSON Schema files next to it (`channel-message.schema.json`,
`channel-reply.schema.json`, `inbound-unconsumed-event.schema.json`) are generated from the
same `ChannelMessage` / `ChannelReply` / `InboundUnconsumedEvent` types the NuGet packages
ship, via `dotnet run --project tools/Antiphon.Messaging.SchemaGen`.
A test fails if the committed schema and a fresh generation diverge.

There is no `schemaVersion` field on the wire. Additive changes stay on these topics;
a genuinely incompatible v2 would ship on new topic names (`channels.v2.*`).

## Topics and keys

| Topic | Direction | Value | Kafka key |
|---|---|---|---|
| `channels.inbound` | gateway → Antiphon | `ChannelMessage` | `Conversation.Id` (per-chat ordering) |
| `channels.outbound` | Antiphon → gateway | `ChannelReply` | conversation id (`ConversationId`, falling back to `ReplyHandle`) |
| `channels.ops.inbound-unconsumed` | gateway → Antiphon | `InboundUnconsumedEvent` | conversation id |

Topic layout today is **shared** (one inbound topic and one outbound topic for every
provider). A per-provider layout is a documented follow-up, not implemented.

`channels.ops.inbound-unconsumed` is additive (CARD-0245). It is **not** a synthetic
`ChannelMessage` on `channels.inbound`. The value is `InboundUnconsumedEvent`
(`inbound-unconsumed-event.schema.json`). Inbound and outbound v1 payloads are unchanged.

Maximum message size is **20 MB** (`max.message.bytes` on the topics, matched by producer
`MessageMaxBytes` and consumer `MaxPartitionFetchBytes` / `FetchMaxBytes`). Anything larger
must be rejected before produce.

## Required fields

These `required` members are part of the contract. Adding a `required` is a major change.

**Inbound (`ChannelMessage`):** `Id`, `Channel`, `ChannelMessageId`, `Conversation` (`Id`,
`Kind`), `Author.Id`, `Timestamp`, `ReplyHandle`, `Raw`. Nested: `Mention.Id`,
`Attachment.Kind`, `Attachment.ChannelRef`, `ReplyReference.ChannelMessageId`.

**Outbound (`ChannelReply`):** `Channel`. Nested: `OutboundAttachment.Kind`.

`Raw` is required so a gateway must send at least `{}`. The server ignores it.

## What the server actually uses

A gateway must get these fields right; everything else in `ChannelMessage` is carried
through or ignored.

| Field | Server use | Consequence of getting it wrong |
|---|---|---|
| `Channel` | The `ChatChannel.Provider` key and the first half of `ConversationKey` (`{provider}:{conversationId}`). Any string is accepted. | Replies route back on `reply.Channel == Provider`; a gateway must consume with the same key it produced. |
| `Conversation.Id` | Second half of `ConversationKey`; catalog row identity (`Provider`+`ExternalId`); **the Kafka message key** (per-chat ordering) | Unstable id ⇒ a new catalog row per message and replies to the wrong place. |
| `ChannelMessageId` | Dedupe — but only **equality with the channel's `LastChannelMessageId`** (a Kafka redelivery of the most recent message). Not a set. | Non-unique ids ⇒ dropped messages; it is not a general idempotency key and must not be treated as one. |
| `Author.IsSelf` | Inbound handler returns immediately when true | A gateway that does not mark its own bot's echoes loops the agent on itself. |
| `Text`, `Attachments[].Content` | Routed if either is non-empty; attachments saved to the agent inbox | Neither ⇒ logged, not routed. |
| `ReplyHandle` | Stored on the catalog row; copied verbatim into `ChannelReply.ReplyHandle` | Opaque to Antiphon. May equal the conversation id (Telegram does). |
| `Raw` | Persisted (in the gateway's own inbox) — the server ignores it | `required` on the record, so a gateway must send at least `{}`. |
| `Timestamp`, `Author.DisplayName/Username`, `Conversation.Title/Kind` | Envelope header in the prompt; catalog display | Cosmetic. |
| `Action`, `Sender` (v1.1) | Ask traffic: the action applied as the sender's linked Antiphon login; `Sender.GatewayId` (and `Signature`) checked against the trusted gateways | Missing or untrusted ⇒ ask traffic is ignored (logged); nothing is applied. |

Outbound, the server emits `ChannelReply { Channel, ReplyHandle, ConversationId, Kind, Text,
Attachments }`; an ask's message adds `Ask`, `Actions` and, for an edit it can address, `EditMessageId`, and a reply
to an ask command sets `ReplyToMessageId`. `RawOverrides` is never set by the server today;
`Text` is truncated at 4000 characters before produce. `ConversationId` is always present;
`ReplyHandle` is null only if the catalog row is missing.

**No per-message correlation on the wire.** A reply is addressed to a conversation, not to
the inbound message that prompted it. A gateway that wants threading must keep
conversation-level state. Idempotency/settlement of replies is entirely server-internal.
The one exception is an ask (v1.1, below): its replies carry `ask { id, version }` so a gateway can
edit the message it posted for that ask.

## v1.1: asks (actions, callbacks, verified sender)

Antiphon sends an **ask** (a review gate, an agent's question; docs/features/015-actionable-asks/design.md) to a
person's linked chat account and takes their answer back. All of it is additive and optional: the new properties are
**omitted from the wire when null**, so a v1 payload round-trips byte for byte, and a v1 gateway that ignores them still
works (the text lists the commands; the person types them).

**Outbound (`ChannelReply`):**

| Field | Meaning |
|---|---|
| `ask { id, version }` | The ask this reply shows. `version` bumps on every change. |
| `actions[] { id, label, command, style, needsReason }` | The ask's actions. Render one button per action that does not `needsReason` (`style` `primary`/`danger`/`default`); the others are typed (`/reject <reason>`). An **empty list on an edit removes the buttons** (the ask is answered). Null: not an ask, render as before. |
| `editMessageId` | The channel-native id of an earlier message to edit in place. |

**Edit in place.** For a reply with `ask`, a gateway edits the message it posted for the same ask id in the same
conversation (`editMessageId`, else its own memory of `(conversation, ask id) → message id`). A gateway that cannot edit,
or no longer knows the message (a restart), or whose edit fails, posts a new message. **Fallback to text:** a gateway that
does not render actions sends `text` as is; Antiphon's text always lists the commands.

**Inbound (`ChannelMessage`):**

| Field | Meaning |
|---|---|
| `action { askId, version, actionId, reason }` | A structured callback (a button press). `text` may be null. Antiphon parses it exactly like the typed command. Set `replyTo` to the ask's message when the provider says which message was pressed. |
| `sender { providerUserId, displayName, workspace, gatewayId, signature }` | Who sent it, as the gateway verified it with its provider. `workspace` is the provider team (a Slack team id) or null. |

**Gateway id and signature.** The gateway library's ingress fills `sender` from `author` when the adapter did not, stamps
`AntiphonGateway:GatewayId`, and, when `AntiphonGateway:SigningSecret` is set, signs the message
(`ChannelSignature.Stamp`). The signature is lowercase-hex HMAC-SHA256 under the shared secret of these lines joined by
`\n`: `v1.1`, `channel`, `conversation.id`, `channelMessageId`, `sender.providerUserId`, `sender.workspace`,
`sender.gatewayId`, `action.askId`, `action.version`, `action.actionId`, `action.reason`, `text` (a missing value is an
empty line). `ChannelSignature.Verify` checks it in constant time. Never commit the secret; supply it through the
environment or user-secrets.

**Trust.** Antiphon applies ask traffic (an `action`, a command replying to an ask, `/link <code>`) only from a gateway id
it trusts (`Asks:Chat:Gateways:<gatewayId>`), with a valid signature when it holds that gateway's secret, and only from a
provider user linked to an Antiphon login. Everything else in the inbound message flow is unchanged. Restrict who can
produce to `channels.inbound` with Kafka ACLs per gateway principal.

**Shipped adapters.** Slack renders Block Kit buttons (`action_id` `ask:<actionId>`, `value` `<askId>|<version>|<actionId>`),
edits with `chat.update`, and turns `block_actions` interactive envelopes into `action` messages
(`channelMessageId` `action:<message ts>:<action ts>`). Telegram renders an inline keyboard (`callback_data`
`ask:<askId N>:<version>:<actionId>`, at most 64 bytes), edits with `editMessageText`, turns `callback_query` updates into
`action` messages (`channelMessageId` `cb:<callback id>`) and answers the callback.
**Delivery receipts (phase 4).** After a gateway posts or edits the message for an ask (a reply with `ask`), it reports the
message's id back on `channels.inbound` as a `ChannelMessage` from itself (`author.isSelf: true`), with no text and a
`receipt { askId, version, channelMessageId }` field. Its `channelMessageId` is `receipt:<askId>:<version>:<message id>`.
It is stamped and signed like any inbound message, and the signed lines gain `receipt`, `receipt.askId`, `receipt.version`
and `receipt.channelMessageId` after `text`, so a message without a receipt signs as before. Antiphon takes a receipt only
from a trusted gateway (with a valid signature when it holds that gateway's secret). It records the id on that
conversation's copy of the ask, so later versions carry it as `editMessageId` and edit the message in place, even after
the gateway restarted and forgot its own map. The gateway library's outbound does this when `AntiphonGateway:GatewayId` is
set (`GatewayOutboundService`). A gateway that sends no receipts still works: Antiphon then learns a copy's id from the
first press on it.

**Microsoft Teams (phase 4).** `Antiphon.Messaging.Teams` renders an ask as an Adaptive Card.
- Each action is an `Action.Submit` with data `{ antiphonAsk, version, actionId }`. When an action needs a reason, the card
  has a `reason` text input.
- It updates the card with `PUT /v3/conversations/{id}/activities/{activityId}`.
- A submit (or an `adaptiveCard/action` invoke) becomes an `action` message whose `replyTo` is the card's activity.
- The sender is the Azure AD object id, and `workspace` is the tenant.

The host's messaging endpoint must validate the Bot Framework JWT before it hands an activity to the adapter.

## Enums

Serialized as PascalCase names (`"Group"`, `"Answer"`, `"Image"`), not integers.

Unknown names are **not** a hard failure. A tolerant reader maps them to a declared
sentinel so adding an enum member is a minor change:

| Enum | Sentinel |
|---|---|
| `AttachmentKind` | `Other` |
| `ChannelReplyKind` | `Answer` |
| `ConversationKind` | `Group` |

Unknown **properties** are ignored. Nulls are written (not omitted).

## Attachments

`Attachment.Content` and `OutboundAttachment.Content` are `byte[]` on the CLR and
**base64 strings** on the wire (`contentEncoding: base64` in the schema). The 20 MB bus
cap is the serialized size, so raw attachment bytes must stay under ~14 MB.

`Attachment.InlineLimitBytes` (optional, CARD-1799) is set by a gateway that kept an attachment
metadata-only because the file is larger than its inline cap; the value is that cap in bytes.
The server then names the file, its size and the limit in the agent note. Leave it null for an
inlined file or a failed download.

## Compatibility

Wire contract is additive-only within a major. New optional properties and new enum
members are minor. Removing/renaming a property, changing a type, making an optional
field required, changing a topic name or key, or changing the meaning of `Channel` /
`Conversation.Id` / `ChannelMessageId` / `ReplyHandle` is major — and a major ships on
new topic names.

JSON is camelCase (`JsonSerializerDefaults.Web`). The canonical .NET options live in
`Antiphon.Messaging.MessagingJson`.
