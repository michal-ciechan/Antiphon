using System.Runtime.InteropServices;
using System.Text.Json;
using Antiphon.Checkpoints;
using Antiphon.Tests.Infrastructure;
using Antiphon.Tests.TestHelpers;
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
    public async Task C2122_clean_source_builds_without_caller_esbuild_hard_links()
    {
        var (repo, sha) = CreateRepository();
        var binary = Path.Combine(repo, "client/node_modules/esbuild/bin/esbuild");
        var alias = Path.Combine(repo, "client/node_modules/.bin/esbuild");
        Directory.CreateDirectory(Path.GetDirectoryName(binary)!);
        Directory.CreateDirectory(Path.GetDirectoryName(alias)!);
        File.WriteAllText(binary, "caller dependency");
        CreateHardLink(binary, alias);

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
    public void C2122_external_output_alias_refuses_with_path_and_remedy()
    {
        var (repo, _) = CreateRepository();
        var outside = Path.Combine(TempDir(), "cache");
        File.WriteAllText(outside, "external bytes");
        const string relative = "App/bin-earlier/payload";
        var output = Path.Combine(repo, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        CreateHardLink(outside, output);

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
    public void C2122_generated_cache_read_deadline_is_recorded_and_stops_scan(CancellationToken cancellationToken)
    {
        var (repo, _) = CreateRepository();
        const string relative = "client/node_modules/.cache/pending";
        var cache = Path.GetFullPath(Path.Combine(repo, relative));
        Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
        File.WriteAllText(cache, "pending cache bytes");
        var later = Path.Combine(Path.GetDirectoryName(cache)!, "z-after-stall");
        File.WriteAllText(later, "another generated cache entry");

        var readFixture = new HostCleanupCheckpointFixture();
        var bytes = "pending cache bytes"u8.ToArray();
        readFixture.Io.Put(readFixture.Payload, bytes);
        readFixture.Io.StreamFactory = () => new DelayedCacheRead(bytes, readFixture.Clock);
        var readAfterStall = false;
        var stalled = BuildConfinement.CaptureLedger(repo, BuildArgs, stamp: path =>
        {
            if (path == cache)
                return BuildConfinement.Stamp(path, _ => ReceiptFile.Digest(readFixture.Context, readFixture.Payload, cancellationToken));
            if (path == later) readAfterStall = true;
            return BuildConfinement.Stamp(path);
        });
        readAfterStall.ShouldBeFalse("the scanner must not spend another read deadline on a generated cache entry");
        stalled.Refusal.ShouldBe("unreadable");
        stalled.Value.ShouldBeNull("a partial capture must never be admitted");
        stalled.Detail.ShouldContain("SOURCE SKIPPED " + relative + " reason=source-read-skipped");
        stalled.Detail.ShouldContain("read-stalled: 0 of 19 bytes; no progress within 3s");
    }

    private sealed class DelayedCacheRead(byte[] bytes, ControlledTimeProvider clock) : MemoryStream(bytes, writable: false)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            clock.Advance(TimeSpan.FromSeconds(4));
            return base.ReadAsync(buffer, cancellationToken);
        }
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
    private static extern int LinkUnix(string existing, string alias);

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LinkWindows(string alias, string existing, IntPtr reserved);

    private static void CreateHardLink(string existing, string alias)
    {
        if (OperatingSystem.IsWindows())
            LinkWindows(alias, existing, IntPtr.Zero).ShouldBeTrue(Marshal.GetLastPInvokeError().ToString());
        else if (OperatingSystem.IsLinux())
            LinkUnix(existing, alias).ShouldBe(0, Marshal.GetLastPInvokeError().ToString());
        else
            Skip.Test("hard-link custody qualification requires Linux or Windows");
    }
}
