using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>CARD-1729 Phase 9: watchdog cases that need no database, moved from <see cref="WatchdogServiceTests"/>.</summary>
[Category("Unit")]
public sealed class WatchdogServiceUnitTests
{
    [Test]
    public void Watchdog_matches_known_prompt_patterns()
    {
        var matcher = new WatchdogMatcher();
        var settings = new WatchdogSettings();

        matcher.Match("Press Enter to continue", settings.Rules)!.Response.ShouldBe("\r");
        matcher.Match("Do you want to proceed? (Y/n)", settings.Rules)!.Response.ShouldBe("y\r");
        matcher.Match("Delete generated file? [y/N]", settings.Rules)!.Response.ShouldBe("n\r");
    }
}
