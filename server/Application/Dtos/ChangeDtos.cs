using System.Text.Json.Serialization;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Dtos;

/// <summary>GitHub #236: the agent work behind a PR: its task and card, and the person who owns it.</summary>
public sealed record ChangeBuiltByDto(Guid? TaskId, string? TaskTitle, AgentTaskStatus? TaskStatus, Guid? CardId, string? CardIdentifier,
    string? CardTitle, Guid? BoardId, string? OwnerLogin, string Source);

/// <summary>GitHub #236: one "Send agent to fix" on a change, for its timeline.</summary>
public sealed record ChangeFixDto(Guid Id, Guid RunId, int Round, string HeadSha, IReadOnlyList<Guid> FindingIds, IReadOnlyList<string> FailedChecks,
    string StartedBy, bool Automatic, string Reason, Guid? AgentTaskId, string? AgentTaskTitle, AgentTaskStatus? AgentTaskStatus, string Mode,
    DateTime CreatedAt);

/// <summary>GitHub #236: a review run's change: who built it, what was sent to fix it, and whether a fix can start now.</summary>
public sealed record RunChangeDto(Guid RunId, string Repo, int? PrNumber, string HeadRef, ChangeBuiltByDto? BuiltBy, IReadOnlyList<ChangeFixDto> Fixes,
    int OpenFindings, bool CanFix, string? CannotFixReason)
{
    /// <summary>GitHub #237: the change's flow strip (null until the PR is classified).</summary>
    public FlowStripDto? Strip { get; init; }
}

/// <summary>GitHub #236: a PR linked to agent work, as a task or card shows it (with its latest review run).</summary>
public sealed record ChangeLinkDto(string Repo, int PrNumber, string? Url, string HeadRef, Guid? RunId, ReviewStage? Stage, ReviewRunStatus? Status,
    Guid? TaskId, Guid? CardId, string? OwnerLogin, string Source);

/// <summary>
/// GitHub #236: who a change waits on: <c>me</c>, <c>reviewer</c> (a person's gate), <c>review</c> (Antiphon's review is running),
/// <c>agent</c> (a fix is running), <c>ci</c> (checks still running), <c>merge</c> (approved, waiting to merge) or <c>nobody</c>.
/// </summary>
public static class ChangeWaitingOn
{
    public const string Me = "me";
    public const string Reviewer = "reviewer";
    public const string Review = "review";
    public const string Agent = "agent";
    public const string Ci = "ci";
    public const string Merge = "merge";
    public const string Nobody = "nobody";
}

/// <summary>GitHub #236: one change in My changes: a PR I authored or my agent built.</summary>
public sealed record MyChangeDto(
    string Repo,
    int? PrNumber,
    string Title,
    string? Url,
    Guid? RunId,
    ReviewStage? Stage,
    ReviewRunStatus? Status,
    string WaitingOn,
    string? WaitingOnDetail,
    int OpenFindings,
    int OpenBlockers,
    IReadOnlyList<string> FailedChecks,
    int PendingChecks,
    bool Authored,
    ChangeBuiltByDto? BuiltBy,
    ChangeFixDto? LatestFix,
    bool CanFix,
    DateTime UpdatedAt)
{
    /// <summary>GitHub #237: the change's flow strip (null until the PR is classified).</summary>
    public FlowStripDto? Strip { get; init; }
}

public sealed record MyChangesDto(string Login, IReadOnlyList<MyChangeDto> Items, DateTime GeneratedAt);

/// <summary>
/// GitHub #236: start "Send agent to fix". <see cref="FindingIds"/> empty: every open finding; <see cref="IncludeChecks"/> adds the PR's
/// failed checks (null: when there are no open findings). <see cref="Note"/> is added to the agent's brief.
/// </summary>
public sealed record SendToFixRequest(IReadOnlyList<Guid>? FindingIds = null, bool? IncludeChecks = null, string? Note = null);

/// <summary>GitHub #236: the fix that started (or, with <see cref="AlreadyRunning"/>, the one already running).</summary>
public sealed record SendToFixResultDto(ChangeFixDto Fix, bool AlreadyRunning)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Message { get; init; }
}
