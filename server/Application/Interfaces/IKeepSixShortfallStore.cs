namespace Antiphon.Server.Application.Interfaces;

public interface IKeepSixShortfallStore
{
    Task<IReadOnlyDictionary<Guid, Guid>> ReadBoardProjectsAsync(Guid[] boardIds, CancellationToken ct);

    Task<IReadOnlyDictionary<Guid, IReadOnlyList<string>>> ReadCandidatesAsync(
        Guid[] boardIds, DateTime asOf, CancellationToken ct);

    Task<IReadOnlyDictionary<Guid, KeepSixProjectRollup>> ReadProjectRollupsAsync(
        Guid[] projectIds, CancellationToken ct);
}

public sealed record KeepSixProjectRollup(int Open, DateTime? LastCreated, DateTime? LastCompleted);
