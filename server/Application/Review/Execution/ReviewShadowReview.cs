using System.Text.Json;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Review.Execution;

/// <summary>GitHub #210: one shadow finding as the run page shows it, apart from the real review; never posted or counted.</summary>
public sealed record ReviewShadowFindingDto(int Iteration, string Group, string CheckId, string Severity, double Confidence, string FilePath,
    int? Line, bool InDiff, string Anchor, string Title, string Body, string? Suggestion, string? Note);

/// <summary>GitHub #210: one shadow check's status row from its reviewer in an iteration (pass, finding, n/a or unverified).</summary>
public sealed record ReviewShadowCheckDto(int Iteration, string Group, string CheckId, string Status, string? Detail);

/// <summary>GitHub #210: the shadow review a run recorded: each iteration's latest collate, its shadow findings and check rows.</summary>
public static class ReviewShadowReview
{
    public static (IReadOnlyList<ReviewShadowFindingDto> Findings, IReadOnlyList<ReviewShadowCheckDto> Checks) Of(ReviewRun run)
    {
        var findings = new List<ReviewShadowFindingDto>();
        var checks = new List<ReviewShadowCheckDto>();
        foreach (var iteration in run.Nodes.Where(n => n.OutputJson is { } json && json.Contains("\"shadowChecks\"", StringComparison.Ordinal))
                     .GroupBy(n => n.Iteration).OrderBy(g => g.Key))
        {
            var output = iteration.OrderByDescending(n => n.Sequence).Select(n => Read(n.OutputJson)).FirstOrDefault(o => o?.ShadowChecks is not null);
            if (output is null)
                continue;
            findings.AddRange((output.Shadow ?? []).Select(f => new ReviewShadowFindingDto(iteration.Key, f.Group, f.Check, f.Severity, f.Confidence,
                f.File, f.Line, f.InDiff, f.Anchor, f.Title, f.Body, f.Suggestion, f.Note)));
            checks.AddRange((output.ShadowChecks ?? []).Select(c => new ReviewShadowCheckDto(iteration.Key, c.Group, c.Check, c.Status, c.Detail)));
        }

        return (findings, checks);
    }

    private static CollateOutput? Read(string? json)
    {
        try
        {
            return json is null ? null : JsonSerializer.Deserialize<CollateOutput>(json, ReviewWalk.Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
