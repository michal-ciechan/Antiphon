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
    decimal CostUsd, string CostBasis, long LatencyMs)
{
    /// <summary>GitHub #169: <see cref="DecisionCall.HttpStatus"/>; null for older rows.</summary>
    public int? HttpStatus { get; init; }

    /// <summary>GitHub #169: <see cref="DecisionCall.ErrorReason"/>; null for older rows.</summary>
    public string? ErrorReason { get; init; }

    /// <summary>GitHub #169: <see cref="DecisionCall.ArtifactAttempt"/>; null for older rows.</summary>
    public int? ArtifactAttempt { get; init; }

    /// <summary>GitHub #169: <see cref="DecisionCall.ArtifactParts"/>; null for older rows.</summary>
    public IReadOnlyList<string>? ArtifactParts { get; init; }

    /// <summary>GitHub #171: <see cref="DecisionCall.CallId"/>; null for older rows.</summary>
    public Guid? CallId { get; init; }

    /// <summary>GitHub #171: <see cref="DecisionCall.ProviderCallId"/>; null for older rows.</summary>
    public string? ProviderCallId { get; init; }

    /// <summary>GitHub #171: <see cref="DecisionCall.CacheReadTokens"/>; null for older rows.</summary>
    public long? CacheReadTokens { get; init; }

    /// <summary>GitHub #171: <see cref="DecisionCall.CacheWriteTokens"/>; null for older rows.</summary>
    public long? CacheWriteTokens { get; init; }

    /// <summary>GitHub #171: <see cref="DecisionCall.ThinkingTokens"/>; null for older rows.</summary>
    public long? ThinkingTokens { get; init; }
}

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
    public const int MaxTimeoutSeconds = 600;

    public static async Task<NodeResult> PromptAsync(ReviewWalk walk, WorkflowNode node, ReviewNodeExecution execution, CancellationToken ct)
    {
        if (!TryReadParams(node, out var schema, out var template))
            return NodeResult.Fail("The prompt node needs prompt text and a flat string outputSchema.");

        if (!TryReadTimeout(node, out var timeout))
            return NodeResult.Fail($"The prompt node's timeout must be whole seconds from 1 to {MaxTimeoutSeconds}.");

        var chain = walk.ChainName(node);
        var completions = walk.Services.GetRequiredService<CompletionChain>();
        // One total budget covers the context fetch (the diff) and every chain call; each call is cut at what remains.
        var total = TotalBudget(walk, timeout);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(total);
        CompletionChainResult answered;
        try
        {
            CompletionRequest request;
            try
            {
                var context = await ReviewPromptContext.BuildAsync(walk, execution, node.ListParam("context"), budget.Token);
                request = ReviewPromptInputs.BuildRequest(walk, execution, node.ListParam("inputs"), template, context);
            }
            catch (ArgumentException)
            {
                return NodeResult.Fail("The prompt node's inputs, context or template references are invalid.");
            }

            request = request with { Instructions = $"{request.Instructions}\n\n{OutputRequirement(schema)}" };
            answered = await completions.CompleteAsync(chain, request, text => schema.TryParse(text, out _), budget.Token);
        }
        catch (DecisionChainException ex)
        {
            var kind = ex.Kind?.ToString() ?? "Exhausted";
            return NodeResult.Fail($"Prompt chain '{chain}' failed ({kind}): {DecisionChainException.SummarizeCalls(ex.Calls)}",
                Spend(ex.Calls), new PromptOutput(null, Attempts(ex.Calls)));
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            // The node's budget ran out: calls made before the cut, a paid schema failure included, keep their spend.
            var calls = (ex as CompletionChainCanceledException)?.Calls ?? [];
            return NodeResult.Fail($"Prompt chain '{chain}' gave no answer within {total.TotalSeconds:0}s.",
                Spend(calls), calls.Count > 0 ? new PromptOutput(null, Attempts(calls)) : null);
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

    /// <summary>
    /// The node's <c>timeout</c> (whole seconds, 1 to <see cref="MaxTimeoutSeconds"/>), else 120 seconds; never more
    /// than the executor lease less 10 seconds, so a walk keeps its claim.
    /// </summary>
    private static TimeSpan TotalBudget(ReviewWalk walk, int? timeout)
    {
        var lease = Math.Max(30, walk.Services.GetService<IOptions<ReviewExecutorSettings>>()?.Value.LeaseSeconds ?? 300);
        return TimeSpan.FromSeconds(Math.Min(timeout ?? MaxTotalSeconds, lease - 10));
    }

    /// <summary>An absent <c>timeout</c> reads as null; a present one must be whole seconds from 1 to <see cref="MaxTimeoutSeconds"/>.</summary>
    internal static bool TryReadTimeout(WorkflowNode node, out int? seconds)
    {
        seconds = null;
        if (!node.Params.TryGetValue("timeout", out var raw))
            return true;

        long? whole = raw switch
        {
            long l => l,
            int i => i,
            double d when d == Math.Floor(d) && Math.Abs(d) < int.MaxValue => (long)d,
            decimal m when m == decimal.Floor(m) && Math.Abs(m) < int.MaxValue => (long)m,
            _ => null,
        };
        if (whole is not (>= 1 and <= MaxTimeoutSeconds))
            return false;

        seconds = (int)whole.Value;
        return true;
    }

    private static PromptAttempt[] Attempts(IReadOnlyList<DecisionCall> calls) =>
        calls.Select(c => new PromptAttempt(c.Provider, c.Outcome, c.ResolvedModel, c.InputTokens, c.OutputTokens, c.CostUsd,
            c.CostBasis, (long)c.Latency.TotalMilliseconds)
        {
            HttpStatus = c.HttpStatus,
            ErrorReason = c.ErrorReason,
            ArtifactAttempt = c.ArtifactAttempt,
            ArtifactParts = c.ArtifactParts,
            CallId = c.CallId,
            ProviderCallId = c.ProviderCallId,
            CacheReadTokens = c.CacheReadTokens,
            CacheWriteTokens = c.CacheWriteTokens,
            ThinkingTokens = c.ThinkingTokens,
        }).ToArray();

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
