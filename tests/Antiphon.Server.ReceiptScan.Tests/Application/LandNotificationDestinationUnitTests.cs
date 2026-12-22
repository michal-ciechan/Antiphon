using Antiphon.Tests.TestHelpers;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class LandNotificationDestinationUnitTests
{
    [Test]
    [Arguments("none")]
    [Arguments("missing")]
    [Arguments("stopped")]
    [Arguments("failed")]
    public Task Destination_snapshots_remain_owed(string state) =>
        LandNotificationDestinationAssertions.AssertDestinationAsync(state);
}
