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

    [Test]
    public async Task C2122_real_row_refuses_hard_link_in_active_output()
    {
        if (!OperatingSystem.IsLinux()) Skip.Test("the MSBuild hard-link fixture uses ln");
        var (repo, _) = CreateRepository();
        var outside = Path.Combine(TempDir(), "caller-bytes");
        File.WriteAllText(outside, "external bytes");
        WriteSdkProject(repo, """
            <Target Name="LinkOutsideFile" AfterTargets="Build">
              <Exec Command="ln -- &quot;$(FixtureOutside)&quot; &quot;$(OutputPath)linked-payload&quot;" />
            </Target>
            """);
        var sha = Commit(repo);

        var result = await RealRow(repo, sha, null, "--clean-source",
            "--msbuild-property", "FixtureOutside=" + outside);

        result.Exit.ShouldBe(2, result.Output);
        result.Output.ShouldContain("output_custody_unverified");
        result.Output.ShouldContain("linked-payload");
        ReportValidator.Validate(result.Report, sha).ShouldNotBeNull();
        var alias = Path.Combine(result.Report.Worktree!, "App/bin-clean-source/linked-payload");
        File.ReadAllText(alias).ShouldBe("external bytes");
        File.ReadAllText(outside).ShouldBe("external bytes");
        CheckpointFixtureProcess.Git(repo, "worktree", "remove", "--force", result.Report.Worktree!);
        Directory.Delete(Path.GetDirectoryName(result.Report.Worktree!)!);
    }

    [Test]
    public async Task C2122_real_row_refuses_external_project_symlink_before_sdk_evaluation()
    {
        if (OperatingSystem.IsWindows()) Skip.Test("native symlink creation requires the fixture account's link privilege");
        var (repo, _) = CreateRepository();
        var outside = Path.Combine(TempDir(), "External.csproj");
        File.Move(Path.Combine(repo, Project), outside);
        File.CreateSymbolicLink(Path.Combine(repo, Project), outside);
        var sha = Commit(repo);
        var sdk = new NoSdkLaunch();

        (int Exit, string Output, ReportModel Report) result;
        try { result = await RealRow(repo, sha, new ProcessDriver(sdk), "--clean-source"); }
        finally { File.Delete(Path.Combine(repo, Project)); }

        result.Exit.ShouldBe(2, result.Output);
        result.Output.ShouldContain("clean_source_project_outside");
        result.Output.ShouldContain(Project);
        sdk.Count.ShouldBe(0);
        ReportValidator.Validate(result.Report, sha).ShouldNotBeNull();
    }

    [Test]
    public async Task C2122_real_row_refuses_external_import_before_sdk_evaluation()
    {
        var (repo, _) = CreateRepository();
        var outside = Path.Combine(TempDir(), "External.targets");
        File.WriteAllText(outside, "<Project />");
        WriteSdkProject(repo, $"""<Import Project="{System.Security.SecurityElement.Escape(outside)}" />""");
        var sha = Commit(repo);
        var sdk = new NoSdkLaunch();

        var result = await RealRow(repo, sha, new ProcessDriver(sdk), "--clean-source");

        result.Exit.ShouldBe(2, result.Output);
        result.Output.ShouldContain("clean_source_project_outside");
        result.Output.ShouldContain(outside);
        sdk.Count.ShouldBe(0);
        ReportValidator.Validate(result.Report, sha).ShouldNotBeNull();
    }

    [Test]
    public async Task C2122_real_row_deadline_refuses_before_tracked_stamps_or_sdk_launch()
    {
        var (repo, sha) = CreateRepository();
        var cache = Path.Combine(repo, "client/node_modules/pending");
        Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
        File.WriteAllText(cache, "pending cache bytes");
        var bytes = "pending cache bytes"u8.ToArray();
        var read = new HostCleanupCheckpointFixture();
        read.Io.Put(read.Payload, bytes);
        read.Io.StreamFactory = () => new DelayedCacheRead(bytes, read.Clock);
        var sdk = new NoSdkLaunch();
        var stamped = new List<string>();
        var driver = new ProcessDriver(sdk)
        {
            StandaloneStamp = path =>
            {
                stamped.Add(path);
                return path == cache
                    ? BuildConfinement.Stamp(path, _ => ReceiptFile.Digest(read.Context, read.Payload))
                    : BuildConfinement.Stamp(path);
            },
        };

        var result = await RealRow(repo, sha, driver);

        result.Exit.ShouldBe(2, result.Output);
        result.Output.ShouldContain("read-stalled:");
        sdk.Count.ShouldBe(0);
        ReportValidator.Validate(result.Report, sha).ShouldNotBeNull();
        stamped.ShouldContain(cache);
        stamped.Skip(stamped.IndexOf(cache) + 1).ShouldBeEmpty();
    }

    private sealed class NoSdkLaunch : IProcessHandleFactory
    {
        public int Count { get; private set; }
        public IProcessHandle Create(System.Diagnostics.ProcessStartInfo startInfo)
        {
            Count++;
            throw new InvalidOperationException("unexpected SDK invocation: " + startInfo.FileName);
        }
    }

    private static void WriteSdkProject(string repo, string body)
    {
        File.WriteAllText(Path.Combine(repo, Project), $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net9.0</TargetFramework>
                <OutputType>Exe</OutputType>
              </PropertyGroup>
              <ItemGroup><PackageReference Include="TUnit" Version="1.44.0" /></ItemGroup>
              {body}
            </Project>
            """);
        File.WriteAllText(Path.Combine(repo, "App/Fixture.cs"), """
            public class CustodyWitness
            {
                [TUnit.Core.Test]
                public void Passes() { }
            }
            """);
    }

    private static async Task<(int Exit, string Output, ReportModel Report)> RealRow(
        string repo, string sha, IDriver? driver, params string[] flags)
    {
        using var output = new StringWriter();
        var results = Path.Combine(repo, ".antiphon/real-row");
        var exit = await Antiphon.Checkpoints.Program.RunAsync(
        [
            "row", "--repo-root", repo, "--name", "CP-real", "--project", Project, "--output-path", "bin-clean-source/",
            "--filter", "/*/*/CustodyWitness/Passes", "--results-root", results, "--expected-source-sha", sha,
            "--slots", "off", "--row-timeout", "45s", ..flags,
        ], new CheckpointApp.Runtime { Driver = driver, Output = output });
        var report = Directory.GetFiles(results, "report.json", SearchOption.AllDirectories).Single();
        return (exit, output.ToString(), JsonSerializer.Deserialize<ReportModel>(File.ReadAllText(report), CheckpointApp.Json)!);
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
        return (root, Commit(root));
    }

    private static string Commit(string root)
    {
        CheckpointFixtureProcess.Git(root, "add", ".");
        CheckpointFixtureProcess.Git(root, "-c", "user.name=checkpoint", "-c", "user.email=checkpoint@example.invalid",
            "-c", "commit.gpgsign=false", "commit", "--no-verify", "-m", "fixture");
        return CheckpointFixtureProcess.Git(root, "rev-parse", "HEAD").Trim();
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
