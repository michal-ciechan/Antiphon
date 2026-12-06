using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): late failed-report discovery for one failure notice, on the same unit of work as the
/// supervision recovery that calls it (it edits the tracked notice and may stage a parent notice). The server
/// implementation runs <c>LateFailedReportForwarder</c>, which still takes the database context directly.
/// </summary>
public interface ILateFailedReportDiscovery
{
    Task DiscoverAsync(AgentTask task, TaskSupervisionNotice failure, DateTime now, CancellationToken ct);
}
