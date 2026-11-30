using System.Text.RegularExpressions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review.Execution;

/// <summary>
/// A Prompt node's stored output (GH-63): the accepted values only, or none after a failure, and bounded
/// metadata for every call the chain made. Prompts, input data and raw responses are never stored.
/// </summary>
public sealed record PromptOutput(IReadOnlyDictionary<string, string>? Values, IReadOnlyList<PromptAttempt> Attempts);

/// <summary>One chain call: the entry's provider alias, its stable outcome code, and its spend.</summary>
public sealed record PromptAttempt(string Provider, string Outcome, string? Model, long InputTokens, long OutputTokens,
    decimal CostUsd, string CostBasis, long LatencyMs);

/// <summary>
/// Runs a Prompt node (GH-63 S2): builds the request from the named input blocks, asks the node's
/// completion chain for one JSON object, admits a response only when the output schema parses it (a
/// malformed paid answer falls through to the next entry; a rejected request stops the chain), and
/// stores only the parsed values. A failure carries any spend; the executor applies onFailure.
/// </summary>
internal static partial class ReviewPromptSteps
{
    public const int MaxPromptChars = 8 * 1024;
    public const int MaxInputs = 8;
    private const int MaxTotalSeconds = 120;

    public static async Task<NodeResult> PromptAsync(ReviewWalk walk, WorkflowNode node, ReviewNodeExecution execution, CancellationToken ct)
    {
        if (!TryReadParams(node, out var schema, out var template))
            return NodeResult.Fail("The prompt node needs prompt text and a flat string outputSchema.");

        CompletionRequest request;
        try
        {
            request = ReviewPromptInputs.BuildRequest(walk, execution, node.ListParam("inputs"), template);
        }
        catch (ArgumentException)
        {
            return NodeResult.Fail("The prompt node's inputs or template references are invalid.");
        }

        request = request with { Instructions = $"{request.Instructions}\n\n{OutputRequirement(schema)}" };
        var chain = ReviewWorkflowSteps.Control(node.Kind)!.Contract.Chain!.Resolve(node).Value;
        var completions = walk.Services.GetRequiredService<CompletionChain>();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TotalBudget(walk));
        CompletionChainResult answered;
        try
        {
            answered = await completions.CompleteAsync(chain, request, text => schema.TryParse(text, out _), budget.Token);
        }
        catch (DecisionChainException ex)
        {
            var kind = ex.Kind?.ToString() ?? "Exhausted";
            return NodeResult.Fail($"Prompt chain '{chain}' failed ({kind}): {DecisionChainException.SummarizeCalls(ex.Calls)}",
                Spend(ex.Calls), new PromptOutput(null, Attempts(ex.Calls)));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return NodeResult.Fail($"Prompt chain '{chain}' gave no answer within {TotalBudget(walk).TotalSeconds:0}s.");
        }

        if (!schema.TryParse(answered.Text, out var values))
            throw new InvalidOperationException("The completion chain admitted a response the prompt schema refuses.");

        return NodeResult.Ok(null, $"Prompt answered {values.Count} field(s) via {answered.ServedBy.Provider}",
            new PromptOutput(values, Attempts(answered.Calls)), NodeUsage.From(answered.Calls, answered.CostUsd));
    }

    /// <summary>The authored prompt and schema a Prompt node needs; shared with the validator.</summary>
    internal static bool TryReadParams(WorkflowNode node, out ReviewPromptOutputSchema schema, out string template)
    {
        schema = null!;
        template = "";
        if (!node.Params.TryGetValue("outputSchema", out var raw) || !ReviewPromptOutputSchema.TryRead(raw, out var read)
            || !node.Params.TryGetValue("prompt", out var prompt) || prompt is not string { Length: > 0 and <= MaxPromptChars } text
            || string.IsNullOrWhiteSpace(text))
            return false;

        schema = read;
        template = text;
        return true;
    }

    /// <summary>The text inside each <c>{{...}}</c> in an authored template.</summary>
    internal static IEnumerable<string> TemplateTokens(string template) =>
        Token().Matches(template).Select(match => match.Groups["token"].Value);

    [GeneratedRegex(@"\{\{(?<token>[^{}]*)\}\}", RegexOptions.CultureInvariant)]
    private static partial Regex Token();

    private static string OutputRequirement(ReviewPromptOutputSchema schema) =>
        "Answer with exactly one JSON object and nothing before or after it. It has exactly these keys, each once, "
        + $"each a nonblank string of at most {ReviewPromptOutputSchema.MaxFieldCharacters} characters: "
        + string.Join(", ", schema.Fields) + ".";

    /// <summary>The smaller of 120 seconds and the executor lease less 10 seconds, so a walk keeps its claim.</summary>
    private static TimeSpan TotalBudget(ReviewWalk walk)
    {
        var lease = Math.Max(30, walk.Services.GetService<IOptions<ReviewExecutorSettings>>()?.Value.LeaseSeconds ?? 300);
        return TimeSpan.FromSeconds(Math.Min(MaxTotalSeconds, lease - 10));
    }

    private static PromptAttempt[] Attempts(IReadOnlyList<DecisionCall> calls) =>
        calls.Select(c => new PromptAttempt(c.Provider, c.Outcome, c.ResolvedModel, c.InputTokens, c.OutputTokens, c.CostUsd,
            c.CostBasis, (long)c.Latency.TotalMilliseconds)).ToArray();

    /// <summary>The spend of a failed chain, attributed to the last provider that answered, or null when none did.</summary>
    private static NodeUsage? Spend(IReadOnlyList<DecisionCall> calls)
    {
        if (calls.LastOrDefault(c => c.ResolvedModel is not null) is not { } billed)
            return null;

        ReviewTransport? transport = Enum.TryParse<ReviewTransport>(billed.Transport, ignoreCase: true, out var parsed) ? parsed : null;
        var bases = calls.Where(c => c.ResolvedModel is not null).Select(c => c.CostBasis).Distinct(StringComparer.Ordinal).Count();
        return new NodeUsage(billed.Provider, billed.ResolvedModel, transport, calls.Sum(c => c.InputTokens), calls.Sum(c => c.OutputTokens),
            calls.Sum(c => c.CostUsd), bases > 1 ? "api-equivalent" : billed.CostBasis);
    }
}
