using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Decisions;

namespace Antiphon.Server.Application.Review.Layers;

/// <summary>
/// GitHub #181: the default prompt change agent: one call to the completion chain <c>Review:Layers:PromptChangeChain</c> (by default
/// <c>completions-deep</c>, the top tier) with the request, the prompt and its sections, and the layers it may write, answered with a JSON
/// proposal: the layer, why, and the smallest anchored patch (#176). With no such chain configured the proposal carries a problem.
/// </summary>
public sealed class CompletionReviewPromptChangeAgent(CompletionChain completions) : IReviewPromptChangeAgent
{
    public const int MaxPromptChars = 40_000;

    public const string Guidance = """
        You change the review prompts of the Antiphon review engine. A person asked for a change in plain words. The prompt is assembled from
        layers (built-in, instance, org, team, facets, the reviewed repo's .antiphon/review); each layer may add an anchored patch
        (prompts/*.patch.md) that changes a named section of a prompt: append, prepend, replace or remove the section with that anchor.
        Decide which of the writable layers the change belongs in: the repo layer for a rule about this repository's code, a team layer for a
        rule of the team that owns several repos, the org layer for a rule for every repo. Then write the smallest change: prefer append or
        prepend to the most fitting existing section; replace or remove only when the request needs it. A section with a guard may only be
        appended or prepended to. Never copy the whole prompt. When the prompt has no anchors, add the text at its end ("extends").
        Answer with one JSON object only, no prose and no code fence:
        {"layer": "repo|team|org", "why": "<why this layer>", "ops": [{"op": "append|prepend|replace|remove", "anchor": "<anchor>", "text": "<text>"}], "extends": null, "summary": "<one line>"}
        """;

    public async Task<ReviewPromptChangeProposal> ProposeAsync(ReviewPromptChangeAgentRequest request, CancellationToken ct)
    {
        if (!completions.IsConfigured(request.Chain))
            return new ReviewPromptChangeProposal("", "", [], null, "")
            {
                Problem = $"the prompt change chain '{request.Chain}' is not configured (Review:Layers:PromptChangeChain, Review:Completions:Chains)",
            };
        var sections = new StringBuilder();
        foreach (var section in request.Sections)
            sections.Append("- ").Append(section.Anchor ?? "(no anchor)").Append(": set by ").Append(section.SetBy)
                .AppendLine(section.Guard is { } guard ? $"; locked by {guard} (append or prepend only)" : "");
        var layers = new StringBuilder();
        foreach (var layer in request.Layers)
            layers.Append("- ").Append(layer.Kind).Append(": ").Append(layer.Label).Append(" (").Append(layer.Repo).Append(':').Append(layer.Path).Append(')')
                .AppendLine(layer.Allowed ? "" : $"; not writable: {layer.Why}");
        var prompt = request.PromptText.Length <= MaxPromptChars ? request.PromptText : request.PromptText[..MaxPromptChars] + "\n[truncated]";
        var inputs = new List<CompletionInput>
        {
            new("request", request.Request, "The change the person asked for"),
            new("prompt", $"{request.Target}{(request.Anchor is { } anchor ? $" (the section they picked: {anchor})" : "")}\n\n{prompt}", "The prompt as a run reads it"),
            new("sections", sections.Length == 0 ? "(the prompt has no anchored sections)" : sections.ToString(), "Its sections"),
            new("layers", layers.ToString() + (request.PreferredLayer is { } preferred ? $"\nThe person asked for the {preferred} layer." : ""),
                "The layers you may write"),
        };
        var result = await completions.CompleteAsync(request.Chain, new CompletionRequest(Guidance, inputs, "text"), ct);
        return Parse(result.Text) with { Model = result.ServedBy.ResolvedModel, CostUsd = result.CostUsd };
    }

    /// <summary>The agent's JSON answer; an answer that does not read as one carries a problem, never a silent change.</summary>
    public static ReviewPromptChangeProposal Parse(string text)
    {
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        try
        {
            if (start >= 0 && end > start)
            {
                using var doc = JsonDocument.Parse(text[start..(end + 1)]);
                var root = doc.RootElement;
                string Read(string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
                var ops = new List<ReviewPromptChangeOp>();
                if (root.TryGetProperty("ops", out var list) && list.ValueKind == JsonValueKind.Array)
                {
                    foreach (var op in list.EnumerateArray().Where(o => o.ValueKind == JsonValueKind.Object))
                    {
                        string Field(string name) => op.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
                        ops.Add(new ReviewPromptChangeOp(Field("op").Trim().ToLowerInvariant(), Field("anchor").Trim(), Field("text")));
                    }
                }

                var extends = Read("extends");
                return new ReviewPromptChangeProposal(Read("layer").Trim().ToLowerInvariant(), Read("why"), ops, extends.Length == 0 ? null : extends,
                    Read("summary"));
            }
        }
        catch (JsonException)
        {
        }

        return new ReviewPromptChangeProposal("", "", [], null, "")
        {
            Problem = "the change agent's answer is not the JSON proposal asked for: " + (text.Length <= 500 ? text : text[..500]),
        };
    }
}
