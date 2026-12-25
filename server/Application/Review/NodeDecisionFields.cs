using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// Reads the structured decision fields of a stored decision execution for the run view (GH-61).
/// Output is read by shape, not by node id, so a renamed categorise or select step still shows its
/// fields: a <c>changeKind</c> with the six scores and categories, or <c>candidates</c> with the
/// checks marked selected. Anything else, including output stored before these fields existed or
/// output that does not parse, yields null and the execution renders as before.
/// GitHub #104 adds each answer's trace (<c>decisionAnswers</c>); GitHub #128 adds every chain call of a Decision or
/// Completion execution (<c>decisionCalls</c>, bounded, with <c>decisionCallsOmitted</c> past the cap).
/// </summary>
public static class NodeDecisionFields
{
    /// <summary>GitHub #128: at most this many chain calls are stored per execution; the rest are counted in <c>decisionCallsOmitted</c>.</summary>
    public const int MaxStoredCalls = 64;

    /// <summary>GitHub #128: at most this many question names are stored per call; <c>questionCount</c> keeps the full count.</summary>
    public const int MaxStoredQuestions = 16;

    /// <summary>GitHub #128: each stored text value (chain, provider, transport, model, outcome, basis, question name) is cut to this length.</summary>
    public const int MaxStoredText = 128;

    /// <summary>CARD-2180: rejected candidates returned on the run, after every selected and shadow-selected row.</summary>
    public const int MaxReturnedRejectedCandidates = 32;

    /// <summary>CARD-2180: each newly projected string is cut to this length. A cut value ends with an ellipsis.</summary>
    public const int MaxProjectedText = 240;

    internal const string AnswersKey = "decisionAnswers";
    internal const string CallsKey = "decisionCalls";
    internal const string CallsOmittedKey = "decisionCallsOmitted";

    /// <summary>
    /// What an execution of <paramref name="kind"/> stores as its output, or null to store nothing: the step's output, with the
    /// GitHub #104 answer traces beside it when there are any, and for a Decision or Completion execution (GitHub #128) every
    /// chain call behind <paramref name="usage"/>, as a Prompt execution keeps its attempts. A step that produced no output and
    /// no answer traces keeps no calls either, so a row's "has output" reads stay as they were.
    /// </summary>
    internal static string? StoredOutput(ReviewNodeKind kind, object? output, NodeUsage? usage)
    {
        var answers = usage?.AnswerTraces ?? [];
        IReadOnlyList<DecisionCall> calls = kind is ReviewNodeKind.Decision or ReviewNodeKind.Completion && (output is not null || answers.Count > 0)
            ? usage?.Calls ?? []
            : [];
        if (answers.Count > 0 || calls.Count > 0)
            return Write(output, answers, calls);
        return output is null ? null : ReviewWalk.ToJson(output);
    }

    internal static string Write(object? output, IReadOnlyList<DecisionAnswerTrace> answers) => Write(output, answers, []);

    /// <summary>
    /// The step's output with the GitHub #104 answer traces (when any) and the GitHub #128 call list (when any, bounded)
    /// beside its own fields. An output that is not a JSON object is stored as it is, with neither.
    /// </summary>
    internal static string Write(object? output, IReadOnlyList<DecisionAnswerTrace> answers, IReadOnlyList<DecisionCall> calls)
    {
        if ((output is null ? new JsonObject() : JsonSerializer.SerializeToNode(output, ReviewWalk.Json)) is not JsonObject root)
            return ReviewWalk.ToJson(output!);

        if (answers.Count > 0)
            root[AnswersKey] = JsonSerializer.SerializeToNode(answers, ReviewWalk.Json);
        if (calls.Count > 0)
        {
            root[CallsKey] = JsonSerializer.SerializeToNode(Bound(calls), ReviewWalk.Json);
            if (calls.Count > MaxStoredCalls)
                root[CallsOmittedKey] = calls.Count - MaxStoredCalls;
        }
        return ReviewWalk.ToJson(root);
    }

