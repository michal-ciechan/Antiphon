using System.Globalization;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Review.Execution;

/// <summary>
/// GitHub #201: one reviewer call (one reviewer execution) as the cost footer, the run page and the run API show it: its agent turns,
/// tool calls and calls per tool from its stored output (<see cref="ReviewerOutput.Activity"/>); its file reads and those of files its
/// pack did not hold, from the iteration's context ledger (<see cref="CollateOutput.ReviewerReads"/>; null when the ledger knows
/// nothing); and the per-call cap that stopped it (GitHub #164; null when none did).
/// </summary>
public sealed record ReviewReviewerCall(Guid ExecutionId, string Group, int Iteration, int Turns, int ToolCalls, IReadOnlyDictionary<string, int> Tools)
{
    public int? FileReads { get; init; }
    public int? ReadsOutsidePack { get; init; }
    public int? FilesOutsidePack { get; init; }
    public ReviewCallCap? Cap { get; init; }

    /// <summary>Called out in the footer and on the run page: capped, or at or over <paramref name="turnsWarnAt"/> turns (0: never by turns).</summary>
    public bool IsFlagged(int turnsWarnAt) => Cap is not null || turnsWarnAt > 0 && Turns >= turnsWarnAt;
}

/// <summary>
/// GitHub #201: the reviewer calls of a run that counted their turns and tool calls (one-shot <c>cli</c> and <c>api</c> reviewers), in
/// execution order, from the stored executions only (no model call). Empty for a run whose reviewers counted none (delegated,
/// chain-routed, cache hits, rows stored before GitHub #201), so the footer and every body stay as they were.
/// </summary>
public sealed record ReviewReviewerActivity(IReadOnlyList<ReviewReviewerCall> Calls)
{
    /// <summary>The default <c>Review:Policy:CostTurnsWarnAt</c>: a reviewer call of this many turns or more is called out.</summary>
    public const int DefaultTurnsWarnAt = 20;

    public static readonly ReviewReviewerActivity None = new([]);

    public int Turns => Calls.Sum(c => c.Turns);
    public int ToolCalls => Calls.Sum(c => c.ToolCalls);

    /// <summary>The calls per tool over every call, most used first (then by name).</summary>
    public IReadOnlyList<KeyValuePair<string, int>> Tools => Calls.SelectMany(c => c.Tools)
        .GroupBy(t => t.Key, StringComparer.Ordinal).Select(g => KeyValuePair.Create(g.Key, g.Sum(t => t.Value)))
        .OrderByDescending(t => t.Value).ThenBy(t => t.Key, StringComparer.Ordinal).ToList();

    /// <summary>The call with the most turns (the first such in execution order); null when there is none.</summary>
    public ReviewReviewerCall? Largest => Calls.Count == 0 ? null : Calls.MaxBy(c => c.Turns);

    public IReadOnlyList<ReviewReviewerCall> Flagged(int turnsWarnAt) => Calls.Where(c => c.IsFlagged(turnsWarnAt)).ToList();

    public static ReviewReviewerActivity From(ReviewRun run)
    {
        var reads = new Dictionary<(int Iteration, string Group), ReviewGroupReads>();
        foreach (var collate in run.Nodes.Where(n => n.OutputJson is { } json && json.Contains("\"reviewerReads\"", StringComparison.Ordinal))
                     .OrderBy(n => n.Sequence))
        {
            foreach (var row in Read<StoredReads>(collate.OutputJson)?.ReviewerReads ?? [])
                reads[(collate.Iteration, row.Group)] = row;
        }

        var calls = new List<ReviewReviewerCall>();
        foreach (var execution in run.Nodes.Where(n => n.ItemKey is not null && n.OutputJson is { } json
                         && json.Contains("\"activity\"", StringComparison.Ordinal))
                     .OrderBy(n => n.Sequence))
        {
            if (Read<StoredActivity>(execution.OutputJson) is not { Activity: { } activity } stored)
                continue;
            var group = execution.ItemKey!;
            var read = reads.GetValueOrDefault((execution.Iteration, group));
            calls.Add(new ReviewReviewerCall(execution.Id, group, execution.Iteration, activity.Turns, activity.ToolCalls,
                activity.Tools ?? new Dictionary<string, int>())
            {
                FileReads = read?.Reads,
                ReadsOutsidePack = read?.OutsidePack,
                FilesOutsidePack = read?.FilesOutsidePack,
                Cap = execution.Outcome == ReviewNodeExecution.CappedOutcome ? stored.Cap : null,
            });
        }

        return calls.Count == 0 ? None : new ReviewReviewerActivity(calls);
    }

