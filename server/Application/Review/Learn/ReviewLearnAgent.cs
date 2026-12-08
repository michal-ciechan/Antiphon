using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Decisions;

namespace Antiphon.Server.Application.Review.Learn;

/// <summary>
/// GitHub #191: the default learn agent: one call to the completion chain <c>Review:Learn:Chain</c> (by default <c>completions-deep</c>,
/// the top tier) with the signal group and the check, answered with a JSON proposal of the smallest change. With no such chain configured
/// the proposal carries a problem; a model is never called without one.
/// </summary>
public sealed class CompletionReviewLearnAgent(CompletionChain completions) : IReviewLearnAgent
{
    public const int MaxCheckChars = 20_000;

    public const string Guidance = """
        You improve the checks and prompts of the Antiphon code review engine from what people said on its findings. You get one group of
        replies on findings of the same check, in the same repo and path, and the check's text. Propose the SMALLEST change that would have
        produced the outcome the people expected. Pick one kind:
        - "do-not-flag": a line added to the check that posted the findings, saying what not to flag (for false positives and by-design code).
        - "example": an Examples entry on that check (a bad and a good case), when the finding's suggestion was the wrong direction.
        - "context-note": a note for future reviews ("in this repo, X is only added when Y"), from a standing instruction about the code.
        - "severity": a new severity for the check (nit, minor, major or blocker), when people say it matters more or less than posted.
        - "new-check": a new candidate check, from a missed issue or a standing instruction no existing check covers; give its id
          (letters, digits and '-'), title and prompt.
        Write the text as it should read in the check or note, in the imperative, keeping every condition the people set. Never weaken
        a check further than the replies ask. "normalized" states the change in a few words without repo, path or people names, so the
        same rule from another repo reads the same.
        Answer with one JSON object only, no prose and no code fence:
        {"kind": "do-not-flag|example|context-note|severity|new-check", "text": "<text added>", "severity": null, "newCheckId": null, "newCheckTitle": null, "summary": "<one line>", "why": "<why this change>", "normalized": "<the rule in a few words>"}
        Answer {"kind": "none", "why": "<why>"} when the replies ask for no change.
        """;

    /// <summary><c>learn-v1-&lt;sha12&gt;</c> over <see cref="Guidance"/>: a new prompt is a new version.</summary>
    public static readonly string Version = "learn-v1-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Guidance)))[..12];

    public string PromptVersion => Version;

    public async Task<ReviewLearnAgentProposal> ProposeAsync(ReviewLearnAgentRequest request, CancellationToken ct)
    {
        if (!completions.IsConfigured(request.Chain))
            return new ReviewLearnAgentProposal("", "", "", "", "")
            {
                Problem = $"the learn chain '{request.Chain}' is not configured (Review:Learn:Chain, Review:Completions:Chains)",
            };
        var signals = new StringBuilder();
        for (var i = 0; i < request.Signals.Count; i++)
        {
            var s = request.Signals[i];
            signals.Append("### Reply ").Append(i + 1).Append(" by ").Append(s.Actor).Append(": ").Append(s.Outcome)
                .Append(s.StandingInstruction ? " (gives a standing instruction" + (s.Scope is { } scope ? $", scope {scope}{(s.ScopePath is { } p ? $" {p}" : "")}" : "") + ")" : "")
                .AppendLine()
                .Append("Finding at ").Append(s.FilePath).Append(": ").AppendLine(s.FindingTitle)
                .AppendLine(Clip(s.FindingBody, 1500));
            if (s.Instruction is { Length: > 0 } instruction)
                signals.Append("Instruction: ").AppendLine(Clip(instruction, 1500));
            if (s.Reply is { Length: > 0 } reply)
                signals.Append("Reply: ").AppendLine(Clip(reply, 1500));
            signals.AppendLine();
        }

        var check = request.CheckId is null
            ? "(the findings came from no check)"
            : $"{request.CheckId} (severity {request.CheckSeverity ?? "unknown"}; sections: {string.Join(", ", request.CheckAnchors)})\n\n"
              + Clip(request.CheckText ?? "(the check's text is not in this configuration)", MaxCheckChars);
        var inputs = new List<CompletionInput>
        {
            new("signals", signals.ToString(), "What people said on the findings"),
            new("check", check, "The check that posted them"),
            new("scope", $"repo {request.Repo}{(request.Team is { } team ? $", team {team}" : "")}{(request.PathGlob is { } glob ? $", path {glob}" : "")}; "
                + $"the change is written to the {request.LayerKind} layer", "Where the change applies"),
        };
        var result = await completions.CompleteAsync(request.Chain, new CompletionRequest(Guidance, inputs, "text"), ct);
        return Parse(result.Text) with { Model = result.ServedBy.ResolvedModel, CostUsd = result.CostUsd };
    }

    /// <summary>The agent's JSON answer; an answer that does not read as one carries a problem, never a silent change.</summary>
    public static ReviewLearnAgentProposal Parse(string text)
    {
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        try
        {
            if (start >= 0 && end > start)
            {
                using var doc = JsonDocument.Parse(text[start..(end + 1)]);
                var root = doc.RootElement;
                string? Read(string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                var kind = (Read("kind") ?? "").Trim().ToLowerInvariant();
                var proposal = new ReviewLearnAgentProposal(kind, Read("text")?.Trim() ?? "", Read("summary")?.Trim() ?? "", Read("why")?.Trim() ?? "",
                    Read("normalized")?.Trim() ?? "")
                {
                    Severity = Read("severity")?.Trim().ToLowerInvariant(),
                    NewCheckId = Read("newCheckId")?.Trim(),
                    NewCheckTitle = Read("newCheckTitle")?.Trim(),
                };
                return kind == "none" ? proposal with { Problem = $"the learn agent proposes no change: {proposal.Why}" } : proposal;
            }
        }
        catch (JsonException)
        {
        }

        return new ReviewLearnAgentProposal("", "", "", "", "")
        {
            Problem = "the learn agent's answer is not the JSON proposal asked for: " + (text.Length <= 500 ? text : text[..500]),
        };
    }

    private static string Clip(string text, int max) => text.Length <= max ? text : text[..max] + " ...";
}
