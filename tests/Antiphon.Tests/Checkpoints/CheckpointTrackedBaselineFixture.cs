using System.Diagnostics;
using System.Text;
using Antiphon.Checkpoints;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

// Shared fixture of the tracked-baseline row tests (group-110 round 16): CheckpointTrackedBaselineTests holds the
// scripted-build tool-logic cases, CheckpointTrackedBaselineBuildContractTests (the checkpoint contracts suite) the
// two real-build MSBuild contracts. A repository with an isolated git environment, the row verb and the validate verb.
public abstract class CheckpointTrackedBaselineFixture : CheckpointTestBase
{
    private protected const string OutputPath = "bin-probe/";
    private protected const string OriginalText = "TRACKED-ORIGINAL";
    private protected CheckpointFixtureGitEnvironment _git = null!;

    // The five historical MSBuild routes retain detection/receipt/path assertions.
    // Automatic worktree/index restoration assertions are deliberately retired.
    // A null factory is a real build (the kept transitive contract).
    private protected async Task AssertDetectedAsync(string root, string name, Victim victim, CancellationToken cancellationToken,
        ScriptedBuildProcessFactory? factory = null, IProjectGraphEvaluator? evaluator = null)
    {
        Commit(root);
        var head = GitOut(root, "rev-parse", "HEAD").Trim();
        var tool = await RunToolAsync(root, name + "-tool", cancellationToken, factory, evaluator);
        if (factory is not null)
            factory.Builds.Count.ShouldBe(1, tool.Output);
        AssertDetected(tool, victim, head);
        var report = Directory.GetFiles(Path.Combine(root, ".antiphon", "tool-results"), "report.json", SearchOption.AllDirectories).Single();
        (await ValidateReceiptAsync(report, head)).Exit.ShouldBe(2);
    }

    private protected static void AssertDetected(RunResult result, Victim victim, string head)
    {
        result.Exit.ShouldBe(2, result.Output);
        result.Output.ShouldContain("refused: tampered", Case.Sensitive);
        result.Output.ShouldContain("TAMPERED " + victim.Relative, Case.Sensitive);
        result.Output.ShouldContain("manual command:", Case.Sensitive);
        result.Output.ShouldContain(head, Case.Sensitive);
        result.Output.ShouldNotContain("buildSource=verified", Case.Sensitive);
        var bytes = File.ReadAllBytes(victim.FullPath);
        bytes.ShouldNotBe(victim.Bytes, "the tool must leave the build-result bytes in place");
        if (victim.Relative.EndsWith(".dll")) { bytes[0].ShouldBe((byte)'M'); bytes[1].ShouldBe((byte)'Z'); }
        else System.Text.Encoding.UTF8.GetString(bytes).ShouldContain(victim.Relative.EndsWith(".txt") ? "generated version 1" : "AssemblyVersion");
    }

    // The validate verb, validate-checkpoint-receipt.ps1's body since unit 20, in process.
    private protected static async Task<RunResult> ValidateReceiptAsync(string receipt, string head)
    {
        var output = new StringWriter();
        var exit = await Antiphon.Checkpoints.Program.RunAsync(["validate", "--evidence", receipt, "--expected-source-sha", head],
            new Antiphon.Checkpoints.CheckpointApp.Runtime { Output = output });
        return new RunResult(exit, output.ToString());
    }
    private protected Victim Plant(string root, string relative)
    {
        var bytes = Encoding.ASCII.GetBytes(OriginalText);
        var path = WriteBytes(root, relative, bytes);
        return new Victim(relative.Replace('\\', '/'), path, bytes);
    }

    private protected string BeginRepo()
    {
        var scope = TempDir();
        var root = Path.Combine(scope, "repo");
        Directory.CreateDirectory(root);
        _git = CheckpointFixtureGitEnvironment.Create(Path.Combine(scope, "git-isolation"));
        Git(root, "init", "-b", "card1199");
        Write(root, ".gitignore", "bin-*/\nobj/\n.antiphon/\n.checkpoint-test-root.json\n");
        return root;
    }

    private protected void Commit(string root)
    {
        Git(root, "add", "-A");
        Git(root, "-c", "user.email=card-1199@example.invalid", "-c", "user.name=card-1199",
            "-c", "commit.gpgsign=false", "commit", "-m", "fixture", "--no-verify");
    }

    private protected async Task<RunResult> RunToolAsync(string root, string name, CancellationToken cancellationToken,
        ScriptedBuildProcessFactory? factory = null, IProjectGraphEvaluator? evaluator = null) =>
        await RunToolAsync(root, name, "/*/*/Unused/*", "1", cancellationToken, factory: factory, evaluator: evaluator);

    // A null factory runs real builds on the session's warm compiler.
    private protected async Task<RunResult> RunToolAsync(string root, string name, string filter, string minExecuted, CancellationToken cancellationToken,
        string? stamp = null, ScriptedBuildProcessFactory? factory = null, IProjectGraphEvaluator? evaluator = null)
    {
        using var phase = TestTiming.BeginPhase(TestPhaseKind.OurCode, "checkpoint-tool");
        var output = new StringWriter();
        var runtime = factory is null ? CheckpointWarmCompiler.ToolRuntime(_git, output) : factory.ToolRuntime(_git, output, evaluator);
        var exit = await Antiphon.Checkpoints.Program.RunAsync(
        [
            "row", "--repo-root", root, "--slots", "off", "--strict-source",
            "--name", name, "--project", "App/App.csproj",
            "--output-path", OutputPath, "--filter", filter,
            "--results-root", ".antiphon/tool-results", "--min-executed", minExecuted,
        ], stamp is null ? runtime : new Antiphon.Checkpoints.CheckpointApp.Runtime { Output = output, Driver = runtime.Driver, RowStamp = () => stamp });
        cancellationToken.ThrowIfCancellationRequested();
        return new RunResult(exit, output.ToString());
    }

    private protected static string WriteBytes(string root, string relative, byte[] bytes)
    {
        var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private protected static void Write(string root, string relative, string content)
    {
        if (relative.EndsWith(".csproj", StringComparison.Ordinal)) content = content.Replace("<PropertyGroup>", "<PropertyGroup><DefaultItemExcludes>$(DefaultItemExcludes);bin-*/**</DefaultItemExcludes>", StringComparison.Ordinal);
        WriteBytes(root, relative, Encoding.UTF8.GetBytes(content));
    }

    private protected string GitOut(string root, params string[] args) => _git.Git(root, args);

    private protected void Git(string root, params string[] args)
    {
        _ = GitOut(root, args);
    }

    private protected sealed record Victim(string Relative, string FullPath, byte[] Bytes);

    private protected sealed record RunResult(int Exit, string Output);
}
