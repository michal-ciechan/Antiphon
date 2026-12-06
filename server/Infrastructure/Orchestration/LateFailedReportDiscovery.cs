using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;

namespace Antiphon.Server.Infrastructure.Orchestration;

/// <summary><see cref="ILateFailedReportDiscovery"/> over the supervision recovery's own context.</summary>
internal sealed class LateFailedReportDiscovery(AppDbContext db) : ILateFailedReportDiscovery
{
    public Task DiscoverAsync(AgentTask task, TaskSupervisionNotice failure, DateTime now, CancellationToken ct) =>
        LateFailedReportForwarder.DiscoverAsync(db, task, failure, now, ct);
}
