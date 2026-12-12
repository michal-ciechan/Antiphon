using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>A PR under review that has no flow yet: what classifying it needs.</summary>
public sealed record FlowRunCandidate(Guid RunId, ReviewHost Host, string Repo, int PrNumber, string Title, string? Url, string AuthorLogin, string HeadRef,
    string BaseSha, string? RepositoryKey);

/// <summary>A PR's newest review run as the strip reads it: status, stage, open findings, and who an open gate waits on.</summary>
public sealed record FlowRunState(Guid RunId, ReviewRunStatus Status, ReviewStage Stage, int OpenFindings, string? GateWaitingOn, DateTime StartedAt);

/// <summary>What a card's flow and strip read of it.</summary>
public sealed record FlowCardFacts(Guid Id, string Identifier, string Title, string Description, IReadOnlyList<string> Labels, CardStatus Status,
    string? OwnerLogin, string? Repo, string? RepoPath, DateTime? ArchivedAt);

/// <summary>GitHub #237: flows, architecture reviews and plan comments.</summary>
public interface IFlowStore
{
    Task<ChangeFlow?> ForPrAsync(string repo, int prNumber, CancellationToken ct);

    /// <summary>The card's own row (before its PR exists).</summary>
    Task<ChangeFlow?> ForCardAsync(Guid cardId, CancellationToken ct);

    Task<ChangeFlow?> GetAsync(Guid id, CancellationToken ct);

    /// <summary>Inserts or updates. A concurrent insert of the same change returns the row that won, unchanged.</summary>
    Task<ChangeFlow> SaveAsync(ChangeFlow flow, CancellationToken ct);

    Task<List<ChangeFlow>> ActiveAsync(int take, CancellationToken ct);

    /// <summary>Active PR runs started since <paramref name="since"/> with no flow, newest first, one per PR.</summary>
    Task<List<FlowRunCandidate>> UnclassifiedRunsAsync(DateTime since, int take, CancellationToken ct);

    /// <summary>
    /// Cards being built (in progress, in review or needing a decision, with an agent task since <paramref name="since"/>) that have
    /// no flow and no PR yet, newest first.
    /// </summary>
    Task<List<Guid>> UnclassifiedCardsAsync(DateTime since, int take, CancellationToken ct);

    /// <summary>The architecture reviews of a PR or its card, newest first.</summary>
    Task<List<ArchitectureReview>> ArchitectureAsync(string? repo, int? prNumber, Guid? cardId, CancellationToken ct);

    Task AddArchitectureAsync(ArchitectureReview review, CancellationToken ct);

    /// <summary>
    /// GitHub #237: the plan approved for this PR (or the card that built it) with its text at the approved revision: a person's
    /// approval first, else an agent's. Null when no approval pinned a plan.
    /// </summary>
    Task<ArchitectureReview?> ApprovedPlanAsync(string repo, int prNumber, CancellationToken ct);

    Task<FlowCardFacts?> CardAsync(Guid cardId, CancellationToken ct);

    /// <summary>The PR's newest non-dry-run review run, or null.</summary>
    Task<FlowRunState?> RunStateAsync(string repo, int prNumber, CancellationToken ct);

    /// <summary>The PR a review run is for.</summary>
    Task<(string Repo, int PrNumber)?> RunPrAsync(Guid runId, CancellationToken ct);

    /// <summary>The newest agent task on the card (the agent building it), with its status.</summary>
    Task<(Guid TaskId, AgentTaskStatus Status)?> CardTaskAsync(Guid cardId, CancellationToken ct);

    Task<AgentTaskStatus?> TaskStatusAsync(Guid taskId, CancellationToken ct);

    /// <summary>The logins that effectively belong to any of <paramref name="teams"/> (keys <c>org/team</c>, or slugs).</summary>
    Task<List<string>> TeamMembersAsync(IReadOnlyCollection<string> teams, CancellationToken ct);

    /// <summary>Every active team's key, for the Team flow filter.</summary>
    Task<List<string>> TeamKeysAsync(CancellationToken ct);

    Task<List<PlanComment>> PlanCommentsAsync(string root, string file, CancellationToken ct);
    Task AddPlanCommentAsync(PlanComment comment, CancellationToken ct);
    Task MarkPlanCommentsSentAsync(IReadOnlyCollection<Guid> ids, Guid taskId, DateTime at, CancellationToken ct);
}
