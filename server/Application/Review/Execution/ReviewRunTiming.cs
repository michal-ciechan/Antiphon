using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review.Execution;

/// <summary>
/// GitHub #194: where a run's time went, from the start and end times stored on its node executions (no background job, no
/// model call). <see cref="Work"/> is the wall time the engine's own steps ran: overlapping steps (parallel reviewers inside
/// their fan-out) count once, and wait nodes, gates and the gaps between steps (the run queued) are left out.
/// <see cref="Models"/> is the wall time spent in model calls: decision and completion chain calls from their stored start
/// and latency, and every other execution that made a call (a reviewer) from its own start and end. <see cref="Waited"/> is the
/// time spent in wait nodes and gates, by who was waited on (<see cref="Parties"/>). An execution still running or parked
/// counts up to <c>now</c>.
/// </summary>
internal sealed record ReviewRunTiming(TimeSpan Work, TimeSpan Models, IReadOnlyDictionary<string, TimeSpan> Waited)
{
    /// <summary>The wait node param naming who it waits on; a gate always waits on a person.</summary>
    public const string WaitsOnParam = "waitsOn";

    public const string Author = "author";
    public const string Human = "human";
    public const string Ci = "ci";
    public const string Base = "base";

    /// <summary>Who a run can wait on, in the order the footer lists them.</summary>
    public static IReadOnlyList<string> Parties { get; } = [Author, Human, Ci, Base];

    public static readonly ReviewRunTiming None = new(TimeSpan.Zero, TimeSpan.Zero, new Dictionary<string, TimeSpan>(StringComparer.Ordinal));

    private const string CacheHit = "hit";

    public TimeSpan WaitedTotal => Waited.Values.Aggregate(TimeSpan.Zero, (sum, part) => sum + part);

    public TimeSpan WaitedOn(string party) => Waited.TryGetValue(party, out var time) ? time : TimeSpan.Zero;

    /// <summary>The party named by a wait node's <c>waitsOn</c>, or null for a value that is not one.</summary>
    public static string? ParseParty(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        Author => Author,
        Human => Human,
        Ci => Ci,
        Base => Base,
        _ => null,
    };

    /// <summary>
    /// The run's timing at <paramref name="now"/>. GitHub #233: <paramref name="include"/> keeps only some executions (one round's
    /// iterations, for the footer's round bullets); null keeps every one.
    /// </summary>
    public static ReviewRunTiming From(ReviewRun run, WorkflowDefinition? workflow, DateTime now, Func<ReviewNodeExecution, bool>? include = null)
    {
        var work = new List<(DateTime Start, DateTime End)>();
        var models = new List<(DateTime Start, DateTime End)>();
        var untimedModels = TimeSpan.Zero;
        var waited = Parties.ToDictionary(p => p, _ => TimeSpan.Zero, StringComparer.Ordinal);
        foreach (var execution in include is null ? run.Nodes : run.Nodes.Where(include))
        {
            var span = Span(execution, now);
            if (IsWait(execution, workflow))
            {
                if (span is { } wait)
                    waited[PartyOf(execution, workflow)] += wait.End - wait.Start;
                continue;
            }

            if (span is { } busy)
                work.Add(busy);
            var (calls, _) = NodeDecisionFields.ReadCalls(execution);
            if (calls.Count > 0)
            {
                foreach (var call in calls)
                {
                    var latency = TimeSpan.FromMilliseconds(Math.Max(0, call.LatencyMs));
                    if (call.StartedAt is { } at)
                        models.Add((at, at + latency));
                    else
                        untimedModels += latency;
                }
            }
            else if (span is { } call && MadeModelCall(execution))
                models.Add(call);
        }

        return new(Union(work), Union(models) + untimedModels, waited);
    }

    /// <summary>A wait or a gate: the engine is not working while it is open.</summary>
    private static bool IsWait(ReviewNodeExecution execution, WorkflowDefinition? workflow) =>
        execution.Kind is ReviewNodeKind.Wait or ReviewNodeKind.Gate
        || workflow?.Node(execution.NodeId)?.Kind is ReviewNodeKind.Wait or ReviewNodeKind.Gate;

    /// <summary>A gate waits on a person; a wait on its <c>waitsOn</c> party, else the author (its park state, design 3.1).</summary>
    private static string PartyOf(ReviewNodeExecution execution, WorkflowDefinition? workflow)
    {
        var node = workflow?.Node(execution.NodeId);
        if (execution.Kind == ReviewNodeKind.Gate || node?.Kind == ReviewNodeKind.Gate)
            return Human;
        return ParseParty(node?.StringParam(WaitsOnParam)) ?? Author;
    }

    private static bool MadeModelCall(ReviewNodeExecution execution) =>
        execution.CacheStatus != CacheHit
        && (execution.Model is not null || execution.InputTokens != 0 || execution.OutputTokens != 0 || execution.CostUsd != 0);

    /// <summary>The execution's start to its end, or to <paramref name="now"/> while it runs or is parked; null when it has none.</summary>
    private static (DateTime Start, DateTime End)? Span(ReviewNodeExecution execution, DateTime now)
    {
        if (execution.StartedAt is not { } start || start > now)
            return null;
        var end = execution.CompletedAt
            ?? (execution.Status is ReviewNodeStatus.Running or ReviewNodeStatus.Waiting or ReviewNodeStatus.Pending ? now : start);
        if (end > now)
            end = now;
        return end > start ? (start, end) : null;
    }

    /// <summary>The time covered by <paramref name="spans"/>, counting overlaps once.</summary>
    private static TimeSpan Union(List<(DateTime Start, DateTime End)> spans)
    {
        var total = TimeSpan.Zero;
        DateTime? openStart = null, openEnd = null;
        foreach (var (start, end) in spans.Where(s => s.End > s.Start).OrderBy(s => s.Start))
        {
            if (openEnd is { } current && start <= current)
            {
                if (end > current)
                    openEnd = end;
                continue;
            }
            if (openStart is { } s0 && openEnd is { } e0)
                total += e0 - s0;
            openStart = start;
            openEnd = end;
        }
        if (openStart is { } s1 && openEnd is { } e1)
            total += e1 - s1;
        return total;
    }
}
