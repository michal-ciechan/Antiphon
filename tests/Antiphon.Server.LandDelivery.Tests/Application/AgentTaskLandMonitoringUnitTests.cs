using Antiphon.Server.Domain.Enums;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class AgentTaskLandMonitoringUnitTests
{
    [Test]
    [Arguments(false, LandPublicationOutcome.Landed, LandCleanupStatus.Complete)]
    [Arguments(false, LandPublicationOutcome.AlreadyPresent, LandCleanupStatus.Pending)]
    [Arguments(true, LandPublicationOutcome.Landed, LandCleanupStatus.Refused)]
    [Arguments(true, LandPublicationOutcome.AlreadyPresent, LandCleanupStatus.Pending)]
    public Task Aged_payload_preserves_landing_evidence(bool heldCleanup, LandPublicationOutcome publication, LandCleanupStatus cleanup) =>
        AgentTaskLandMonitoringTests.AgedPayloadPreservesLandingEvidenceAsync(heldCleanup, publication, cleanup);
}
