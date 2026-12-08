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
            $"Send \"{LinkCommand} {code}\" to the Antiphon bot from the Slack or Telegram account to link, before {expires:yyyy-MM-dd HH:mm} UTC. The code works once.");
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
            await ReplyAsync(message, "That link code is unknown, used or expired. Get a new one in Antiphon's inbox (Link a chat account) and send /link <code> here.", ct);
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
        await ReplyAsync(message, $"Linked to Antiphon as {claimed.Login}. Asks for {claimed.Login} come here; revoke it in Antiphon's inbox or with `antiphon asks unlink`.", ct);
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
                          + $"Open Antiphon's inbox ({InboxLink()}), choose Link a chat account, and send {LinkCommand} <code> here.";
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
        if (ask.State == AskState.Open && Chat.Kinds.Contains(ask.Kind, StringComparer.OrdinalIgnoreCase))
        {
            var recipients = ask.Recipients.Select(r => r.Login).ToList();
            var links = await store.ListActiveLinksAsync(recipients, ct);
            var waiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!settings.Value.Digest.IsImmediate(ask.Kind))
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

            foreach (var line in ask.Thread.Where(t => t.Kind == "reply" && t.Seq > delivery.SentSeq).OrderBy(t => t.Seq))
            {
                ok &= await SendAsync(new ChannelReply
                {
                    Channel = delivery.Provider, ConversationId = delivery.ConversationId, ReplyHandle = delivery.ReplyHandle ?? delivery.ConversationId,
                    ReplyToMessageId = delivery.ChannelMessageId, Text = Cap($"{line.Author}: {line.Text}", MaxChatText),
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
        var preferences = (await asks.ListPreferencesAsync(pending.SelectMany(a => a.Recipients).Select(r => r.Login).Distinct().ToList(), ct))
            .Where(AskQuietHours.UsesDigest).ToList();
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
            if (preference.DigestMinutes <= 0 && preference.HeldSince is null)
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

                text.Append("\nEach follows as its own message with its actions; all of them are in Antiphon's inbox: ").Append(InboxLink());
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
        text.Append("**").Append(ask.Title).Append("**\n\n").Append(Cap(ask.Body, 2500)).Append("\n\n");
        IReadOnlyList<ReplyAction> buttons = [];
        switch (ask.State)
        {
            case AskState.Open:
                var chatActions = all.Where(a => Risky(ask, a) is null).ToList();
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

    private static bool IsLinkCommand(string text) =>
        text.StartsWith(LinkCommand, StringComparison.OrdinalIgnoreCase) && (text.Length == LinkCommand.Length || char.IsWhiteSpace(text[LinkCommand.Length]));

    private static string Provider(string channel) => channel.Length == 0 ? channel : char.ToUpperInvariant(channel[0]) + channel[1..];

    private static ChatLinkDto ToDto(ChatIdentityLink l) =>
        new(l.Id, l.Provider, l.Workspace, l.ProviderUserId, l.DisplayName, l.ConversationId, l.Enabled, l.CreatedAt, l.RevokedAt, l.RevokedBy);

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static string Cap(string? text, int max) => text is null ? "" : text.Length <= max ? text : text[..max];

    private DateTime Now() => time.GetUtcNow().UtcDateTime;
}
