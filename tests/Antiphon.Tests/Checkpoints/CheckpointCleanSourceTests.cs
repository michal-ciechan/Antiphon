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

    // One real head-mode build carries both the source-inventory bypass (ignored, untracked and hard-linked
    // inputs stay unread) and the default no-clean outcome (the row output and the warm folders stay).
    [Test]
    public async Task C2274_head_row_does_not_read_ignored_or_untracked_source_files_and_keeps_outputs_by_default()
    {
        var (repo, _) = CreateRepository();
        WriteSdkProject(repo, "");
        File.AppendAllText(Path.Combine(repo, ".gitignore"), "bin/\nobj/\n");
        var sha = Commit(repo);
        foreach (var folder in WarmFolders)
            File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(repo, "App", folder)).FullName, "kept.txt"), "warm");
        var cache = Directory.CreateDirectory(Path.Combine(repo, "bin")).FullName;
        for (var i = 0; i < 2048; i++)
            File.WriteAllText(Path.Combine(cache, $"cache-{i}.txt"), "warm build output");
        File.WriteAllText(Path.Combine(repo, "local.txt"), "untracked input");
        var outside = Path.Combine(TempDir(), "cache");
        File.WriteAllText(outside, "external bytes");
        var alias = Path.Combine(Directory.CreateDirectory(Path.Combine(repo, "App", "bin-earlier")).FullName, "payload");
        CreateHardLink(outside, alias);
        var originalOutside = NativeHardLink.Observe(outside);
        var originalAlias = NativeHardLink.Observe(alias);
        originalAlias.ShouldBe(originalOutside);
        originalOutside.Links.ShouldBe(2u);
        var stamped = new List<string>();
        var driver = new ProcessDriver
        {
            StandaloneStamp = path =>
            {
                stamped.Add(path);
                return BuildConfinement.Stamp(path);
            },
            TestStartOverride = CheckpointWarmCompiler.ApplyAsync,
        };

        var result = await RealRow(repo, sha, driver);

        stamped.ShouldBeEmpty("head mode must bypass the source inventory");
        result.Exit.ShouldBe(0, result.Output);
        result.Report.Worktree.ShouldBe(repo);
        result.Report.Source.SourceMode.ShouldBe("head");
        result.Report.Source.Start.DirtyFiles.ShouldBe(0);
        ReportValidator.Validate(result.Report, sha).ShouldBeNull(result.Output);
        Directory.GetFiles(cache).Length.ShouldBe(2048);
        File.ReadAllText(alias).ShouldBe("external bytes");
        File.ReadAllText(outside).ShouldBe("external bytes");
        NativeHardLink.Observe(alias).ShouldBe(originalAlias, "the earlier output alias must retain its identity and link count");
        NativeHardLink.Observe(outside).ShouldBe(originalOutside, "the external file must retain its identity and link count");
        AssertCleanedOnlyWhenRequested(repo, result.Report, cleanOutputs: false);
        var (exit, output) = await ValidateRow(repo, sha);
        exit.ShouldBe(0, output);
        output.ShouldContain("sourceMode=head");
    }

    // One head-mode row carries the deprecated no-op alias with an ordinary MSBuild construct and the requested
    // output clean (the row output goes, the warm folders stay). The build is scripted (group-110): the tool never
    // reads the construct, which only the build would run; the real head-mode SDK row is the test above.
    [Test]
    public async Task C2274_deprecated_alias_runs_project_with_ordinary_msbuild_construct_and_cleans_when_requested()
    {
        var (repo, _) = CreateRepository();
        // Inert under the scripted build (no MSBuild runs); kept so the fixture still names the construct the test is named for.
        WriteSdkProject(repo, """
            <Target Name="FixtureHook" BeforeTargets="BeforeBuild">
              <CallTarget Targets="FixtureInner" />
            </Target>
            <Target Name="FixtureInner" />
            """);
        File.AppendAllText(Path.Combine(repo, ".gitignore"), "bin/\nobj/\n");
        var sha = Commit(repo);
        foreach (var folder in WarmFolders)
            File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(repo, "App", folder)).FullName, "kept.txt"), "warm");

        var result = await RealRow(repo, sha, PassingBuild(), "--clean-source", "--clean-outputs");

        result.Exit.ShouldBe(0, result.Output);
        result.Output.ShouldContain("--clean-source is deprecated");
        result.Report.Worktree.ShouldBe(repo);
        result.Report.Rows.Single().Executed.ShouldBe(1);
        ReportValidator.Validate(result.Report, sha).ShouldBeNull(result.Output);
        AssertCleanedOnlyWhenRequested(repo, result.Report, cleanOutputs: true);
        var (exit, output) = await ValidateRow(repo, sha);
        exit.ShouldBe(0, output);
        output.ShouldContain("sourceMode=head");
    }

    [Test]
    public async Task C2274_head_validator_refuses_a_green_row_with_tracked_edits()
    {
        var (repo, _) = CreateRepository();
        WriteSdkProject(repo, "");
        var sha = Commit(repo);
        File.AppendAllText(Path.Combine(repo, "App/Fixture.cs"), "\n// local tracked edit\n");

        // Scripted green build and run (group-110): the subject is the source evidence and the validator.
        var result = await RealRow(repo, null, PassingBuild());

        result.Exit.ShouldBe(0, result.Output);
        result.Report.Source.Start.Commit.ShouldBe(sha);
        result.Report.Source.State.ShouldBe("dirty");
        result.Report.Source.Start.DirtyFiles.ShouldBe(1);
        result.Report.Rows.Single().Source.Start.DirtyFiles.ShouldBe(1);
        var (exit, output) = await ValidateRow(repo, sha);
        exit.ShouldBe(ExitCodes.Invalid, output);
        output.ShouldContain("reason=report_failed sourceMode=head");
    }

    [Test]
    [Arguments("--assume-unchanged")]
    [Arguments("--skip-worktree")]
    public async Task C2274_head_row_refuses_hidden_index_flags(string flag)
    {
        var (repo, sha) = CreateRepository();
        CheckpointFixtureProcess.Git(repo, "update-index", flag, Project);
        File.AppendAllText(Path.Combine(repo, Project), "\n<!-- hidden edit -->\n");
        var driver = FailingBuild();

        var result = await RealRow(repo, sha, driver);

        result.Exit.ShouldBe(ExitCodes.Invalid, result.Output);
        result.Report.Source.Start.ErrorCode.ShouldBe("indexed_path_hidden");
        result.Report.Source.SourceMode.ShouldBe("head");
        driver.Calls.ShouldBeEmpty();
    }

    [Test]
    public async Task C2274_nested_head_row_refuses_a_hidden_sibling_edit()
    {
        var (repo, _) = CreateRepository();
        var nested = Directory.CreateDirectory(Path.Combine(repo, "nested")).FullName;
        var nestedProject = Path.Combine(nested, Project);
        Directory.CreateDirectory(Path.GetDirectoryName(nestedProject)!);
        File.Copy(Path.Combine(repo, Project), nestedProject);
        var sha = Commit(repo);
        CheckpointFixtureProcess.Git(repo, "update-index", "--skip-worktree", Project);
        File.AppendAllText(Path.Combine(repo, Project), "\n<!-- hidden sibling edit -->\n");
        var driver = FailingBuild();

        var result = await RealRow(nested, sha, driver);

        result.Report.Source.Start.ErrorCode.ShouldBe("indexed_path_hidden", result.Output);
        var expectedRoot = Path.GetFullPath(CheckpointFixtureProcess.Git(repo, "rev-parse", "--show-toplevel").Trim());
        result.Report.Source.Start.WorktreeRoot.ShouldBe(expectedRoot);
        result.Exit.ShouldBe(ExitCodes.Invalid, result.Output);
        driver.Calls.ShouldBeEmpty();
    }

    private static readonly string[] WarmFolders = ["bin", "obj", "bin-foreign"];

    // The --clean-outputs contract: only the row's own output folder goes, and only when requested.
    private static void AssertCleanedOnlyWhenRequested(string repo, ReportModel report, bool cleanOutputs)
    {
        report.CleanedOutputs.ShouldBe(cleanOutputs);
        Directory.Exists(Path.Combine(repo, "App/bin-clean-source")).ShouldBe(!cleanOutputs);
        foreach (var folder in WarmFolders)
            File.ReadAllText(Path.Combine(repo, "App", folder, "kept.txt")).ShouldBe("warm");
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
        settlement.Detail.ShouldContain("remedy: use the assigned worktree and default HEAD and tracked-file checks for task checkpoints.");
        settlement.Detail.ShouldContain("Resolve the listed paths if Merge or rc needs strict source proof.");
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
            // git reports the toplevel with '/' on Windows; compare the full path.
            var full = Path.GetFullPath(path);
            if (full == cache)
                return BuildConfinement.Stamp(path, _ => ReceiptFile.Digest(readFixture.Context, readFixture.Payload, cancellationToken));
            if (full == Path.GetFullPath(later)) readAfterStall = true;
            return BuildConfinement.Stamp(path);
        });
        readAfterStall.ShouldBeFalse("the scanner must not spend another read deadline on a generated cache entry");
        stalled.Refusal.ShouldBe("unreadable");
        stalled.Value.ShouldBeNull("a partial capture must never be admitted");
        stalled.Detail.ShouldContain("SOURCE SKIPPED " + relative + " reason=source-read-skipped");
        stalled.Detail.ShouldContain("read-stalled: 0 of 19 bytes; no progress within 3s");
    }

    [Test]
    public async Task C2122_real_row_deadline_refuses_before_tracked_stamps_or_sdk_launch()
    {
        var (repo, sha) = CreateRepository();
        var cache = Path.GetFullPath(Path.Combine(repo, "client/node_modules/pending"));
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
                // git reports the toplevel with '/' on Windows; compare the full path.
                path = Path.GetFullPath(path);
                stamped.Add(path);
                return path == cache
                    ? BuildConfinement.Stamp(path, _ => ReceiptFile.Digest(read.Context, read.Payload))
                    : BuildConfinement.Stamp(path);
            },
        };

        var result = await RealRow(repo, sha, driver, "--strict-source");

        result.Exit.ShouldBe(2, result.Output);
        result.Report.Source.SourceMode.ShouldBe("strict");
        result.Output.ShouldContain("read-stalled:");
        sdk.Count.ShouldBe(0);
        ReportValidator.Validate(result.Report, sha).ShouldNotBeNull();
        stamped.ShouldContain(cache);
        stamped.Skip(stamped.IndexOf(cache) + 1).ShouldBeEmpty();
    }

    // Hard-link custody of the active output still applies to an in-place row: a build that leaves a multiply linked
    // file in its own output is refused output_custody_unverified, and neither name's bytes are touched.
    [Test]
    public async Task C2122_real_row_refuses_hard_link_in_active_output()
    {
        var (repo, _) = CreateRepository();
        var outside = Path.Combine(TempDir(), "caller-bytes");
        File.WriteAllText(outside, "external bytes");
        WriteSdkProject(repo, "");
        var sha = Commit(repo);

        var result = await RealRow(repo, sha, new LinkedBuildOutput(outside));

        result.Exit.ShouldBe(2, result.Output);
        result.Output.ShouldContain("output_custody_unverified");
        result.Output.ShouldContain("linked-payload");
        ReportValidator.Validate(result.Report, sha).ShouldNotBeNull();
        result.Report.Worktree.ShouldBe(repo);
        File.ReadAllText(Path.Combine(repo, "App/bin-clean-source/linked-payload")).ShouldBe("external bytes");
        File.ReadAllText(outside).ShouldBe("external bytes");
    }

    // A scripted green build and run (group-110), then the test plants the hard link in the active output.
    private sealed class LinkedBuildOutput(string outside) : IDriver
    {
        private readonly ProcessDriver _driver = PassingBuild();

        public async Task<DriverResult> RunAsync(DriverRequest request, CancellationToken cancellationToken)
        {
            var result = await _driver.RunAsync(request, cancellationToken);
            if (CheckpointFixtures.IsBuild(request) && result.ExitCode == 0)
                CreateHardLink(outside, Path.Combine(request.WorkingDirectory, "App/bin-clean-source/linked-payload"));
            return result;
        }

        public void Kill(bool entireProcessTree) => _driver.Kill(entireProcessTree);
    }

    // The removed --strict-source detached mode wrote cleanSource and externalInputs. Its receipts must still validate
    // as before: complete, matching the SDK files on disk, from its own checkout path, and named on every row line.
    [Test]
    public void Legacy_detached_receipts_still_validate_as_before()
    {
        var sha = CheckpointReportFixture.Sha;
        var sdk = Directory.CreateDirectory(Path.Combine(TempDir(), "sdk", "9.0.100")).FullName;
        var packages = Directory.CreateDirectory(Path.Combine(TempDir(), "packages")).FullName;
        File.WriteAllText(Path.Combine(sdk, "Sdk.props"), "<Project />");
        File.WriteAllText(Path.Combine(packages, "tunit.props"), "<Project />");
        sdk = CleanExternalInputs.NativePath(sdk);
        packages = CleanExternalInputs.NativePath(packages);
        var files = new[] { Path.Combine(sdk, "Sdk.props"), Path.Combine(packages, "tunit.props") }
            .Order(StringComparer.Ordinal)
            .Select(path => CleanExternalInputs.Capture(path, CancellationToken.None)).ToList();
        var inputs = new CleanExternalInputs("9.0.100", sdk,
            Antiphon.HostCleanup.Checkpoints.FilesystemIdentityReader.Read(
                CheckpointCleanupDefaults.Context.Io, sdk),
            packages, files);
        inputs.IsComplete().ShouldBeTrue();
        var checkout = Path.Combine(Path.GetTempPath(), "antiphon-clean-source-" + new string('0', 32), "source");
        var plainLine = CheckpointReportFixture.CountReport().Rows.Single().Line!;

        ReportModel Legacy(CleanExternalInputs? external, string worktree, bool cleanSource = true, string? line = null)
        {
            var report = CheckpointReportFixture.CountReport();
            report.Worktree = worktree;
            // The report and its row share one SourceEvidence, as the row verb writes them.
            report.Source.CleanSource = cleanSource;
            report.Source.ExternalInputs = external;
            report.Rows.Single().Line = line ?? plainLine + " cleanSource=true externalInputs=" + (external?.Digest ?? "missing");
            return report;
        }

        ReportValidator.Validate(Legacy(inputs, checkout), sha).ShouldBeNull("a complete legacy receipt");
        ReportValidator.Validate(Legacy(null, checkout), sha).ShouldBe("report_source_ineligible", "externalInputs missing");
        var changed = inputs with { Files = [files[0] with { Sha256 = new string('0', 64) }, .. files.Skip(1)] };
        ReportValidator.Validate(Legacy(changed, checkout), sha).ShouldBe("receipt_external_inputs_unverified", "sha256 changed");
        ReportValidator.Validate(Legacy(inputs, TempDir()), sha)
            .ShouldBe("receipt_external_inputs_unverified", "cleanSource=true from an ordinary worktree");
        ReportValidator.Validate(Legacy(null, checkout, cleanSource: false, line: plainLine), sha)
            .ShouldBe("receipt_external_inputs_unverified", "the legacy checkout path without cleanSource");
        ReportValidator.Validate(Legacy(inputs, checkout, line: plainLine), sha)
            .ShouldBe("receipt_external_inputs_disagreement", "a row line without cleanSource=/externalInputs=");
        ReportValidator.Validate(Legacy(null, TempDir(), cleanSource: false), sha)
            .ShouldBe("receipt_external_inputs_disagreement", "cleanSource= on an ordinary row line");
        ReportValidator.Validate(CheckpointReportFixture.CountReport(), sha).ShouldBeNull("the ordinary control receipt");
    }

    // The detached clean-source checkout was removed: the value is an invalid input, refused before any build.
    [Test]
    public async Task Strict_source_detached_is_refused_as_invalid_input()
    {
        var (repo, sha) = CreateRepository();
        var driver = FailingBuild();
        using var output = new StringWriter();

        var exit = await Antiphon.Checkpoints.Program.RunAsync(
            RowArguments(repo, sha, Path.Combine(repo, ".antiphon/detached"), "--strict-source", "detached"),
            new CheckpointApp.Runtime { Driver = driver, Output = output });

        exit.ShouldBe(ExitCodes.Invalid, output.ToString());
        output.ToString().ShouldContain("--strict-source detached was removed");
        driver.Calls.ShouldBeEmpty();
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

    // A green row below ProcessDriver (head-mode Prepare and output custody still run): the standard library build
    // into the rewritten App/bin-clean-source/ and a passing CustodyWitness.Passes TRX.
    private static ProcessDriver PassingBuild() =>
        new ScriptedBuildProcessFactory { Run = ScriptedBuildProcessFactory.Passing("CustodyWitness.Passes") }.Driver();

    private static FakeDriver FailingBuild()
    {
        var driver = new FakeDriver();
        driver.When(CheckpointFixtures.IsBuild, (_, _) => Task.FromResult(new DriverResult(1, "", "")));
        return driver;
    }

    // LF on every platform, as a Linux checkout of this file already writes it: under a Windows CRLF checkout the raw
    // strings held CR, so every head-mode source read of a fresh (racy) fixture commit declined to five git children.
    // The racy CR decline itself is CheckpointHeadSourceInProcessTests' autocrlf-racy and ident-racy scenarios.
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
            """.ReplaceLineEndings("\n"));
        File.WriteAllText(Path.Combine(repo, "App/Fixture.cs"), """
            public class CustodyWitness
            {
                [TUnit.Core.Test]
                public void Passes() { }
            }
            """.ReplaceLineEndings("\n"));
    }

    private static async Task<(int Exit, string Output, ReportModel Report)> RealRow(
        string repo, string? sha, IDriver? driver, params string[] flags)
    {
        using var output = new StringWriter();
        var results = Path.Combine(repo, ".antiphon/real-row");
        var exit = await Antiphon.Checkpoints.Program.RunAsync(RowArguments(repo, sha, results, flags),
            new CheckpointApp.Runtime { Driver = driver, Output = output });
        var report = Directory.GetFiles(results, "report.json", SearchOption.AllDirectories).Single();
        return (exit, output.ToString(), JsonSerializer.Deserialize<ReportModel>(File.ReadAllText(report), CheckpointApp.Json)!);
    }

    private static async Task<(int Exit, string Output)> ValidateRow(string repo, string sha)
    {
        using var output = new StringWriter();
        var report = Directory.GetFiles(Path.Combine(repo, ".antiphon/real-row"), "report.json", SearchOption.AllDirectories).Single();
        var exit = await Antiphon.Checkpoints.Program.RunAsync(
            ["validate", "--repo-root", repo, "--evidence", report, "--expected-source-sha", sha],
            new CheckpointApp.Runtime { Output = output });
        return (exit, output.ToString());
    }

    private static string[] RowArguments(string repo, string? sha, string results, params string[] flags) =>
        [
            "row", "--repo-root", repo, "--name", "CP-real", "--project", Project, "--output-path", "bin-clean-source/",
            "--filter", "/*/*/CustodyWitness/Passes", "--results-root", results,
            ..(sha is null ? Array.Empty<string>() : new[] { "--expected-source-sha", sha }),
            "--slots", "off", "--row-timeout", "45s", ..flags,
        ];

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
        File.WriteAllText(Path.Combine(root, Project),
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net9.0</TargetFramework></PropertyGroup></Project>");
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
