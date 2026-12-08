# Antiphon.Messaging.Teams

Microsoft Teams `IChannelAdapter` (a Bot Framework bot) for the Antiphon messaging bus, contract v1.1 (GitHub #183 phase 4).
Pair it with `Antiphon.Messaging.Gateway` to run a Teams gateway.

**Status: a library only.** The grill on #183 (CARD-2339, Q8) kept Teams a library for now: it is not hosted in
`Antiphon.Messaging.Service`, because hosting needs Bot Framework token validation of inbound activities. Reopen when a Teams
tenant needs it; Slack is the supported chat app for asks ([docs/messaging/slack-setup.md](../../docs/messaging/slack-setup.md)).

- **Inbound:** Teams posts activities to your bot's messaging endpoint. Your host must validate the request's Bot Framework JWT
  (the `Authorization` header, against the Bot Framework OpenID metadata) and then call `AcceptActivityAsync(json)`.
  `ReceiveAsync` yields the normalized messages. Text has the bot's `<at>` mention stripped. An Adaptive Card `Action.Submit`
  (or an `adaptiveCard/action` invoke) on an ask's card becomes `ChannelMessage.Action`, with the card's `reason` input. The
  sender is the user's Azure AD object id, and the workspace is the tenant id. `Teams:AllowedTenantIds` fails closed when it is
  set.
- **Outbound:** a reply is a markdown message. An ask (`ChannelReply.Ask`) becomes an Adaptive Card:
  - one `Action.Submit` per action, with data `{ antiphonAsk, version, actionId }`;
  - a reason box when an action needs a reason.

  A newer version of the ask updates the card in place (`PUT /v3/conversations/{id}/activities/{activityId}`). It uses
  `EditMessageId`, else the card this adapter posted. The gateway reports each posted card's id back as a delivery receipt.
- **Credentials:** `Teams:AppId` and `Teams:AppPassword` (client credentials; never commit the secret). Also `Teams:TokenUrl` and
  `Teams:ServiceUrl`, used for a conversation the adapter has not heard from yet.

The adapter is tested against a fake Bot Framework (`tests/Antiphon.Messaging.Tests/FakeTeams`). It has not been run against a
real tenant. JWT validation of inbound activities is the host's job and is not part of this package yet.

## Versioning and compatibility

The same as the other `Antiphon.Messaging*` packages: lock-step versions (`Messaging.Pack.props`), an additive-only wire contract
within a major, and the public API pinned by `PublicAPI.Shipped.txt`.
