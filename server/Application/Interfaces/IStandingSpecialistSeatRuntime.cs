using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

public interface IStandingSpecialistSeatRuntime
{
    Task<string?> StartRefusalAsync(Agent seat, DelegationSettings settings, CancellationToken ct);
    Task<bool> CatchUpAndIsWorkingAsync(Guid sessionId, CancellationToken ct);
    Task KillAsync(Guid sessionId, CancellationToken ct);
}
