using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// GitHub #276: what the cost report reads. Either the runs started in <see cref="Since"/> .. <see cref="Until"/> (newest first, at most
/// <see cref="MaxRuns"/>, of <see cref="Repo"/> when set), or the one run <see cref="RunId"/>. Dry runs and eval runs are left out.
/// <see cref="LimitOutcome"/> is the route outcome that marks a round ended at the bot-round limit.
/// </summary>
public sealed record ReviewCostQuery(DateTime Since, DateTime Until, string? Repo, Guid? RunId, int MaxRuns, string LimitOutcome);

/// <summary>
/// A run of the report: its pull request, author, the subject's code-owner teams and its cost: the stored cost, or its node executions'
/// sum when that is larger (a run from before GitHub #214, GitHub #357).
/// </summary>
public sealed record ReviewCostRunRow(Guid RunId, string Repo, int? PrNumber, string Title, string AuthorLogin,
    IReadOnlyList<string> OwnerTeams, decimal CostUsd, DateTime StartedAt, string? Url = null);

/// <summary>One iteration (a round) of a run: what started it and when.</summary>
public sealed record ReviewCostIterationRow(Guid RunId, int Iteration, int Round, string Trigger, DateTime StartedAt);

/// <summary>
/// A run iteration's node executions: their summed cost (reviewer fan-out items included) and whether one routed to the limit; GitHub
/// #279: and the part of the cost that superseded executions (reviewer calls a push stopped) spent.
/// </summary>
public sealed record ReviewCostNodeRow(Guid RunId, int Iteration, decimal CostUsd, bool HitLimit, decimal SupersededCostUsd = 0m);

/// <summary>A finding of a run: when it was raised, its status, its flags, and its last Fixed event (or last update, when Fixed).</summary>
public sealed record ReviewCostFindingRow(Guid RunId, DateTime CreatedAt, ReviewFindingStatus Status, IReadOnlyList<string> Flags,
    DateTime? FixedAt);

/// <summary>A response to one of a run's findings by a person (a login without the <c>[bot]</c> suffix).</summary>
public sealed record ReviewCostHumanEventRow(Guid RunId, DateTime At);

/// <summary>An effective team membership: a manual include, or synced with no manual exclude.</summary>
public sealed record ReviewCostTeamMember(string TeamKey, string Login);

public sealed record ReviewCostData(
    IReadOnlyList<ReviewCostRunRow> Runs,
    IReadOnlyList<ReviewCostIterationRow> Iterations,
    IReadOnlyList<ReviewCostNodeRow> Nodes,
    IReadOnlyList<ReviewCostFindingRow> Findings,
    IReadOnlyList<ReviewCostHumanEventRow> HumanEvents,
    bool Truncated);

public interface IReviewCostReportStore
{
    /// <summary>The runs <paramref name="scope"/> may read that <paramref name="query"/> selects, with their rounds, costs and findings.</summary>
    Task<ReviewCostData> LoadAsync(ReviewRunScope scope, ReviewCostQuery query, CancellationToken ct);

    /// <summary>Every effective team membership.</summary>
    Task<IReadOnlyList<ReviewCostTeamMember>> TeamMembersAsync(CancellationToken ct);
}
