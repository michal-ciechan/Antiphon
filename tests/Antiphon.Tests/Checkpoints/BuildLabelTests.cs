using Antiphon.Checkpoints;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

[Category("Unit")]
public sealed class BuildLabelTests
{
    [Test]
    [Arguments("tests/Antiphon.Tests", "bin-antiphon.tests", "tests/Antiphon.Tests/bin/")]
    [Arguments("tests/Antiphon.Tests/Antiphon.Tests.csproj", "bin-antiphon.tests", "tests/Antiphon.Tests/bin/")]
    [Arguments("scripts/lib/Folder/Other.csproj", "bin-other", "scripts/lib/Folder/bin/")]
    [Arguments("tests/a..b c", "bin-a.b.c", "tests/a..b c/bin/")]
    [Arguments("", "bin-project", null)]
    public void A_project_names_its_build_and_its_default_output(string project, string name, string? output)
    {
        BuildLabel.For(project).ShouldBe(name);
        CheckpointOutputNames.IsIsolatedOutputId(name).ShouldBeTrue();
        BuildLabel.DefaultOutput(project).ShouldBe(output);
        BuildLabel.For(project, taken => taken == name).ShouldBe(name + "-2");
    }
}
