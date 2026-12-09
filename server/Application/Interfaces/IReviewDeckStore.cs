using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>GitHub #217: a deck's listing row, without its story and hunks JSON.</summary>
public sealed record ReviewDeckHeader(Guid Id, Guid RunId, string Repo, int? PrNumber, string HeadSha, int Iteration, string Kind, string Title,
    string? FocusFile, string Source, string? CreatedBy, int Slides, string? Model, decimal CostUsd, DateTime CreatedAt);

/// <summary>GitHub #217: the stored PR explainer decks (run artifacts keyed by repo, PR and head SHA).</summary>
public interface IReviewDeckStore
{
    Task AddAsync(ReviewDeck deck, CancellationToken ct);

    Task<ReviewDeck?> FindAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// The decks of run <paramref name="runId"/> plus every deck of the same repo and PR, newest first; the caller filters
    /// the other runs' decks by the viewer's read scope.
    /// </summary>
    Task<IReadOnlyList<ReviewDeckHeader>> ListAsync(Guid runId, string repo, int? prNumber, CancellationToken ct);
}