    /// <summary>The first <see cref="MaxStoredCalls"/> calls, in the order made, with text truncated and question names capped.</summary>
    internal static IReadOnlyList<DecisionCallTrace> Bound(IReadOnlyList<DecisionCall> calls) =>
        calls.Take(MaxStoredCalls).Select(c => new DecisionCallTrace(
            Cut(c.Chain), c.Entry, Cut(c.Provider), Cut(c.Transport), c.ResolvedModel is null ? null : Cut(c.ResolvedModel), Cut(c.Outcome),
            c.Questions.Take(MaxStoredQuestions).Select(Cut).ToList(), c.Questions.Count, c.InputTokens, c.OutputTokens, c.CostUsd,
            Cut(c.CostBasis), (long)Math.Max(0, c.Latency.TotalMilliseconds), c.StartedAt)
        {
            Reason = c.Reason is null ? null : Cut(c.Reason),
            // GitHub #169: the HTTP status, the enumerated error reason and the artifact attempt that kept the call's input and output.
            HttpStatus = c.HttpStatus,
            ErrorReason = c.ErrorReason is null ? null : Cut(c.ErrorReason),
            ArtifactAttempt = c.ArtifactAttempt,
            ArtifactParts = c.ArtifactParts?.Select(Cut).ToList(),
            // GitHub #171: the call's id (naming its record parts), the provider's id for it and its token split.
            CallId = c.CallId,
            ProviderCallId = c.ProviderCallId is null ? null : Cut(c.ProviderCallId),
            CacheReadTokens = c.CacheReadTokens,
            CacheWriteTokens = c.CacheWriteTokens,
            ThinkingTokens = c.ThinkingTokens,
        }).ToList();

