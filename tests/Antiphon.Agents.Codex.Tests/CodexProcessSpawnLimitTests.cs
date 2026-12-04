using Shouldly;
using TUnit.Core;

namespace Antiphon.Agents.Codex.Tests;

/// <summary>
/// CARD-0208 for the opt-in Codex assembly: its process-spawning classes share a 1-wide lane through this
/// assembly's own <see cref="ProcessSpawnLimit"/>. The roster moved here with the classes from ProcessSpawnLimitTests
/// in Antiphon.SessionRunner.Tests, ProcessSpawnLimitInvariantTests in Antiphon.Agents.Pty.Tests and
/// TuiProcessSpawnLimitTests in Antiphon.Tests.Tui (Herdr/Codex extraction slice 2). It is a floor, not a census.
/// </summary>
[Category("Unit")]
public class CodexProcessSpawnLimitTests
{
    [Test]
    public void Codex_assembly_caps_concurrent_process_spawning_tests_at_one()
    {
        new ProcessSpawnLimit().Limit.ShouldBe(1);
    }

    [Test]
    public void Codex_process_spawning_classes_carry_the_limiter()
    {
        Type[] expected =
        [
            typeof(Antiphon.SessionRunner.Tests.CodexCliVersionProbeTests),
            typeof(Antiphon.SessionRunner.Tests.CodexCliVersionWindowsTests),
            typeof(Antiphon.SessionRunner.Tests.CodexCommandLengthHttpAcceptanceTests),
            typeof(Antiphon.SessionRunner.Tests.CodexLaunchRefusalTests),
            typeof(Antiphon.Agents.Pty.Tests.CodexCanaryTests),
            typeof(CodexComposerContractTests),
            typeof(CodexContractTests),
            typeof(CodexRealServiceAdapterTests),
            typeof(Antiphon.Agents.Pty.Tests.CodexDoneDetectionCanaryTests),
            typeof(Antiphon.Agents.Pty.Tests.CodexMcpBootProbeTests),
            typeof(Antiphon.Agents.Pty.Tests.CodexOverlayCanaryTests),
            typeof(Antiphon.Tests.Agents.CodexAdapterLocalShellTests),
            // Herdr/Codex extraction slice 18: the real-CLI classes moved from Antiphon.Tests.
            typeof(Antiphon.Tests.Agents.CodexBootWedgeProbeTests),
            typeof(Antiphon.Tests.Agents.CodexCommandLengthSessionTests),
            typeof(Antiphon.Tests.Agents.CodexRealCliStubProxyCanaryTests),
        ];

        var actual = typeof(ProcessSpawnLimit).Assembly.GetTypes()
            .Where(type => type.IsClass
                           && Attribute.GetCustomAttribute(type, typeof(ParallelLimiterAttribute<ProcessSpawnLimit>)) is not null)
            .ToHashSet();

        actual.ShouldNotBeEmpty();
        actual.IsSupersetOf(expected).ShouldBeTrue(
            "missing: "
            + string.Join(", ", expected.Except(actual).Select(type => type.Name).OrderBy(name => name, StringComparer.Ordinal)));
    }
}
