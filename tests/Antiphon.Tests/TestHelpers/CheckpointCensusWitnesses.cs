using Antiphon.Tests.TestHelpers;
using Shouldly;

namespace Antiphon.TestSupport.Invariants;

public sealed partial class TestClassificationGuardTests
{
    static partial void AssertLinkedAssemblies()
    {
        foreach (var assembly in CheckpointCensusAssembly.All)
            AssertRegistry(assembly);
    }
}

public sealed partial class NativeLinuxPolicyWitnessTests
{
    static partial void AssertLinkedAssemblies()
    {
        foreach (var assembly in CheckpointCensusAssembly.All)
        {
            var report = InspectAssembly(assembly);
            report.Success.ShouldBeTrue(report.Text);
        }
    }
}
