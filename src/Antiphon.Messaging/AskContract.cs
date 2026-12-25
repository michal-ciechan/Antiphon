namespace Antiphon.Messaging;

/// <summary>
/// Contract v1.1 (GitHub #183): the Antiphon ask a <see cref="ChannelReply"/> shows. A gateway that remembers which message it
/// posted for an ask in a conversation edits that message when a newer <see cref="Version"/> arrives (or posts a new one when the
/// channel cannot edit).
/// </summary>
public sealed record AskReference
{
    /// <summary>The ask's id (a GUID in its "D" form).</summary>
    public required string Id { get; init; }

    /// <summary>The ask's version; it bumps on every change.</summary>
    public required int Version { get; init; }
}

/// <summary>
/// Contract v1.1 (GitHub #183): one action an ask offers. A gateway that renders buttons shows one per action (an action that
/// <see cref="NeedsReason"/> is typed as its <see cref="Command"/> instead); any other gateway leaves the text alone, which already
/// lists the commands. A button press comes back as <see cref="ChannelMessage.Action"/>.
/// </summary>
public sealed record ReplyAction
{
    /// <summary>The action's id (<c>accept</c>, <c>reject</c>, <c>explain</c>), echoed back in <see cref="ChannelAction.ActionId"/>.</summary>
    public required string Id { get; init; }

    public required string Label { get; init; }

    /// <summary>The command form a person can type instead (<c>/accept</c>, <c>/reject &lt;reason&gt;</c>).</summary>
    public required string Command { get; init; }

    /// <summary><c>default</c>, <c>primary</c> or <c>danger</c>.</summary>
    public string Style { get; init; } = "default";

    /// <summary>The action takes a reason or text after its command, so a plain button cannot carry it.</summary>
    public bool NeedsReason { get; init; }
}

/// <summary>
/// Contract v1.1 (GitHub #183): a structured action callback, such as a button press on an ask's message. Antiphon parses it
/// exactly as it parses the typed command, so every channel behaves the same.
/// </summary>
public sealed record ChannelAction
{
    public required string AskId { get; init; }

    /// <summary>The ask version the person saw; an action the newer version no longer offers is refused.</summary>
    public int? Version { get; init; }

    public required string ActionId { get; init; }

    public string? Reason { get; init; }
}

/// <summary>
/// Contract v1.1 (GitHub #183 phase 4): a delivery receipt. After a gateway posts (or edits) the message for an ask
/// (<see cref="ChannelReply.Ask"/>), it puts one on the inbound topic as a <see cref="ChannelMessage"/> from itself
/// (<see cref="Participant.IsSelf"/>) carrying this, so Antiphon learns every copy's message id and edits instead of reposting, even
/// after the gateway restarts and forgets its own map. Like an action, it counts only from a trusted gateway (and signed when that
/// gateway has a secret).
/// </summary>
public sealed record ChannelDeliveryReceipt
{
    /// <summary>The ask the posted message shows.</summary>
    public required string AskId { get; init; }

    /// <summary>The ask version the message shows.</summary>
    public int? Version { get; init; }

    /// <summary>The channel-native id of the posted (or edited) message.</summary>
    public required string ChannelMessageId { get; init; }
}

/// <summary>
/// Contract v1.1 (GitHub #183): who sent an inbound message, as the gateway verified it with its provider. Antiphon applies an
/// action only when <see cref="GatewayId"/> is one it trusts (and, when it holds that gateway's secret, the <see cref="Signature"/>
/// matches) and the provider user is linked to an Antiphon login.
/// </summary>
public sealed record VerifiedSender
{
    /// <summary>The provider's user id (a Slack <c>U…</c>, a Telegram user id).</summary>
    public required string ProviderUserId { get; init; }

    public string? DisplayName { get; init; }

    /// <summary>The provider workspace or team (a Slack team id); null where the provider has none.</summary>
    public string? Workspace { get; init; }

    /// <summary>The gateway that received the message, stamped by the gateway's ingress.</summary>
    public string? GatewayId { get; init; }

    /// <summary>Optional HMAC-SHA256 over the message (<see cref="ChannelSignature"/>), lowercase hex.</summary>
    public string? Signature { get; init; }
}
