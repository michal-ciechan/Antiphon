using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>Composable PostgreSQL literal search over public card fields.</summary>
internal static class CardReadQuery
{
    internal static IQueryable<Card> Create(AppDbContext db, string? query)
    {
        if (query is null)
            return db.Cards.AsNoTracking();

        var terms = CardSearchTerms.Parse(query);
        // Text columns always match the literal as a substring. Identifier, external key and URL
        // match as substrings only for plain text; a reference form (183, #183, GH-183, a URL)
        // matches them exactly so 183 never finds CARD-1834 or issue #1830.
        return db.Cards.FromSqlRaw(@"
            SELECT c.* FROM ""Cards"" AS c
            WHERE c.""Alias"" ILIKE @pattern ESCAPE '\'
               OR c.""Title"" ILIKE @pattern ESCAPE '\'
               OR c.""Description"" ILIKE @pattern ESCAPE '\'
               OR c.""TerminalReason"" ILIKE @pattern ESCAPE '\'
               OR EXISTS (SELECT 1 FROM jsonb_array_elements_text(c.""LabelsJson"") AS label(value)
                          WHERE label.value ILIKE @pattern ESCAPE '\')
               OR (NOT @referenceOnly AND c.""Identifier"" ILIKE @pattern ESCAPE '\')
               OR lower(c.""Identifier"") = ANY(@identifiers)
               OR c.""Identifier"" ILIKE @identifierSuffix
               OR EXISTS (SELECT 1 FROM ""ExternalIssueRefs"" AS r
                          WHERE r.""CardId"" = c.""Id""
                            AND (r.""Author"" ILIKE @pattern ESCAPE '\'
                                 OR (NOT @referenceOnly AND (r.""ExternalKey"" ILIKE @pattern ESCAPE '\'
                                                            OR r.""Url"" ILIKE @pattern ESCAPE '\'))
                                 OR lower(r.""ExternalKey"") = ANY(@issueKeys)
                                 OR lower(r.""Url"") = ANY(@issueUrls)
                                 OR r.""Url"" ILIKE @issueUrl
                                 OR r.""Url"" ILIKE @pullUrl))",
            Text("pattern", terms.Pattern),
            new NpgsqlParameter("referenceOnly", NpgsqlDbType.Boolean) { Value = terms.ReferenceOnly },
            TextArray("identifiers", terms.Identifiers),
            Text("identifierSuffix", terms.IdentifierSuffixPattern),
            TextArray("issueKeys", terms.IssueKeys),
            TextArray("issueUrls", terms.IssueUrls),
            Text("issueUrl", terms.IssueUrlPattern),
            Text("pullUrl", terms.PullUrlPattern)).AsNoTracking();
    }

    /// <summary>
    /// Search relevance, lowest first: 0 = the query names this card's identifier or its tracker
    /// issue exactly, 1 = the title contains the literal, 2 = any other matching field. Must stay in
    /// step with the reference arms of <see cref="Create"/>.
    /// </summary>
    internal static IQueryable<RankedCardRow> Rank(IQueryable<Card> cards, CardSearchTerms terms)
    {
        var identifiers = terms.Identifiers;
        var identifierSuffix = terms.IdentifierSuffixPattern;
        var issueKeys = terms.IssueKeys;
        var issueUrls = terms.IssueUrls;
        var issueUrl = terms.IssueUrlPattern;
        var pullUrl = terms.PullUrlPattern;
        var pattern = terms.Pattern;
        return cards.Select(c => new RankedCardRow
        {
            Id = c.Id,
            UpdatedAt = c.UpdatedAt,
            Rank = identifiers.Contains(c.Identifier.ToLower())
                    || (identifierSuffix != null && EF.Functions.ILike(c.Identifier, identifierSuffix))
                    || (c.ExternalIssueRef != null
                        && (issueKeys.Contains(c.ExternalIssueRef.ExternalKey.ToLower())
                            || issueUrls.Contains(c.ExternalIssueRef.Url.ToLower())
                            || (issueUrl != null && EF.Functions.ILike(c.ExternalIssueRef.Url, issueUrl))
                            || (pullUrl != null && EF.Functions.ILike(c.ExternalIssueRef.Url, pullUrl))))
                ? 0
                : EF.Functions.ILike(c.Title, pattern, "\\") ? 1 : 2,
        });
    }

    private static NpgsqlParameter Text(string name, string? value) =>
        new(name, NpgsqlDbType.Text) { Value = (object?)value ?? DBNull.Value };

    private static NpgsqlParameter TextArray(string name, string[] values) =>
        new(name, NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = values };
}

internal sealed class RankedCardRow
{
    public Guid Id { get; init; }
    public DateTime UpdatedAt { get; init; }
    public int Rank { get; init; }
}
