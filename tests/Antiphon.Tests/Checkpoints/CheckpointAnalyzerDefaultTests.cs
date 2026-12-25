using System.Text.Json;
using Antiphon.Checkpoints;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

/// <summary>
/// Inner-loop checkpoint rows build without Roslyn analyzers (docs/investigations/2026-11-30-dev-loop-speed.md: 41 s of a
/// 231 s Antiphon.Tests rebuild). A row keeps them with --analyzers, with an explicit RunAnalyzers property, or when it is a
/// Merge/rc-cut final-tree row (CP-merge-subset-*). The receipt records which build it was, so an analyzer-free receipt
/// cannot pass for a full build. In process: a FakeDriver stands in for dotnet, --no-slot asks no broker.
/// </summary>
[Category("Unit")]
public sealed class CheckpointAnalyzerDefaultTests : CheckpointTestBase
{
    private const string Off = "--property:RunAnalyzers=false";

    private sealed record Result(int Exit, string Text, string[] Builds, string[] Runs, ReportModel Report);

    private async Task<Result> Row(string name, params string[] flags)
    {
        var repo = TempDir();
        Directory.CreateDirectory(Path.Combine(repo, "tests", "Antiphon.Tests"));
        var driver = new FakeDriver();
        driver.When(CheckpointFixtures.IsRun, (request, _) =>
        {
            Directory.CreateDirectory(CheckpointFixtures.ResultsDirectory(request));
            File.Copy(CheckpointFixtures.Trx("c585-green.trx"), CheckpointFixtures.TrxFile(request));
            return Task.FromResult(new DriverResult(0, "", ""));
        });
        var output = new StringWriter();
        var arguments = new List<string>
        {
            "row", "--repo-root", repo, "--name", name, "--project", "tests/Antiphon.Tests",
            "--output-path", "bin-analyzers-" + Guid.NewGuid().ToString("N")[..8] + "/",
            "--filter", "/*/*/C585SampleTests/*", "--results-root", "results", "--no-slot",
        };
        arguments.AddRange(flags);
        var exit = await Antiphon.Checkpoints.Program.RunAsync(arguments.ToArray(), new CheckpointApp.Runtime
        {
            Output = output,
            Driver = driver,
            Platform = new FakePlatform { IsWindows = true },
            SourceCapture = _ => CheckpointFixtures.CleanSource(),
            EnvironmentLookup = _ => null,
        });
        var report = Directory.GetFiles(Path.Combine(repo, "results"), "report.json", SearchOption.AllDirectories).Single();
        return new Result(exit, output.ToString(),
            driver.Calls.Where(CheckpointFixtures.IsBuild).Select(call => string.Join(" ", call.Arguments)).ToArray(),
            driver.Calls.Where(CheckpointFixtures.IsRun).Select(call => string.Join(" ", call.Arguments)).ToArray(),
            JsonSerializer.Deserialize<ReportModel>(File.ReadAllText(report), ReportWriter.Json)!);
    }

    [Test]
    public async Task default_row_builds_without_analyzers_and_its_receipt_says_off()
    {
        var row = await Row("CP-1");
        row.Exit.ShouldBe(0, row.Text);
        row.Builds.Single().Split(' ').ShouldContain(Off, row.Builds.Single());
        row.Runs.Single().Split(' ').ShouldContain(Off, "the no-build run must carry the properties the build had");
        row.Report.Analyzers.ShouldBe("off", "an analyzer-free receipt must say so");
        row.Text.ShouldContain("ANALYZERS off");
    }

    [Test]
    public async Task analyzers_flag_keeps_analyzers_and_its_receipt_says_on()
    {
        var row = await Row("CP-1", "--analyzers");
        row.Exit.ShouldBe(0, row.Text);
        row.Builds.Single().ShouldNotContain("RunAnalyzers");
        row.Report.Analyzers.ShouldBe("on");
        row.Text.ShouldContain("ANALYZERS on");
    }

    [Test]
    public async Task merge_final_tree_row_keeps_analyzers()
    {
        var row = await Row("CP-merge-subset-tests");
        row.Exit.ShouldBe(0, row.Text);
        row.Builds.Single().ShouldNotContain("RunAnalyzers");
        row.Report.Analyzers.ShouldBe("on");
    }

    [Test]
    public async Task an_explicit_run_analyzers_property_is_never_overwritten()
    {
        var row = await Row("CP-1", "--msbuild-property", "RunAnalyzers=true");
        row.Exit.ShouldBe(0, row.Text);
        row.Builds.Single().Split(' ').ShouldContain("--property:RunAnalyzers=true");
        row.Builds.Single().ShouldNotContain(Off);
        row.Report.Analyzers.ShouldBe("on");
    }

    [Test]
    public void manifest_runs_default_off_unless_flagged_or_a_merge_row_is_selected()
    {
        CheckpointManifest Manifest() => ManifestLoader.LoadYaml(CheckpointFixtures.SampleYaml(), TempDir());

        var plain = Manifest();
        AnalyzerPolicy.Apply(plain, analyzersFlag: false, selectedRows: []).ShouldBeFalse();
        plain.Build.Properties[AnalyzerPolicy.Property].ShouldBe("false");
        AnalyzerPolicy.State(plain.Build.Properties).ShouldBe("off");

        var flagged = Manifest();
        AnalyzerPolicy.Apply(flagged, analyzersFlag: true, selectedRows: []).ShouldBeTrue();
        flagged.Build.Properties.ContainsKey(AnalyzerPolicy.Property).ShouldBeFalse();
        AnalyzerPolicy.State(flagged.Build.Properties).ShouldBe("on");

        var merge = Manifest();
        merge.Checkpoints.Add(new CheckpointSpec { Id = "CP-merge-subset-tests", Build = "bin-ex", Filter = "/*/*/X/*" });
        AnalyzerPolicy.Apply(merge, analyzersFlag: false, selectedRows: []).ShouldBeTrue("an unselected run runs every row");
        var mergeNotSelected = Manifest();
        mergeNotSelected.Checkpoints.Add(new CheckpointSpec { Id = "CP-merge-subset-tests", Build = "bin-ex", Filter = "/*/*/X/*" });
        AnalyzerPolicy.Apply(mergeNotSelected, analyzersFlag: false, selectedRows: ["CP-1"]).ShouldBeFalse();
    }
}
