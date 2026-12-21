using System.Text;
using Antiphon.Checkpoints;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

// Group-110 (2026-12-14): the scripted build (ScriptedBuildProcessFactory, ScriptedGraphEvaluator) replaces real
// dotnet children in the tool-logic tests. These contracts keep it equal to real MSBuild, so it cannot drift
// silently when the SDK changes what a build writes or how a reference is evaluated.
[Category("Unit")]
[Category("Slow")]
[ParallelLimiter<CheckpointToolSpawnLimit>]
public sealed class CheckpointScriptedBuildFidelityTests : CheckpointTestBase
{
    private const string OutputPath = "bin-probe/";

    // The standard App/App.csproj library fixture through the row verb (strict source): the files a real confined
    // build leaves anywhere in the fixture tree (the rewritten output folder's bin and artifacts/obj layout, the tool's
    // own files, and any write to an allowed unledgered root such as the project-local App/obj) are the files the
    // scripted build leaves there, and both print MSBuild's success summary and bind the build source. Only .git and
    // .antiphon (the row's results) are left out.
    [Test]
    [Timeout(300_000)]
    public async Task scripted_build_writes_the_file_set_of_a_real_build(CancellationToken cancellationToken)
    {
        var (fakeRoot, fakeGit) = StandardRepo();
        var factory = new ScriptedBuildProcessFactory();
        var fake = await RunRowAsync(fakeRoot, factory.ToolRuntime(fakeGit, new StringWriter()), cancellationToken);
        factory.Builds.Count.ShouldBe(1, fake.Output);

        var (realRoot, realGit) = StandardRepo();
        var real = await RunRowAsync(realRoot, CheckpointWarmCompiler.ToolRuntime(realGit, new StringWriter()), cancellationToken);

        var realFiles = Files(realRoot);
        var fakeFiles = Files(fakeRoot);
        realFiles.ShouldContain("App/bin-probe/App.dll", string.Join("\n", realFiles));
        var detail = "real only:\n  " + string.Join("\n  ", realFiles.Except(fakeFiles))
            + "\nscripted only:\n  " + string.Join("\n  ", fakeFiles.Except(realFiles))
            + "\n--- real row ---\n" + real.Output + "\n--- scripted row ---\n" + fake.Output;
        fakeFiles.ShouldBe(realFiles, detail);
        real.Output.ShouldContain("Build succeeded", Case.Sensitive, detail);
        fake.Output.ShouldContain("Build succeeded", Case.Sensitive, detail);
        Token(real.Output, "buildSource=").ShouldBe("buildSource=verified", detail);
        Token(fake.Output, "buildSource=").ShouldBe(Token(real.Output, "buildSource="), detail);
        // The run step of a library: no TRX and the same runner exit (ScriptedChild.NotRunnable is the default run).
        real.Output.ShouldContain("(runner exit 1)", Case.Sensitive, detail);
        fake.Output.ShouldContain("(runner exit 1)", Case.Sensitive, detail);
        fake.Exit.ShouldBe(real.Exit, detail);
        real.Output.ShouldNotContain("refused:", Case.Sensitive, detail);
        fake.Output.ShouldNotContain("refused:", Case.Sensitive, detail);
    }

