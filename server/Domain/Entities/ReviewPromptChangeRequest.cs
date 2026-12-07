using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Domain.Entities;

/// <summary>
/// GitHub #181: a prompt change asked for in plain words, the change agent's proposal and the pull request it became. <see cref="Status"/>
/// is <c>proposed</c> (an anchored patch and its final-prompt diff wait for confirmation), <c>refused</c> (a guard or a permission blocks
/// it: <see cref="Guard"/> or <see cref="Problem"/> says which), <c>failed</c> (no usable proposal) or <c>opened</c> (the pull request is open
/// against the repo that owns the layer). Shown on the run's and the repo's prompts view.
/// </summary>
public sealed class ReviewPromptChangeRequest
{
    public Guid Id { get; set; }

    /// <summary>The run whose prompts view the request was made from; null for a request made from a preview.</summary>
    public Guid? RunId { get; set; }

    public ReviewHost Host { get; set; }

    /// <summary>The reviewed repo (<c>owner/name</c>).</summary>
    public string Repo { get; set; } = "";

    /// <summary>The prompt (<c>reviewer-brief</c>, <c>reviewer</c>, <c>check:&lt;id&gt;</c>, <c>template:&lt;name&gt;</c>) and the section picked.</summary>
    public string Target { get; set; } = "";

    public string? Anchor { get; set; }

    /// <summary>The final prompt the request was made on (<c>reviewer/&lt;group&gt;</c>), whose before and after are shown.</summary>
    public string? PromptKey { get; set; }

    /// <summary>The request in the person's words.</summary>
    public string Request { get; set; } = "";

    public string RequestedBy { get; set; } = "";

    public string Status { get; set; } = "";

    /// <summary>The layer's kind (<c>repo</c>, <c>team</c>, <c>org</c>) and label, the repo that owns it and the file the change writes there.</summary>
    public string? LayerKind { get; set; }

    public string? Layer { get; set; }

    public string? LayerRepo { get; set; }

    public string? FilePath { get; set; }

    /// <summary>Why the agent chose the layer, and its one-line summary.</summary>
    public string? Why { get; set; }

    public string? Summary { get; set; }

    /// <summary>The anchored patch file's full text.</summary>
    public string? PatchText { get; set; }

    /// <summary>The final prompt before and after the change, and their line diff.</summary>
    public string? BeforePrompt { get; set; }

    public string? AfterPrompt { get; set; }

    public string? PromptDiff { get; set; }

    /// <summary>The guard that refused the change, and why a request was refused or failed.</summary>
    public string? Guard { get; set; }

    public string? Problem { get; set; }

    /// <summary>The preview the proposal was made against (jsonb), so confirming opens the same change.</summary>
    public string? PreviewJson { get; set; }

    public string? Model { get; set; }

    public decimal CostUsd { get; set; }

    public int? PullRequestNumber { get; set; }

    public string? PullRequestUrl { get; set; }

    public string? Branch { get; set; }

    /// <summary>The eval variant (#165) that points at the pull request's ref, and the eval started with it.</summary>
    public string? EvalVariant { get; set; }

    public string? EvalId { get; set; }

    public string? ConfirmedBy { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }

    public DateTime? ConfirmedAt { get; set; }
}
