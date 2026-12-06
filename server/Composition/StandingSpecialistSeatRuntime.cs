using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;

namespace Antiphon.Server.Composition;

internal sealed class StandingSpecialistSeatRuntime(AppDbContext db, AgentSessionRuntime runtime, AgentSessionService sessions)
    : IStandingSpecialistSeatRuntime
{
    public Task<string?> StartRefusalAsync(Agent seat, DelegationSettings settings, CancellationToken ct) =>
        StandingSpecialistSeatPolicy.StartRefusalAsync(new StandingSpecialistSeatPolicyStore(db), seat, settings, automatic: true, ct);

    public async Task<bool> CatchUpAndIsWorkingAsync(Guid sessionId, CancellationToken ct)
    {
        await runtime.CatchUpTranscriptAsync(sessionId, ct);
        return await SessionMessageQueueService.IsWorkingAsync(db, sessionId, ct);
    }

    public Task KillAsync(Guid sessionId, CancellationToken ct) =>
        sessions.KillAsync(sessionId, SessionTerminationSource.SystemRequest, ct);
}
