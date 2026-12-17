using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// GitHub #217: a deck's listing row, without its story and hunks JSON. GitHub #218: with its prompt version (part of the cache key),
/// the generation call's tokens and what its single-slide regenerations cost.
/// </summary>
public sealed record ReviewDeckHeader(Guid Id, Guid RunId, string Repo, int? PrNumber, string HeadSha, int Iteration, string Kind, string Title,
    string? FocusFile, string Source, string? CreatedBy, int Slides, string? Model, decimal CostUsd, DateTime CreatedAt,
    string PromptVersion = "", long InputTokens = 0, long OutputTokens = 0, decimal RegenerationCostUsd = 0,
    Guid? PreviousDeckId = null, string? PreviousHeadSha = null, string? UpdateMode = null, string BaseSha = "", string? Finding = null);

/// <summary>
/// GitHub #219: a review run of one pull request, for a deck over several: the run, the PR, its title and URL, and its head now (the
/// latest iteration's head, else the subject's).
/// </summary>
public sealed record ReviewDeckPrRun(Guid RunId, string Repo, int PrNumber, string Title, string HeadSha, string BaseSha, string? Url,
    DateTime StartedAt, ReviewHost Host, string? ProviderRepositoryKey, bool NameReused, bool CurrentName)
{
    public (ReviewHost Host, string Repository, int Number) Identity =>
        (Host, ProviderRepositoryKey ?? Repo.ToLowerInvariant(), PrNumber);
}

/// <summary>GitHub #217: the stored PR explainer decks (run artifacts keyed by repo, PR and head SHA).</summary>
public interface IReviewDeckStore
{
    Task AddAsync(ReviewDeck deck, CancellationToken ct);

    /// <summary>GitHub #219: stores the pull requests of a deck over several, each at its pinned head SHA.</summary>
    Task AddMembersAsync(IReadOnlyList<ReviewDeckMember> members, CancellationToken ct);

    /// <summary>GitHub #219: the member pull requests of these decks, in order.</summary>
    Task<IReadOnlyList<ReviewDeckMember>> ListMembersAsync(IReadOnlyCollection<Guid> deckIds, CancellationToken ct);

    /// <summary>
    /// GitHub #219: live candidates for these exact names, newest first. Name reuse and renames
    /// are determined from all captured repository identities, independently of PR number.
    /// The caller matches each pin's host, repository and PR and applies the viewer's read scope.
    /// </summary>
    Task<IReadOnlyList<ReviewDeckPrRun>> FindPrRunsAsync(IReadOnlyCollection<(string Repo, int PrNumber)> prs, CancellationToken ct);

    /// <summary>GitHub #219: PR review runs whose title or head branch mentions <paramref name="text"/> (a ticket key), newest first.</summary>
    Task<IReadOnlyList<ReviewDeckPrRun>> FindRunsMentioningAsync(string text, int take, CancellationToken ct);

    /// <summary>The deck with its story and hunks JSON (assembled from its parts when it is stored in parts).</summary>
    Task<ReviewDeck?> FindAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// GitHub #218 follow-up: the decks an incremental update may start from: of <paramref name="kind"/> at a head other than
    /// <paramref name="headSha"/>, of run <paramref name="runId"/> or any run of the same PR, newest first; the caller filters them by the
    /// viewer's read scope.
    /// </summary>
    Task<IReadOnlyList<ReviewDeckHeader>> FindPreviousAsync(Guid runId, string repo, int? prNumber, string headSha, string kind, CancellationToken ct);

    /// <summary>
    /// The decks of run <paramref name="runId"/> plus every deck of the same repo and PR (GitHub #219: and every deck over several PRs that
    /// has this PR as a member), newest first; the caller filters the other runs' decks by the viewer's read scope.
    /// </summary>
    Task<IReadOnlyList<ReviewDeckHeader>> ListAsync(Guid runId, string repo, int? prNumber, CancellationToken ct);

    /// <summary>
    /// GitHub #218: the decks stored under the cache key (repo, PR, head SHA, kind and prompt version), newest first: of run
    /// <paramref name="runId"/>, plus any run of the same PR; the caller filters them by the viewer's read scope. GitHub #317: a finding
    /// deck's key also holds its finding and lines (<paramref name="finding"/>; null for every other kind).
    /// </summary>
    Task<IReadOnlyList<ReviewDeckHeader>> FindCachedAsync(Guid runId, string repo, int? prNumber, string headSha, string kind, string promptVersion,
        CancellationToken ct, string? finding = null);

    /// <summary>GitHub #218: stores a regenerated slide: the deck's story, its slide versions and the regenerations' total cost.</summary>
    Task UpdateSlidesAsync(Guid id, string storyJson, string slideVersionsJson, decimal regenerationCostUsd, CancellationToken ct);

    /// <summary>
    /// GitHub #218 (reopened): stores a slide written on open: the deck's story (the slide in place, no longer pending), and adds the
    /// slide call's cost and tokens to the deck's own (a written slide is part of the deck, not a regeneration). <paramref name="model"/>
    /// fills the deck's model when it has none yet.
    /// </summary>
    Task UpdateOpenedSlideAsync(Guid id, string storyJson, decimal costUsd, long inputTokens, long outputTokens, string? model, CancellationToken ct);

    /// <summary>GitHub #218: the mean cost of the repo's last few generated decks, for the "Generate deck" estimate; null for none.</summary>
    Task<decimal?> RecentCostAsync(string repo, CancellationToken ct);
}

/// <summary>GitHub #218: each review viewer's own preferences.</summary>
public interface IReviewUserPreferenceStore
{
    Task<ReviewUserPreference?> FindAsync(string login, CancellationToken ct);

    Task<ReviewUserPreference> SetDeckGenerationAsync(string login, string? deckGeneration, DateTime now, CancellationToken ct);

    /// <summary>GitHub #278 follow-up: the viewer's own summary layout for the UI preview; null clears it.</summary>
    Task<ReviewUserPreference> SetSummaryLayoutAsync(string login, string? summaryLayout, DateTime now, CancellationToken ct);

    /// <summary>GitHub #280: the viewer's own saved queue filters and chip toggles (JSON); null clears them.</summary>
    Task<ReviewUserPreference> SetQueueFiltersAsync(string login, string? queueFilters, DateTime now, CancellationToken ct);

    /// <summary>GitHub #281: the viewer's own queue sections and their collapsed and hidden state (JSON); null clears them.</summary>
    Task<ReviewUserPreference> SetQueueSectionsAsync(string login, string? queueSections, DateTime now, CancellationToken ct);

    /// <summary>GitHub #329: the viewer's own people display (<c>avatar</c>, <c>letters</c>, <c>full</c>, <c>auto</c>); null follows the instance.</summary>
    Task<ReviewUserPreference> SetPeopleDisplayAsync(string login, string? peopleDisplay, DateTime now, CancellationToken ct);
}
