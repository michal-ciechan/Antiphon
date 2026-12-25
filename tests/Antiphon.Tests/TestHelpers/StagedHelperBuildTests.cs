using System.Diagnostics;
using System.Xml.Linq;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

// Builds a Lib <- Helper <- Consumer fixture that runs the real CopyStagedHelpers target. The two cases for one absolute
// OutputPath (CARD-1841) went with that layout: Directory.Build.targets refuses it (CustomBuildOutputRefusalTests).
[Category("Integration")]
[Category("Slow")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class StagedHelperBuildTests
{
    // A reused worktree kept other platforms' native libraries in every staged copy after CARD-2707 had removed
    // them from the helpers' own outputs: the copy only added files. A warm build now drops what its source no
    // longer has, inside the staged folder and its glob only.
    [Test]
    [Timeout(180_000)]
    public async Task Warm_build_removes_staged_files_its_helper_no_longer_produces(CancellationToken cancellationToken)
    {
        var root = CreateFixture();
        try
        {
            var first = await BuildAsync(root, [], cancellationToken);
            first.Exit.ShouldBe(0, first.Text);
            var output = Path.Combine(root, "Consumer", "bin", "Debug", "net9.0");
            var staged = Path.Combine(output, "helper");
            var expected = Inventory(staged);
            var written = WriteTimes(staged);
            var stale = new[]
            {
                Path.Combine(staged, "Stale.dll"),
                Path.Combine(staged, "runtimes", "win-arm64", "native", "stale.dll"),
            };
            var outside = Path.Combine(output, "outside-helper.txt");
            foreach (var path in stale.Append(outside))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, "stale");
            }

            var warm = await BuildAsync(root, [], cancellationToken);
            warm.Exit.ShouldBe(0, warm.Text);

            foreach (var path in stale)
                File.Exists(path).ShouldBeFalse(path);
            Inventory(staged).ShouldBe(expected);
            WriteTimes(staged).ShouldBe(written, "a warm build deletes or copies no file it keeps");
            File.Exists(outside).ShouldBeTrue(outside);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static List<string> Inventory(string dir)
    {
        Directory.Exists(dir).ShouldBeTrue(dir);
        return Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(dir, file).Replace('\\', '/'))
            .Order(StringComparer.Ordinal).ToList();
    }

    private static List<string> WriteTimes(string dir) =>
        Inventory(dir).Select(file => file + " " + File.GetLastWriteTimeUtc(Path.Combine(dir, file)).Ticks).ToList();

    private static string CreateFixture()
    {
        var root = Directory.CreateTempSubdirectory("c1841-staged-").FullName;
        // Keep any Directory.Build.* above the temp root out of the fixture.
        File.WriteAllText(Path.Combine(root, "Directory.Build.props"), "<Project />");
        File.WriteAllText(Path.Combine(root, "Directory.Build.targets"), "<Project />");
        Write(root, "Lib/Lib.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net9.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        Write(root, "Lib/Value.cs", "namespace Lib; public static class Value { public static int Card => 1841; }");
        Write(root, "Helper/Helper.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net9.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /></ItemGroup>
            </Project>
            """);
        Write(root, "Helper/Program.cs", "System.Console.WriteLine(Lib.Value.Card);");
        Write(root, "Consumer/Consumer.csproj", $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net9.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="../Helper/Helper.csproj" ReferenceOutputAssembly="false" /></ItemGroup>
              <ItemGroup><StagedHelper Include="$(MSBuildThisFileDirectory)../Helper/Helper.csproj" Folder="helper" Glob="**\*" /></ItemGroup>
            {RealCopyStagedHelpersTarget()}
            </Project>
            """);
        return root;
    }

    // The target text from StagedHelpers.targets, so the fixture builds what the tests build.
    private static string RealCopyStagedHelpersTarget()
    {
        var project = XDocument.Load(Path.Combine(FindRepoRoot(), "tests", "Shared", "StagedHelpers.targets"));
        return project.Descendants("Target")
            .Single(target => (string?)target.Attribute("Name") == "CopyStagedHelpers")
            .ToString();
    }

    internal static void Write(string root, string relative, string text)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private static Task<(int Exit, string Text)> BuildAsync(string root, string[] layout, CancellationToken cancellationToken) =>
        RunAsync(root, "dotnet",
        [
            "build", "Consumer/Consumer.csproj", "--nologo", "-nodeReuse:false", "-tl:off", "-v:minimal",
            "--property:UseAppHost=false", .. layout,
        ], cancellationToken);

    internal static async Task<(int Exit, string Text)> RunAsync(string root, string file, string[] args, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(file)
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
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

    internal static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "tests", "Antiphon.Tests", "Antiphon.Tests.csproj")))
                return dir.FullName;
        }

        throw new InvalidOperationException("repository root not found above " + AppContext.BaseDirectory);
    }
}
