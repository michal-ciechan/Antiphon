using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>GitHub #236: who built a branch: the latest agent task on it, its card, and the person who owns that work.</summary>
public sealed record ChangeBuilder(Guid? TaskId, Guid? CardId, string? OwnerLogin);

/// <summary>GitHub #236: a link to write (one row per PR; see <see cref="IChangeStore.UpsertLinkAsync"/>).</summary>
public sealed record ChangeLinkDraft(ReviewHost Host, string Repo, int PrNumber, string HeadRef, string? Url, Guid? AgentTaskId, Guid? CardId,
    string? OwnerLogin, string Source);

/// <summary>GitHub #236: the latest review run for a linked PR.</summary>
/// <summary>Where a fix on a building task continues: the directory, and the workspace that task ran in.</summary>
public sealed record ChangeFollowUp(string Directory, WorkspaceMode Workspace);

public sealed record ChangeRunRef(string Repo, int PrNumber, Guid RunId);

/// <summary>GitHub #236: change links (PR to agent work) and fix requests.</summary>
public interface IChangeStore
{
    Task<ChangeLink?> FindLinkAsync(string repo, int prNumber, CancellationToken ct);

    /// <summary>
    /// Insert or update the PR's link. An existing row keeps its task, card and owner unless the draft is <see cref="ChangeLink.SourceOpened"/>
    /// (Antiphon opened the PR, so it knows) or the row has none; head ref and URL follow the draft.
    /// </summary>
    Task<ChangeLink> UpsertLinkAsync(ChangeLinkDraft draft, DateTime now, CancellationToken ct);

    /// <summary>The agent work on <paramref name="headRef"/>: the latest agent task whose worktree branch it is, else a card's worktree.</summary>
    Task<ChangeBuilder?> DetectBuilderAsync(string headRef, CancellationToken ct);

    /// <summary>
    /// PRs reviewed since <paramref name="since"/> that have no link yet and whose head branch is an agent task's or a card's worktree
    /// branch (at most <paramref name="take"/>): the candidates the link sweep detects.
    /// </summary>
    Task<List<ChangeLinkDraft>> UnlinkedAgentPullRequestsAsync(DateTime since, int take, CancellationToken ct);

    /// <summary>Links by owner, task or card (whichever are given), newest first.</summary>
    Task<List<ChangeLink>> LinksAsync(string? ownerLogin, Guid? taskId, Guid? cardId, int take, CancellationToken ct);

    /// <summary>The latest review run of each linked PR that has one.</summary>
    Task<List<ChangeRunRef>> LatestRunsAsync(IReadOnlyCollection<ChangeLink> links, CancellationToken ct);

    Task AddFixAsync(ChangeFix fix, CancellationToken ct);
    Task<List<ChangeFix>> FixesAsync(Guid runId, CancellationToken ct);

    /// <summary>The latest fix of each run that has one.</summary>
    Task<Dictionary<Guid, ChangeFix>> LatestFixesAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct);

    /// <summary>Whether a fix with this (run, round) or (run, head) was already started automatically.</summary>
    Task<bool> AutomaticFixExistsAsync(Guid runId, int? round, string? headSha, CancellationToken ct);

    /// <summary>Status, title and owner of these agent tasks (missing ids are left out).</summary>
    Task<Dictionary<Guid, (AgentTaskStatus Status, string Title, string? OwnerLogin, Guid? CardId)>> TasksAsync(IReadOnlyCollection<Guid> taskIds,
        CancellationToken ct);

    /// <summary>Identifier and title of these cards.</summary>
    Task<Dictionary<Guid, (string Identifier, string Title, Guid BoardId)>> CardsAsync(IReadOnlyCollection<Guid> cardIds, CancellationToken ct);

    /// <summary>
    /// Where a follow-up on this task runs: its agent's directory while the agent exists; once the pool swept the agent, the repository of
    /// a Worktree task (the follow-up continues its branch from there) or else the task's own directory. Null for an unknown task.
    /// </summary>
    Task<ChangeFollowUp?> FollowUpAsync(Guid taskId, CancellationToken ct);

    /// <summary>The local checkout of a repo (<c>owner/name</c>), matched against projects' git URLs.</summary>
    Task<string?> LocalRepositoryPathAsync(string repo, CancellationToken ct);
}