    /// <summary>
    /// The footer's part: <c>3 calls, 41 turns (max 27: correctness), 38 tool calls (Read 22, Grep 14, Glob 2)</c>; null when no
    /// reviewer call counted any. Group and tool names are literal text. GitHub #233: without <paramref name="largest"/> the max part is
    /// left out (the footer's run totals, where no reviewer group entry sits outside its round).
    /// </summary>
    public string? Text(bool largest = true)
    {
        if (Calls.Count == 0)
            return null;
        var text = new StringBuilder()
            .Append(Calls.Count == 1 ? "1 call" : $"{Count(Calls.Count)} calls").Append(", ")
            .Append(Count(Turns)).Append(Turns == 1 ? " turn" : " turns");
        if (largest && Calls.Count > 1 && Largest is { } max)
            text.Append(" (max ").Append(Count(max.Turns)).Append(": ").Append(Name(max)).Append(')');
        text.Append(", ").Append(Count(ToolCalls)).Append(ToolCalls == 1 ? " tool call" : " tool calls");
        if (Tools.Count > 0)
            text.Append(" (").Append(string.Join(", ", Tools.Select(t => $"{ReviewSummaryRenderer.Literal(t.Key)} {Count(t.Value)}"))).Append(')');
        return text.ToString();
    }

    /// <summary>
    /// One line per call to look at (<see cref="Flagged"/>): <c>correctness took 27 turns and 38 tool calls, 22 file reads (14 of files
    /// not in the pack) · [transcript](&lt;url&gt;)</c>, with <c>; capped: MaxTurns 100 reached</c> for a capped call. The link is the
    /// call's transcript page (GitHub #199) when <paramref name="runUrl"/> is known.
    /// </summary>
    public IReadOnlyList<string> Callouts(int turnsWarnAt, string? runUrl) =>
        Flagged(turnsWarnAt).Select(call => Callout(call, runUrl)).ToList();

    /// <summary>One call to look at; GitHub #233: without <paramref name="iterationLabel"/> (under its round bullet) the group has no iteration.</summary>
    internal string Callout(ReviewReviewerCall call, string? runUrl, bool iterationLabel = true)
    {
        var text = new StringBuilder(iterationLabel ? Name(call) : ReviewSummaryRenderer.Literal(call.Group)).Append(" took ")
            .Append(Count(call.Turns)).Append(call.Turns == 1 ? " turn" : " turns").Append(" and ")
            .Append(Count(call.ToolCalls)).Append(call.ToolCalls == 1 ? " tool call" : " tool calls");
        if (call.FileReads is { } fileReads)
        {
            text.Append(", ").Append(Count(fileReads)).Append(fileReads == 1 ? " file read" : " file reads");
            if (call.ReadsOutsidePack is { } outside)
                text.Append(" (").Append(Count(outside)).Append(" of files not in the pack)");
        }
        if (call.Cap is { } cap)
            text.Append("; capped: ").Append(ReviewSummaryRenderer.Literal(cap.Reason));
        if (TranscriptUrl(runUrl, call) is { } url)
            text.Append(" · [transcript](<").Append(url).Append(">)");
        return text.ToString();
    }

    /// <summary>The call's transcript page (GitHub #199) under the public run URL; null without one.</summary>
    public static string? TranscriptUrl(string? runUrl, ReviewReviewerCall call) =>
        runUrl is null ? null : $"{runUrl}/executions/{call.ExecutionId:D}/transcript";

    /// <summary>The group, with its iteration when the same group ran in more than one.</summary>
    private string Name(ReviewReviewerCall call)
    {
        var name = ReviewSummaryRenderer.Literal(call.Group);
        return Calls.Count(c => c.Group == call.Group) > 1 ? $"{name} (iteration {call.Iteration.ToString(CultureInfo.InvariantCulture)})" : name;
    }

    private static string Count(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

    private static T? Read<T>(string? json) where T : class
    {
        try
        {
            return json is null ? null : JsonSerializer.Deserialize<T>(json, ReviewWalk.Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record StoredActivity(ReviewerActivity? Activity, ReviewCallCap? Cap);

    private sealed record StoredReads(IReadOnlyList<ReviewGroupReads>? ReviewerReads);
}
