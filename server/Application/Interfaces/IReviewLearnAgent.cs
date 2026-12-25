namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// GitHub #191: one learn signal as the learn agent reads it: what the person said (<see cref="Outcome"/>, the instruction and its scope,
/// the reply), the finding it was on, and the thread.
/// </summary>
public sealed record ReviewLearnAgentSignal(string Outcome, bool StandingInstruction, string? Instruction, string? Scope, string? ScopePath,
    string? Reply, string FindingTitle, string FindingBody, string FilePath, string? ThreadUrl, string Actor);

/// <summary>
/// GitHub #191: what the learn agent is asked: one group of signals (the same check, path and repo), the check that posted the findings
/// (its text with its anchors, severity and whether it is locked or gates on a person), the layer the change will be written to, and the
/// completion chain to use.
/// </summary>
public sealed record ReviewLearnAgentRequest(
    string Repo,
    string? Team,
    string? CheckId,
    string? CheckText,
    IReadOnlyList<string> CheckAnchors,
    string? CheckSeverity,
    string? PathGlob,
    string LayerKind,
    IReadOnlyList<ReviewLearnAgentSignal> Signals,
    string Chain);

/// <summary>
/// GitHub #191: the learn agent's smallest change. <see cref="Kind"/> is <c>do-not-flag</c> (a line on the check that posted the finding),
/// <c>example</c> (an Examples entry on that check), <c>context-note</c> (a note for future packs), <c>severity</c> (the check's new
/// <see cref="Severity"/>) or <c>new-check</c> (a candidate check: <see cref="NewCheckId"/>, <see cref="NewCheckTitle"/> and the prompt in
/// <see cref="Text"/>). <see cref="Normalized"/> states the change without repo-specific names, so the same change in another repo reads the
/// same (promotion). <see cref="Problem"/> says why no change is proposed.
/// </summary>
public sealed record ReviewLearnAgentProposal(string Kind, string Text, string Summary, string Why, string Normalized)
{
    public string? Severity { get; init; }
    public string? NewCheckId { get; init; }
    public string? NewCheckTitle { get; init; }
    public string? Model { get; init; }
    public decimal CostUsd { get; init; }
    public string? Problem { get; init; }
}

/// <summary>GitHub #191: the strong model that turns a group of learn signals into the smallest check or prompt change.</summary>
public interface IReviewLearnAgent
{
    /// <summary>The version of the agent's prompt, recorded in each proposal's provenance.</summary>
    string PromptVersion { get; }

    Task<ReviewLearnAgentProposal> ProposeAsync(ReviewLearnAgentRequest request, CancellationToken ct);
}
