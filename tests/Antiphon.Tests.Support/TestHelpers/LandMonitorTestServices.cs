using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.Extensions.Options;

namespace Antiphon.Tests.TestHelpers;

internal static class LandMonitorTestServices
{
    public static AgentTaskLandMonitorService CreateLandMonitor(AppDbContext db, TimeProvider clock,
        IOptions<DelegationSettings> settings, IEventBus events, AgentTaskLandQueue? queue = null,
        IRepositoryMutationLease? leases = null, LandVerificationWaits? verificationWaits = null) =>
        new(new AgentTaskLandMonitorStore(db), new EfUnitOfWork(db), new EfRowLocks(db), clock,
            settings, events, queue, leases, verificationWaits);
}
