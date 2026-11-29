using Antiphon.Tests.TestHelpers;
using Shouldly;

namespace Antiphon.TestSupport.Invariants;

public sealed partial class TestClassificationGuardTests
{
    static partial void AssertLinkedAssemblies() => AssertRegistry(CheckpointCensusAssembly.Value);
}

public sealed partial class NativeLinuxPolicyWitnessTests
{
    static partial void AssertLinkedAssemblies()
    {
        var report = InspectAssembly(CheckpointCensusAssembly.Value);
        report.Success.ShouldBeTrue(report.Text);
    }
}
