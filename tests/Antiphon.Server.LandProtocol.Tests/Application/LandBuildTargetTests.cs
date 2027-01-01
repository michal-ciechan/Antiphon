using System.Diagnostics;
using Antiphon.Server.Application.Services;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class LandBuildTargetTests
{
    [Test]
    [Arguments("server/GymStat.slnx", "server/App.csproj")]
    [Arguments("App.sln", "example/Example.slnx")]
    [Arguments("My App/App.csproj", "obj/Generated.csproj")]
    [Arguments("Root.csproj", "tests/Tests.csproj")]
    public async Task Builds_the_selected_target_from_the_worktree(string target, string other)
    {
        var (result, builds) = await VerifyAsync(target, other);
        result.Ok.ShouldBeTrue(result.Tail);
        builds.ShouldHaveSingleItem().ShouldBe(target);
    }

    [Test]
    [Arguments("")]
    [Arguments("a/First.sln|b/Second.slnx")]
    [Arguments("One.csproj|Two.csproj")]
    public async Task Missing_or_ambiguous_target_refuses_before_build(string files)
    {
        var paths = files.Split('|', StringSplitOptions.RemoveEmptyEntries);
        var (result, builds) = await VerifyAsync(paths);
        result.Ok.ShouldBeFalse();
        builds.ShouldBeEmpty();
        result.Step.ShouldBe("build-target");
        if (paths.Length == 0)
            result.Tail.ShouldContain("no solution or project");
        foreach (var path in paths)
            result.Tail.ShouldContain(path);
    }

    [Test]
    [Arguments("Database.sqlproj|App/App.csproj", "Database.sqlproj")]
    [Arguments("build.proj|App.csproj", "build.proj")]
    [Arguments("App.esproj", "App.esproj")]
    [ParallelLimiter<ProcessSpawnLimit>] // The only case that starts dotnet build.
    public async Task Root_folder_matches_dotnet_build(string files, string selected)
    {
        var paths = files.Split('|');
        var root = OwnedTempRoot.CreateOwned();
        try
        {
            foreach (var path in paths)
            {
                var file = Path.Combine(root, path);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, "<Project />\n");
            }

            (await DotNetBuildTargetAsync(root)).ShouldBe(selected);
        }
        finally { OwnedTempRoot.Release(root); }

        var (result, builds) = await VerifyAsync(paths);
        result.Ok.ShouldBeTrue(result.Tail);
        builds.ShouldHaveSingleItem().ShouldBe(selected);
    }

    /// <summary>The file <c>dotnet build</c> names when the directory is the only argument.</summary>
    private static async Task<string> DotNetBuildTargetAsync(string root)
    {
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo("dotnet", "build --nologo -v:q")
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        process.Start();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        // dotnet build is killed with its tree if it has not exited in 60 seconds.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
        }

        var output = await stdout + await stderr;
        var prefix = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var mark = line.IndexOf(" : ", StringComparison.Ordinal);
            if (mark < 0 || !line.StartsWith(prefix, StringComparison.Ordinal))
                continue;
            var head = line[..mark];
            var paren = head.IndexOf('(');
            if (paren >= 0)
                head = head[..paren];
            return Path.GetRelativePath(root, head).Replace('\\', '/');
        }

        throw new InvalidOperationException("dotnet build named no project:\n" + output);
    }

    private static async Task<(LandVerification Result, List<string?> Builds)> VerifyAsync(params string[] paths)
    {
        var root = OwnedTempRoot.CreateOwned();
        try
        {
            foreach (var path in paths)
            {
                var file = Path.Combine(root, path);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, "");
            }
            var builds = new List<string?>();
            var result = await AgentTaskLandService.VerifyDotNetAsync(root, null, null, default,
                runProcess: (cwd, _, _, _, args) =>
                {
                    var target = args.FirstOrDefault(arg => File.Exists(Path.Combine(cwd, arg)));
                    builds.Add(target is null ? null : Path.GetRelativePath(root, Path.Combine(cwd, target)).Replace('\\', '/'));
                    return Task.FromResult(new AgentTaskLandService.ProcessResult(true, "", ""));
                }, artifactsPath: Path.Combine(root, "artifacts"));
            return (result, builds);
        }
        finally { OwnedTempRoot.Release(root); }
    }
}
