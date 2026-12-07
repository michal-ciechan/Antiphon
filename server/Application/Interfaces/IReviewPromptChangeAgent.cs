namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// GitHub #181: a layer a prompt change may be written to: its kind (<c>repo</c>, <c>team</c>, <c>org</c>), its label, the repo and folder
/// that hold it, whether the person asking may write it (and why not), and whether a run reads anchored patches from it.
/// </summary>
public sealed record ReviewPromptChangeLayer(string Kind, string Label, string Repo, string Path, bool Allowed, string? Why = null);

/// <summary>GitHub #181: one section of the prompt being changed: its anchor, text, the layer that set it, and the guard that locks it (if any).</summary>
public sealed record ReviewPromptChangeSection(string? Anchor, string Text, string SetBy, string? Guard);

/// <summary>
/// GitHub #181: what the change agent is asked: the person's request in their words, the prompt it is about (<see cref="Target"/>:
/// <c>reviewer-brief</c>, <c>reviewer</c>, <c>check:&lt;id&gt;</c> or <c>template:&lt;name&gt;</c>) and the section they picked, the prompt's
/// sections with who set each, the layers it may write, the layer the person asked for (if any), and the completion chain to use.
/// </summary>
public sealed record ReviewPromptChangeAgentRequest(
    string Request,
    string Target,
    string? Anchor,
    string PromptText,
    IReadOnlyList<ReviewPromptChangeSection> Sections,
    IReadOnlyList<ReviewPromptChangeLayer> Layers,
    string? PreferredLayer,
    string Chain);

/// <summary>GitHub #181: one anchored patch operation (#176): <c>append</c>, <c>prepend</c>, <c>replace</c> or <c>remove</c> of a section.</summary>
public sealed record ReviewPromptChangeOp(string Op, string Anchor, string Text);

/// <summary>
/// GitHub #181: the agent's proposal: the layer kind it chose and why, the smallest change as anchored patch operations (or, for a prompt
/// without anchors, <see cref="Extends"/>: text added at its end), a one-line summary, and the model and cost of the call.
/// <see cref="Problem"/> says why no proposal could be made.
/// </summary>
public sealed record ReviewPromptChangeProposal(string Layer, string Why, IReadOnlyList<ReviewPromptChangeOp> Ops, string? Extends, string Summary)
{
    public string? Model { get; init; }
    public decimal CostUsd { get; init; }
    public string? Problem { get; init; }
}

/// <summary>GitHub #181: the agent that turns a prompt change request in plain words into an anchored patch in the right layer.</summary>
public interface IReviewPromptChangeAgent
{
    Task<ReviewPromptChangeProposal> ProposeAsync(ReviewPromptChangeAgentRequest request, CancellationToken ct);
}
