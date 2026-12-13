# CARD-2405 — review-only ask inbound is already on master

Date: 2026-12-13. Base: `origin/master` `c9089224cf46eb96d91ed902000a761e8b54ff66` (fetched this run). Card: CARD-2405, Backlog, external GitHub #225 (still open, label `status:review`; this pass did not comment, label, or close it). No source edit. No build and no test run.

Verdict: every acceptance point is met on that master tip. The card can close Done. The mechanism landed in `568ef96c3480a748dbc1275783bf9e7ac9f4e2fa` (`feat(asks): read ask chat traffic without the agent channel bridge (#225)`, 2026-12-10) and is an ancestor of `c9089224`. `git log 568ef96..c9089224` does not touch `AskInboundHostedService.cs`, `ReviewOnlyComposition.cs`, `ReviewOnlyStartupCompositionTests.cs`, `ReviewEndToEndApiTests.AskInbound.cs`, or `AskEndpoints.cs`.

The ask behaviours (`/link` reply, outbound produce, button act, in-place edit, receipt message id, smoke-test hops) were already in the asks service from #183 (`155484f2aaf3`, `2014477118b3`, `7723b88ccadf`). #225 hosts a consumer that feeds that same `AskChatService.HandleInboundAsync` when the agent channel bridge does not run.

## Acceptance

On a review-only host with a trusted, signed gateway and `ChannelBridge:Enabled=false`:

| Point | Verdict | Evidence |
|---|---|---|
| `/link <code>` links the account and the bot answers "Linked to Antiphon as \<login\>" | met | Consumer calls `AskChatService.HandleInboundAsync` (`server/Application/Services/AskInboundHostedService.cs:91-98`, `568ef96`). Link reply is `AskChatService.cs:257-260` (`7723b88ccadf`). Committed test `ReviewEndToEndApiTests.AskInbound.cs:62-68` (`568ef96`) asserts `Linked to Antiphon as lee.` |
| An open `review-gate` ask then reaches that account on `channels.outbound` | met | After a successful link, `LinkAsync` calls `RouteAsync` (`AskChatService.cs:260`, `155484f2aaf3`). `SendAsync` calls `IAntiphonMessagingProducer.SendAsync` (`AskChatService.cs:700-705`, `155484f2aaf3`), which produces to `OutboundTopic` (`src/Antiphon.Messaging.Client/KafkaAntiphonMessagingProducer.cs:26-35`, `a435246d323f`). That path does not use `ChannelOutboundHostedService`. The ask sweep stays registered in review-only mode (`AntiphonComposition.cs:1041`; it is not in `RunnerServices` or `AgentChannelServices`). Test `AskInbound.cs:70-74`. |
| A button press applies as the linked login, and the message is edited in place | met | `ActAsync` runs `AskService.ActAsync` as `link.Login` (`AskChatService.cs:304-308`, `155484f2aaf3`). A changed copy is sent with `EditMessageId = delivery.ChannelMessageId` (`AskChatService.cs:517-523`, `155484f2aaf3`). Test `AskInbound.cs:82-91` (accept as lee, `EditMessageId` equals the posted ts, gate `decidedBy` is lee). |
| A gateway delivery receipt sets the delivery's message id | met | `HandleReceiptAsync` writes `receipt.ChannelMessageId` (`AskChatService.cs:224-230`, `2014477118b3`). The consumer commits the offset after that returns (`AskInboundHostedService.cs:71-72`, `568ef96`). Test `AskInbound.cs:76-80`. |
| A message that is not ask traffic is acknowledged and dropped, with no `ChatChannel` row | met | Non-ask returns false from `HandleInboundAsync` (`AskChatService.cs:168-169`) and is logged at Debug (`AskInboundHostedService.cs:95-97`, `568ef96`), then acknowledged as `ignored` (`AskInboundHostedService.cs:72`). The consumer has no `ChatChannel` or `ChannelInbound` write. Those writes live only on the bridge, after ask traffic returns false (`ChannelBridgeService.cs:172-207`, upsert at `:192`). Test `AskInbound.cs:93-100` expects zero `ChatChannels` for that conversation and no reply. |
| `ReviewOnlyStartupCompositionTests` lists the new consumer and still excludes `ChannelBridgeService`, `ChannelOutboundHostedService`, and `InboundUnconsumedEventConsumer` | met | `tests/Antiphon.Tests/Application/ReviewOnlyStartupCompositionTests.cs:52-68` (`568ef96`): contain `AskInboundHostedService`, not those three, own keyed consumer `asks-inbound`. Production registration: `AntiphonComposition.cs:1462-1479` (`568ef96`) when `ShouldHost` (`AskInboundHostedService.cs:42-46`) and the bridge is not running. Review-only removes `AgentChannelServices` even with messaging on (`ReviewOnlyComposition.cs:69-79` and `:102-106`, exclusion union at `:105` from `568ef96`; the three types were already the agent-channel set in `dc5b6b2c5a48`). Messaging off still removes `AskInboundHostedService` with the other broker services (`ReviewOnlyComposition.cs:61-67`, `:107-110`). |
| `antiphon asks smoke-test` passes every hop up to `inbound` | met | Hops are `settings`, `link`, `gateway`, `open`, `outbound`, `receipt`, `inbound` (`AskChatService.cs:356-409`, receipt and inbound hops `7723b88ccadf`). `receipt` is ok only when every delivery has `ChannelMessageId`, which the consumer sets from the gateway receipt. `inbound` is the manual "press It works / reply /ok" hop and is recorded ok once that wait finishes (`AskChatService.cs:409`). Grill test `ReviewEndToEndApiTests.AskGrill.cs:237-278` asserts all seven hops ok, including `inbound`, when the signed receipt arrives. The CLI posts `POST /api/asks/smoke-test` and prints pass/fail (`scripts/lib/Antiphon.Nightly/AsksCli.cs:173-182`). |

