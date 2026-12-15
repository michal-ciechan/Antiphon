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

    // Group-110 round 22: the NTFS/Linux custody witnesses of the intermediate cache (hard-linked props, a props
    // symlink, a hard-linked run lock, the creator's exclusive handle) moved here from CheckpointWarmBuildTests.

    [Test]
    public void props_replace_breaks_a_hard_link_without_writing_the_outside_file()
    {
        var root = TempDir();
        var source = Arrange(root);
        var outside = Path.Combine(root, "outside-sentinel.txt");
        var props = Path.Combine(root, CheckpointIntermediateCache.ProjectProps);
        Directory.CreateDirectory(Path.GetDirectoryName(props)!);
        File.WriteAllBytes(outside, "outside-sentinel-not-props"u8.ToArray());
        try
        {
            NativeHardLink.Create(props, outside);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or PlatformNotSupportedException or IOException or UnauthorizedAccessException)
        {
            Skip.Test("hard links are unavailable on this volume (" + ex.GetType().Name + ")");
        }

        var before = File.ReadAllBytes(outside);
        var mtime = File.GetLastWriteTimeUtc(outside);
        using var cache = CheckpointIntermediateCache.TryOpen(root, source, source.Commit);
        cache.ShouldNotBeNull();
        File.ReadAllBytes(outside).ShouldBe(before);
        File.GetLastWriteTimeUtc(outside).ShouldBe(mtime);
        File.ReadAllText(props).ShouldBe(CheckpointIntermediateCache.PropsText);
        var propsId = NativeHardLink.Observe(props);
        var outsideId = NativeHardLink.Observe(outside);
        propsId.Links.ShouldBe(1u);
        outsideId.Links.ShouldBe(1u);
        propsId.FileId.ShouldNotBe(outsideId.FileId);
    }

    [Test]
    public void props_symlink_is_a_typed_refusal()
    {
        var root = TempDir();
        var source = Arrange(root);
        var outside = Path.Combine(root, "outside-sentinel.txt");
        var props = Path.Combine(root, CheckpointIntermediateCache.ProjectProps);
        Directory.CreateDirectory(Path.GetDirectoryName(props)!);
        File.WriteAllBytes(outside, "outside-sentinel-not-props"u8.ToArray());
        try
        {
            File.CreateSymbolicLink(props, outside);
        }
        catch (Exception linkFailure) when (linkFailure is PlatformNotSupportedException or IOException or UnauthorizedAccessException)
        {
            Skip.Test("symlinks are unavailable on this volume (" + linkFailure.GetType().Name + ")");
        }

        var before = File.ReadAllBytes(outside);
        var mtime = File.GetLastWriteTimeUtc(outside);
        try
        {
            var refusal = Should.Throw<Exception>(() => CheckpointIntermediateCache.TryOpen(root, source, source.Commit));
            refusal.GetType().Name.ShouldBe("CheckpointCacheRefusal");
            refusal.Message.ShouldBe("link-component");
            File.ReadAllBytes(outside).ShouldBe(before);
            File.GetLastWriteTimeUtc(outside).ShouldBe(mtime);
            File.Exists(outside).ShouldBeTrue();
        }
        finally
        {
            // The fixture inventory rejects a temp root that still contains a reparse.
            try { File.Delete(props); }
            catch (Exception deleteFailure) when (deleteFailure is IOException or UnauthorizedAccessException) { }
        }
    }

    [Test]
    public void linked_run_lock_stays_one_inode_and_both_runs_go_cold()
    {
        var root = TempDir();
        var source = Arrange(root);
        var outside = Path.Combine(root, "outside-sentinel.txt");
        var home = Path.Combine(root, ".antiphon", "checkpoint-obj", "obj");
        var lockPath = Path.Combine(home, "run.lock");
        Directory.CreateDirectory(home);
        File.WriteAllBytes(outside, "outside-lock-sentinel"u8.ToArray());
        try
        {
            NativeHardLink.Create(lockPath, outside);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or PlatformNotSupportedException or IOException or UnauthorizedAccessException)
        {
            Skip.Test("hard links are unavailable on this volume (" + ex.GetType().Name + ")");
        }

        var before = File.ReadAllBytes(outside);
        var mtime = File.GetLastWriteTimeUtc(outside);
        var identity = NativeHardLink.Observe(lockPath);
        using (var first = CheckpointIntermediateCache.TryOpen(root, source, source.Commit))
            first.ShouldBeNull("a multiply linked lock is not a cache gate");
        File.ReadAllBytes(outside).ShouldBe(before);
        File.GetLastWriteTimeUtc(outside).ShouldBe(mtime);
        var after = NativeHardLink.Observe(lockPath);
        after.FileId.ShouldBe(identity.FileId, "the lock name stays on the planted inode");
        after.Links.ShouldBe(identity.Links);

        using (var second = CheckpointIntermediateCache.TryOpen(root, source, source.Commit))
            second.ShouldBeNull("a second executor stays off that same lock");
        NativeHardLink.Observe(lockPath).FileId.ShouldBe(identity.FileId);
        File.ReadAllBytes(outside).ShouldBe(before);

        var heldRoot = TempDir();
        var heldSource = Arrange(heldRoot);
        var holder = CheckpointIntermediateCache.TryOpen(heldRoot, heldSource, heldSource.Commit);
        try
        {
            holder.ShouldNotBeNull();
            var heldLock = Path.Combine(heldRoot, ".antiphon", "checkpoint-obj", "obj", "run.lock");
            var alias = Path.Combine(heldRoot, "lock-alias");
            NativeHardLink.Create(alias, heldLock);
            using var contender = CheckpointIntermediateCache.TryOpen(heldRoot, heldSource, heldSource.Commit);
            contender.ShouldBeNull("a contender does not take a second lock inode");
        }
        finally
        {
            holder?.Dispose();
        }

        var heldLockAfter = Path.Combine(heldRoot, ".antiphon", "checkpoint-obj", "obj", "run.lock");
        var aliasAfter = Path.Combine(heldRoot, "lock-alias");
        var heldIdentity = NativeHardLink.Observe(heldLockAfter);
        var aliasIdentity = NativeHardLink.Observe(aliasAfter);
        heldIdentity.FileId.ShouldBe(aliasIdentity.FileId);
        heldIdentity.Links.ShouldBe(aliasIdentity.Links);
        heldIdentity.Links.ShouldBe(2u);
        File.ReadAllBytes(aliasAfter).ShouldBe(File.ReadAllBytes(heldLockAfter));
    }

    [Test]
    public void cache_file_creation_does_not_reopen_its_exclusive_handle()
    {
        var root = TempDir();
        var path = Path.Combine(root, "staged.seal");
        var io = new ExclusiveOpenIo(path);
        var context = new CheckpointCleanupContext(io, CheckpointCleanupDefaults.Context.Git);
        var write = new CheckpointWrite(context);

        var refusal = write.OpenCreate(path, write.Under(root), out var stream);
        using (stream)
        {
            refusal.ShouldBeNull();
            stream.ShouldNotBeNull();
            io.ExclusivePathProbes.ShouldBe(0, "Windows denies a second open while the creator holds FileShare.None");
            write.WasCreated(path).ShouldBeTrue();
            context.Registry.Identity(path).ShouldNotBeNull();
        }

        context.Registry.Identity(path).ShouldBe(FilesystemIdentityReader.Read(io, path));
    }

    private static SourceObservation Arrange(string root)
    {
        LibGit2Sharp.Repository.Init(root);
        return new SourceObservation(new string('a', 40), 0, "source fingerprint", DateTimeOffset.UtcNow, "known");
    }
}
