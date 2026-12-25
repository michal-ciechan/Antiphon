namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-0440: the local repository paths of registered, unarchived projects, which act as extra
/// dispatch roots beside <c>Delegation:AllowedRoots</c> for callers without a Delegation Capability.
/// Paths are returned as stored; the resolver decides which are usable.
/// </summary>
public interface IRegisteredProjectRootStore
{
    Task<IReadOnlyList<string>> ListAsync(CancellationToken ct);
}
