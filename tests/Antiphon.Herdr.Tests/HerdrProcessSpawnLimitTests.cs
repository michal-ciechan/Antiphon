using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

/// <summary>
/// CARD-0208 for the opt-in Herdr assembly: its process-spawning classes share a 1-wide lane through this
/// assembly's own <see cref="ProcessSpawnLimit"/>. The roster moved here from ProcessSpawnLimitTests in
/// Antiphon.SessionRunner.Tests with the classes (Herdr/Codex extraction slice 1). It is a floor, not a census.
/// </summary>
[Category("Unit")]
public class HerdrProcessSpawnLimitTests
{
    [Test]
    public void Herdr_assembly_caps_concurrent_process_spawning_tests_at_one()
    {
        new ProcessSpawnLimit().Limit.ShouldBe(1);
    }

    // A field, not a local: the live-lane gate scan reads test bodies, and the canary type names would make this unit
    // test look like a real-CLI gate (slice 17b).
    private static readonly Type[] Expected =
    [
        typeof(HerdrAdoptionSweepTests),
        typeof(HerdrAttachTests),
        typeof(HerdrContractTests),
        typeof(HerdrWireContractTests),
        typeof(HerdrGrokNativeSessionLiveTests),
        typeof(HerdrPaneChildKillTests),
        typeof(HerdrLabelFollowSchedulingTests),
        typeof(HerdrLabelSnapshotTests),
        typeof(HerdrPaneDisposalGuardedLiveTests),
        typeof(HerdrPaneDisposalServiceTests),
        typeof(HerdrPaneDisposalStopRegressionTests),
        typeof(Antiphon.Tests.Agents.CodexHerdrRealCliStubProxyCanaryTests),
        typeof(Antiphon.Tests.Agents.GrokHerdrRealCliStubProxyCanaryTests),
    ];

    [Test]
    public void Herdr_process_spawning_classes_carry_the_limiter()
    {
        var expected = Expected;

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
