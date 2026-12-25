using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Domain.Entities;

/// <summary>
/// GitHub #236: a pull request and the agent work that built it. Written when Antiphon opens the PR (a card's
/// <c>POST /api/cards/{id}/pr</c>) or detects it (a review subject whose head branch is an agent task's or a card's worktree
/// branch). One row per PR; <see cref="OwnerLogin"/> is the person whose agent built it (the task's or card's owner).
/// </summary>
public sealed class ChangeLink
{
    public const string SourceOpened = "opened";
    public const string SourceDetected = "detected";

    public Guid Id { get; set; }
    public ReviewHost Host { get; set; } = ReviewHost.GitHub;

    /// <summary><c>owner/name</c>.</summary>
    public string Repo { get; set; } = "";

    public int PrNumber { get; set; }
    public string HeadRef { get; set; } = "";
    public string? Url { get; set; }

    /// <summary>The agent task that built the branch (the latest task on it), when known.</summary>
    public Guid? AgentTaskId { get; set; }

    public Guid? CardId { get; set; }
    public string? OwnerLogin { get; set; }

    /// <summary><see cref="SourceOpened"/> or <see cref="SourceDetected"/>.</summary>
    public string Source { get; set; } = SourceDetected;

    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>
/// GitHub #236: one "Send agent to fix" on a change: who started it (or the repo rule that did, and why), what it was given (open
/// findings, failed checks) and the agent task doing it. Shown on the change's timeline (the review run page).
/// </summary>
public sealed class ChangeFix
{
    public const string ModeResumed = "resumed";
    public const string ModeFresh = "fresh";

    public Guid Id { get; set; }
    public Guid RunId { get; set; }
    public string Repo { get; set; } = "";
    public int? PrNumber { get; set; }
    public int Round { get; set; }

    /// <summary>The PR head the fix was started at; an automatic check fix runs once per head.</summary>
    public string HeadSha { get; set; } = "";

    public List<Guid> FindingIds { get; set; } = [];
    public List<string> FailedChecks { get; set; } = [];
    public string StartedBy { get; set; } = "";
    public bool Automatic { get; set; }
    public string Reason { get; set; } = "";
    public Guid? AgentTaskId { get; set; }

    /// <summary><see cref="ModeResumed"/> (a follow-up on the agent that built the change) or <see cref="ModeFresh"/>.</summary>
    public string Mode { get; set; } = ModeFresh;

    public DateTime CreatedAt { get; set; }
}
