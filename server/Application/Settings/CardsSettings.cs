namespace Antiphon.Server.Application.Settings;

/// <summary>Bounds the intentionally small card representations used by list surfaces.</summary>
public sealed class CardsSettings
{
    public const string SectionName = "Cards";

    public int SummaryPreviewChars { get; set; } = 200;
    public int MaxListResults { get; set; } = 500;

    /// <summary>
    /// The board summary view sends the newest this many cards of each terminal column (Done, Canceled) and every column's
    /// card count; the rest are paged by GET /api/boards/{id}/columns/{columnId}/cards. 0 or less sends every card.
    /// </summary>
    public int SummaryTerminalCards { get; set; } = 50;
}
