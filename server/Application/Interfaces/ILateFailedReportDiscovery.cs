using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): late failed-report discovery for one failure notice, on the same unit of work as the
/// supervision recovery that calls it (it edits the tracked notice and may stage a parent notice). The implementation
/// is <c>LateFailedReportForwarder</c>, built over stores and a unit of work on the recovery's own context.
/// </summary>
public interface ILateFailedReportDiscovery
{
    Task DiscoverAsync(AgentTask task, TaskSupervisionNotice failure, DateTime now, CancellationToken ct);
}