    /// <summary>
    /// GitHub #128: the chain calls a Decision or Completion execution stored, in the order made, and how many were left out
    /// by <see cref="MaxStoredCalls"/>. Empty for other rows, older rows and output that does not parse.
    /// </summary>
    public static (IReadOnlyList<DecisionCallTrace> Calls, int Omitted) ReadCalls(ReviewNodeExecution execution)
    {
        if (execution.Kind is not (ReviewNodeKind.Decision or ReviewNodeKind.Completion) || execution.OutputJson is not { Length: > 0 } json)
            return ([], 0);

        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object ? Calls(document.RootElement) : ([], 0);
        }
        catch (JsonException)
        {
            return ([], 0);
        }
    }

    public static NodeDecisionDto? Read(ReviewNodeExecution execution)
    {
        if (execution.OutputJson is not { Length: > 0 } json)
            return null;

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            var answers = root.TryGetProperty(AnswersKey, out var stored) && stored.ValueKind == JsonValueKind.Array
                ? stored.Deserialize<IReadOnlyList<DecisionAnswerTrace>>(ReviewWalk.Json)
                : null;
            var (calls, omitted) = execution.Kind is ReviewNodeKind.Decision or ReviewNodeKind.Completion ? Calls(root) : ([], 0);
            var storedCalls = calls.Count > 0 ? calls : null;
            if (execution.Kind != ReviewNodeKind.Decision)
                return answers is { Count: > 0 } || storedCalls is not null
                    ? new NodeDecisionDto(null, null, null, null, answers, storedCalls, omitted)
                    : null;

            var changeKind = String(root, "changeKind");
            var scores = Scores(root);
            var categories = Strings(root, "categories");
            var selected = SelectedChecks(root);
            var (candidates, candidatesOmitted) = ReadCandidates(root);
            return changeKind is null && scores is null && categories is null && selected is null && answers is null && storedCalls is null
                && candidates is null
                ? null
                : new NodeDecisionDto(changeKind, scores, categories, selected, answers, storedCalls, omitted, candidates, candidatesOmitted);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static (IReadOnlyList<DecisionCallTrace> Calls, int Omitted) Calls(JsonElement root)
    {
        if (!root.TryGetProperty(CallsKey, out var stored) || stored.ValueKind != JsonValueKind.Array)
            return ([], 0);

        var calls = (stored.Deserialize<IReadOnlyList<DecisionCallTrace?>>(ReviewWalk.Json) ?? [])
            .OfType<DecisionCallTrace>().Where(c => c.Provider is not null && c.Outcome is not null)
            .Select(c => c with { Questions = c.Questions ?? [] }).ToList();
        return (calls, Math.Max(0, Int(root, CallsOmittedKey) ?? 0));
    }

    /// <summary><paramref name="value"/> cut to <see cref="MaxStoredText"/> characters, never between a surrogate pair.</summary>
    private static string Cut(string value)
    {
        if (value is null || value.Length <= MaxStoredText)
            return value!;
        var length = char.IsHighSurrogate(value[MaxStoredText - 1]) ? MaxStoredText - 1 : MaxStoredText;
        return value[..length];
    }

    /// <summary>
    /// <paramref name="value"/> cut to <see cref="MaxProjectedText"/> characters. A longer value keeps 239 code units
    /// (238 when the next unit would split a surrogate pair) and ends with an ellipsis.
    /// </summary>
    internal static string ProjectText(string value)
    {
        if (value.Length <= MaxProjectedText)
            return value;
        var budget = MaxProjectedText - 1;
        var length = char.IsHighSurrogate(value[budget - 1]) ? budget - 1 : budget;
        return string.Concat(value.AsSpan(0, length), "\u2026");
    }

    /// <summary>
    /// Selected and shadow-selected candidates, in stored order, then at most <see cref="MaxReturnedRejectedCandidates"/>
    /// rejected candidates (highest numeric probability first, ties by stored index, then rows with no probability).
    /// Both results stay null when <c>candidates</c> is missing or not an array.
    /// </summary>
    private static (IReadOnlyList<DecisionCandidateDto>? Candidates, int? Omitted) ReadCandidates(JsonElement root)
    {
        if (!root.TryGetProperty("candidates", out var candidates) || candidates.ValueKind != JsonValueKind.Array)
            return (null, null);

        var selected = new List<DecisionCandidateDto>();
        var shadowSelected = new List<DecisionCandidateDto>();
        var untyped = new List<DecisionCandidateDto>();
        var scored = new List<(int Index, double Probability, DecisionCandidateDto Candidate)>();
        var unscored = new List<DecisionCandidateDto>();
        var index = 0;
        foreach (var candidate in candidates.EnumerateArray())
        {
            var stored = index++;
            if (candidate.ValueKind != JsonValueKind.Object || String(candidate, "id") is not { } rawId)
                continue;
            var row = new DecisionCandidateDto(
                ProjectText(rawId),
                Project(candidate, "title"),
                Project(candidate, "category"),
                Project(candidate, "severity"),
                Project(candidate, "layer"),
                Project(candidate, "derivedFrom"),
                Number(candidate, "probability"),
                Bool(candidate, "selected"),
                Bool(candidate, "shadow"),
                Bool(candidate, "shadowSelected"),
                Project(candidate, "reason"));
            if (row.Selected == true)
                selected.Add(row);
            else if (row.ShadowSelected == true)
                shadowSelected.Add(row);
            else if (row.Selected is null)
                untyped.Add(row);
            else if (row.Probability is { } probability)
                scored.Add((stored, probability, row));
            else
                unscored.Add(row);
        }

        var rejected = scored
            .OrderByDescending(row => row.Probability)
            .ThenBy(row => row.Index)
            .Select(row => row.Candidate)
            .Concat(unscored)
            .ToList();
        var kept = rejected.Take(MaxReturnedRejectedCandidates).ToList();
        return (selected.Concat(shadowSelected).Concat(untyped).Concat(kept).ToList(), rejected.Count - kept.Count);
    }

    private static string? Project(JsonElement element, string name) =>
        String(element, name) is { } value ? ProjectText(value) : null;

    private static bool? Bool(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : null;

    private static double? Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number)
            ? number
            : null;

    private static DecisionScoresDto? Scores(JsonElement root) =>
        Int(root, "reach") is { } reach
        && Int(root, "externalContract") is { } contract
        && Int(root, "data") is { } data
        && Int(root, "rollbackAtRelease") is { } rollback
        && Int(root, "reversalAfterMonths") is { } reversal
        && Int(root, "exposure") is { } exposure
            ? new DecisionScoresDto(reach, contract, data, rollback, reversal, exposure)
            : null;

    private static IReadOnlyList<DecisionCheckDto>? SelectedChecks(JsonElement root)
    {
        if (!root.TryGetProperty("candidates", out var candidates) || candidates.ValueKind != JsonValueKind.Array)
            return null;

        var selected = new List<DecisionCheckDto>();
        foreach (var candidate in candidates.EnumerateArray())
        {
            if (candidate.ValueKind == JsonValueKind.Object
                && candidate.TryGetProperty("selected", out var flag) && flag.ValueKind == JsonValueKind.True
                && String(candidate, "id") is { } id)
                selected.Add(new DecisionCheckDto(id, String(candidate, "title"), String(candidate, "layer"), String(candidate, "derivedFrom")));
        }

        return selected;
    }

    private static string? String(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int? Int(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number
            : null;

    private static IReadOnlyList<string>? Strings(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!).ToList()
            : null;
}