## Optional, same area

Met. Admin-only `POST /api/asks/links` is `AskEndpoints.cs:50-58` (`568ef96`): `ReviewService.IsCredentialAdmin`, else `403 ask_link_admin_required`. `AddLinkByAdminAsync` (`AskChatService.cs:75-113`, `568ef96`) requires a gateway in `Asks:Chat:Gateways`, records an `admin-link` receipt, and routes open asks. Test `AskInbound.cs:113-165`.

## Switch

`Asks:Chat:Inbound:Enabled` defaults true (`AskSettings.cs:151-154`, `568ef96`). `ShouldHost` is true only when the bridge is not running and `Asks:Enabled`, `Asks:Chat:Enabled`, and `Asks:Chat:Inbound:Enabled` are on. The consumer group is `AntiphonMessaging:ConsumerGroup` + `-asks` (`AskInboundHostedService.cs:39`, `AntiphonComposition.cs:1475`), so it does not commit the bridge's offsets. Trust rules are unchanged: gateway allowlist, HMAC when the gateway has a secret, receipt de-duplication, linked-account act (`AskChatService.cs:173-206`). Untrusted or unsigned traffic logs the existing warnings (`AskChatService.cs:176-177`, `:181-183`, `:219-220`).

## In-flight overlap

None. There is no remaining slice. The landed files are the ask consumer, ask chat service, review-only composition, ask endpoints, and their tests. They do not include `RunnerTerminalSession.cs`, `AgentSessionService.cs`, `AgentTaskDispatcher*.cs`, `PhoneHome*`, `HostStats*`, `ReviewIdentity*`, `ReviewViewer.cs`, `CurrentUserMiddleware.cs`, `ReviewService` `RefreshAsync` / `RequestRoundAsync` / `DecideAsync` / `SyncThreadsAsync`, `ReviewFixVerifier`, `ReviewThreadSync`, `ICodeHost`, or `ReviewCheck` / `ReviewCheckParser` / `FileConventions` / `ReviewCatalogue`.

## Not done, noted

None. No fix.

## Remaining uncertainties

- The named tests were not executed in this pass. The verdict is the source and the committed test text on `c9089224`.
- GitHub #225 is still open. Closing CARD-2405 does not by itself close that issue.
- The smoke-test `inbound` hop does not press the button itself. Button apply is the separate acceptance point above, covered by the consumer test.
