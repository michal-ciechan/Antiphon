using System.Diagnostics;
using System.Text.Json.Nodes;
using Antiphon.Nightly;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// Task 90a1d815: Antiphon.sln is diff-aware in the qualification selection (impacted-classes --release-uncapped, which the
/// restart planner runs). A range that only adds projects to the solution impacts the test classes of the added projects
/// and leaves the selection complete; a removed, moved or re-identified project, a changed configuration and text the
/// parser cannot read keep the old whole-impact verdict, with the rule that fired in the reason. Each witness is a small git
/// repository whose only change in the range is Antiphon.sln; the real pair is a trimmed copy of the CARD-1729 range
/// 0b71794b..ce3ed0a5 (Fixtures/solution-impact).
/// </summary>
[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class SolutionImpactTests
{
    private const string CsharpType = "{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}";
    private const string Bar = "{11111111-1111-1111-1111-111111111111}";
    private const string Foo = "{22222222-2222-2222-2222-222222222222}";

    [Test]
    public void C90A_Adding_a_project_impacts_only_that_project()
    {
        using var world = new World();
        var a = world.Commit(Solution((Bar, "Bar.Tests", @"tests\Bar.Tests\Bar.Tests.csproj")));
        var b = world.Commit(Solution((Bar, "Bar.Tests", @"tests\Bar.Tests\Bar.Tests.csproj"), (Foo, "Foo.Tests", @"tests\Foo.Tests\Foo.Tests.csproj")));

        var json = world.Select(a, b);

        json["complete"]!.GetValue<bool>().ShouldBeTrue(json.ToJsonString());
        json["incompleteReasons"]!.AsArray().Count.ShouldBe(0);
        Classes(json).ShouldBe(["FooTests"]);
        json["solution"]!["rule"]!.GetValue<string>().ShouldBe("sln-projects-added");
        json["solution"]!["added"]!.AsArray().Select(p => p!["name"]!.GetValue<string>()).ShouldBe(["Foo.Tests"]);
    }

    [Test]
    [Arguments("removed", "allowlisted:Antiphon.sln;sln-project-removed:Bar.Tests")]
    [Arguments("guid", "allowlisted:Antiphon.sln;sln-project-guid-changed:Bar.Tests")]
    [Arguments("configuration", "allowlisted:Antiphon.sln;sln-configuration-changed:SolutionConfigurationPlatforms")]
    [Arguments("project-configuration", "allowlisted:Antiphon.sln;sln-project-configuration-changed:{11111111-1111-1111-1111-111111111111}.Debug|Any_CPU.Build.0")]
    public void C90A_A_non_additive_solution_change_stays_whole_with_its_rule(string change, string reason)
    {
        using var world = new World();
        var both = new[] { (Bar, "Bar.Tests", @"tests\Bar.Tests\Bar.Tests.csproj"), (Foo, "Foo.Tests", @"tests\Foo.Tests\Foo.Tests.csproj") };
        var a = world.Commit(Solution(both));
        var after = change switch
        {
            "removed" => Solution(both[1]),
            "guid" => Solution(("{33333333-3333-3333-3333-333333333333}", "Bar.Tests", @"tests\Bar.Tests\Bar.Tests.csproj"), both[1]),
            "configuration" => Solution(both).Replace("\t\tRelease|Any CPU = Release|Any CPU\n", "\t\tRelease|Any CPU = Release|Any CPU\n\t\tRelease|ARM64 = Release|ARM64\n"),
            _ => Solution(both).Replace(Bar + ".Debug|Any CPU.Build.0 = Debug|Any CPU\n", ""),
        };
        var b = world.Commit(after);

        var json = world.Select(a, b);

        json["complete"]!.GetValue<bool>().ShouldBeFalse();
        json["incompleteReasons"]!.AsArray().Select(r => r!.GetValue<string>()).ShouldBe([reason]);
    }

    [Test]
    public void C90A_A_solution_the_parser_cannot_read_stays_whole()
    {
        using var world = new World();
        var a = world.Commit(Solution((Bar, "Bar.Tests", @"tests\Bar.Tests\Bar.Tests.csproj")));
        var b = world.Commit("this is not a solution file\n");

        var json = world.Select(a, b);

        json["complete"]!.GetValue<bool>().ShouldBeFalse();
        json["incompleteReasons"]!.AsArray().Select(r => r!.GetValue<string>()).ShouldBe(["allowlisted:Antiphon.sln;sln-unparseable:new:no-header"]);
    }

    [Test]
    public void C90A_The_real_CARD_1729_solution_change_is_a_pure_addition()
    {
        using var world = new World();
        world.Write("tests/Antiphon.Tests.Tui/TuiFixtureTests.cs", "public sealed class TuiFixtureTests { }\n");
        var a = world.Commit(File.ReadAllText(Fixture("antiphon-0b71794b.sln.txt")));
        var b = world.Commit(File.ReadAllText(Fixture("antiphon-ce3ed0a5.sln.txt")));

        var json = world.Select(a, b);

        json["complete"]!.GetValue<bool>().ShouldBeTrue(json.ToJsonString());
        json["solution"]!["rule"]!.GetValue<string>().ShouldBe("sln-projects-added");
        json["solution"]!["added"]!.AsArray().Select(p => p!["name"]!.GetValue<string>()).Order(StringComparer.Ordinal).ShouldBe(
        [
            "Antiphon.DockerStack.Fixture", "Antiphon.LandGraphAudit.Core", "Antiphon.Server.Integrations", "Antiphon.Server.Integrations.Tests",
            "Antiphon.Server.Runners", "Antiphon.Server.Runners.Tests", "Antiphon.Tests.Tui", "Antiphon.TimeoutAudit",
        ]);
        Classes(json).ShouldBe(["TuiFixtureTests"]);
    }

    private static string[] Classes(JsonObject json) =>
        json["classes"]!.AsArray().Select(c => c!["class"]!.GetValue<string>()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    private static string Fixture(string name)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Antiphon.sln"))) dir = dir.Parent;
        var root = dir?.FullName ?? throw new DirectoryNotFoundException("Antiphon.sln was not found.");
        return Path.Combine(root, "tests", "Antiphon.Tests.Scripts", "Scripts", "Fixtures", "solution-impact", name);
    }

    /// <summary>A solution of these C# projects, each with the twelve Debug/Release x Any CPU/x64/x86 rows.</summary>
    private static string Solution(params (string Guid, string Name, string Path)[] projects)
    {
        var text = "﻿\nMicrosoft Visual Studio Solution File, Format Version 12.00\n# Visual Studio Version 17\nVisualStudioVersion = 17.0.31903.59\n"
            + "MinimumVisualStudioVersion = 10.0.40219.1\n";
        foreach (var p in projects) text += "Project(\"" + CsharpType + "\") = \"" + p.Name + "\", \"" + p.Path + "\", \"" + p.Guid + "\"\nEndProject\n";
        text += "Global\n\tGlobalSection(SolutionConfigurationPlatforms) = preSolution\n\t\tDebug|Any CPU = Debug|Any CPU\n\t\tRelease|Any CPU = Release|Any CPU\n"
            + "\tEndGlobalSection\n\tGlobalSection(ProjectConfigurationPlatforms) = postSolution\n";
        foreach (var p in projects)
            foreach (var config in new[] { "Debug", "Release" })
                foreach (var platform in new[] { "Any CPU", "x64", "x86" })
                    text += "\t\t" + p.Guid + "." + config + "|" + platform + ".ActiveCfg = " + config + "|Any CPU\n"
                        + "\t\t" + p.Guid + "." + config + "|" + platform + ".Build.0 = " + config + "|Any CPU\n";
        return text + "\tEndGlobalSection\n\tGlobalSection(SolutionProperties) = preSolution\n\t\tHideSolutionNode = FALSE\n\tEndGlobalSection\nEndGlobal\n";
    }

    private sealed class World : IDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "sln-impact-" + Guid.NewGuid().ToString("N"));

        public World()
        {
            Repo = Directory.CreateDirectory(Path.Combine(root, "repo")).FullName;
            Git("init", "-q", "-b", "main");
            Write("tests/impacted-classes.json", "{\"schema\":1,\"kinds\":[]}\n");
            Write("tests/derived-impact-index.json", "{\"schema\":1,\"edges\":[],\"cappedPaths\":[{\"path\":\"Antiphon.sln\",\"classes\":2,\"reason\":\"allowlist\"}],\"allowlist\":[\"Antiphon.sln\"]}\n");
            // The test projects exist before the range: only the solution changes in it.
            Write("tests/Bar.Tests/BarTests.cs", "public sealed class BarTests { }\n");
            Write("tests/Foo.Tests/FooTests.cs", "public sealed class FooTests { }\n");
        }

        public string Repo { get; }

        public void Write(string relative, string text)
        {
            var path = Path.Combine(Repo, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }

        public string Commit(string solution)
        {
            Write("Antiphon.sln", solution);
            Git("add", "-A");
            Git("-c", "user.name=fixture", "-c", "user.email=fixture@example.invalid", "commit", "-q", "-m", "sln");
            return Git("rev-parse", "HEAD").Trim();
        }

        /// <summary>impacted-classes --range old..new --release-uncapped --json on the repository, in-process.</summary>
        public JsonObject Select(string oldSha, string newSha)
        {
            var options = ImpactedClassesOptions.Parse(["--range", oldSha + ".." + newSha, "--release-uncapped", "--json", "--repo", Repo], Repo, Repo);
            var output = new StringWriter();
            var error = new StringWriter();
            var code = ImpactedClasses.Run(options, NightlyHost.Production(output, error));
            code.ShouldBe(0, error.ToString());
            return JsonNode.Parse(output.ToString())!.AsObject();
        }

        public void Dispose()
        {
            try { ReadOnlyDirectory.Delete(root); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private string Git(params string[] args)
        {
            var start = new ProcessStartInfo("git") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add("-C");
            start.ArgumentList.Add(Repo);
            foreach (var arg in args) start.ArgumentList.Add(arg);
            using var git = Process.Start(start)!;
            var text = git.StandardOutput.ReadToEnd();
            var err = git.StandardError.ReadToEnd();
            git.WaitForExit();
            if (git.ExitCode != 0) throw new InvalidOperationException("git " + string.Join(' ', args) + ": " + err);
            return text;
        }
    }
}
