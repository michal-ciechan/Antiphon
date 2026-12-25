namespace Antiphon.Server.Application.Interfaces;

public interface ISessionStateDeletionStore
{
    Task<Guid[]> SessionIdsAsync(IReadOnlyList<Guid> boardIds, CancellationToken ct);
}
