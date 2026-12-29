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
            var result = await AgentTaskLandService.VerifyWithObserverAsync(root, null, null, default,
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
