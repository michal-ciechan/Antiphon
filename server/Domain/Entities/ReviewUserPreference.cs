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

    /// <summary>
    /// GitHub #278 follow-up: this viewer's own summary layout (YAML or JSON, as <c>Review:Policy:SummaryLayout</c> takes it), used only by the
    /// Antiphon UI's summary preview; what is posted on the code host follows the policy. Null previews the policy's layout.
    /// </summary>
    public string? SummaryLayout { get; set; }

    /// <summary>
    /// GitHub #280: this viewer's own saved queue filters and which named filters they toggled on or off, as JSON
    /// (<c>{"saved":[{"name","query","default"}],"on":{"name":true}}</c>). Null: none saved, every chip at its default.
    /// </summary>
    public string? QueueFilters { get; set; }

    /// <summary>
    /// GitHub #281: this viewer's own queue sections and which sections they collapsed or hid, as JSON
    /// (<c>{"personal":[{"name","query","order","repeat"}],"state":{"key":{"collapsed":true,"hidden":false}}}</c>). Null: no personal
    /// section, every section at its configured default.
    /// </summary>
    public string? QueueSections { get; set; }

    /// <summary>
    /// GitHub #329: how this viewer sees people: <c>avatar</c> (avatars only), <c>letters</c> (avatar and initials), <c>full</c> (full names
    /// where there is room) or <c>auto</c>. Null follows the instance's <c>People:Avatars:Display</c>.
    /// </summary>
    public string? PeopleDisplay { get; set; }
    public DateTime UpdatedAt { get; set; }
}
