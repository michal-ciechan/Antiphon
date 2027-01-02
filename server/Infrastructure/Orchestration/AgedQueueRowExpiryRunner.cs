using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;

namespace Antiphon.Server.Infrastructure.Orchestration;

/// <summary>
/// <see cref="IAgedQueueRowExpiryRunner"/> over the sweep's own context (CARD-1729 Phase 9): <see cref="AgedQueueRowExpiry"/>
/// still takes the context until its own port.
/// </summary>
internal sealed class AgedQueueRowExpiryRunner(AppDbContext db) : IAgedQueueRowExpiryRunner
{
    public Task<AgedQueueRowExpiryDto> ExpireAsync(IServiceProvider queueServices, DateTime cutoff, bool apply,
        TimeSpan? lockWait, CancellationToken ct, AgedQueueRowRule rule = AgedQueueRowRule.SourceTaskEnded) =>
        new AgedQueueRowExpiry(new AgedQueueRowExpiryStore(db), queueServices.GetRequiredService<SessionMessageQueueService>(), rule)
            .ExpireAsync(cutoff, apply, lockWait, ct);
}
