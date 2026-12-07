namespace Antiphon.Server.Domain.Entities;

/// <summary>
/// GitHub #182: one notification in a person's Antiphon inbox (you were asked on a card's grill, answers differ and you settle,
/// the agent proposed card changes). <see cref="Recipient"/> is the signed-in login it is for.
/// </summary>
public sealed class InboxItem
{
    public Guid Id { get; set; }

    public string Recipient { get; set; } = "";

    /// <summary>What happened: <c>grill-asked</c>, <c>grill-questions</c>, <c>grill-disagreement</c>, <c>card-proposal</c>.</summary>
    public string Kind { get; set; } = "";

    public string Title { get; set; } = "";

    public string? Body { get; set; }

    /// <summary>Where to act (a page or the card).</summary>
    public string? Link { get; set; }

    public Guid? CardId { get; set; }

    /// <summary>The record it is about (a grill session or a proposal).</summary>
    public Guid? SourceId { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime? ReadAt { get; set; }
}
