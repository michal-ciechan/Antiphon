using Antiphon.Nightly;
using Antiphon.Server.Application.Services;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// CARD-0245: the server reads the document that the apphost-watchdog-state-observer command writes. The rest of the command is
/// tested in Antiphon.Desktop.Tests, which builds no server project; this row needs both sides.
/// </summary>
[Category("Integration")]
public sealed class AppHostWatchdogStateDocumentContractTests
{
    [Test]
    public void The_server_reads_the_unhealthy_document_that_the_observer_writes()
    {
        using var world = new AppHostWorld();
        var options = AppHostObserverOptions.Parse(["--task-name", "Antiphon-CARD0245-fixture"], world.Root);
        AppHostWatchdogStateObserver.Run(options, world.Host(), world).ShouldBe(0);
        AppHostWatchdogStateDocument.TryParse(File.ReadAllText(world.LogPath("apphost-watchdog-state.json")), out var document).ShouldBeTrue();
        document!.IsUnhealthy.ShouldBeTrue();
    }
}
