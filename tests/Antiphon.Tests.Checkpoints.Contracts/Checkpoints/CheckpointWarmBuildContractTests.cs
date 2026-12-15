using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Antiphon.Checkpoints;
using Antiphon.HostCleanup.Checkpoints;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Win32.SafeHandles;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

// MSBuild contract half of CheckpointWarmBuildTests (group-110 round 16): real SDK builds of a referencing project
// with the shared intermediate layout prove that a second fresh bin skips CoreCompile and that an edit recompiles only
// the edited project. It runs in the checkpoint contracts suite, selected when the build driver or BuildStep changes,
// and in rc Full (an SDK upgrade changes this behaviour with no repository diff).
[Category("Unit")]
[ParallelLimiter<CheckpointToolSpawnLimit>]
public sealed class CheckpointWarmBuildContractTests : CheckpointTestBase
{
    [Test]
    public void C2378_ReferencingProject_second_fresh_bin_skips_core_compile()
    {
        const string skip = "Skipping target \"CoreCompile\" because all output files are up-to-date with respect to the input files.";
        var root = TempDir();
        var graph = Path.Combine(root, "graph");
        Directory.CreateDirectory(Path.Combine(graph, "Lib"));
        Directory.CreateDirectory(Path.Combine(graph, "App"));
        File.WriteAllText(Path.Combine(graph, "nuget.config"), """
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <packageSources>
                <clear />
              </packageSources>
            </configuration>
            """);
        File.WriteAllText(Path.Combine(graph, "Lib", "Lib.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>disable</ImplicitUsings>
                <Nullable>disable</Nullable>
              </PropertyGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(graph, "Lib", "Marker.cs"), "namespace Lib; public static class Marker { public static int Value => 7; }\n");
        File.WriteAllText(Path.Combine(graph, "App", "App.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>disable</ImplicitUsings>
                <Nullable>disable</Nullable>
              </PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="..\Lib\Lib.csproj" />
              </ItemGroup>
            </Project>
            """);
        var appSource = Path.Combine(graph, "App", "Marker.cs");
        File.WriteAllText(appSource, "namespace App; public static class Marker { public static int Use() => Lib.Marker.Value; }\n");

        var source = CheckpointFixtures.CleanSource();
        using var cache = CheckpointIntermediateCache.TryOpen(graph, source, source.Commit);
        cache.ShouldNotBeNull();
        var properties = BuildStep.PropertyArguments(new Dictionary<string, string> { ["UseAppHost"] = "false" }, OperatingSystem.IsWindows()).ToList();
        var partition = cache.Prepare("App/App.csproj", properties);
        partition.ShouldNotBeNull();
        partition.Invalidate().ShouldBeTrue();

        var first = BuildGraph(graph, "App/App.csproj", "bin-c2378-one/", partition.Path);
        first.Exit.ShouldBe(0, first.Stdout + first.Stderr);
        var firstApp = DllHash(Path.Combine(graph, "App", "bin-c2378-one"), "App.dll");
        var firstLib = DllHash(Path.Combine(graph, "App", "bin-c2378-one"), "Lib.dll");
        var secondStarted = Stopwatch.StartNew();
        var second = BuildGraph(graph, "App/App.csproj", "bin-c2378-two/", partition.Path);
        secondStarted.Stop();
        Console.WriteLine(FormattableString.Invariant($"C2378 second bin wallSeconds={secondStarted.Elapsed.TotalSeconds:F3}"));
        second.Exit.ShouldBe(0, second.Stdout + second.Stderr);
        var secondLog = second.Stdout + "\n" + second.Stderr;
        var skipped = SkippedProjects(secondLog, skip);
        skipped.ShouldContain("App.csproj", CoreCompileLines(secondLog));
        skipped.ShouldContain("Lib.csproj", CoreCompileLines(secondLog));
        DllHash(Path.Combine(graph, "App", "bin-c2378-two"), "App.dll").ShouldBe(firstApp);
        DllHash(Path.Combine(graph, "App", "bin-c2378-two"), "Lib.dll").ShouldBe(firstLib);

        File.WriteAllText(appSource, "namespace App; public static class Marker { public static int Use() => Lib.Marker.Value + 1; }\n");
        File.SetLastWriteTimeUtc(appSource, DateTime.UtcNow);
        var editedStarted = Stopwatch.StartNew();
        var edited = BuildGraph(graph, "App/App.csproj", "bin-c2378-three/", partition.Path);
        editedStarted.Stop();
        Console.WriteLine(FormattableString.Invariant($"C2378 edited bin wallSeconds={editedStarted.Elapsed.TotalSeconds:F3}"));
        edited.Exit.ShouldBe(0, edited.Stdout + edited.Stderr);
        var editedLog = edited.Stdout + "\n" + edited.Stderr;
        var editedSkips = SkippedProjects(editedLog, skip);
        editedSkips.ShouldNotContain("App.csproj", CoreCompileLines(editedLog));
        editedSkips.ShouldContain("Lib.csproj", CoreCompileLines(editedLog));
        DllHash(Path.Combine(graph, "App", "bin-c2378-three"), "App.dll").ShouldNotBe(firstApp);
        DllHash(Path.Combine(graph, "App", "bin-c2378-three"), "Lib.dll").ShouldBe(firstLib);
    }

    private static CheckpointFixtureProcess.Output BuildGraph(string root, string project, string output, string partition)
    {
        var properties = BuildStep.PropertyArguments(new Dictionary<string, string> { ["UseAppHost"] = "false" }, OperatingSystem.IsWindows()).ToList();
        BuildStep.AppendSharedLayout(properties, root, project, output, partition);
        var arguments = BuildStep.BuildArguments(project, output, properties, 1);
        arguments.Add("-v:d");
        var start = new ProcessStartInfo("dotnet") { WorkingDirectory = root };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        start.Environment["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"] = "1";
        CheckpointWarmCompiler.Apply(start);
        return CheckpointFixtureProcess.Run(start, 60_000);
    }

    private static string DllHash(string output, string name)
    {
        var matches = Directory.EnumerateFiles(output, name, SearchOption.AllDirectories)
            .Where(path => path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .All(segment => !segment.Equals("ref", StringComparison.OrdinalIgnoreCase)))
            .ToArray();
        matches.ShouldNotBeEmpty("implementation " + name + " under " + output);
        var hashes = matches.Select(path => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))).Distinct(StringComparer.Ordinal).ToArray();
        hashes.Length.ShouldBe(1, string.Join("\n", matches));
        return hashes[0];
    }

    private static HashSet<string> SkippedProjects(string log, string skip)
    {
        var names = new Dictionary<int, string>();
        var skipped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // SDK 10.0.404 -v:d prints the skip under the Target header, without a project number.
        string? diagnosticProject = null;
        foreach (var raw in log.Split('\n'))
        {
            var line = raw.Trim();
            var target = Regex.Match(line, @"^Target ""[^""]+"" in file "".+"" from project ""([^""]+\.csproj)""");
            if (target.Success)
                diagnosticProject = Path.GetFileName(target.Groups[1].Value);
            var building = Regex.Match(line, @"Project ""([^""]+\.csproj)"" \((\d+)(?::\d+)?\) is building ""([^""]+\.csproj)"" \((\d+)");
            if (building.Success)
            {
                names[int.Parse(building.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture)] = Path.GetFileName(building.Groups[1].Value);
                names[int.Parse(building.Groups[4].Value, System.Globalization.CultureInfo.InvariantCulture)] = Path.GetFileName(building.Groups[3].Value);
            }
            var self = Regex.Match(line, @"^(\d+)>Project ""([^""]+\.csproj)""");
            if (self.Success)
                names[int.Parse(self.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)] = Path.GetFileName(self.Groups[2].Value);
            var numbered = Regex.Match(line, @"^(\d+)>" + Regex.Escape(skip));
            if (numbered.Success
                && names.TryGetValue(int.Parse(numbered.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture), out var project))
                skipped.Add(project);
            else if ((numbered.Success || line.EndsWith(skip, StringComparison.Ordinal)) && diagnosticProject is not null)
                skipped.Add(diagnosticProject);
        }
        return skipped;
    }

    private static string CoreCompileLines(string log) =>
        string.Join("\n", log.Split('\n').Where(line => line.Contains("CoreCompile", StringComparison.Ordinal)).Take(30));
}
