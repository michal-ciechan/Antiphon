using System.Runtime.InteropServices;
using System.Text.Json;
using Antiphon.Checkpoints;
using Antiphon.Tests.TestHelpers;
using Antiphon.TestSupport;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

[Category("Unit")]
[ParallelLimiter<CheckpointToolSpawnLimit>]
public sealed class CheckpointCleanSourceTests : CheckpointTestBase
{
    private const string Project = "App/App.csproj";
    private static readonly string[] BuildArgs = ["build", Project, "--property:OutputPath=bin-clean-source/"];

    [Test]
    [NativeLinuxOnly("creates npm-style hard links with link(2)")]
    public async Task C2122_clean_source_builds_without_caller_esbuild_hard_links()
    {
        var (repo, sha) = CreateRepository();
        var binary = Path.Combine(repo, "client/node_modules/esbuild/bin/esbuild");
        var alias = Path.Combine(repo, "client/node_modules/.bin/esbuild");
        Directory.CreateDirectory(Path.GetDirectoryName(binary)!);
        Directory.CreateDirectory(Path.GetDirectoryName(alias)!);
        File.WriteAllText(binary, "caller dependency");
        Link(binary, alias).ShouldBe(0);

        var cwd = new List<string>();
        var driver = new FakeDriver();
        driver.When(CheckpointFixtures.IsBuild, (request, _) =>
        {
            cwd.Add(request.WorkingDirectory);
            var ledger = BuildConfinement.CaptureLedger(request.WorkingDirectory, BuildArgs).Value!;
            var settlement = BuildConfinement.AdmitLedger(ledger).Settlement;
            return Task.FromResult(new DriverResult(settlement.Kind is null ? 0 : 2, "", settlement.Detail));
        });
        driver.When(CheckpointFixtures.IsRun, (request, _) =>
        {
            cwd.Add(request.WorkingDirectory);
            File.Copy(CheckpointFixtures.Trx("c585-green.trx"), CheckpointFixtures.TrxFile(request));
            return Task.FromResult(new DriverResult(0, "", ""));
        });
        var results = Path.Combine(repo, ".antiphon/receipts");
        var output = new StringWriter();
        var exit = await Antiphon.Checkpoints.Program.RunAsync(
        [
            "row", "--repo-root", repo, "--name", "CP-1", "--project", Project, "--output-path", "bin-clean-source/",
            "--filter", "/*/*/C585SampleTests/*", "--results-root", results, "--expected-source-sha", sha,
            "--no-slot", "--clean-source", "--row-timeout", "45s",
        ], new CheckpointApp.Runtime { Driver = driver, Output = output });

        exit.ShouldBe(0, output.ToString());
        cwd.Count.ShouldBe(2);
        cwd[0].ShouldNotBe(repo);
        cwd[1].ShouldBe(cwd[0]);
        Directory.Exists(cwd[0]).ShouldBeFalse("the tool owns removal of the detached checkout");
        File.ReadAllText(alias).ShouldBe("caller dependency");
        var receipt = Directory.GetFiles(results, "report.json", SearchOption.AllDirectories).Single();
        var report = JsonSerializer.Deserialize<ReportModel>(File.ReadAllText(receipt), CheckpointApp.Json)!;
        report.Worktree.ShouldBe(cwd[0]);
        ReportValidator.Validate(report, sha).ShouldBeNull(output.ToString());
    }

    [Test]
    [NativeLinuxOnly("creates an external hard link with link(2)")]
    public void C2122_external_output_alias_refuses_with_path_and_remedy()
    {
        var (repo, _) = CreateRepository();
        var outside = Path.Combine(TempDir(), "cache");
        File.WriteAllText(outside, "external bytes");
        const string relative = "App/bin-earlier/payload";
        var output = Path.Combine(repo, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        Link(outside, output).ShouldBe(0);

        var ledger = BuildConfinement.CaptureLedger(repo, BuildArgs).Value!;
        var settlement = BuildConfinement.AdmitLedger(ledger).Settlement;
        settlement.Kind.ShouldBe("unreadable", settlement.Detail);
        settlement.Paths.ShouldBe([relative]);
        settlement.Detail.ShouldContain("SOURCE SKIPPED " + relative + " reason=hard-linked-source");
        settlement.Detail.ShouldContain("rerun the row with --clean-source");
        File.ReadAllText(outside).ShouldBe("external bytes");
    }

    [Test]
    [Timeout(20_000)]
    [NativeLinuxOnly("creates a FIFO with mkfifo(3)")]
    public void C2122_generated_cache_fifo_is_recorded_without_waiting_for_a_writer()
    {
        var (repo, _) = CreateRepository();
        const string relative = "client/node_modules/.cache/pending";
        var cache = Path.Combine(repo, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
        MakeFifo(cache, 0x180).ShouldBe(0);

        var ledger = BuildConfinement.CaptureLedger(repo, BuildArgs).Value!;
        var settlement = BuildConfinement.AdmitLedger(ledger).Settlement;
        settlement.Kind.ShouldBe("unreadable", settlement.Detail);
        settlement.Paths.ShouldBe([relative]);
        settlement.Detail.ShouldContain("SOURCE SKIPPED " + relative + " reason=source-read-skipped");
        settlement.Detail.ShouldContain("selected file is not regular");

        var later = Path.Combine(repo, "client/node_modules/.cache/z-after-stall");
        File.WriteAllText(later, "another generated cache entry");
        var readAfterStall = false;
        var stalled = BuildConfinement.CaptureLedger(repo, BuildArgs, stamp: path =>
        {
            if (path == cache) return "unreadable|read-stalled: 0 of 65 bytes; no progress within 3s";
            if (path == later) readAfterStall = true;
            return BuildConfinement.Stamp(path);
        }).Value!;
        readAfterStall.ShouldBeFalse("the scanner must not spend another read deadline on a generated cache entry");
        var stalledAdmission = BuildConfinement.AdmitLedger(stalled).Settlement;
        stalledAdmission.Kind.ShouldBe("unreadable");
        stalledAdmission.Paths.ShouldBe([relative]);
        stalledAdmission.Detail.ShouldContain("SOURCE SKIPPED " + relative + " reason=source-read-skipped");
    }

    private (string Root, string Sha) CreateRepository()
    {
        var root = TempDir();
        Directory.CreateDirectory(Path.Combine(root, "App"));
        File.WriteAllText(Path.Combine(root, Project), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        File.WriteAllText(Path.Combine(root, ".gitignore"), ".antiphon/\nclient/node_modules/\nbin-*/\n");
        CheckpointFixtureProcess.Git(root, "init");
        CheckpointFixtureProcess.Git(root, "add", ".");
        CheckpointFixtureProcess.Git(root, "-c", "user.name=checkpoint", "-c", "user.email=checkpoint@example.invalid",
            "-c", "commit.gpgsign=false", "commit", "--no-verify", "-m", "fixture");
        return (root, CheckpointFixtureProcess.Git(root, "rev-parse", "HEAD").Trim());
    }

    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int Link(string existing, string alias);

    [DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)]
    private static extern int MakeFifo(string path, uint mode);
}
