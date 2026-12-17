using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// GitHub #298: a human-facing gate (review, approval, merge or disputed findings) for the review stats: its run's pull request and
/// author, the run's code-owner teams, when it opened and how it was decided and by whom.
/// </summary>
public sealed record ReviewStatsGateRow(Guid GateId, Guid RunId, string Repo, int? PrNumber, string Title, string AuthorLogin,
    IReadOnlyList<string> OwnerTeams, ReviewGateKind Kind, string? TeamKey, string? AssigneeLogin, DateTime OpenedAt, DateTime? DecidedAt,
    ReviewGateDecision? Decision, string? DecidedBy, string? Url = null, string? LayerTeam = null);

/// <summary>GitHub #298: imported threads carry the external author's login in the check id.</summary>
public sealed record ReviewStatsFindingRow(Guid RunId, ReviewSeverity Severity, ReviewFindingStatus Status, string? CheckId, bool External,
    string? ReactionsJson = null);

/// <summary>
/// GitHub #298: per run, when its first round finished (the latest completed node of its first iteration), when the bot approved it (the
/// first successful bot approval), and how many candidates the verifier dropped (the latest verify output of each node and iteration).
/// </summary>
public sealed record ReviewStatsRunRow(Guid RunId, DateTime? FirstReviewAt, DateTime? BotApprovedAt, int VerifierDrops, string? LayerTeam = null);

public sealed record ReviewStatsTeamRow(IReadOnlyList<string> OwnerTeams, string? LayerTeam, string? GateTeam = null);

/// <summary>GitHub #298: candidates for scheduled stats, including teams with only gate activity.</summary>
public sealed record ReviewStatsParticipants(IReadOnlyList<ReviewStatsTeamRow> Teams, IReadOnlyList<string> Authors, IReadOnlyList<string> Deciders);

public sealed record ReviewStatsData(IReadOnlyList<ReviewStatsRunRow> Runs, IReadOnlyList<ReviewStatsFindingRow> Findings,
    IReadOnlyList<ReviewStatsGateRow> Gates);

/// <summary>GitHub #298: what the review stats read beyond the #276 cost report.</summary>
public interface IReviewStatsStore
{
    /// <summary>
    /// The findings, run times and gates of <paramref name="runIds"/>, plus every other gate <paramref name="scope"/> may read that was open
    /// at some point in <paramref name="since"/> .. <paramref name="until"/> (dry runs and eval runs left out).
    /// </summary>
    Task<ReviewStatsData> LoadAsync(ReviewRunScope scope, IReadOnlyCollection<Guid> runIds, DateTime since, DateTime until, CancellationToken ct);

    /// <summary>Participants of runs started or gates open at any point in <paramref name="since"/> .. <paramref name="until"/>.</summary>
    Task<ReviewStatsParticipants> ParticipantsAsync(DateTime since, DateTime until, CancellationToken ct);
}
