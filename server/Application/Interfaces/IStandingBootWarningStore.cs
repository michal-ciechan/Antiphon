using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

internal interface IStandingBootWarningStore : IAsyncDisposable
{
    IUnitOfWork UnitOfWork { get; }
    Task<AgentSession?> TryLockSessionAsync(Guid sessionId, CancellationToken ct);
    Task<IReadOnlyList<StandingBootOwner>> ReadOwnersAsync(Guid sessionId, CancellationToken ct);
    Task<StandingBootTaskOwner> ReadTaskOwnerAsync(Guid sessionId, CancellationToken ct);
    Task<List<string?>> ReadWarningKeysAsync(Guid sessionId, string keyPrefix, CancellationToken ct);
    Task<(long PromptSequence, DateTime PromptAt)?> ReadBootPromptAsync(
        AgentSession session, DateTime launchClock, CancellationToken ct);
    void AddWarning(AgentIncident warning);
}
