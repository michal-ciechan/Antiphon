using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// The board-scope walk CARD-0040's binder and CARD-0218's card-id resolver share. Identifiers
/// are unique per BOARD, not globally, so a short name is resolved narrowest-first and uniqueness
/// is demanded inside the scope that answers — never a silent first row.
/// </summary>
public sealed record CardScopeContext(
    Guid? ExplicitBoardId,
    Guid? InheritedCardId,
    Guid? CallerSessionId,
    string? Directory)
{
    public static readonly CardScopeContext None = new(null, null, null, null);
}

public sealed record CardMatch(
    Guid Id,
    string Identifier,
    string Title,
    CardStatus Status,
    Guid BoardId,
    string BoardName);

public sealed record CardScopeResult(
    CardMatch? Match,
    IReadOnlyList<CardMatch> Candidates,
    string ScopeName)
{
    public const string AmbiguousCode = "card_identifier_ambiguous";

    /// <summary>
    /// The one sentence both the card API's 409 and the binder's Warning event print.
    /// Titles are truncated at 60 characters here; the problem-details extension carries them whole.
    /// </summary>
    public static string DescribeCandidates(string canonical, IReadOnlyList<CardMatch> candidates)
    {
        var ordered = candidates
            .OrderBy(m => m.BoardName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(m => m.Identifier, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var lines = new System.Text.StringBuilder();
        lines.Append($"Card identifier '{canonical}' matches {ordered.Count} cards:");
        foreach (var match in ordered)
        {
            var title = match.Title.Length <= 60 ? match.Title : match.Title[..59] + "…";
            lines.AppendLine();
            lines.Append($"  {match.BoardName}  {match.Id}  {match.Status}  \"{title}\"");
        }

        lines.AppendLine();
        lines.Append("Pass -Board <name|guid>, use the card's guid, or run from the project's checkout.");
        return lines.ToString();
    }
}
