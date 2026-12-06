using System.Runtime.CompilerServices;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;

namespace Antiphon.Server.Composition;

internal sealed class SpecialistRequestPersistence(AppDbContext db)
    : EfSpecialistRequestStore(db), ISpecialistRequestStore
{
    public Task<string?> StartRefusalAsync(Agent seat, DelegationSettings settings, CancellationToken ct, bool requireCapability = true) =>
        StandingSpecialistSeatPolicy.StartRefusalAsync(new StandingSpecialistSeatPolicyStore(Context), seat, settings, true, ct, requireCapability: requireCapability);

    public Task<bool> IsWorkingAsync(Guid sessionId, CancellationToken ct,
        [CallerFilePath] string callerFile = "", [CallerMemberName] string callerMember = "") =>
        SessionMessageQueueService.IsWorkingAsync(Context, sessionId, ct, callerFile, callerMember);
}
