using Antiphon.Nightly;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0415 V18. What the specialist-routing command refuses before any request, and its ASCII source.
/// SpecialistRoutingScriptTests (Antiphon.Server.StandingSessions.Tests) runs the command against the in-process server.
/// </summary>
[Category("Unit")]
public class SpecialistRoutingUsageTests
{
    [Test]
    public void Card0415_V18_helper_usage_errors_and_ascii_source()
    {
        File.ReadAllBytes(Path.Combine(DelegateScriptRunner.RepoRoot, "scripts", "lib", "Antiphon.Nightly", "SpecialistRoutingCli.cs")).ShouldAllBe(b => b < 128);
        var agent = Guid.NewGuid().ToString("D");
        Should.Throw<NightlyUsageException>(() => SpecialistRoutingCliOptions.Parse(["inspect"], null, null)).Message.ShouldBe("--agent is required and must be a GUID");
        Should.Throw<NightlyUsageException>(() => SpecialistRoutingCliOptions.Parse(["inspect", "--agent", agent, "--disable"], null, null)).Message
            .ShouldBe("--candidates and --disable apply only to set");
        Should.Throw<NightlyUsageException>(() => SpecialistRoutingCliOptions.Parse(["set", "--agent", agent], null, null)).Message
            .ShouldBe("set requires --candidates Kind/Level,... or --disable");
        SpecialistRoutingCliOptions.Parse(["--agent", agent], null, null).Verb.ShouldBe("inspect");
    }
}
