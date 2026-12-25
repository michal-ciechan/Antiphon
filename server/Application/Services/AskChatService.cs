using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Antiphon.Messaging;
using Antiphon.Messaging.Client;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// GitHub #183 phase 2 (docs/features/015-actionable-asks/design.md): asks over chat through the messaging bus (contract v1.1).
/// <list type="bullet">
/// <item><b>Identity linking:</b> the inbox shows a one-time code; the person sends <c>/link &lt;code&gt;</c> from the chat account and
/// the account is linked to their login (listed, toggled and revoked through the API, the inbox and the CLI).</item>
/// <item><b>Router:</b> each open ask of a chat kind goes to every enabled linked account of its recipients (once per conversation),
/// with its actions; a newer version edits the message in place (the reply names the ask and the earlier message), and the agent's
/// replies are posted in its thread. Answering anywhere updates every copy.</item>
/// <item><b>Inbound:</b> a button press (<see cref="ChannelMessage.Action"/>) or a command replying to an ask's message, from a trusted
/// gateway (and signed when that gateway has a secret), de-duplicated by provider message id, is applied by
/// <see cref="AskService.ActAsync"/> in a scope whose viewer is the linked login, so the recipient and subject checks of the API apply.
/// An unlinked sender is told how to link; risky actions (UI-only, admin-marked, spend above the limit) reply with a link to confirm
/// in Antiphon. Every refusal is in the ask's thread.</item>
/// </list>
/// </summary>
public sealed class AskChatService(
    IAskChatStore store,
    IAskStore asks,
    IServiceScopeFactory scopes,
    IAntiphonMessagingProducer producer,
    IOptions<AskSettings> settings,
    IOptions<ReviewSettings> reviewSettings,
    TimeProvider time,
    ILogger<AskChatService> logger)
{
    public const string LinkCommand = "/link";

    /// <summary>Where a person gets a link code (the grill's Q3: Antiphon has no Profile page; chat texts must say this).</summary>
    public const string ChatAccountsPlace = "Inbox > Chat accounts";
    private const string CodeAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    private const int CodeLength = 8;
    private const int MaxChatText = 3800;

    private AskChatSettings Chat => settings.Value.Chat;

    // ---- identity linking ----

    /// <summary>A new one-time code for <paramref name="login"/>; the raw code is returned once and only its hash is kept.</summary>
    public async Task<ChatLinkCodeDto> CreateCodeAsync(string login, CancellationToken ct)
    {
        var code = new string(RandomNumberGenerator.GetItems(CodeAlphabet.AsSpan(), CodeLength));
        var now = Now();
        var expires = now.AddMinutes(Math.Clamp(Chat.LinkCodeMinutes, 1, 24 * 60));
        await store.AddCodeAsync(new ChatLinkCode { Id = Guid.NewGuid(), CodeHash = Hash(code), Login = login, CreatedAt = now, ExpiresAt = expires }, ct);
        return new ChatLinkCodeDto(code, expires,
            $"Send \"{LinkCommand} {code}\" to the Antiphon bot from the Slack or Telegram account to link, before {expires:yyyy-MM-dd HH:mm} UTC. "
            + $"The code works once; get a new one in Antiphon under {ChatAccountsPlace}.");
    }

    /// <summary>
    /// GitHub #225: an instance administrator links a chat account directly (no <c>/link</c>), for a host where a person cannot message
    /// the bot. It replaces any active link of that account, is recorded like a <c>/link</c> link (an inbound receipt with outcome
    /// <c>admin-link</c> naming the account, and a log line naming the administrator), and routes the login's open asks to it at once.
    /// The caller checks the administrator.
    /// </summary>
    public async Task<ChatLinkDto> AddLinkByAdminAsync(CreateChatLinkRequest request, string admin, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        void Require(string field, string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                errors[field] = [$"{field} is required."];
        }

        Require("provider", request.Provider);
        Require("providerUserId", request.ProviderUserId);
        Require("conversationId", request.ConversationId);
        Require("gatewayId", request.GatewayId);
        Require("login", request.Login);
        if (!string.IsNullOrWhiteSpace(request.GatewayId) && !Chat.Gateways.ContainsKey(request.GatewayId.Trim()))
            errors["gatewayId"] = [$"Gateway {request.GatewayId.Trim()} is not in Asks:Chat:Gateways; presses and receipts from it would be dropped."];
        if (errors.Count > 0)
            throw new ValidationException(errors);
        if (!Chat.Enabled)
            throw new ConflictException("Asks:Chat:Enabled is off, so no ask is delivered to chat.", "ask_chat_disabled");

        var conversation = request.ConversationId.Trim();
        var link = new ChatIdentityLink
        {
            Id = Guid.NewGuid(), Provider = request.Provider.Trim(), Workspace = request.Workspace?.Trim() ?? "",
            ProviderUserId = request.ProviderUserId.Trim(), DisplayName = string.IsNullOrWhiteSpace(request.DisplayName) ? null : request.DisplayName.Trim(),
            Login = request.Login.Trim(), ConversationId = conversation, ReplyHandle = conversation, GatewayId = request.GatewayId.Trim(),
            Enabled = true, CreatedAt = Now(),
        };
        await store.AddLinkAsync(link, admin, ct);
        await store.TryAddReceiptAsync(new AskInboundReceipt
        {
            Id = Guid.NewGuid(), Provider = link.Provider, ConversationId = conversation, ProviderMessageId = $"admin-link:{link.Id:N}",
            GatewayId = link.GatewayId, ProviderUserId = link.ProviderUserId, Outcome = "admin-link", ReceivedAt = link.CreatedAt,
        }, ct);
        logger.LogInformation("Linked {Provider} account {ProviderUser} to {Login} by administrator {Admin} (no /link)", link.Provider,
            link.ProviderUserId, link.Login, admin);
        await RouteAsync(ct);
        return ToDto(link);
    }

    public async Task<IReadOnlyList<ChatLinkDto>> ListLinksAsync(string login, bool includeRevoked, CancellationToken ct) =>
        (await store.ListLinksAsync(login, includeRevoked, ct)).Select(ToDto).ToList();

    public async Task<ChatLinkDto> SetEnabledAsync(Guid id, string login, bool enabled, CancellationToken ct)
    {
        if (!await store.UpdateLinkAsync(id, login, enabled, revoke: false, Now(), ct))
            throw new NotFoundException("Chat link", id);
        return (await ListLinksAsync(login, includeRevoked: false, ct)).Single(l => l.Id == id);
    }

    public async Task RevokeAsync(Guid id, string login, CancellationToken ct)
    {
        if (!await store.UpdateLinkAsync(id, login, enabled: null, revoke: true, Now(), ct))
            throw new NotFoundException("Chat link", id);
        logger.LogInformation("Chat link {Link} revoked by {Login}", id, login);
    }

    // ---- inbound ----

    /// <summary>
    /// Handles an inbound message when it is ask traffic (an action callback, <c>/link</c>, or a command or reply on an ask's message);
    /// false leaves it to the agent routing of the channel bridge. Ask traffic from an untrusted gateway is dropped (true, nothing done).
    /// </summary>
    public async Task<bool> HandleInboundAsync(ChannelMessage message, CancellationToken ct)
    {
        if (Chat.Enabled && message.Receipt is { } delivered)
            return await HandleReceiptAsync(message, delivered, ct);
        if (!Chat.Enabled || message.Author.IsSelf)
            return false;
        var text = message.Text?.Trim() ?? "";
        var isLink = IsLinkCommand(text);
        Guid? askId = null;
        if (message.Action is { } action)
        {
            if (!Guid.TryParse(action.AskId, out var parsed))
                return false;
            askId = parsed;
        }
        else if (!isLink)
        {
            AskDelivery? delivery = null;
            if (message.ReplyTo is { } replyTo)
                delivery = await store.FindDeliveryByMessageAsync(message.Channel, message.Conversation.Id, replyTo.ChannelMessageId, ct);
            if (delivery is null && text.StartsWith('/'))
            {
                // A typed command with no reply-to: the newest open ask in this conversation, only when the command is one of its own.
                var latest = await store.FindLatestOpenDeliveryAsync(message.Channel, message.Conversation.Id, ct);
                if (latest is not null && await asks.FindAsync(latest.AskId, tracked: false, ct) is { } open
                    && AskActions.Parse(text, null, null, AskService.Actions(open)) is not (AskCommand.Unknown or AskCommand.Prompt))
                    delivery = latest;
            }

            if (delivery is null)
                return false;
            askId = delivery.AskId;
        }

        // From here it is ask traffic: only a trusted gateway's (and, with a secret, a signed) message is looked at.
        var gatewayId = message.Sender?.GatewayId;
        if (gatewayId is null || !Chat.Gateways.TryGetValue(gatewayId, out var gateway))
        {
            logger.LogWarning("Dropped ask traffic on {Provider} from an untrusted gateway ({Gateway})", message.Channel, gatewayId ?? "none");
            return true;
        }

        if (!string.IsNullOrEmpty(gateway?.Secret) && !ChannelSignature.Verify(message, gateway.Secret))
        {
            logger.LogWarning("Dropped ask traffic on {Provider} from gateway {Gateway}: the signature does not match", message.Channel, gatewayId);
            return true;
        }

        var sender = message.Sender!;
        var receipt = new AskInboundReceipt
        {
            Id = Guid.NewGuid(), Provider = message.Channel, ConversationId = message.Conversation.Id, ProviderMessageId = message.ChannelMessageId,
            GatewayId = gatewayId, ProviderUserId = sender.ProviderUserId, AskId = askId, Outcome = isLink ? "link" : "action", ReceivedAt = Now(),
        };
        if (!await store.TryAddReceiptAsync(receipt, ct))
        {
            logger.LogInformation("Ignored a repeated {Provider} message {MessageId}", message.Channel, message.ChannelMessageId);
            return true;
        }

        if (isLink)
        {
            await LinkAsync(message, sender, text, ct);
            return true;
        }

        await ActAsync(message, sender, askId!.Value, text, ct);
        return true;
    }

    /// <summary>
    /// Phase 4: a gateway's delivery receipt, from a trusted gateway (signed when it has a secret): the copy of the ask in that
    /// conversation learns its message id, so later versions edit it even after the gateway restarted. Always handled (true).
    /// </summary>
    private async Task<bool> HandleReceiptAsync(ChannelMessage message, ChannelDeliveryReceipt receipt, CancellationToken ct)
    {
        var gatewayId = message.Sender?.GatewayId;
        if (gatewayId is null || !Chat.Gateways.TryGetValue(gatewayId, out var gateway)
            || (!string.IsNullOrEmpty(gateway?.Secret) && !ChannelSignature.Verify(message, gateway.Secret)))
        {
            logger.LogWarning("Dropped a delivery receipt on {Provider} from an untrusted or unsigned gateway ({Gateway})", message.Channel,
                gatewayId ?? "none");
            return true;
        }

        if (!Guid.TryParse(receipt.AskId, out var askId) || string.IsNullOrWhiteSpace(receipt.ChannelMessageId))
            return true;
        var delivery = await store.FindDeliveryAsync(askId, message.Channel, message.Conversation.Id, ct);
        if (delivery is null)
            return true;
        if (delivery.ChannelMessageId != receipt.ChannelMessageId)
            await store.UpdateDeliveryAsync(delivery.Id, 0, 0, null, receipt.ChannelMessageId, Now(), ct);
        return true;
    }

    private async Task LinkAsync(ChannelMessage message, VerifiedSender sender, string text, CancellationToken ct)
    {
        var code = text.Length > LinkCommand.Length ? text[LinkCommand.Length..].Trim().ToUpperInvariant() : "";
        var claimed = code.Length == 0 ? null : await store.ClaimCodeAsync(Hash(code), Now(), ct);
        if (claimed is null)
        {
            await ReplyAsync(message,
                $"That link code is unknown, used or expired. Get a new one in Antiphon under {ChatAccountsPlace} ({InboxLink()}, Link a chat account) and send {LinkCommand} <code> here.",
                ct);
            return;
        }

        var link = new ChatIdentityLink
        {
            Id = Guid.NewGuid(), Provider = message.Channel, Workspace = sender.Workspace ?? "", ProviderUserId = sender.ProviderUserId,
            DisplayName = sender.DisplayName ?? message.Author.DisplayName ?? message.Author.Username, Login = claimed.Login,
            ConversationId = message.Conversation.Kind == ConversationKind.Direct ? message.Conversation.Id : sender.ProviderUserId,
            ReplyHandle = message.Conversation.Kind == ConversationKind.Direct ? message.Conversation.Id : null,
            GatewayId = sender.GatewayId, Enabled = true, CreatedAt = Now(),
        };
        await store.AddLinkAsync(link, claimed.Login, ct);
        await store.SetCodeLinkAsync(claimed.Id, link.Id, ct);
        logger.LogInformation("Linked {Provider} account {ProviderUser} to {Login}", link.Provider, link.ProviderUserId, link.Login);
        await ReplyAsync(message,
            $"Linked to Antiphon as {claimed.Login}. Asks for {claimed.Login} come here; pause or revoke it in Antiphon under {ChatAccountsPlace} or with `antiphon asks unlink`.",
            ct);
        await RouteAsync(ct);
    }

    private async Task ActAsync(ChannelMessage message, VerifiedSender sender, Guid askId, string text, CancellationToken ct)
    {
        var who = $"{message.Channel}:{sender.ProviderUserId}";
        var ask = await asks.FindAsync(askId, tracked: false, ct);
        if (ask is null)
        {
            await ReplyAsync(message, "That ask no longer exists.", ct);
            return;
        }

        var actionId = message.Action?.ActionId;
        var reason = message.Action?.Reason;
        var commandText = message.Action is null ? text : null;
        var link = await store.FindActiveLinkAsync(message.Channel, sender.Workspace ?? "", sender.ProviderUserId, ct);
        if (link is null)
        {
            var refusal = $"This {Provider(message.Channel)} account is not linked to an Antiphon login, so nothing was done. "
                          + $"In Antiphon, open {ChatAccountsPlace} ({InboxLink()}), choose Link a chat account, and send {LinkCommand} <code> here.";
            await asks.AppendAsync(ask.Id, Refusal(who, message.Channel, refusal, actionId), ct);
            await ReplyAsync(message, refusal, ct);
            return;
        }

        // The message this conversation shows for the ask: learnt from the callback, so later versions edit it in place.
        var delivery = await store.FindDeliveryAsync(ask.Id, message.Channel, message.Conversation.Id, ct);
        if (delivery is { ChannelMessageId: null } && message.ReplyTo?.ChannelMessageId is { } shown)
            await store.UpdateDeliveryAsync(delivery.Id, 0, 0, null, shown, Now(), ct);

        var command = AskActions.Parse(commandText, actionId, reason, AskService.Actions(ask));
        if (command is AskCommand.Act act && Risky(ask, act.Action) is { } why)
        {
            var refusal = $"{act.Action.Command.Split(' ')[0]} on this ask is confirmed in Antiphon, not from chat ({why}): {ask.SubjectLink ?? InboxLink()}";
            await asks.AppendAsync(ask.Id, Refusal(link.Login, message.Channel, refusal, act.Action.Id), ct);
            await ReplyAsync(message, refusal, ct);
            return;
        }

        string reply;
        AskDto? after = null;
        try
        {
            var known = reviewSettings.Value.Viewers.TryGetValue(link.Login, out var configured) ? configured : null;
            var viewer = new ReviewViewer(link.Login, known?.DisplayName ?? link.DisplayName, known?.Teams ?? []) { LoginSource = "chat link" };
            await using var scope = ReviewSystemViewer.CreateScope(scopes, viewer);
            var result = await scope.ServiceProvider.GetRequiredService<AskService>().ActAsync(ask.Id, link.Login,
                new AskActRequest(commandText, actionId, reason, message.Action?.Version, message.Channel), requireScope: null, ct);
            after = result.Ask;
            reply = result.Reply;
            if (command is AskCommand.Explain or AskCommand.Prompt
                && after.Thread.LastOrDefault(t => t.Kind == "prompt" && string.Equals(t.Author, link.Login, StringComparison.OrdinalIgnoreCase)) is { } prompt
                && after.Thread.FirstOrDefault(t => t.Kind == "reply" && t.Seq > prompt.Seq) is { } answer)
                reply = $"Explanation ({answer.Author}): {answer.Text}";
        }
        catch (HttpException e) when (e.StatusCode is 400 or 403 or 404 or 409)
        {
            reply = e.Message;
        }

        // The person who asked here got the answer inline; the router relays it only to the other copies.
        if (after is not null && delivery is not null)
            await store.UpdateDeliveryAsync(delivery.Id, 0, after.Thread.Count == 0 ? 0 : after.Thread.Max(t => t.Seq), null, null, Now(), ct);
        await ReplyAsync(message, reply, ct);
        await RouteAskAsync(ask.Id, ct);
    }

    /// <summary>Why the action is too risky for chat (provisional decision), or null.</summary>
    private string? Risky(Ask ask, AskActionDto action)
    {
        if (action.UiOnly)
            return ask.Kind == AskKinds.ReviewGate ? "it merges the pull request" : "it is marked UI-only";
        if (Chat.UiOnlyActions.Any(a => string.Equals(a, $"{ask.Kind}:{action.Id}", StringComparison.OrdinalIgnoreCase)))
            return "an admin marked it UI-only";
        if (AskService.Data(ask).GetValueOrDefault("amount") is { } amount
            && decimal.TryParse(amount, NumberStyles.Number, CultureInfo.InvariantCulture, out var spend) && spend > Chat.MaxChatSpend)
            return $"the spend {spend.ToString(CultureInfo.InvariantCulture)} is above the chat limit of {Chat.MaxChatSpend.ToString(CultureInfo.InvariantCulture)}";
        return null;
    }

    // ---- the smoke test (the grill's Q8) ----

    /// <summary>
    /// <c>POST /api/asks/smoke-test</c> (<c>antiphon asks smoke-test</c>): checks the settings, the viewer's linked chat account and its
    /// gateway, opens a test ask to the viewer, produces it to <c>channels.outbound</c>, and waits up to <paramref name="waitSeconds"/>
    /// for the gateway's delivery receipt on <c>channels.inbound</c>. Each hop says what it saw or what to fix. Pressing the test ask's
    /// button in chat checks the way back.
    /// </summary>
    public async Task<AskSmokeTestDto> SmokeTestAsync(string login, int? waitSeconds, CancellationToken ct)
    {
        var hops = new List<AskSmokeHopDto>();
        AskSmokeTestDto Done(Guid? id) => new(hops.All(h => h.Ok), id, hops);
        await using var scope = ReviewSystemViewer.CreateScope(scopes, AskService.System);
        var service = scope.ServiceProvider.GetRequiredService<AskService>();
        var problems = service.SelfCheck();
        hops.Add(new("settings", problems.Count == 0, problems.Count == 0 ? "The ask and chat settings are complete." : string.Join(" ", problems)));
        if (!Chat.Enabled)
            return Done(null);

        var links = (await store.ListActiveLinksAsync([login], ct)).Where(l => l.Enabled).ToList();
        if (links.Count == 0)
        {
            hops.Add(new("link", false,
                $"{login} has no linked chat account with delivery on. In Antiphon, open {ChatAccountsPlace}, choose Link a chat account, and send {LinkCommand} <code> to the bot."));
            return Done(null);
        }

        hops.Add(new("link", true, string.Join("; ", links.Select(l => $"{l.Provider} account {l.DisplayName ?? l.ProviderUserId} (conversation {l.ConversationId})"))));
        var gateways = links.Select(l => l.GatewayId ?? "").Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var untrusted = gateways.Where(g => g.Length == 0 || !Chat.Gateways.ContainsKey(g)).ToList();
        var unsigned = gateways.Except(untrusted).Where(g => string.IsNullOrWhiteSpace(Chat.Gateways[g]?.Secret)).ToList();
        hops.Add(new("gateway", untrusted.Count == 0,
            untrusted.Count > 0
                ? $"Linked through gateway {string.Join(", ", untrusted.Select(g => g.Length == 0 ? "(none)" : g))}, which is not in Asks:Chat:Gateways: presses and receipts from it are dropped."
                : $"Gateway {string.Join(", ", gateways)} is trusted" + (unsigned.Count > 0 ? $", unsigned ({string.Join(", ", unsigned)} has no Secret)." : ", with a signing secret.")));

        var opened = await service.OpenAsync(new OpenAskRequest(
            AskKinds.AgentQuestion, "smoke-test", login, InboxLink(), "Antiphon smoke test",
            $"A test ask from `antiphon asks smoke-test`, run by {login} at {Now():yyyy-MM-dd HH:mm} UTC. Press It works (or reply /ok) to check the way back.",
            AskActions.AgentQuestion([new CreateAskOption("ok", "It works")]), [new AskRecipientDto(login, "ran the smoke test")],
            $"smoke-test:{Guid.NewGuid():D}", login, AllowsPrompt: false, new Dictionary<string, string?> { ["smokeTest"] = "true" }, TimeSpan.FromMinutes(30)), ct);
        hops.Add(new("open", true, $"Opened test ask {opened.Id:D} (agent-question, sent at once; it expires in 30 minutes)."));

        await RouteAskAsync(opened.Id, ct);
        var deliveries = await store.ListDeliveriesAsync(opened.Id, ct);
        hops.Add(new("outbound", deliveries.Count > 0, deliveries.Count > 0
            ? $"Produced to the outbound topic for {string.Join(", ", deliveries.Select(d => $"{d.Provider}:{d.ConversationId}"))}."
            : Chat.Kinds.Contains(AskKinds.AgentQuestion, StringComparer.OrdinalIgnoreCase)
                ? "Nothing was produced: the messaging producer failed (see the server log for the Kafka error and check AntiphonMessaging:BootstrapServers)."
                : "Nothing was produced: agent-question is not in Asks:Chat:Kinds."));
        if (deliveries.Count == 0)
            return Done(opened.Id);

        var deadline = time.GetUtcNow() + TimeSpan.FromSeconds(Math.Clamp(waitSeconds ?? 20, 0, 120));
        IReadOnlyList<AskDelivery> current;
        while (true)
        {
            current = await store.ListDeliveriesAsync(opened.Id, ct);
            if (current.All(d => d.ChannelMessageId is not null) || time.GetUtcNow() >= deadline)
                break;
            await Task.Delay(TimeSpan.FromMilliseconds(500), time, ct);
        }

        var missing = current.Where(d => d.ChannelMessageId is null).ToList();
        hops.Add(new("receipt", missing.Count == 0, missing.Count == 0
            ? $"The gateway posted it ({string.Join(", ", current.Select(d => $"{d.Provider} message {d.ChannelMessageId}"))}) and its delivery receipt came back on the inbound topic."
            : $"No delivery receipt from the gateway for {string.Join(", ", missing.Select(d => $"{d.Provider}:{d.ConversationId}"))} yet: check the gateway is running, "
              + "consumes the outbound topic (Kafka settings), posts to the provider (its log), and stamps AntiphonGateway:GatewayId with the signing secret Antiphon trusts."));
        hops.Add(new("inbound", true, $"Manual: press It works on the test message (or reply /ok); `antiphon asks show {opened.Id:D}` then shows it answered."));
        return Done(opened.Id);
    }

    // ---- the router ----

    /// <summary>One pass: deliver new asks to linked accounts, edit the copies of changed ones, relay the agent's replies.</summary>
    public async Task<int> RouteAsync(CancellationToken ct)
    {
        if (!Chat.Enabled)
            return 0;
        var ids = await store.ListAsksToRouteAsync(Chat.Kinds, 100, ct);
        // Phase 4: release the low-urgency asks of people out of quiet hours and due a digest, with one digest message each.
        var (released, changes) = await DigestAsync(ids, ct);
        foreach (var id in ids)
            changes += await RouteAskAsync(id, ct, released);
        return changes;
    }

    /// <summary>Brings every chat copy of the ask up to date; returns how many messages it sent.</summary>
    public Task<int> RouteAskAsync(Guid askId, CancellationToken ct) => RouteAskAsync(askId, ct, released: null);

    /// <summary>
    /// <paramref name="released"/>: the people with quiet hours or digests whose low-urgency asks may go out now (they just got their
    /// digest). Anyone else with those preferences gets a new low-urgency copy only from the sweep's next digest; copies already sent
    /// are always kept up to date.
    /// </summary>
    private async Task<int> RouteAskAsync(Guid askId, CancellationToken ct, IReadOnlySet<string>? released)
    {
        if (!Chat.Enabled)
            return 0;
        var ask = await asks.FindAsync(askId, tracked: false, ct);
        if (ask is null)
            return 0;
        var deliveries = await store.ListDeliveriesAsync(ask.Id, ct);
        var targets = new List<ChatIdentityLink>();
        var digestOnly = IsDigestOnly(ask);
        if (ask.State == AskState.Open && Chat.Kinds.Contains(ask.Kind, StringComparer.OrdinalIgnoreCase))
        {
            var recipients = ask.Recipients.Select(r => r.Login).ToList();
            var links = await store.ListActiveLinksAsync(recipients, ct);
            var waiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (digestOnly)
            {
                // The grill's Q5: a digest-only author sees the finding only in a digest, so it waits for the next one.
                foreach (var login in recipients.Where(l => released?.Contains(l) != true))
                    waiting.Add(login);
            }
            else if (!settings.Value.Digest.IsImmediate(ask.Kind))
            {
                foreach (var preference in await asks.ListPreferencesAsync(recipients, ct))
                {
                    if (AskQuietHours.UsesDigest(preference) && released?.Contains(preference.Login) != true)
                        waiting.Add(preference.Login);
                }
            }

            targets = links.Where(l => l.Enabled && !waiting.Contains(l.Login))
                .GroupBy(l => (l.Provider, l.ConversationId))
                .Select(g => g.First())
                .Where(l => !deliveries.Any(d => d.Provider == l.Provider && d.ConversationId == l.ConversationId))
                .ToList();
        }

        var maxSeq = ask.Thread.Count == 0 ? 0 : ask.Thread.Max(t => t.Seq);
        var (text, actions) = Render(ask);
        var hash = Hash(text + "\n" + string.Join(",", actions.Select(a => a.Id)));
        var sent = 0;
        foreach (var link in targets)
        {
            if (digestOnly)
            {
                // Listed in the digest just sent: recorded so it is not listed again, with no message of its own to edit.
                await store.AddDeliveryAsync(new AskDelivery
                {
                    Id = Guid.NewGuid(), AskId = ask.Id, LinkId = link.Id, Login = link.Login, Provider = link.Provider, ConversationId = link.ConversationId,
                    ReplyHandle = link.ConversationId, SentVersion = ask.Version, SentSeq = maxSeq, SentHash = hash, DigestOnly = true, CreatedAt = Now(),
                    UpdatedAt = Now(),
                }, ct);
                continue;
            }

            var reply = new ChannelReply
            {
                Channel = link.Provider, ConversationId = link.ConversationId, ReplyHandle = link.ConversationId, Kind = ChannelReplyKind.Question,
                Text = text, Ask = new AskReference { Id = ask.Id.ToString("D"), Version = ask.Version }, Actions = actions,
            };
            if (!await SendAsync(reply, ct))
                continue;
            await store.AddDeliveryAsync(new AskDelivery
            {
                Id = Guid.NewGuid(), AskId = ask.Id, LinkId = link.Id, Login = link.Login, Provider = link.Provider, ConversationId = link.ConversationId,
                ReplyHandle = link.ConversationId, SentVersion = ask.Version, SentSeq = maxSeq, SentHash = hash, CreatedAt = Now(), UpdatedAt = Now(),
            }, ct);
            sent++;
        }

        foreach (var delivery in deliveries.Where(d => d.SentVersion < ask.Version))
        {
            if (delivery.DigestOnly)
            {
                await store.UpdateDeliveryAsync(delivery.Id, ask.Version, maxSeq, hash, null, Now(), ct);
                continue;
            }

            var ok = true;
            if (delivery.SentHash != hash)
            {
                ok = await SendAsync(new ChannelReply
                {
                    Channel = delivery.Provider, ConversationId = delivery.ConversationId, ReplyHandle = delivery.ReplyHandle ?? delivery.ConversationId,
                    Kind = ask.State == AskState.Open ? ChannelReplyKind.Question : ChannelReplyKind.Answer, Text = text,
                    Ask = new AskReference { Id = ask.Id.ToString("D"), Version = ask.Version }, Actions = actions,
                    EditMessageId = delivery.ChannelMessageId,
                }, ct);
                sent += ok ? 1 : 0;
            }

            // The agent's replies, and the grill's Q7 reminders (a reminder, recipients widened), go in the copy's thread.
            foreach (var line in ask.Thread.Where(t => t.Kind is "reply" or "reminder" && t.Seq > delivery.SentSeq).OrderBy(t => t.Seq))
            {
                if (line.Kind == "reminder" && ask.State != AskState.Open)
                    continue;
                ok &= await SendAsync(new ChannelReply
                {
                    Channel = delivery.Provider, ConversationId = delivery.ConversationId, ReplyHandle = delivery.ReplyHandle ?? delivery.ConversationId,
                    ReplyToMessageId = delivery.ChannelMessageId,
                    Text = Cap(line.Kind == "reminder" ? $"{line.Text} ({ask.Title})" : $"{line.Author}: {line.Text}", MaxChatText),
                }, ct);
                sent++;
            }

            if (ok)
                await store.UpdateDeliveryAsync(delivery.Id, ask.Version, maxSeq, hash, null, Now(), ct);
        }

        return sent;
    }

    /// <summary>
    /// Phase 4: quiet hours and digests. Among the open low-urgency asks of <paramref name="ids"/> (kinds not in
    /// <c>Asks:Digest:ImmediateKinds</c>), the recipients with quiet hours or a digest interval who are not holding now get one digest
    /// message per linked conversation listing the asks not yet sent there; those asks then go out as their own messages, with their
    /// actions. Returns the released logins (lower-case) and how many digests went out.
    /// </summary>
    private async Task<(IReadOnlySet<string> Released, int Sent)> DigestAsync(IReadOnlyList<Guid> ids, CancellationToken ct)
    {
        var released = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new List<Ask>();
        foreach (var id in ids)
        {
            if (await asks.FindAsync(id, tracked: false, ct) is { State: AskState.Open } ask
                && Chat.Kinds.Contains(ask.Kind, StringComparer.OrdinalIgnoreCase) && !settings.Value.Digest.IsImmediate(ask.Kind))
                pending.Add(ask);
        }

        if (pending.Count == 0)
            return (released, 0);
        var now = Now();
        bool HasDigestOnly(string login) =>
            pending.Any(a => IsDigestOnly(a) && a.Recipients.Any(r => string.Equals(r.Login, login, StringComparison.OrdinalIgnoreCase)));
        var preferences = (await asks.ListPreferencesAsync(pending.SelectMany(a => a.Recipients).Select(r => r.Login).Distinct().ToList(), ct))
            .Where(p => AskQuietHours.UsesDigest(p) || HasDigestOnly(p.Login)).ToList();
        var sent = 0;
        foreach (var preference in preferences)
        {
            var mine = pending.Where(a => a.Recipients.Any(r => string.Equals(r.Login, preference.Login, StringComparison.OrdinalIgnoreCase))).ToList();
            var links = (await store.ListActiveLinksAsync([preference.Login], ct)).Where(l => l.Enabled).GroupBy(l => (l.Provider, l.ConversationId))
                .Select(g => g.First()).ToList();
            var unsentByLink = new List<(ChatIdentityLink Link, List<Ask> Unsent)>();
            foreach (var link in links)
            {
                var unsent = new List<Ask>();
                foreach (var ask in mine)
                {
                    if (!(await store.ListDeliveriesAsync(ask.Id, ct)).Any(d => d.Provider == link.Provider && d.ConversationId == link.ConversationId))
                        unsent.Add(ask);
                }

                if (unsent.Count > 0)
                    unsentByLink.Add((link, unsent));
            }

            if (AskQuietHours.IsHolding(preference, now))
            {
                // Held: remember since when, so the release comes with a digest.
                if (unsentByLink.Count > 0 && preference.HeldSince is null)
                {
                    preference.HeldSince = now;
                    await asks.SavePreferenceAsync(preference, ct);
                }

                continue;
            }

            released.Add(preference.Login);
            // Quiet hours alone: a digest only for what was held; an ask that comes in outside them just goes out.
            // A digest-only author (the grill's Q5) always gets the digest: it is the only message their findings have.
            if (preference.DigestMinutes <= 0 && preference.HeldSince is null && !unsentByLink.Any(u => u.Unsent.Any(IsDigestOnly)))
                continue;
            var digested = false;
            foreach (var (link, unsent) in unsentByLink)
            {
                var text = new StringBuilder();
                text.Append("**Antiphon digest: ").Append(unsent.Count).Append(unsent.Count == 1 ? " ask" : " asks").Append(" for ").Append(preference.Login)
                    .Append("**\n\n");
                for (var i = 0; i < unsent.Count; i++)
                {
                    text.Append(i + 1).Append(". ").Append(unsent[i].Title);
                    if (unsent[i].SubjectLink is { } subject)
                        text.Append(" (").Append(subject).Append(')');
                    text.Append('\n');
                }

                text.Append(unsent.All(IsDigestOnly)
                    ? "\nYou get findings in digests only: answer them in Antiphon's inbox (/fixed, /wontfix <reason>, /dispute <reason>): "
                    : unsent.Any(IsDigestOnly)
                        ? "\nThe findings are listed here only (digest-only delivery); the rest follow as their own messages with their actions. All of them are in Antiphon's inbox: "
                        : "\nEach follows as its own message with its actions; all of them are in Antiphon's inbox: ").Append(InboxLink());
                if (await SendAsync(new ChannelReply
                    {
                        Channel = link.Provider, ConversationId = link.ConversationId, ReplyHandle = link.ConversationId, Text = Cap(text.ToString(), MaxChatText),
                    }, ct))
                {
                    sent++;
                    digested = true;
                }
            }

            if (digested || (preference.HeldSince is not null && unsentByLink.Count == 0))
            {
                preference.LastDigestAt = digested ? now : preference.LastDigestAt;
                preference.HeldSince = null;
                await asks.SavePreferenceAsync(preference, ct);
            }
        }

        return (released, sent);
    }

    /// <summary>The ask as chat shows it: title, body, its state, and the commands (the buttons exclude what chat may not apply).</summary>
    internal (string Text, IReadOnlyList<ReplyAction> Actions) Render(Ask ask)
    {
        var all = AskService.Actions(ask);
        var text = new StringBuilder();
        text.Append("**").Append(ask.Title).Append("**\n\n").Append(ChatBody(ask)).Append("\n\n");
        IReadOnlyList<ReplyAction> buttons = [];
        switch (ask.State)
        {
            case AskState.Open:
                var chatActions = all.Where(a => Risky(ask, a) is null).ToList();
                if (ask.Kind == AskKinds.CardQuestion)
                {
                    // The grill's Q1: one button per option, without the questions this person already answered, and the grill page.
                    var answered = ask.Thread.Where(t => t.Kind == "action" && t.ActionId is { } id && id.Contains(':'))
                        .Select(t => t.ActionId![..t.ActionId!.IndexOf(':')]).ToHashSet(StringComparer.Ordinal);
                    chatActions = chatActions.Where(a => !(a.Answers && a.Id.Contains(':') && answered.Contains(a.Id[..a.Id.IndexOf(':')]))).ToList();
                    if (ask.SubjectLink is { } grill)
                        text.Append("Grill page: ").Append(Absolute(grill)).Append("\n\n");
                }

                buttons = chatActions.Where(a => a.Id != AskActions.Help.Id)
                    .Select(a => new ReplyAction { Id = a.Id, Label = a.Label, Command = a.Command, Style = a.Style, NeedsReason = a.NeedsReason })
                    .ToList();
                text.Append("Reply to this message with ").Append(string.Join(" · ", chatActions.Select(a => a.Command))).Append('.');
                foreach (var risky in all.Where(a => Risky(ask, a) is not null))
                    text.Append("\n").Append(risky.Label).Append(": confirm in Antiphon, ").Append(ask.SubjectLink ?? InboxLink());
                break;
            case AskState.Answered:
                text.Append("Answered by ").Append(ask.AnsweredBy).Append(" at ").Append(ask.AnsweredAt?.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture))
                    .Append(" UTC: ").Append(all.FirstOrDefault(a => a.Id == ask.AnswerActionId)?.Label ?? ask.AnswerActionId)
                    .Append(ask.AnswerText is { Length: > 0 } why ? $" ({why})" : "").Append('.');
                break;
            default:
                text.Append(ask.State == AskState.Expired ? "Expired unanswered." : $"Closed: {ask.ClosedReason}");
                break;
        }

        return (Cap(text.ToString(), MaxChatText), buttons);
    }

    private static string ChatBody(Ask ask)
    {
        const int maxBody = 2500;
        var body = ask.Body ?? "";
        if (body.Length <= maxBody)
            return body;
        if (ask.Kind != AskKinds.ReviewGate || !AskService.Data(ask).ContainsKey(AskService.GateIdentityKey))
            return body[..maxBody];

        // Clip at a complete annotation line so a partial Markdown code span cannot expose its input to the formatter.
        var start = body.LastIndexOf(AskService.GateIdentityParagraph, StringComparison.Ordinal);
        if (start < 0 || start >= maxBody)
            return body[..maxBody];
        var end = body.LastIndexOf('\n', maxBody);
        return body[..(end >= start + AskService.GateIdentityParagraph.Length ? end : start)];
    }

    // ---- helpers ----

    private async Task ReplyAsync(ChannelMessage message, string text, CancellationToken ct) =>
        await SendAsync(new ChannelReply
        {
            Channel = message.Channel, ConversationId = message.Conversation.Id, ReplyHandle = message.ReplyHandle,
            ReplyToMessageId = message.Action is not null ? message.ReplyTo?.ChannelMessageId : message.ChannelMessageId,
            Text = Cap(text, MaxChatText),
        }, ct);

    private async Task<bool> SendAsync(ChannelReply reply, CancellationToken ct)
    {
        try
        {
            await producer.SendAsync(reply, ct);
            return true;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning(e, "An ask message to {Provider} could not be sent; the router retries it", reply.Channel);
            return false;
        }
    }

    private AskThreadEntry Refusal(string author, string channel, string text, string? actionId) => new()
    {
        At = Now(), Author = Cap(author, 200), Channel = Cap(channel, 32), Kind = "refusal", Text = Cap(text, AskService.MaxText), ActionId = actionId,
    };

    private string InboxLink() => $"{reviewSettings.Value.PublicBaseUrl?.TrimEnd('/')}/inbox";

    /// <summary>A finding ask whose author chose digest-only delivery (the grill's Q5).</summary>
    private static bool IsDigestOnly(Ask ask) =>
        ask.Kind == AskKinds.ReviewFinding && AskService.Data(ask).GetValueOrDefault("delivery") == AskFindingSettings.DeliveryDigest;

    private string Absolute(string link) => link.StartsWith('/') ? $"{reviewSettings.Value.PublicBaseUrl?.TrimEnd('/')}{link}" : link;

    private static bool IsLinkCommand(string text) =>
        text.StartsWith(LinkCommand, StringComparison.OrdinalIgnoreCase) && (text.Length == LinkCommand.Length || char.IsWhiteSpace(text[LinkCommand.Length]));

    private static string Provider(string channel) => channel.Length == 0 ? channel : char.ToUpperInvariant(channel[0]) + channel[1..];

    private static ChatLinkDto ToDto(ChatIdentityLink l) =>
        new(l.Id, l.Provider, l.Workspace, l.ProviderUserId, l.DisplayName, l.ConversationId, l.Enabled, l.CreatedAt, l.RevokedAt, l.RevokedBy);

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static string Cap(string? text, int max) => text is null ? "" : text.Length <= max ? text : text[..max];

    private DateTime Now() => time.GetUtcNow().UtcDateTime;
}
