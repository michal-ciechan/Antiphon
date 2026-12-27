using System.Xml.Linq;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

// Unchanged builds must compile nothing (operator, 2026-12-25: "random build output" from cold builds). Two causes, each
// proven on a small fixture that runs the repository's real targets: a checkpoint build (RunAnalyzers=false) made the next
// plain build recompile every project, and the native pty-host build compiled its references a second time over the
// same obj/. The compile evidence is the write time of obj/.../<project>.dll, which every compiler run rewrites.
[Category("Integration")]
[Category("Slow")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class WarmBuildReuseTests
{
    private const string AnalyzersOff = "--property:RunAnalyzers=false";
    private const string NoAppHost = "--property:UseAppHost=false";

    [Test]
    [Timeout(180_000)]
    public async Task Unchanged_checkpoint_build_leaves_the_next_plain_build_warm(CancellationToken cancellationToken)
    {
        var root = CreateRoot(AnalyzerStampTargets());
        try
        {
            WriteLibrary(root, "Lib/Lib.csproj");
            await BuildAsync(root, "Lib/Lib.csproj", [], cancellationToken);
            var compiled = CompiledAt(root, "Lib", "Lib");

            await BuildAsync(root, "Lib/Lib.csproj", [AnalyzersOff], cancellationToken);
            await BuildAsync(root, "Lib/Lib.csproj", [], cancellationToken);

            CompiledAt(root, "Lib", "Lib").ShouldBe(compiled, "nothing changed, so neither build may compile");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // The other half: what was compiled without analyzers is compiled again when a build asks for them, once.
    [Test]
    [Timeout(180_000)]
    public async Task Assembly_compiled_without_analyzers_is_recompiled_with_them_once(CancellationToken cancellationToken)
    {
        var root = CreateRoot(AnalyzerStampTargets());
        try
        {
            WriteLibrary(root, "Lib/Lib.csproj");
            await BuildAsync(root, "Lib/Lib.csproj", [], cancellationToken);
            TestHelperRecordBuildTests.Write(root, "Lib/Value.cs", "namespace Lib; public static class Value { public static int Card => 2; }");
            await BuildAsync(root, "Lib/Lib.csproj", [AnalyzersOff], cancellationToken);
            var withoutAnalyzers = CompiledAt(root, "Lib", "Lib");
            await BuildAsync(root, "Lib/Lib.csproj", [AnalyzersOff], cancellationToken);
            CompiledAt(root, "Lib", "Lib").ShouldBe(withoutAnalyzers, "an unchanged analyzer-free build compiles nothing");

            await BuildAsync(root, "Lib/Lib.csproj", [], cancellationToken);
            var withAnalyzers = CompiledAt(root, "Lib", "Lib");
            withAnalyzers.ShouldNotBe(withoutAnalyzers, "a plain build must run the analyzers the earlier build skipped");

            await BuildAsync(root, "Lib/Lib.csproj", [], cancellationToken);
            CompiledAt(root, "Lib", "Lib").ShouldBe(withAnalyzers);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    [Timeout(180_000)]
    public async Task Native_pty_host_build_does_not_recompile_its_references(CancellationToken cancellationToken)
    {
        var root = CreateRoot("<Project />");
        try
        {
            WriteLibrary(root, "src/Lib/Lib.csproj");
            TestHelperRecordBuildTests.Write(root, "src/Antiphon.PtyHost/Antiphon.PtyHost.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net9.0</TargetFramework></PropertyGroup>
                  <ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /></ItemGroup>
                </Project>
                """);
            TestHelperRecordBuildTests.Write(root, "src/Antiphon.PtyHost/Program.cs", "System.Console.WriteLine(Lib.Value.Card);");
            TestHelperRecordBuildTests.Write(root, "tests/Shared/OwnedPtyHost.targets",
                File.ReadAllText(Path.Combine(TestHelperRecordBuildTests.RepoRoot(), "tests", "Shared", "OwnedPtyHost.targets")));
            TestHelperRecordBuildTests.Write(root, "tests/Consumer/Consumer.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net9.0</TargetFramework></PropertyGroup>
                  <ItemGroup><ProjectReference Include="../../src/Antiphon.PtyHost/Antiphon.PtyHost.csproj" ReferenceOutputAssembly="false" /></ItemGroup>
                  <Import Project="../Shared/OwnedPtyHost.targets" />
                </Project>
                """);
            // As a checkpoint builds it: on Windows only this build lacks the native executable (CARD-0683).
            await BuildAsync(root, "tests/Consumer/Consumer.csproj", [NoAppHost], cancellationToken);
            var library = CompiledAt(root, "src/Lib", "Lib");
            var host = CompiledAt(root, "src/Antiphon.PtyHost", "Antiphon.PtyHost");

            await BuildAsync(root, "tests/Consumer/Consumer.csproj", [NoAppHost], cancellationToken);

            CompiledAt(root, "src/Lib", "Lib").ShouldBe(library, "an unchanged build compiled the pty-host's reference");
            CompiledAt(root, "src/Antiphon.PtyHost", "Antiphon.PtyHost").ShouldBe(host, "an unchanged build compiled the pty-host");
            var output = Path.Combine(root, "tests", "Consumer", "bin", "Debug", "net9.0");
            var executable = OperatingSystem.IsWindows() ? "Antiphon.PtyHost.exe" : "Antiphon.PtyHost";
            File.Exists(Path.Combine(output, executable)).ShouldBeTrue("the runner starts the pty-host from the test output itself");
            var run = await TestHelperRecordBuildTests.RunAsync(root, Path.Combine(output, "ptyhost-native", executable), [], cancellationToken);
            run.Exit.ShouldBe(0, run.Text);
            run.Text.Trim().ShouldBe("1", "the staged pty-host runs with its reference beside it");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // The two targets of the repository's Directory.Build.targets, so the fixture runs what every build runs.
    private static string AnalyzerStampTargets()
    {
        var project = XDocument.Load(Path.Combine(TestHelperRecordBuildTests.RepoRoot(), "Directory.Build.targets"));
        string[] names = ["AntiphonReadAssemblyTimeBeforeCompile", "_TouchLastBuildWithSkipAnalyzers"];
        var targets = project.Descendants("Target").Where(target => names.Contains((string?)target.Attribute("Name")));
        return new XDocument(new XElement("Project", targets)).ToString();
    }

    private static string CreateRoot(string buildTargets)
    {
        var root = Directory.CreateTempSubdirectory("warm-build-").FullName;
        // Keep any Directory.Build.* above the temp root out of the fixture.
        File.WriteAllText(Path.Combine(root, "Directory.Build.props"), "<Project />");
        File.WriteAllText(Path.Combine(root, "Directory.Build.targets"), buildTargets);
        return root;
    }

    private static void WriteLibrary(string root, string project)
    {
        TestHelperRecordBuildTests.Write(root, project, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net9.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        TestHelperRecordBuildTests.Write(root, Path.Combine(Path.GetDirectoryName(project)!, "Value.cs"),
            "namespace Lib; public static class Value { public static int Card => 1; }");
    }

    private static DateTime CompiledAt(string root, string folder, string assembly)
    {
        var path = Path.Combine(root, folder, "obj", "Debug", "net9.0", assembly + ".dll");
        File.Exists(path).ShouldBeTrue(path);
        return File.GetLastWriteTimeUtc(path);
    }

    private static async Task BuildAsync(string root, string project, string[] properties, CancellationToken cancellationToken)
    {
        var build = await TestHelperRecordBuildTests.RunAsync(root, "dotnet",
            ["build", project, "--nologo", "-nodeReuse:false", "-tl:off", "-v:minimal", .. properties], cancellationToken);
        build.Exit.ShouldBe(0, build.Text);
    }
}
