using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.Infrastructure;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Antiphon.Checkpoints;
using Antiphon.HostCleanup.Checkpoints;
using Shouldly;
using TUnit.Core;
using Antiphon.TestSupport;

namespace Antiphon.Tests.Checkpoints;

[Category("Unit")]
public sealed partial class OutputCleanupTests : CheckpointTestBase
{
    [Test]
    public void older_than_preserves_run_folders_without_a_creation_ledger()
    {
        var root = TempDir();
        var old = Path.Combine(root, "20200101-000000-aaaa");
        var young = Path.Combine(root, "20990101-000000-bbbb");
        Directory.CreateDirectory(old);
        Directory.CreateDirectory(young);
        CheckpointFixtures.MarkRun(old, alive: false);
        CheckpointFixtures.MarkRun(young, alive: true);
        Directory.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-8));
        var dry = OutputCleanup.RemoveOlderRuns(root, TimeSpan.FromDays(7), dryRun: true);
        dry.Deleted.ShouldBeEmpty();
        dry.Refusals.ShouldContain("output-ledger-missing");
        Directory.Exists(old).ShouldBeTrue();
        var removed = OutputCleanup.RemoveOlderRuns(root, TimeSpan.FromDays(7), dryRun: false);
        removed.Deleted.ShouldBeEmpty();
        removed.Refusals.ShouldContain("output-ledger-missing");
        Directory.Exists(old).ShouldBeTrue();
        Directory.Exists(young).ShouldBeTrue();
    }

    // CARD-1242 F1: mock inventory entry, since this test cannot chown. Red at 2b293e51f (no custody).
    [Test]
    public void custody_refuses_an_entry_owned_by_another_uid()
    {
        OutputCustody.Refusal(InWindow(), CustodyWindow).ShouldBeNull();
        OutputCustody.Refusal(InWindow() with { Owner = 0 }, CustodyWindow).ShouldBe("foreign-owner");
    }

    // CARD-1242 F1: an entry whose ctime precedes the root's creation was not written by this build.
    [Test]
    public void custody_refuses_an_entry_changed_before_the_root_was_created()
    {
        OutputCustody.Refusal(InWindow() with { Changed = DateTimeOffset.FromUnixTimeSeconds(999) }, CustodyWindow)
            .ShouldBe("changed-before-root");
    }

    // CARD-1242 F1: links, special files and entries changed or modified after the exit are refused;
    // a directory inside the window is adopted.
    [Test]
    public void custody_refuses_links_special_files_and_entries_after_the_build_exit()
    {
        OutputCustody.Refusal(InWindow() with { Links = 2 }, CustodyWindow).ShouldBe("multiple-links");
        OutputCustody.Refusal(InWindow(0xA1FF), CustodyWindow).ShouldBe("not-regular");
        OutputCustody.Refusal(InWindow(0x11A4), CustodyWindow).ShouldBe("not-regular");
        OutputCustody.Refusal(InWindow() with { Changed = DateTimeOffset.FromUnixTimeSeconds(2_001) }, CustodyWindow)
            .ShouldBe("changed-after-build");
        OutputCustody.Refusal(InWindow() with { Modified = DateTimeOffset.FromUnixTimeSeconds(2_001) }, CustodyWindow)
            .ShouldBe("modified-after-build");
        OutputCustody.Refusal(InWindow(0x41C0) with { Links = 3 }, CustodyWindow).ShouldBeNull();
    }

    [Test]
    public void manual_clean_refuses_an_unrecorded_directory()
    {
        var root = InitGitRepo();
        var output = Path.Combine(root, "bin-manual");
        Directory.CreateDirectory(output);
        File.WriteAllText(Path.Combine(output, "keep.txt"), "keep");
        var run = Path.Combine(root, ".antiphon", "checkpoints", "run-manual");
        Directory.CreateDirectory(run);
        var manifest = new CheckpointManifest();
        manifest.Builds.Add(new BuildSpec { Id = "bin-manual", Project = "sample", OutputPath = "bin-manual/" });
        manifest.Checkpoints.Add(new CheckpointSpec
        {
            Id = "CP-1", After = ["all"], Build = "bin-manual", Filter = "/*/*/*/*",
            EstimatedMinutes = 1, MinExecuted = 1,
        });
        File.WriteAllText(Path.Combine(run, "manifest.resolved.yaml"), ManifestLoader.ToYaml(manifest));
        new RunStateStore().Write(Path.Combine(run, "state.json"), new RunState
        {
            RunId = "run-manual",
            Phase = "done",
        });
        var outputText = new StringWriter();
        var exit = Antiphon.Checkpoints.Program.RunAsync(["clean", "--repo-root", root, "--run", "run-manual"],
            new CheckpointApp.Runtime { Output = outputText }).GetAwaiter().GetResult();

        File.Exists(Path.Combine(output, "keep.txt")).ShouldBeTrue();
        exit.ShouldNotBe(0);
        var text = outputText.ToString();
        text.ShouldContain("refused: not-created-by-run");
        text.ShouldNotContain("deleted ");
    }

    [Test]
    public void tracked_build_stamp_is_not_deleted_or_replaced()
    {
        var root = InitGitRepo();
        var binding = new CheckpointBuildBinding
        {
            RepositoryRoot = Path.GetFullPath(root),
            Project = Path.GetFullPath(Path.Combine(root, "sample")),
            OutputPath = Path.GetFullPath(Path.Combine(root, "sample", "bin-tracked")),
        };
        Directory.CreateDirectory(binding.OutputPath);
        File.WriteAllText(binding.PathName, "original-stamp");
        Git(root, "add", "--", "sample/bin-tracked/checkpoint-build-source.json");
        Git(root, "-c", "user.email=card-1199@example.invalid", "-c", "user.name=card-1199",
            "-c", "commit.gpgsign=false", "commit", "-m", "stamp", "--no-verify");

        binding.Invalidate().ShouldBe("tracked");
        File.ReadAllText(binding.PathName).ShouldBe("original-stamp");
        binding.Write().ShouldBe("tracked");
        File.ReadAllText(binding.PathName).ShouldBe("original-stamp");
    }

    [Test]
    public void refusal_report_names_the_reason_and_does_not_claim_deleted()
    {
        var model = new ReportModel
        {
            RunId = "run",
            ExitCode = 2,
            Verdict = "RED",
            OutputNames = ["bin-safe/"],
            CleanedOutputs = false,
            CleanupRefusals = ["tracked"],
        };
        var text = ReportWriter.Markdown(model);
        text.ShouldContain("refused: tracked");
        text.ShouldNotContain("deleted");
        ReportValidator.Validate(model, new string('a', 40)).ShouldBe("cleanup_refused");
    }

    [Test]
    public void parent_symlink_does_not_delete_a_tracked_stamp()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows())
            Skip.Test("Parent-link qualification requires Linux or Windows");

        var root = InitGitRepo();
        var output = Path.Combine(root, "proj", "bin-stamp");
        Directory.CreateDirectory(output);
        var stamp = Path.Combine(output, "checkpoint-build-source.json");
        File.WriteAllText(stamp, "original-stamp");
        Git(root, "add", "--", "proj/bin-stamp/checkpoint-build-source.json");
        Git(root, "-c", "user.email=card-1199@example.invalid", "-c", "user.name=card-1199",
            "-c", "commit.gpgsign=false", "commit", "-m", "stamp", "--no-verify");

        var linkRoot = Path.Combine(Path.GetTempPath(), "c1199-parent-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(linkRoot);
        var link = Path.Combine(linkRoot, "parent-link");
        if (!OperatingSystem.IsWindows())
            Directory.CreateSymbolicLink(link, output);
        var via = Path.Combine(link, "checkpoint-build-source.json");
        try
        {
            if (OperatingSystem.IsWindows())
            {
                Junction(link, output);
                File.GetAttributes(link).HasFlag(FileAttributes.ReparsePoint).ShouldBeTrue();
            }
            // The row's build-source stamp (CheckpointBuildBinding, the row verb's since unit 20) written through a parent
            // link: refused before any byte moves, so the tracked stamp behind the link keeps its bytes.
            var binding = new CheckpointBuildBinding { RepositoryRoot = root, Project = Path.Combine(root, "proj"), OutputPath = link };
            binding.PathName.ShouldBe(via);
            var refused = binding.Write();
            refused.ShouldNotBeNull();
            binding.Invalidate().ShouldNotBeNull("a reuse check through the link is refused too");
            File.ReadAllText(stamp).ShouldBe("original-stamp", refused);
        }
        finally
        {
            if (Directory.Exists(link))
                Directory.Delete(link);
            if (Directory.Exists(linkRoot))
                Directory.Delete(linkRoot, recursive: true);
        }
    }

    [Test]
    public async Task stop_refuses_to_overwrite_tracked_state_json()
    {
        var root = InitGitRepo();
        var run = Path.Combine(root, "run-stop");
        Directory.CreateDirectory(run);
        var statePath = Path.Combine(run, "state.json");
        new RunStateStore().Write(statePath, new RunState { RunId = "run-stop", Phase = "running" });
        var original = File.ReadAllBytes(statePath);
        Git(root, "add", "--", "run-stop/state.json");
        Git(root, "-c", "user.email=card-1199@example.invalid", "-c", "user.name=card-1199",
            "-c", "commit.gpgsign=false", "commit", "-m", "state", "--no-verify");
        CheckpointFixtures.MarkRun(run, alive: false);

        var output = new StringWriter();
        var exit = await Antiphon.Checkpoints.Program.RunAsync(
            ["stop", "--run", run, "--repo-root", root],
            new CheckpointApp.Runtime { Output = output });

        exit.ShouldBe(ExitCodes.Invalid);
        File.ReadAllBytes(statePath).ShouldBe(original);
        var text = output.ToString();
        text.ShouldContain("refused: tracked");
        text.ShouldNotContain("stopped ");
    }

    [Test]
    public async Task cleanup_refusal_exits_2_without_claiming_deleted()
    {
        var root = InitGitRepo();
        var results = Path.Combine(root, "results");
        var run = Path.Combine(results, "20200101-000000-aaaa");
        var nested = Path.Combine(run, "nested");
        Directory.CreateDirectory(nested);
        var kept = Path.Combine(nested, "kept.txt");
        File.WriteAllText(kept, "tracked-nested");
        Git(nested, "init", "-q", "-b", "inner");
        Git(nested, "add", "--", "kept.txt");
        Git(nested, "-c", "user.email=card-1199@example.invalid", "-c", "user.name=card-1199",
            "-c", "commit.gpgsign=false", "commit", "-m", "inner", "--no-verify");
        CheckpointFixtures.MarkRun(run, alive: false);
        Directory.SetLastWriteTimeUtc(run, DateTime.UtcNow.AddDays(-8));

        var output = new StringWriter();
        var exit = await Antiphon.Checkpoints.Program.RunAsync(
            ["clean", "--repo-root", root, "--results-root", results, "--older-than", "7d"],
            new CheckpointApp.Runtime { Output = output });

        File.ReadAllText(kept).ShouldBe("tracked-nested");
        exit.ShouldBe(ExitCodes.Invalid);
        var text = output.ToString();
        // A separate clean invocation has no creation custody and therefore
        // refuses without traversing or deleting any older run.
        text.ShouldContain("refused: not-created-by-run; cleanup requires current-process creation records");
        text.ShouldContain("left in place: " + results + "; remove it manually");
        Directory.Exists(run).ShouldBeTrue();
        text.ShouldNotContain("deleted ");
    }

    [Test]
    public async Task run_refuses_tracked_latest_before_writing()
    {
        var root = InitGitRepo();
        var results = Path.Combine(root, "results");
        Directory.CreateDirectory(results);
        var latest = Path.Combine(results, "latest");
        File.WriteAllText(latest, "original-latest");
        Git(root, "add", "--", "results/latest");
        Git(root, "-c", "user.email=card-1199@example.invalid", "-c", "user.name=card-1199",
            "-c", "commit.gpgsign=false", "commit", "-m", "latest", "--no-verify");
        var original = File.ReadAllBytes(latest);
        var launched = 0;
        var output = new StringWriter();
        var manifest = new CheckpointManifest
        {
            ResultsRoot = "results",
            Builds = [new BuildSpec { Id = "bin-audit", Project = "proj/App.csproj", OutputPath = "bin-audit/" }],
            Checkpoints = [new CheckpointSpec { Id = "CP-1", After = ["S1"], Build = "bin-audit", Filter = "/*/*/ExampleSurfaceTests/*", MinExecuted = 1 }],
        };

        var started = await CheckpointApp.StartAsync(manifest, new RunRequest(), root, output,
            new CheckpointApp.Runtime { Launch = _ => { launched++; return 1; } });

        started.ExitCode.ShouldBe(ExitCodes.Invalid);
        launched.ShouldBe(0);
        File.ReadAllBytes(latest).ShouldBe(original);
        output.ToString().ShouldContain("refused: tracked");
        Directory.GetDirectories(results).ShouldBeEmpty();
    }

    [Test]
    public async Task execute_refuses_tracked_paths_before_rejecting_input()
    {
        var root = InitGitRepo();
        var run = Path.Combine(root, "run-exec");
        Directory.CreateDirectory(run);
        var ownership = Path.Combine(run, "executor-ownership.json");
        var report = Path.Combine(run, "report.md");
        var request = Path.Combine(run, "request.json");
        File.WriteAllText(ownership, "owned-bytes");
        File.WriteAllText(report, "report-bytes");
        File.WriteAllText(request, "{not-json");
        Git(root, "add", "--", "run-exec/executor-ownership.json", "run-exec/report.md", "run-exec/request.json");
        Git(root, "-c", "user.email=card-1199@example.invalid", "-c", "user.name=card-1199",
            "-c", "commit.gpgsign=false", "commit", "-m", "tracked-run", "--no-verify");
        var owned = File.ReadAllBytes(ownership);
        var reported = File.ReadAllBytes(report);
        var requested = File.ReadAllBytes(request);
        var output = new StringWriter();

        var exit = await CheckpointApp.ExecuteAsync(run, CancellationToken.None, new CheckpointApp.Runtime { Output = output });

        exit.ShouldBe(ExitCodes.Invalid);
        exit.ShouldNotBe(ExitCodes.ExecutorCrashed);
        File.ReadAllBytes(ownership).ShouldBe(owned);
        File.ReadAllBytes(report).ShouldBe(reported);
        File.ReadAllBytes(request).ShouldBe(requested);
        output.ToString().ShouldContain("refused: tracked");
    }

    [Test]
    public async Task build_refuses_tracked_output_before_the_driver()
    {
        // The build writes the project's standard bin/ and obj/ (operator, 2026-12-21); a tracked file there is refused
        // before the driver starts.
        var root = InitGitRepo();
        WriteProject(root, "proj/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net9.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        var outputDir = Path.Combine(root, "proj", "bin");
        Directory.CreateDirectory(outputDir);
        var dll = Path.Combine(outputDir, "App.dll");
        File.WriteAllText(dll, "dll-bytes");
        Git(root, "add", "--", "proj/bin/App.dll");
        Git(root, "-c", "user.email=card-1199@example.invalid", "-c", "user.name=card-1199",
            "-c", "commit.gpgsign=false", "commit", "-m", "dll", "--no-verify");
        var original = File.ReadAllBytes(dll);
        var driver = new FakeDriver();
        driver.When(CheckpointFixtures.IsBuild, (_, _) => Task.FromResult(new DriverResult(0, "", "")));
        var results = Path.Combine(root, "row-results");
        Directory.CreateDirectory(results);
        var output = new StringWriter();
        var result = await new RowRunner(driver, new RuntimePlatform()).RunAsync(new RowRequest
        {
            Name = "CP-1",
            Project = "proj/App.csproj",
            OutputPath = "bin-audit/",
            Filter = "/*/*/ExampleSurfaceTests/*",
            ResultsDirectory = results,
            WorkingDirectory = root,
            Source = new SourceEvidence { Start = CheckpointFixtures.CleanSource() },
        }, output, CancellationToken.None);

        result.ExitCode.ShouldBe(ExitCodes.Invalid);
        driver.Calls.Count.ShouldBe(0);
        File.ReadAllBytes(dll).ShouldBe(original);
        output.ToString().ShouldContain("refused: tracked");
    }

    [Test]
    public async Task referenced_project_tracked_output_is_refused_before_the_build()
    {
        var root = InitGitRepo();
        WriteProject(root, "Lib/Lib.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net9.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        WriteProject(root, "App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net9.0</TargetFramework></PropertyGroup>
              <ItemGroup><ProjectReference Include="..\Lib\Lib.csproj" /></ItemGroup>
            </Project>
            """);
        var dll = Path.Combine(root, "Lib", "bin", "Lib.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(dll)!);
        var original = "tracked-lib-dll-bytes!!"u8.ToArray();
        File.WriteAllBytes(dll, original);
        CommitAll(root);
        Directory.CreateDirectory(Path.Combine(root, "results"));
        var driver = new FakeDriver();
        driver.When(CheckpointFixtures.IsBuild, (_, _) => Task.FromResult(new DriverResult(0, "", "")));
        var rowOutput = new StringWriter();
        var row = await new RowRunner(driver, new RuntimePlatform()).RunAsync(new RowRequest
        {
            Name = "CP-1",
            Project = "App/App.csproj",
            OutputPath = "bin-probe2/",
            Filter = "/*/*/Unused/*",
            ResultsDirectory = Path.Combine(root, "row-results"),
            WorkingDirectory = root,
            Source = new SourceEvidence { Start = CheckpointFixtures.CleanSource() },
        }, rowOutput, CancellationToken.None);
        driver.Calls.Count.ShouldBe(0);
        row.ExitCode.ShouldBe(ExitCodes.Invalid);
        File.ReadAllBytes(dll).ShouldBe(original);
        rowOutput.ToString().ShouldContain("refused: tracked");

        var launched = 0;
        var output = new StringWriter();
        var manifest = ProbeManifest("App/App.csproj", "bin-probe2");

        var started = await CheckpointApp.StartAsync(manifest, new RunRequest(), root, output,
            new CheckpointApp.Runtime { Launch = _ => { launched++; return 1; } });

        started.ExitCode.ShouldBe(ExitCodes.Invalid);
        launched.ShouldBe(0);
        File.ReadAllBytes(dll).ShouldBe(original);
        output.ToString().ShouldContain("refused: tracked");

        var broken = InitGitRepo();
        WriteProject(broken, "App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup><ProjectReference Include="..\Missing\Missing.csproj" /></ItemGroup>
            </Project>
            """);
        CommitAll(broken);
        Directory.CreateDirectory(Path.Combine(broken, "results"));
        var brokenLaunched = 0;
        var brokenOutput = new StringWriter();
        var brokenStart = await CheckpointApp.StartAsync(ProbeManifest("App/App.csproj", "bin-probe2"), new RunRequest(), broken, brokenOutput,
            new CheckpointApp.Runtime { Launch = _ => { brokenLaunched++; return 1; } });
        brokenStart.ExitCode.ShouldBe(ExitCodes.Invalid);
        brokenLaunched.ShouldBe(0);
        brokenOutput.ToString().ShouldContain("refused: project-closure");
    }

    [Test]
    public async Task wrapper_refuses_a_tracked_file_under_a_csproj_output_directory()
    {
        var root = InitGitRepo();
        WriteProject(root, "App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net9.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        var dll = Path.Combine(root, "App", "bin", "App.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(dll)!);
        var original = "tracked-app-dll-21b!!"u8.ToArray();
        original.Length.ShouldBe(21);
        File.WriteAllBytes(dll, original);
        CommitAll(root);
        var outside = Path.Combine(Path.GetTempPath(), "c1199-wrap-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        try
        {
            // The row verb (run-checkpoint.ps1's body since unit 20) refuses a tracked file under the project's standard
            // bin/ before any dotnet call; --output-path only names the build.
            var driver = new FakeDriver();
            driver.When(_ => true, (_, _) =>
            {
                File.WriteAllText(dll, "OVERWRITTEN");
                return Task.FromResult(new DriverResult(0, "", ""));
            });
            var output = new StringWriter();
            var exit = await Antiphon.Checkpoints.Program.RunAsync(
            [
                "row", "--repo-root", root, "--name", "wrapper-preflight", "--project", "App/App.csproj", "--output-path", "bin-wrap/",
                "--filter", "/*/*/Unused/*", "--results-root", Path.Combine(outside, "results"), "--min-executed", "1", "--no-slot",
            ], new CheckpointApp.Runtime { Output = output, Driver = driver, SourceCapture = _ => CheckpointFixtures.CleanSource(), EnvironmentLookup = _ => null });
            exit.ShouldBe(ExitCodes.Invalid, output.ToString());
            File.ReadAllBytes(dll).ShouldBe(original);
            driver.Calls.ShouldBeEmpty(output.ToString());
            output.ToString().ShouldContain("refused: tracked");
        }
        finally
        {
            if (Directory.Exists(outside))
                Directory.Delete(outside, recursive: true);
        }
    }

    [Test]
    public async Task smoke_detach_refuses_tracked_foreign_and_linked_targets()
    {
        var trackedRoot = InitGitRepo();
        var tracked = Path.Combine(trackedRoot, "victim.txt");
        File.WriteAllText(tracked, "TRACKED ORIGINAL");
        CommitAll(trackedRoot);
        var trackedBytes = File.ReadAllBytes(tracked);
        var trackedOut = new StringWriter();
        var trackedExit = await Antiphon.Checkpoints.Program.RunAsync(["smoke-detach", tracked], new CheckpointApp.Runtime { Output = trackedOut });
        trackedExit.ShouldBe(ExitCodes.Invalid);
        File.ReadAllBytes(tracked).ShouldBe(trackedBytes);
        trackedOut.ToString().ShouldContain("refused: tracked");

        var foreign = Path.Combine(TempDir(), "victim.txt");
        File.WriteAllText(foreign, "FOREIGN ORIGINAL");
        var foreignBytes = File.ReadAllBytes(foreign);
        var foreignOut = new StringWriter();
        var foreignExit = await Antiphon.Checkpoints.Program.RunAsync(["smoke-detach", foreign], new CheckpointApp.Runtime { Output = foreignOut });
        foreignExit.ShouldBe(ExitCodes.Invalid);
        File.ReadAllBytes(foreign).ShouldBe(foreignBytes);
        foreignOut.ToString().ShouldContain("refused: unrecorded-existing");

        if (!OperatingSystem.IsLinux())
            return;
        var linkedRoot = TempDir();
        var real = Path.Combine(linkedRoot, "real");
        Directory.CreateDirectory(real);
        var kept = Path.Combine(real, "victim.txt");
        File.WriteAllText(kept, "LINK ORIGINAL");
        var link = Path.Combine(linkedRoot, "link");
        Directory.CreateSymbolicLink(link, real);
        try
        {
            var linkOut = new StringWriter();
            var linkExit = await Antiphon.Checkpoints.Program.RunAsync(["smoke-detach", Path.Combine(link, "victim.txt")],
                new CheckpointApp.Runtime { Output = linkOut });
            linkExit.ShouldBe(ExitCodes.Invalid);
            File.ReadAllText(kept).ShouldBe("LINK ORIGINAL");
            linkOut.ToString().ShouldContain("refused: link-component");
        }
        finally
        {
            if (Directory.Exists(link))
                Directory.Delete(link);
        }
    }

    [Test]
    public async Task stop_refuses_foreign_state_without_writing()
    {
        var root = InitGitRepo();
        var run = Path.Combine(root, "run-foreign");
        Directory.CreateDirectory(run);
        var statePath = Path.Combine(run, "state.json");
        // Supply every serialized fact so the foreign-owner guard is reached after shape validation.
        File.WriteAllText(statePath, System.Text.Json.JsonSerializer.Serialize(new RunState
        { RunId = "other-run", ToolOwner = "not-this-tool", Phase = "running" }, RunStateStore.Json));
        var original = File.ReadAllBytes(statePath);
        CheckpointFixtures.MarkRun(run, alive: false);
        var output = new StringWriter();

        var exit = await Antiphon.Checkpoints.Program.RunAsync(["stop", "--run", run, "--repo-root", root],
            new CheckpointApp.Runtime { Output = output });

        exit.ShouldBe(ExitCodes.Invalid);
        File.ReadAllBytes(statePath).ShouldBe(original);
        output.ToString().ShouldContain("refused: foreign_state");
        output.ToString().ShouldNotContain("stopped ");
    }

    [Test]
    public void cleanup_report_follows_the_directory_post_condition()
    {
        var dir = Path.Combine(TempDir(), "bin-audit");
        Directory.CreateDirectory(dir);
        var kept = SafeWrite.FormatOutputs(["bin-audit/"], [dir]);
        Directory.Exists(dir).ShouldBeTrue();
        kept.ShouldBe("outputs: refused/kept bin-audit/");
        kept.ShouldNotContain("deleted");
        Directory.Delete(dir);
        Directory.Exists(dir).ShouldBeFalse();
        SafeWrite.FormatOutputs(["bin-audit/"], [dir]).ShouldBe("outputs: deleted bin-audit/");
    }

    [Test]
    public void safe_write_refuses_tracked_linked_unrecorded_and_git_failure()
    {
        var trackedRoot = InitGitRepo();
        var tracked = Path.Combine(trackedRoot, "keep.txt");
        File.WriteAllText(tracked, "original");
        Git(trackedRoot, "add", "--", "keep.txt");
        Git(trackedRoot, "-c", "user.email=card-1199@example.invalid", "-c", "user.name=card-1199",
            "-c", "commit.gpgsign=false", "commit", "-m", "keep", "--no-verify");
        SafeWrite.Text(tracked, "changed", SafeWrite.Under(trackedRoot)).ShouldBe("tracked");
        File.ReadAllText(tracked).ShouldBe("original");

        var plain = TempDir();
        var existing = Path.Combine(plain, "keep.txt");
        File.WriteAllText(existing, "original");
        SafeWrite.Text(existing, "changed", SafeWrite.Under(plain)).ShouldBe("unrecorded-existing");
        File.ReadAllText(existing).ShouldBe("original");

        var failing = InitGitRepo();
        var victim = Path.Combine(failing, "keep.txt");
        File.WriteAllText(victim, "original");
        var failingGit = new FailingGit();
        var write = new CheckpointWrite(new(CheckpointCleanupDefaults.Context.Io, failingGit));
        write.Text(victim, "changed", write.Under(failing)).ShouldBe("git-failed");
        failingGit.Calls.ShouldBe(1);
        File.ReadAllText(victim).ShouldBe("original");

        if (!OperatingSystem.IsLinux())
            return;
        var linkedRoot = TempDir();
        var real = Path.Combine(linkedRoot, "real");
        Directory.CreateDirectory(real);
        var kept = Path.Combine(real, "keep.txt");
        File.WriteAllText(kept, "original");
        var link = Path.Combine(linkedRoot, "link");
        Directory.CreateSymbolicLink(link, real);
        try
        {
            SafeWrite.Text(Path.Combine(link, "keep.txt"), "changed", SafeWrite.Under(linkedRoot)).ShouldBe("link-component");
            File.ReadAllText(kept).ShouldBe("original");
        }
        finally
        {
            if (Directory.Exists(link))
                Directory.Delete(link);
        }
    }

    [Test]
    public async Task preflight_git_failure_exits_2_without_writing()
    {
        var root = InitGitRepo();
        var results = Path.Combine(root, "results");
        var outputDir = Path.Combine(root, "proj", "bin-audit");
        Directory.CreateDirectory(results);
        Directory.CreateDirectory(outputDir);
        var latest = Path.Combine(results, "latest");
        var dll = Path.Combine(outputDir, "App.dll");
        File.WriteAllText(latest, "original-latest");
        File.WriteAllText(dll, "dll-bytes");
        var before = new[] { latest, dll }.ToDictionary(path => path, path => (Bytes: File.ReadAllBytes(path), Mtime: File.GetLastWriteTimeUtc(path)));
        var failingGit = new FailingGit();
        var launched = 0;
        var output = new StringWriter();
        var manifest = new CheckpointManifest
        {
            ResultsRoot = "results",
            Builds = [new BuildSpec { Id = "bin-audit", Project = "proj/App.csproj", OutputPath = "bin-audit/" }],
            Checkpoints = [new CheckpointSpec { Id = "CP-1", Build = "bin-audit", Filter = "/*/*/ExampleSurfaceTests/*", MinExecuted = 1 }],
        };
        var started = await CheckpointApp.StartAsync(manifest, new RunRequest(), root, output,
            new CheckpointApp.Runtime
            {
                CleanupContext = new(CheckpointCleanupDefaults.Context.Io, failingGit),
                Launch = _ => { launched++; return 1; },
            });
        started.ExitCode.ShouldBe(ExitCodes.Invalid);
        failingGit.Calls.ShouldBeGreaterThan(0);
        launched.ShouldBe(0);
        output.ToString().ShouldContain("refused: git-failed");
        Directory.GetDirectories(results).ShouldBeEmpty();
        foreach (var (path, snapshot) in before)
        {
            File.ReadAllBytes(path).ShouldBe(snapshot.Bytes);
            File.GetLastWriteTimeUtc(path).ShouldBe(snapshot.Mtime);
        }
    }

    private sealed class FailingGit : ICheckpointGitRunner
    {
        public int Calls { get; private set; }
        public CheckpointGitResult Run(CheckpointGitRequest request)
        {
            Calls++;
            return new(1, "", "fixture git failure", false);
        }
    }

    // In process (DirectoryLink), as mklink /J writes it; no cmd.exe child (group-110 round 39).
    private static void Junction(string link, string target) =>
        DirectoryLink.TryCreate(link, target).ShouldNotBeNull("junction " + link + " -> " + target);

    private static readonly OutputCustody.Window CustodyWindow = new(
        DateTimeOffset.FromUnixTimeSeconds(1_000), DateTimeOffset.FromUnixTimeSeconds(2_000), 1654);

    private static OutputCustody.Entry InWindow(ushort mode = 0x81A4) => new(mode, 1, 1654, 7, 4,
        DateTimeOffset.FromUnixTimeSeconds(1_500), DateTimeOffset.FromUnixTimeSeconds(1_500));

    private string InitGitRepo()
    {
        var root = TempDir();
        Git(root, "init", "-b", "card1199");
        return root;
    }

    private void CommitAll(string root)
    {
        Git(root, "add", "-A");
        Git(root, "-c", "user.email=card-1199@example.invalid", "-c", "user.name=card-1199",
            "-c", "commit.gpgsign=false", "commit", "-m", "fixture", "--no-verify");
    }

    private static void WriteProject(string root, string relative, string xml)
    {
        var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, xml);
    }

    private static CheckpointManifest ProbeManifest(string project, string output) => new()
    {
        ResultsRoot = "results",
        Builds = [new BuildSpec { Id = output, Project = project, OutputPath = output + "/" }],
        Checkpoints = [new CheckpointSpec { Id = "CP-1", After = ["S1"], Build = output, Filter = "/*/*/Unused/*", MinExecuted = 1 }],
    };

    // Fixture setup: the common setup commands run in process (FixtureGitInProcess), anything else in a git child.
    private static void Git(string root, params string[] args)
    {
        if (FixtureGitInProcess.TryRun(root, args) is null)
            CheckpointFixtureProcess.Git(root, args);
    }

    private string Tree()
    {
        var root = TempDir();
        Git(root, "init", "-q", "-b", "card1199");
        SafeWrite.Require(SafeWrite.CreateFreshDirectory(Path.Combine(root, "bin-c723a"), SafeWrite.Under(root)));
        Directory.CreateDirectory(Path.Combine(root, "src"));
        SafeWrite.Require(SafeWrite.CreateFreshDirectory(Path.Combine(root, "src/bin-c723a"), SafeWrite.Under(root)));
        Write(root, "bin-c723a", "out.dll");
        Write(root, Path.Combine("src", "bin-c723a"), "out.dll");
        SafeWrite.Require(OwnedOutputLedger.Seal(Path.Combine(root, "bin-c723a")));
        SafeWrite.Require(OwnedOutputLedger.Seal(Path.Combine(root, "src/bin-c723a")));
        Write(root, "bin-foreign", "keep.txt");
        Write(root, "obj", "keep.o");
        Write(root, "workspace", "keep.txt");
        Write(root, "bin", "keep.dll");
        return root;
    }

    private static void Write(string root, string dir, string file)
    {
        var path = Path.Combine(root, dir);
        Directory.CreateDirectory(path);
        if (SafeWrite.WasCreated(path)) SafeWrite.Require(SafeWrite.Text(Path.Combine(path, file), "x", SafeWrite.Under(path)));
        else File.WriteAllText(Path.Combine(path, file), "x");
    }
}