    // Every graph shape a converted test scripts: the scripted evaluator's declared answer is the real msbuild
    // -getItem:ProjectReference answer under the same confined properties.
    [Test]
    [Timeout(180_000)]
    public void scripted_graph_answers_match_the_real_evaluator(CancellationToken cancellationToken)
    {
        // The standard fixture: no references (ScriptedGraphEvaluator's default).
        var standard = Directory.CreateDirectory(Path.Combine(TempDir(), "standard")).FullName;
        Write(standard, "App/App.csproj", StandardProject);
        AssertSame(standard, new ScriptedGraphEvaluator(), "App/App.csproj", cancellationToken);

        // CheckpointTrackedBaselineTests.imported_props_reference_tampering_is_reported: App imports References.props,
        // which references Lib.
        var imported = Directory.CreateDirectory(Path.Combine(TempDir(), "imported")).FullName;
        Write(imported, "Lib/Lib.csproj", StandardProject);
        Write(imported, "App/References.props",
            "<Project><ItemGroup><ProjectReference Include=\"../Lib/Lib.csproj\" /></ItemGroup></Project>");
        Write(imported, "App/App.csproj",
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net9.0</TargetFramework></PropertyGroup>"
            + "<Import Project=\"References.props\" /></Project>");
        var importedGraph = ScriptedGraphs.ImportedPropsReference(imported);
        AssertSame(imported, importedGraph, "App/App.csproj", cancellationToken);
        AssertSame(imported, importedGraph, "Lib/Lib.csproj", cancellationToken);

        // CheckpointWarmBuildTests' seal fixture, with and without its graph-refusal toggle.
        var seal = Directory.CreateDirectory(Path.Combine(TempDir(), "seal")).FullName;
        Write(seal, "App/App.csproj", "<Project><Import Project=\"Graph.props\" /></Project>");
        Write(seal, "App/Graph.props",
            "<Project><ItemGroup Condition=\"Exists('graph-refusal')\"><ProjectReference Include=\"Absent.csproj\" /></ItemGroup></Project>");
        var toggle = Path.Combine(seal, "App", "graph-refusal");
        var sealGraph = ScriptedGraphs.SealToggle(seal, toggle);
        AssertSame(seal, sealGraph, "App/App.csproj", cancellationToken);
        File.WriteAllText(toggle, "request a missing reference");
        AssertSame(seal, sealGraph, "App/App.csproj", cancellationToken);
    }

    // The fake's own cancellation contract (no process): a held child keeps the driver waiting until the caller
    // cancels, then the driver tree-kills it and its wait returns, as ProcessDriver does for a real child.
    [Test]
    [Timeout(30_000)]
    public async Task scripted_child_held_until_cancelled_is_tree_killed(CancellationToken cancellationToken)
    {
        var factory = new ScriptedBuildProcessFactory
        {
            Run = child =>
            {
                child.Out("running");
                child.HoldUntilKilled();
                return 0;
            },
        };
        var output = new List<string>();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var request = new DriverRequest("dotnet", ["run", "--treenode-filter", "/*/*/Held/*"], TempDir(), OnOutput: line =>
        {
            lock (output) output.Add(line);
            if (line == "running") cancel.Cancel();
        });

        await Should.ThrowAsync<OperationCanceledException>(() => factory.Driver().RunAsync(request, cancel.Token));

        var child = factory.Runs.ShouldHaveSingleItem();
        child.Killed.ShouldBeTrue();
        child.KilledEntireTree.ShouldBeTrue();
        child.ExitCode.ShouldBe(-1);
        output.ShouldBe(["running"]);
    }

    // A kill wins over the script: killed before its wait, the child never runs its script and exits -1; killed while its
    // script runs, it still exits -1.
    [Test]
    public async Task scripted_child_kill_wins_over_its_script()
    {
        var ran = 0;
        IProcessHandle? self = null;
        var factory = new ScriptedBuildProcessFactory
        {
            Other = child =>
            {
                ran++;
                self?.Kill(entireProcessTree: true);
                return 0;
            },
        };
        using (var early = factory.Create(new System.Diagnostics.ProcessStartInfo("dotnet") { WorkingDirectory = TempDir() }))
        {
            early.Start().ShouldBeTrue();
            early.Kill(entireProcessTree: true);
            await early.WaitForExitAsync(CancellationToken.None);
            ran.ShouldBe(0, "a child killed before its wait never runs its script");
            early.ExitCode.ShouldBe(-1);
        }

        using var during = factory.Create(new System.Diagnostics.ProcessStartInfo("dotnet") { WorkingDirectory = TempDir() });
        self = during;
        during.Start().ShouldBeTrue();
        await during.WaitForExitAsync(CancellationToken.None);
        ran.ShouldBe(1);
        during.ExitCode.ShouldBe(-1, "a kill during the script keeps -1, not the script's 0");
        during.HasExited.ShouldBeTrue();
    }

    private static void AssertSame(string root, ScriptedGraphEvaluator scripted, string project, CancellationToken cancellationToken)
    {
        var owned = Path.Combine(root, "App", "bin-probe").Replace('\\', '/') + "/";
        var request = new ProjectGraphEvaluationRequest(Path.GetFullPath(Path.Combine(root, project)), owned, owned + "artifacts", [], root, null);
        var real = BuildConfinement.MsBuildGraphEvaluator.Instance.Evaluate(request, cancellationToken);
        var fake = scripted.Evaluate(request, cancellationToken);
        real.Error.ShouldBeNull(project);
        fake.Error.ShouldBe(real.Error, project);
        Normalize(fake.References).ShouldBe(Normalize(real.References), project + " in " + root);
    }

