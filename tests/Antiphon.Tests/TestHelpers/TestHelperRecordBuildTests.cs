using System.Diagnostics;
using System.Xml.Linq;
using Antiphon.TestSupport;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

// Builds a Lib <- Helper <- Consumer fixture with the shipped tests/Shared/TestHelpers.targets in every output layout and
// starts the helper from the path that TestHelperOutput reads back. One MSBuild process builds all layouts of one fixture.
[Category("Integration")]
[Category("Slow")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class TestHelperRecordBuildTests
{
    private static readonly (string Name, string Consumer, string Helper)[] Layouts =
    [
        ("default", "Consumer/bin/Debug/net9.0", "Helper/bin/Debug/net9.0"),
        ("Release", "Consumer/bin/Release/net9.0", "Helper/bin/Release/net9.0"),
        ("artifacts", "artifacts/bin/Consumer/debug", "artifacts/bin/Helper/debug"),
    ];

    [Test]
    [Timeout(180_000)]
    public async Task A_helper_runs_from_its_own_output_in_every_layout(CancellationToken cancellationToken)
    {
        await WithFixture(async root =>
        {
            string Record(string consumer) => Path.Combine(root, consumer, TestHelperOutput.RecordName);

            foreach (var (_, consumer, _) in Layouts)
                // A copy that an older build left in the consumer's output.
                Write(root, consumer + "/fakegrok/old.dll", "old");

            var build = await BuildLayoutsAsync(root, cancellationToken);
            build.Exit.ShouldBe(0, build.Text);

            foreach (var (name, consumer, helper) in Layouts)
            {
                var output = Path.Combine(root, consumer);
                // The assembly name differs from the project name; the reference for the types alone is not a helper.
                Path.GetFullPath(TestHelperOutput.PathIn(output, "Helper"))
                    .ShouldBe(Path.GetFullPath(Path.Combine(root, helper, "helper-program.dll")), name);
                File.ReadAllLines(Record(consumer)).Length.ShouldBe(1, name);
                Directory.Exists(Path.Combine(output, "fakegrok")).ShouldBeFalse(name + ": the old copy is removed");
                Directory.EnumerateFiles(output, "helper-program*", SearchOption.AllDirectories).ShouldBeEmpty(name + ": nothing is copied");
                foreach (var needed in new[] { "helper-program.runtimeconfig.json", "helper-program.deps.json", "Lib.dll" })
                    File.Exists(Path.Combine(root, helper, needed)).ShouldBeTrue($"{name}: the helper has its own {needed}");
            }

            // The layouts differ only in the folder, so one start is enough.
            var run = await RunAsync(root, "dotnet", [TestHelperOutput.PathIn(Path.Combine(root, Layouts[0].Consumer), "Helper")], cancellationToken);
            run.Exit.ShouldBe(0, run.Text);
            run.Text.Trim().ShouldBe("1841");

            var written = Layouts.Select(layout => File.GetLastWriteTimeUtc(Record(layout.Consumer))).ToArray();
            var warm = await BuildLayoutsAsync(root, cancellationToken);
            warm.Exit.ShouldBe(0, warm.Text);
            foreach (var ((name, consumer, _), before) in Layouts.Zip(written))
                File.GetLastWriteTimeUtc(Record(consumer)).ShouldBe(before, name + ": a warm build writes nothing");

            foreach (var (name, consumer, helper) in Layouts)
            {
                var output = Path.Combine(root, consumer);
                var path = TestHelperOutput.PathIn(output, "Helper");
                Directory.Delete(Path.Combine(root, helper), recursive: true);
                var missing = Should.Throw<FileNotFoundException>(() => TestHelperOutput.PathIn(output, "Helper"), name);
                missing.FileName.ShouldBe(path, name);
                missing.Message.ShouldContain("Helper/Helper.csproj", customMessage: name);
            }
        });
    }

    private static async Task WithFixture(Func<string, Task> body)
    {
        var root = Directory.CreateTempSubdirectory("test-helpers-").FullName;
        try
        {
            // Keep any Directory.Build.* above the temp root out of the fixture.
            Write(root, "Directory.Build.props", "<Project />");
            Write(root, "Directory.Build.targets", "<Project />");
            Write(root, "Lib/Lib.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net9.0</TargetFramework></PropertyGroup>
                </Project>
                """);
            Write(root, "Lib/Value.cs", "namespace Lib; public static class Value { public static int Card => 1841; }");
            Write(root, "Helper/Helper.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net9.0</TargetFramework><AssemblyName>helper-program</AssemblyName></PropertyGroup>
                  <ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /></ItemGroup>
                </Project>
                """);
            Write(root, "Helper/Program.cs", "System.Console.WriteLine(Lib.Value.Card);");
            var targets = XDocument.Load(Path.Combine(RepoRoot(), "tests", "Shared", "TestHelpers.targets"));
            Write(root, "TestHelpers.targets", targets.ToString());
            Write(root, "Consumer/Consumer.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net9.0</TargetFramework></PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="../Lib/Lib.csproj" />
                    <ProjectReference Include="../Helper/Helper.csproj" ReferenceOutputAssembly="false" Private="false" />
                  </ItemGroup>
                  <Import Project="../TestHelpers.targets" />
                </Project>
                """);
            // Debug and Release share one restore. An artifacts build keeps obj/ under its own path, so it has another.
            Write(root, "Layouts.proj", """
                <Project DefaultTargets="Build">
                  <ItemGroup>
                    <OutputLayout Include="default" Set="Configuration=Debug" />
                    <OutputLayout Include="Release" Set="Configuration=Release" />
                    <OutputLayout Include="artifacts" Set="ArtifactsPath=$(MSBuildProjectDirectory)/artifacts" />
                  </ItemGroup>
                  <Target Name="Restore">
                    <MSBuild Projects="Consumer/Consumer.csproj" Targets="Restore" />
                    <MSBuild Projects="Consumer/Consumer.csproj" Targets="Restore" Properties="ArtifactsPath=$(MSBuildProjectDirectory)/artifacts" />
                  </Target>
                  <Target Name="Build">
                    <MSBuild Projects="Consumer/Consumer.csproj" Targets="Build" Properties="%(OutputLayout.Set)" />
                  </Target>
                </Project>
                """);
            await body(root);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    internal static void Write(string root, string relative, string text)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private static Task<(int Exit, string Text)> BuildLayoutsAsync(string root, CancellationToken cancellationToken) =>
        RunAsync(root, "dotnet", ["msbuild", "Layouts.proj", "-restore", "-nologo", "-nodeReuse:false", "-tl:off", "-v:minimal"], cancellationToken);

    internal static async Task<(int Exit, string Text)> RunAsync(string root, string file, string[] args, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(file)
        {
            WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        start.Environment["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"] = "1";
        using var process = Process.Start(start) ?? throw new InvalidOperationException(file + " did not start");
        var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }

        return (process.ExitCode, await stdout + await stderr);
    }

    internal static string RepoRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "Antiphon.sln")))
                return directory.FullName;
        throw new InvalidOperationException("repository root not found above " + AppContext.BaseDirectory);
    }
}
