using Antiphon.Server.Application.Exceptions;

namespace Antiphon.Server.Application.Core;

/// <summary>One BYOA key scope: its name, the area it belongs to, and what it lets a key do.</summary>
public sealed record ByoaScopeInfo(string Name, string Area, string Description);

/// <summary>
/// GitHub #113: the scopes a BYOA (bring your own agent) key can hold (docs/features/014-byoa/reference.md).
/// A scope is <c>area.verb</c>. A request names one scope (<see cref="ByoaRouteScopes"/>), and a key grants it when
/// the key holds it or a scope that implies it: <c>.write</c> implies <c>.read</c> (and <c>reviews.write</c> implies
/// <c>reviews.dryrun</c>), <c>.run</c> and <c>.approve</c> imply <c>.read</c>. <c>area.*</c> is accepted when a key is
/// made and stored as every scope of that area. Unknown scopes are refused; there is no global wildcard.
/// </summary>
public static class ByoaScopes
{
    public const string ReviewsRead = "reviews.read";
    public const string ReviewsDryRun = "reviews.dryrun";
    public const string ReviewsWrite = "reviews.write";
    public const string ReviewsApprove = "reviews.approve";
    public const string ExperimentsRead = "experiments.read";
    public const string ExperimentsWrite = "experiments.write";
    public const string ExperimentsRun = "experiments.run";
    public const string CardsRead = "cards.read";
    public const string CardsWrite = "cards.write";
    public const string AgentsRead = "agents.read";
    public const string AgentsWrite = "agents.write";

    /// <summary>GitHub #185: read schedules, their fires, previews and the trigger catalogue.</summary>
    public const string SchedulesRead = "schedules.read";

    /// <summary>GitHub #185: make and change Prompt and Card schedules into the owner's own agents and cards.</summary>
    public const string SchedulesWrite = "schedules.write";

    /// <summary>GitHub #185: also schedules that spend on each fire (Delegate, ReviewRun, a card start); implies write.</summary>
    public const string SchedulesSpend = "schedules.spend";

    public static IReadOnlyList<ByoaScopeInfo> All { get; } =
    [
        new(ReviewsRead, "reviews", "Read review runs, findings, dropped findings, the queue, workflows and the viewer."),
        new(ReviewsDryRun, "reviews", "Start a dry-run review (POST /api/review-runs with dryRun: true), resolve intake text, validate a workflow."),
        new(ReviewsWrite, "reviews", "Start real reviews, publish a dry run, respond to findings, request rounds, refresh, close, assign and pass gates, save workflow revisions."),
        new(ReviewsApprove, "reviews", "Decide gates (approve, reject, steer) and publish a dry run's approval, as the key's owner."),
        new(ExperimentsRead, "experiments", "Read eval suites and eval runs."),
        new(ExperimentsWrite, "experiments", "Import cases into an eval suite."),
        new(ExperimentsRun, "experiments", "Start an eval run."),
        new(CardsRead, "cards", "Read projects, boards and cards (threads, revisions, diffs)."),
        new(CardsWrite, "cards", "Edit, move, comment on, archive and relate cards; create cards on a board."),
        new(AgentsRead, "agents", "Read agents, agent tasks and session transcripts."),
        new(AgentsWrite, "agents", "Start and stop agents, queue cards, dispatch and reply to agent tasks, message sessions, spawn work from a card."),
        new(SchedulesRead, "schedules", "Read schedules, their next fires and history, previews and the event-trigger catalogue."),
        new(SchedulesWrite, "schedules", "Make, edit, enable, disable, fire and remove Prompt and Card schedules into the owner's own agents and cards."),
        new(SchedulesSpend, "schedules", "Also Delegate and ReviewRun schedules and card starts, which spend on every fire (with acceptSpend)."),
    ];

    private static readonly HashSet<string> Known = All.Select(s => s.Name).ToHashSet(StringComparer.Ordinal);

    /// <summary>The areas, in catalogue order.</summary>
    public static IReadOnlyList<string> Areas { get; } = All.Select(s => s.Area).Distinct(StringComparer.Ordinal).ToList();

    public static bool IsKnown(string scope) => Known.Contains(scope);

    /// <summary>
    /// The scopes a key is made with: trimmed, lower-cased, <c>area.*</c> expanded, duplicates removed, sorted.
    /// Throws <see cref="ValidationException"/> on an empty list or an unknown scope (fail closed).
    /// </summary>
    public static IReadOnlyList<string> Normalize(IEnumerable<string>? requested)
    {
        var result = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var raw in requested ?? [])
        {
            var scope = (raw ?? string.Empty).Trim().ToLowerInvariant();
            if (scope.Length == 0)
                continue;
            if (scope.EndsWith(".*", StringComparison.Ordinal))
            {
                var area = scope[..^2];
                var inArea = All.Where(s => s.Area == area).Select(s => s.Name).ToList();
                if (inArea.Count == 0)
                    throw new ValidationException("scopes", $"'{raw}' names no BYOA area. Areas: {string.Join(", ", Areas)}.");
                result.UnionWith(inArea);
                continue;
            }

            if (!Known.Contains(scope))
                throw new ValidationException("scopes", $"'{raw}' is not a BYOA scope. Scopes: {string.Join(", ", Known.Order(StringComparer.Ordinal))}.");
            result.Add(scope);
        }

        if (result.Count == 0)
            throw new ValidationException("scopes", "A BYOA key needs at least one scope.");
        return result.ToList();
    }

    /// <summary>
    /// Whether <paramref name="held"/> grants <paramref name="required"/>, directly or by implication. A null or unknown
    /// <paramref name="required"/> is never granted: callers decide "any key" before asking.
    /// </summary>
    public static bool Grants(IEnumerable<string> held, string? required)
    {
        if (string.IsNullOrEmpty(required) || !Known.Contains(required))
            return false;
        foreach (var scope in held)
        {
            if (string.Equals(scope, required, StringComparison.Ordinal))
                return true;
            if (Implies(scope, required))
                return true;
        }

        return false;
    }

    private static bool Implies(string held, string required)
    {
        var dot = held.IndexOf('.');
        var requiredDot = required.IndexOf('.');
        if (dot <= 0 || requiredDot <= 0 || !held.AsSpan(0, dot).SequenceEqual(required.AsSpan(0, requiredDot)))
            return false;
        var verb = held[(dot + 1)..];
        var requiredVerb = required[(requiredDot + 1)..];
        return (verb, requiredVerb) switch
        {
            ("write", "read") => true,
            ("write", "dryrun") => true,
            ("run", "read") => true,
            ("approve", "read") => true,
            ("dryrun", "read") => true,
            ("spend", "write") => true,
            ("spend", "read") => true,
            _ => false,
        };
    }
}
