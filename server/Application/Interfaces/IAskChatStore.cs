using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// GitHub #183 phase 2: chat identity links, link codes, ask deliveries and inbound receipts. Every write saves at once and clears
/// the tracker, like <see cref="IAskStore"/>.
/// </summary>
public interface IAskChatStore
{
    Task AddCodeAsync(ChatLinkCode code, CancellationToken ct);

    /// <summary>Marks the unused, unexpired code with this hash used and returns it; null when there is none (single use).</summary>
    Task<ChatLinkCode?> ClaimCodeAsync(string codeHash, DateTime now, CancellationToken ct);

    Task SetCodeLinkAsync(Guid codeId, Guid linkId, CancellationToken ct);

    Task<ChatIdentityLink?> FindActiveLinkAsync(string provider, string workspace, string providerUserId, CancellationToken ct);

    /// <summary>Adds the link, revoking any active link of the same provider account first (a re-link moves it).</summary>
    Task AddLinkAsync(ChatIdentityLink link, string revokedBy, CancellationToken ct);

    Task<IReadOnlyList<ChatIdentityLink>> ListLinksAsync(string login, bool includeRevoked, CancellationToken ct);

    /// <summary>The active links (enabled or not) of these logins, matched case-insensitively.</summary>
    Task<IReadOnlyList<ChatIdentityLink>> ListActiveLinksAsync(IReadOnlyCollection<string> logins, CancellationToken ct);

    /// <summary>Revokes or toggles the login's own link; false when it is not theirs or not active.</summary>
    Task<bool> UpdateLinkAsync(Guid id, string login, bool? enabled, bool revoke, DateTime now, CancellationToken ct);

    Task<IReadOnlyList<AskDelivery>> ListDeliveriesAsync(Guid askId, CancellationToken ct);

    Task AddDeliveryAsync(AskDelivery delivery, CancellationToken ct);

    /// <summary>Moves the delivery forward (never back); a null hash or message id keeps the stored one.</summary>
    Task UpdateDeliveryAsync(Guid id, int sentVersion, int sentSeq, string? sentHash, string? channelMessageId, DateTime now, CancellationToken ct);

    /// <summary>The delivery whose posted message is <paramref name="channelMessageId"/> in that conversation.</summary>
    Task<AskDelivery?> FindDeliveryByMessageAsync(string provider, string conversationId, string channelMessageId, CancellationToken ct);

    /// <summary>The newest delivery to that conversation whose ask is still open (a typed command with no reply-to).</summary>
    Task<AskDelivery?> FindLatestOpenDeliveryAsync(string provider, string conversationId, CancellationToken ct);

    Task<AskDelivery?> FindDeliveryAsync(Guid askId, string provider, string conversationId, CancellationToken ct);

    /// <summary>Records an inbound message; false (nothing written) when the same provider message was handled before.</summary>
    Task<bool> TryAddReceiptAsync(AskInboundReceipt receipt, CancellationToken ct);

    /// <summary>
    /// Asks the router should look at: open asks of these kinds with a recipient who has an enabled link, and asks whose deliveries
    /// show an older version than the ask.
    /// </summary>
    Task<IReadOnlyList<Guid>> ListAsksToRouteAsync(IReadOnlyCollection<string> kinds, int limit, CancellationToken ct);
}