    private static string[] Normalize(IEnumerable<string> paths) =>
        paths.Select(path => Path.GetFullPath(path).Replace('\\', '/'))
            .Select(path => OperatingSystem.IsWindows() ? path.ToLowerInvariant() : path)
            .Order(StringComparer.Ordinal).ToArray();

    private static string[] Files(string root) =>
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .Where(relative => !relative.StartsWith(".git/", StringComparison.Ordinal) && !relative.StartsWith(".antiphon/", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal).ToArray();

    private static string Token(string output, string prefix)
    {
        var index = output.IndexOf(prefix, StringComparison.Ordinal);
        if (index < 0) return "<no " + prefix + ">";
        var end = output.IndexOfAny([' ', '\r', '\n'], index);
        return end < 0 ? output[index..] : output[index..end];
    }

    private const string StandardProject = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net9.0</TargetFramework>
            <AppendTargetFrameworkToOutputPath>false</AppendTargetFrameworkToOutputPath>
          </PropertyGroup>
        </Project>
        """;

    // CheckpointTrackedBaselineTests.clean_untracked_output_build_exits_zero's fixture.
    private (string Root, CheckpointFixtureGitEnvironment Git) StandardRepo()
    {
        var scope = TempDir();
        var root = Path.Combine(scope, "repo");
        Directory.CreateDirectory(root);
        var git = CheckpointFixtureGitEnvironment.Create(Path.Combine(scope, "git-isolation"));
        git.Git(root, "init", "-b", "card1199");
        Write(root, ".gitignore", "bin-*/\nobj/\n.antiphon/\n.checkpoint-test-root.json\n");
        Write(root, "App/App.csproj", StandardProject.Replace("<PropertyGroup>",
            "<PropertyGroup><DefaultItemExcludes>$(DefaultItemExcludes);bin-*/**</DefaultItemExcludes>", StringComparison.Ordinal));
        Write(root, "App/Marker.cs", "namespace App; public static class Marker { public static int Value => 1; }\n");
        Write(root, "keep.txt", "TRACKED-ORIGINAL");
        // The repository's SDK pin: without it the real build takes the newest installed SDK, whose file set (a .NET 11
        // SDK also writes obj/App.csproj.Up2Date) is not the one ScriptedBuildProcessFactory models.
        Write(root, "global.json", RepositorySdkPin());
        git.Git(root, "add", "-A");
        git.Git(root, "-c", "user.email=card-1199@example.invalid", "-c", "user.name=card-1199",
            "-c", "commit.gpgsign=false", "commit", "-m", "fixture", "--no-verify");
        return (root, git);
    }

    private static string RepositorySdkPin()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "global.json");
            if (File.Exists(path) && File.Exists(Path.Combine(dir.FullName, "Antiphon.sln")))
            {
                var sdk = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!["sdk"]!.ToJsonString();
                return "{ \"sdk\": " + sdk + " }\n";
            }
        }
        throw new InvalidOperationException("repository global.json not found above " + AppContext.BaseDirectory);
    }

    private static async Task<(int Exit, string Output)> RunRowAsync(string root, CheckpointApp.Runtime runtime, CancellationToken cancellationToken)
    {
        using var phase = TestTiming.BeginPhase(TestPhaseKind.OurCode, "checkpoint-tool");
        var exit = await Antiphon.Checkpoints.Program.RunAsync(
        [
            "row", "--repo-root", root, "--slots", "off", "--strict-source",
            "--name", "fidelity", "--project", "App/App.csproj",
            "--output-path", OutputPath, "--filter", "/*/*/Unused/*",
            "--results-root", ".antiphon/tool-results", "--min-executed", "1",
        ], runtime);
        cancellationToken.ThrowIfCancellationRequested();
        return (exit, runtime.Output!.ToString()!);
    }

    private static void Write(string root, string relative, string content)
    {
        var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Encoding.UTF8.GetBytes(content.ReplaceLineEndings("\n")));
    }
}
