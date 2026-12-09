namespace Antiphon.Server.Domain.Entities;

/// <summary>
/// GitHub #218: one review viewer's own preferences, keyed by their review login. <see cref="DeckGeneration"/> is <c>never</c> (hide PR
/// explainer decks for this viewer) or <c>lazy</c> (allow on-demand generation where the policy allows it); null follows the policy.
/// A preference only lowers the policy's deck setting, never raises it.
/// </summary>
public sealed class ReviewUserPreference
{
    public string Login { get; set; } = "";
    public string? DeckGeneration { get; set; }
    public DateTime UpdatedAt { get; set; }
}
