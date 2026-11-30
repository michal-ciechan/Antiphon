namespace Antiphon.Server.Application.Services;

/// <summary>Where a card task's worktree starts (CARD-1729: a Core value, decided by AgentTaskWorktreeBaseResolver).</summary>
public enum CardWorktreeBaseDecision { Target, Continue, WaitForLand, Ambiguous, Unknown }

public sealed record CardWorktreeBaseSelection(
    CardWorktreeBaseDecision Decision,
    string FallbackRef,
    Guid? SourceTaskId = null,
    string? SourceBranch = null,
    string? SourceSha = null,
    IReadOnlyList<string>? Warnings = null,
    string? Reason = null,
    int TotalCandidates = 0,
    int InspectedCandidates = 0,
    int GitCommands = 0,
    string? LandingTarget = null,
    DateTime? ObservedAt = null,
    IReadOnlyList<string>? UnreadableBranches = null,
    IReadOnlyDictionary<string, string>? ProvenRemoteTips = null)
{
    public IReadOnlyList<string> CandidateWarnings => Warnings ?? [];
    public bool Incomplete => Reason is "inspection_timeout" or "candidate_limit"
        or "git_command_limit" or "git_inspection_error";
    /// <summary>
    /// A same-card source this store cannot verify (CARD-1480) or cannot read at all (CARD-1640):
    /// dispatch blocks with the remedy instead of starting from the target.
    /// </summary>
    public bool SyncUnverified => Reason is "source_sync_unverified" or "source_unreadable";
}
