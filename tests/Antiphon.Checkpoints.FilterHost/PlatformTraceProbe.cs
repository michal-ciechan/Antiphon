using TUnit.Core;

namespace Antiphon.Tests.FilterHost;

// Temporary transport witness for the two TUnit 1.44 skip paths on Linux.
public sealed class PlatformTraceProbe
{
    [Test]
    public void LinuxHost()
    {
        if (!OperatingSystem.IsLinux()) throw new InvalidOperationException("Linux probe");
    }

    [Test]
    public void RuntimeSkip() => Skip.Test("runtime reason [requires:windows]");

    [Test, WindowsProbe]
    public void AttributeSkip() => throw new InvalidOperationException("attribute ignored");
}

public sealed class WindowsProbeAttribute() : SkipAttribute("attribute reason [requires:windows]")
{
    public override Task<bool> ShouldSkip(TestRegisteredContext context) => Task.FromResult(!OperatingSystem.IsWindows());
}
