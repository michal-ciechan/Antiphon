using Antiphon.TestSupport;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

// Every way a helper can be missing names what to build; none of them returns a path that is not there.
[Category("Unit")]
public sealed class TestHelperOutputTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("test-helper-output-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Test]
    public void A_recorded_helper_is_found_by_its_project_name()
    {
        var built = Path.Combine(Directory.CreateDirectory(Path.Combine(_root, "other", "net10.0")).FullName, "tool.dll");
        File.WriteAllText(built, "");
        Record(@"C:\repo\tools\Some.Tool\Some.Tool.csproj|" + built, "/repo/tests/B/B.csproj|" + built);

        TestHelperOutput.PathIn(_root, "Some.Tool").ShouldBe(built);
        TestHelperOutput.PathIn(_root, "B").ShouldBe(built);
        TestHelperOutput.PathIn(_root, "Some.Tool", "tool.exe").ShouldBe(Path.Combine(Path.GetDirectoryName(built)!, "tool.exe"));
    }

    [Test]
    public void A_helper_that_was_not_built_is_refused_with_its_path_and_project()
    {
        var path = Path.Combine(_root, "gone", "tool.dll");
        Record("/repo/tools/Some.Tool/Some.Tool.csproj|" + path);

        var error = Should.Throw<FileNotFoundException>(() => TestHelperOutput.PathIn(_root, "Some.Tool", "tool.exe"));
        error.FileName.ShouldBe(path);
        error.Message.ShouldContain("Some.Tool is not built: " + path + " is missing. Build /repo/tools/Some.Tool/Some.Tool.csproj");
    }

    [Test]
    public void An_unlisted_helper_and_a_missing_record_say_what_to_add_or_build()
    {
        Should.Throw<FileNotFoundException>(() => TestHelperOutput.PathIn(_root, "Some.Tool"))
            .Message.ShouldContain(TestHelperOutput.RecordName + " is missing. Build the test project");
        Record();
        Should.Throw<InvalidOperationException>(() => TestHelperOutput.PathIn(_root, "Some.Tool"))
            .Message.ShouldContain("add a ProjectReference to it with ReferenceOutputAssembly=\"false\"");
    }

    private void Record(params string[] lines) => File.WriteAllLines(Path.Combine(_root, TestHelperOutput.RecordName), lines);
}
