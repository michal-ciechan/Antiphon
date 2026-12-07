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

    // One real head-mode build carries the deprecated no-op alias with an ordinary MSBuild construct and the
    // requested output clean (the row output goes, the warm folders stay).
    [Test]
    public async Task C2274_deprecated_alias_runs_project_with_ordinary_msbuild_construct_and_cleans_when_requested()
    {
        var (repo, _) = CreateRepository();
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

        var result = await RealRow(repo, sha, null, "--clean-source", "--clean-outputs");

        result.Exit.ShouldBe(0, result.Output);
        result.Output.ShouldContain("--clean-source is deprecated");
        result.Output.ShouldNotContain("CLEAN SOURCE checkout=");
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

        var result = await RealRow(repo, null, null);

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
            return Task.FromResult(new DriverResult(settlement.Kind is null ? 0 : 2, "", settlement.Detail)
            {
                // The SDK preflight wrote the profile in the owned output.
                // Model a completed build so the real ledger can adopt it.
                Exited = DateTimeOffset.UtcNow,
            });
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
            "--no-slot", "--strict-source", "detached", "--row-timeout", "45s",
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
    public async Task C2122_real_row_refuses_hard_link_in_active_output()
    {
        if (!OperatingSystem.IsLinux()) Skip.Test("the MSBuild hard-link fixture uses ln");
        var (repo, _) = CreateRepository();
        var outside = Path.Combine(TempDir(), "caller-bytes");
        File.WriteAllText(outside, "external bytes");
        WriteSdkProject(repo, "");
        var sha = Commit(repo);

        var result = await RealRow(repo, sha, new LinkedBuildOutput(outside), "--strict-source", "detached");

        try
        {
            result.Exit.ShouldBe(2, result.Output);
            result.Output.ShouldContain("output_custody_unverified");
            result.Output.ShouldContain("linked-payload");
            ReportValidator.Validate(result.Report, sha).ShouldNotBeNull();
            var alias = Path.Combine(result.Report.Worktree, "App/bin-clean-source/linked-payload");
            File.ReadAllText(alias).ShouldBe("external bytes");
            File.ReadAllText(outside).ShouldBe("external bytes");
        }
        finally
        {
            if (result.Report.Worktree != repo && Directory.Exists(result.Report.Worktree))
                RemoveFixtureCheckout(repo, result.Report.Worktree);
        }
    }

    private sealed class LinkedBuildOutput(string outside) : IDriver
    {
        private readonly ProcessDriver _driver = new();

        public async Task<DriverResult> RunAsync(DriverRequest request, CancellationToken cancellationToken)
        {
            var result = await _driver.RunAsync(request, cancellationToken);
            if (CheckpointFixtures.IsBuild(request) && result.ExitCode == 0)
                CreateHardLink(outside, Path.Combine(request.WorkingDirectory, "App/bin-clean-source/linked-payload"));
            return result;
        }

        public void Kill(bool entireProcessTree) => _driver.Kill(entireProcessTree);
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
        try { result = await RealRow(repo, sha, new ProcessDriver(sdk), "--strict-source", "detached"); }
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

        var result = await RealRow(repo, sha, new ProcessDriver(sdk), "--strict-source", "detached");

        result.Exit.ShouldBe(2, result.Output);
        result.Output.ShouldContain("clean_source_project_outside");
        result.Output.ShouldContain(outside);
        sdk.Count.ShouldBe(0);
        ReportValidator.Validate(result.Report, sha).ShouldNotBeNull();
    }

    [Test]
    public async Task C2122_real_row_resolves_import_links_before_parent_components()
    {
        if (!OperatingSystem.IsLinux()) Skip.Test("the fixture uses a committed Linux symlink with a relative target");
        var (repo, _) = CreateRepository();
        var app = Path.Combine(repo, "App");
        var outside = TempDir();
        var subdirectory = Directory.CreateDirectory(Path.Combine(outside, "child")).FullName;
        var outsideImport = Path.Combine(outside, "Project.props");
        File.WriteAllText(outsideImport, "<Project />");
        File.WriteAllText(Path.Combine(app, "Project.props"), "<Project />");
        var linkedDirectory = Path.Combine(app, "linked-dir");
        var linkedImport = Path.Combine(app, "redirect.props");
        Directory.CreateSymbolicLink(linkedDirectory, subdirectory);
        File.CreateSymbolicLink(linkedImport, "linked-dir/../Project.props");
        WriteSdkProject(repo, """<Import Project="redirect.props" />""");
        var sha = Commit(repo);
        var sdk = new NoSdkLaunch();

        (int Exit, string Output, ReportModel Report) result;
        try { result = await RealRow(repo, sha, new ProcessDriver(sdk), "--strict-source", "detached"); }
        finally
        {
            File.Delete(linkedImport);
            File.Delete(linkedDirectory);
        }

        result.Exit.ShouldBe(2, result.Output);
        result.Output.ShouldContain("clean_source_project_outside");
        result.Output.ShouldContain("redirect.props");
        result.Output.ShouldContain(subdirectory);
        result.Output.ShouldNotContain("CLEAN SOURCE import-preflight");
        sdk.Count.ShouldBe(0);
        result.Report.Rows.Single().State.ShouldBe("clean_source_project_outside");
        ReportValidator.Validate(result.Report, sha).ShouldBe("report_failed");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C2122_real_row_refuses_effective_import_before_build(bool implicitImport)
    {
        var (repo, _) = CreateRepository();
        var outside = Path.Combine(TempDir(), "External.props");
        File.WriteAllText(outside, "<Project />");
        var escaped = System.Security.SecurityElement.Escape(outside);
        WriteSdkProject(repo, implicitImport ? "" : $"""
            <PropertyGroup><FixtureImport>{escaped}</FixtureImport></PropertyGroup>
            <Import Project="$(FixtureImport)" />
            """);
        var sha = Commit(repo);
        var sdk = new NoSdkLaunch();
        var flags = implicitImport
            ? new[] { "--strict-source", "detached", "--msbuild-property", "DirectoryBuildPropsPath=" + outside }
            : new[] { "--strict-source", "detached" };

        var result = await RealRow(repo, sha, new ProcessDriver(sdk), flags);

        result.Exit.ShouldBe(2, result.Output);
        result.Output.ShouldContain("clean_source_project_outside");
        result.Output.ShouldContain(outside);
        result.Output.ShouldNotContain("CLEAN SOURCE import-preflight");
        sdk.Count.ShouldBe(0);
        result.Report.Rows.Single().State.ShouldBe("clean_source_project_outside");
        ReportValidator.Validate(result.Report, sha).ShouldBe("report_failed");
    }

    [Test]
    public async Task C2122_refuses_external_property_read_before_preprocessing()
    {
        var (repo, _) = CreateRepository();
        var outside = Path.Combine(TempDir(), "fixture.txt");
        File.WriteAllText(outside, "fixture bytes");
        var escaped = System.Security.SecurityElement.Escape(outside);
        WriteSdkProject(repo, $"""
            <PropertyGroup>
              <ExternalText>$([System.IO.File]::ReadAllText('{escaped}'))</ExternalText>
            </PropertyGroup>
            """);
        var sha = Commit(repo);
        var driver = FailingBuild();

        var result = await RealRow(repo, sha, driver, "--strict-source", "detached");

        result.Exit.ShouldBe(2, result.Output);
        result.Output.ShouldContain("clean_source_forbidden_construct");
        result.Output.ShouldNotContain("CLEAN SOURCE import-preflight");
        driver.Calls.ShouldBeEmpty();
    }

    [Test]
    public async Task C2122_refuses_import_introduced_by_restore_before_build()
    {
        var (repo, _) = CreateRepository();
        WriteSdkProject(repo, "");
        var sha = Commit(repo);
        var outside = Path.Combine(TempDir(), "External.targets");
        File.WriteAllText(outside, "<Project />");
        var driver = FailingBuild();
        driver.When(request => request.Arguments[0] == "restore", (request, _) =>
        {
            var output = BuildConfinement.LayoutFor(request.WorkingDirectory, Project, "bin-clean-source/");
            var generated = Path.Combine(output.Artifacts, "obj", "App", "App.csproj.nuget.g.targets");
            Directory.CreateDirectory(Path.GetDirectoryName(generated)!);
            File.WriteAllText(generated, $"""<Project><Import Project="{System.Security.SecurityElement.Escape(outside)}" /></Project>""");
            return Task.FromResult(new DriverResult(0, "", ""));
        });

        var result = await RealRow(repo, sha, driver, "--strict-source", "detached");

        result.Exit.ShouldBe(2, result.Output);
        driver.Count(request => request.Arguments[0] == "restore").ShouldBe(1);
        driver.Count(CheckpointFixtures.IsBuild).ShouldBe(0);
        result.Output.ShouldContain("CLEAN SOURCE import-trace phase=pre-restore");
        result.Output.ShouldContain("CLEAN SOURCE import-preflight phase=post-restore");
        result.Output.ShouldContain("clean_source_project_outside");
        result.Output.ShouldContain(outside);
    }

    [Test]
    public async Task C2122_preprocessed_sdk_inputs_are_required_to_validate_receipt()
    {
        var (repo, _) = CreateRepository();
        WriteSdkProject(repo, "");
        // A toolchain override in an unrelated project cannot change the selected graph.
        File.WriteAllText(Path.Combine(repo, "Unselected.csproj"),
            """<Project Sdk="Microsoft.NET.Sdk" TreatAsLocalProperty="UseAppHost" />""");
        var sha = Commit(repo);
        var result = await RealRow(repo, sha, null, "--strict-source", "detached");

        result.Exit.ShouldBe(0, result.Output);
        var raw = JsonSerializer.Serialize(result.Report, CheckpointApp.Json);
        var json = System.Text.Json.Nodes.JsonNode.Parse(raw)!;
        var source = json["source"]!.AsObject();
        source.ContainsKey("externalInputs").ShouldBeTrue("preprocessing must bind the SDK and NuGet imports");
        result.Output.ShouldContain("CLEAN SOURCE import-trace phase=pre-restore");
        result.Output.ShouldContain("CLEAN SOURCE import-trace phase=post-restore");
        var inputs = source["externalInputs"]!.AsObject();
        inputs["sdkVersion"]!.GetValue<string>().ShouldNotBeNullOrWhiteSpace();
        var files = inputs["files"]!.AsArray();
        files.ShouldContain(file => file!["path"]!.GetValue<string>().EndsWith("Sdk.props", StringComparison.Ordinal));
        files.ShouldContain(file => file!["path"]!.GetValue<string>().Contains("tunit", StringComparison.OrdinalIgnoreCase));
        ReceiptQualification.Validate(raw, sha, [], 1, repo).ShouldBeNull();
        var validation = await ValidateRow(repo, sha);
        validation.Exit.ShouldBe(0, validation.Output);
        validation.Output.ShouldContain("sourceMode=strict");
        source.Remove("externalInputs").ShouldBeTrue();
        ReceiptQualification.Validate(json.ToJsonString(), sha, [], 1, repo).ShouldNotBeNull();
        source["externalInputs"] = inputs;
        files[0]!["sha256"] = new string('0', 64);
        ReceiptQualification.Validate(json.ToJsonString(), sha, [], 1, repo).ShouldNotBeNull();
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

    private sealed class NoSdkLaunch : IProcessHandleFactory
    {
        public int Count { get; private set; }
        public IProcessHandle Create(System.Diagnostics.ProcessStartInfo startInfo)
        {
            Count++;
            throw new InvalidOperationException("unexpected SDK invocation: " + startInfo.FileName);
        }
    }

    [Test]
    [Arguments("failure", 2)]
    [Arguments("timeout", 5)]
    [Arguments("cancellation", 130)]
    public async Task C2122_real_row_cleans_up_before_releasing_slot(string mode, int expected)
    {
        var (repo, _) = CreateRepository();
        WriteSdkProject(repo, """
            <Target Name="DeliberateFailure" BeforeTargets="Build">
              <Error Text="intentional fixture build failure" />
            </Target>
            """);
        var sha = Commit(repo);
        var broker = new CheckoutSlot(repo);
        using var cancellation = new CancellationTokenSource();
        string? ownerMarker = null;
        using var output = new CheckoutLog(line =>
        {
            if (CheckoutPath(line) is not { } checkout) return;
            var markerPath = Path.Combine(Path.GetDirectoryName(checkout)!, "owner.json");
            if (File.Exists(markerPath)) ownerMarker = File.ReadAllText(markerPath);
            if (mode == "cancellation") cancellation.Cancel();
        });

        var exit = await Antiphon.Checkpoints.Program.RunAsync(
            RowArguments(repo, sha, ".antiphon/lease-row", "--strict-source", "detached", "--row-timeout", mode == "timeout" ? "0.001s" : "45s"),
            new CheckpointApp.Runtime { Slots = broker, Output = output, CancellationToken = cancellation.Token });

        exit.ShouldBe(expected, output.ToString());
        Worktrees(repo).ShouldBe(1);
        output.Checkout.ShouldNotBeNull();
        Directory.Exists(output.Checkout).ShouldBeFalse(output.ToString());
        (broker.CountAtGrant, broker.CountAtRelease).ShouldBe((1, 1), output.ToString());
        if (mode == "failure") output.ToString().ShouldContain("intentional fixture build failure");
        using var marker = JsonDocument.Parse(ownerMarker.ShouldNotBeNull());
        marker.RootElement.GetProperty("LeaseId").GetString().ShouldBe(CheckoutSlot.LeaseId);
        var registration = marker.RootElement.GetProperty("Registration");
        var registrationId = registration.GetProperty("Id").GetString();
        registrationId.ShouldNotBeNullOrWhiteSpace();
        registration.GetProperty("Gitdir").GetProperty("FileId").GetUInt64().ShouldBeGreaterThan(0UL);
        var pointer = registration.GetProperty("BackPointer").GetString()!.TrimEnd('\r', '\n');
        Path.GetFullPath(pointer, Path.Combine(repo, ".git", "worktrees", registrationId!))
            .ShouldBe(Path.Combine(output.Checkout!, ".git"));
        var owner = marker.RootElement.GetProperty("Owner");
        owner.GetProperty("Pid").GetInt32().ShouldBe(Environment.ProcessId);
        owner.GetProperty("StartUtcTicks").GetInt64().ShouldBeGreaterThan(0);
    }

    [Test]
    public Task C2122_real_row_recovers_checkout_and_registration_after_owner_death() =>
        RecoverAfterOwnerDeath(replaceCheckout: false);

    [Test]
    public Task C2122_real_row_recovery_preserves_replacement_with_original_git_pointer() =>
        RecoverAfterOwnerDeath(replaceCheckout: true);

    [Test]
    public async Task C2122_registration_replaced_after_verification_preserves_descendants()
    {
        var (repo, sha) = CreateRepository();
        string? registration = null;
        string? sentinel = null;
        using var output = new CheckoutLog(_ => { });
        try
        {
            var exit = await Antiphon.Checkpoints.Program.RunAsync(
                RowArguments(repo, sha, ".antiphon/swap-registration", "--strict-source", "detached"),
                new CheckpointApp.Runtime
                {
                    Driver = FailingBuild(), Output = output,
                    CleanRegistrationVerified = directory =>
                    {
                        registration = directory;
                        if (OperatingSystem.IsWindows())
                        {
                            // The retained Windows handle denies the rename itself.
                            // Place the sentinel first so that refusal also proves custody.
                            WriteSentinel(directory);
                        }
                        Directory.Move(directory, directory + "-original");
                        WriteSentinel(directory);
                    },
                });

            exit.ShouldBe(2, output.ToString());
            File.Exists(sentinel.ShouldNotBeNull()).ShouldBeTrue("the replacement registration was never authorized for deletion");
            File.ReadAllText(sentinel!).ShouldBe("replacement bytes");
            output.ToString().ShouldContain("cleanup_refused");
        }
        finally
        {
            if (registration is not null && Directory.Exists(registration + "-original"))
            {
                ReadOnlyDirectory.Delete(registration);
                Directory.Move(registration + "-original", registration);
            }
            RemoveRetiredFixtureParent(output.Checkout);
        }

        void WriteSentinel(string directory)
        {
            sentinel = Path.Combine(directory, "nested", "sentinel");
            Directory.CreateDirectory(Path.GetDirectoryName(sentinel)!);
            File.WriteAllText(sentinel, "replacement bytes");
        }
    }

    [Test]
    public async Task C2122_registration_refuses_same_device_mount_before_descent()
    {
        var (repo, sha) = CreateRepository();
        string? sentinel = null;
        DirectoryLink? junction = null;
        using var output = new CheckoutLog(_ => { });
        try
        {
            var exit = await Antiphon.Checkpoints.Program.RunAsync(
                RowArguments(repo, sha, ".antiphon/mounted-registration", "--strict-source", "detached"),
                new CheckpointApp.Runtime
                {
                    Driver = FailingBuild(), Output = output,
                    CleanRegistrationVerified = directory =>
                    {
                        var mounted = Path.Combine(directory, "mounted");
                        if (OperatingSystem.IsWindows())
                        {
                            var target = TempDir();
                            junction = DirectoryLink.TryCreate(mounted, target).ShouldNotBeNull("Windows requires a real junction");
                            sentinel = Path.Combine(target, "sentinel");
                        }
                        else
                        {
                            Directory.CreateDirectory(mounted);
                            sentinel = Path.Combine(mounted, "sentinel");
                        }
                        File.WriteAllText(sentinel, "mounted bytes");
                    },
                    CleanMountId = (path, id) => Path.GetFileName(path) == "mounted" ? id + 1 : id,
                });

            exit.ShouldBe(2, output.ToString());
            File.Exists(sentinel.ShouldNotBeNull()).ShouldBeTrue("cleanup must stop before reading the mounted directory");
            File.ReadAllText(sentinel!).ShouldBe("mounted bytes");
            output.ToString().ShouldContain("cleanup_refused");
            output.ToString().ShouldContain("mount");
        }
        finally
        {
            junction?.Dispose();
            RemoveRetiredFixtureParent(output.Checkout);
        }
    }

    private static FakeDriver FailingBuild()
    {
        var driver = new FakeDriver();
        driver.When(CheckpointFixtures.IsBuild, (_, _) => Task.FromResult(new DriverResult(1, "", "")));
        return driver;
    }

    private static void RemoveRetiredFixtureParent(string? checkout)
    {
        if (checkout is null) return;
        var parent = Path.GetDirectoryName(checkout)!;
        Path.GetFileName(parent).ShouldStartWith("antiphon-clean-source-");
        if (Directory.Exists(parent)) ReadOnlyDirectory.Delete(parent);
    }

    private async Task RecoverAfterOwnerDeath(bool replaceCheckout)
    {
        var (repo, _) = CreateRepository();
        WriteSdkProject(repo, """
            <Target Name="DeliberateFailure" BeforeTargets="Build">
              <Error Text="intentional fixture build failure" />
            </Target>
            """);
        var sha = Commit(repo);
        var start = new System.Diagnostics.ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = repo,
        };
        var assembly = typeof(CheckpointCleanSourceTests).Assembly.Location;
        foreach (var arg in new[] { "exec", "--runtimeconfig", Path.ChangeExtension(assembly, ".runtimeconfig.json"),
            "--depsfile", Path.ChangeExtension(assembly, ".deps.json"), typeof(Antiphon.Checkpoints.Program).Assembly.Location }
            .Concat(RowArguments(repo, sha, ".antiphon/owner-death", "--strict-source", "detached")))
            start.ArgumentList.Add(arg);
        using var owner = System.Diagnostics.Process.Start(start)!;
        RegisterCheckpointChild(owner);
        var stderr = owner.StandardError.ReadToEndAsync();
        string? checkout = null;
        string? replaced = null;
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (await owner.StandardOutput.ReadLineAsync(deadline.Token) is { } line)
            {
                if ((checkout = CheckoutPath(line)) is not null) break;
            }
            checkout.ShouldNotBeNull("the child must register a checkout before it is killed");
            owner.Kill(entireProcessTree: true);
            await owner.WaitForExitAsync(deadline.Token);
            await stderr;
            Directory.Exists(checkout).ShouldBeTrue();
            Worktrees(repo).ShouldBe(2);

            if (replaceCheckout)
            {
                var privateParent = Path.GetDirectoryName(checkout)!;
                // Resume at the cleanup transition where the old name no longer
                // identifies the original checkout. Retain the original inode in the fixture.
                File.WriteAllText(Path.Combine(privateParent, "cleanup-authorized"), checkout);
                var original = checkout + "-original";
                Directory.Move(checkout, original);
                replaced = original;
                Directory.CreateDirectory(checkout);
                File.Copy(Path.Combine(replaced, ".git"), Path.Combine(checkout, ".git"));
                File.WriteAllText(Path.Combine(checkout, "sentinel"), "replacement bytes");
            }

            var next = await RealRow(repo, sha, null, "--strict-source", "detached");

            next.Exit.ShouldBe(2, next.Output);
            next.Output.ShouldContain("intentional fixture build failure");
            if (replaceCheckout)
            {
                var sentinel = Path.Combine(checkout, "sentinel");
                var pointer = Path.Combine(checkout, ".git");
                File.Exists(sentinel).ShouldBeTrue("cleanup must preserve the replacement directory and its sentinel");
                File.Exists(pointer).ShouldBeTrue("cleanup must preserve the replacement's original pointer bytes");
                File.ReadAllText(sentinel).ShouldBe("replacement bytes");
                File.ReadAllText(pointer).ShouldBe(File.ReadAllText(Path.Combine(replaced!, ".git")));
                next.Output.ShouldContain("cleanup_refused");
            }
            else
                Directory.Exists(checkout).ShouldBeFalse(next.Output);
            Worktrees(repo).ShouldBe(1);
        }
        finally
        {
            if (!owner.HasExited)
            {
                owner.Kill(entireProcessTree: true);
                await owner.WaitForExitAsync();
            }
            if (checkout is not null && replaced is not null)
            {
                if (Directory.Exists(checkout)) ReadOnlyDirectory.Delete(checkout);
                Directory.Move(replaced, checkout);
                if (Worktrees(repo) > 1)
                    RemoveFixtureCheckout(repo, checkout);
                else
                    ReadOnlyDirectory.Delete(Path.GetDirectoryName(checkout)!);
            }
            else if (checkout is not null && Directory.Exists(checkout))
                RemoveFixtureCheckout(repo, checkout);
        }
    }

    private static int Worktrees(string repo) => CheckpointFixtureProcess.Git(repo, "worktree", "list", "--porcelain")
        .Split('\n').Count(line => line.StartsWith("worktree ", StringComparison.Ordinal));

    private static void RemoveFixtureCheckout(string repo, string checkout)
    {
        var parent = Path.GetDirectoryName(checkout)!;
        Path.GetFileName(parent).ShouldStartWith("antiphon-clean-source-");
        CheckpointFixtureProcess.Git(repo, "worktree", "remove", "--force", checkout);
        foreach (var marker in new[] { "owner.json", "cleanup.lock", "cleanup-authorized", "retained" })
            File.Delete(Path.Combine(parent, marker));
        Directory.Delete(parent);
    }

    private sealed class CheckoutSlot(string repo) : IBuildSlotClient
    {
        public const string LeaseId = "c2122000-0000-4000-8000-000000000001";
        public int CountAtGrant { get; private set; }
        public int CountAtRelease { get; private set; }

        public Task<SlotSession> ProbeAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new SlotSession("enabled", 4));

        public Task<SlotLease> AcquireAsync(SlotSession session, string label, CancellationToken cancellationToken)
        {
            CountAtGrant = Worktrees(repo);
            return Task.FromResult(new SlotLease
            {
                State = "granted",
                LeaseId = CheckoutSlot.LeaseId,
                ReleaseAsync = _ =>
                {
                    CountAtRelease = Worktrees(repo);
                    return Task.CompletedTask;
                },
            });
        }
    }

    private sealed class CheckoutLog(Action<string> observe) : StringWriter
    {
        public string? Checkout { get; private set; }

        public override void WriteLine(string? value)
        {
            base.WriteLine(value);
            if (value is null) return;
            Checkout ??= CheckoutPath(value);
            observe(value);
        }
    }

    private static string? CheckoutPath(string line)
    {
        const string prefix = "CLEAN SOURCE checkout=";
        var end = line.IndexOf(" source=", StringComparison.Ordinal);
        return line.StartsWith(prefix, StringComparison.Ordinal) && end > prefix.Length
            ? line[prefix.Length..end] : null;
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
