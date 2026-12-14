using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

// Detect only: the build's resulting bytes and index must survive the row verb (scripts/run-checkpoint.ps1's body since
// unit 20). Each row guards against automatic restore/delete or a false preservation claim.
// Group-110 (2026-12-14): the build is scripted below ProcessDriver (ScriptedBuildProcessFactory), so the confinement,
// settlement and receipts still run; the shape's mutation, once a classic target's Exec (sh, or mutate-shape.ps1 on
// Windows), is the same operations in C#, with index changes through the fixture's isolated git CLI. No dotnet child
// remains, only fixture and tool git, hence the git lane. The real strict SDK row is
// CheckpointTrackedBaselineTests.fresh_checkout_run_executes_a_test.
[Category("Unit")]
[Category("Slow")]
[ParallelLimiter<CheckpointGitSpawnLimit>]
public sealed class CheckpointShapeConflictTests : CheckpointTestBase
{
    private const string OutputPath = "bin-probe/";
    private const string TrackedBytes = "TRACKED-ORIGINAL";
    private CheckpointFixtureGitEnvironment _git = null!;

    [Test]
    [Timeout(240_000)]
    public Task shape_directory_on_file(CancellationToken cancellationToken)
    {
        return AssertShapeAsync("directory-on-file", cancellationToken);
    }

    [Test]
    [Timeout(240_000)]
    public Task shape_file_on_directory(CancellationToken cancellationToken)
    {
        return AssertShapeAsync("file-on-directory", cancellationToken);
    }

    [Test]
    [Timeout(240_000)]
    public Task shape_symlink_on_file(CancellationToken cancellationToken)
    {
        return AssertShapeAsync("symlink-on-file", cancellationToken);
    }

    [Test]
    [Timeout(120_000)]
    public Task shape_untracked_descendant(CancellationToken cancellationToken) =>
        AssertShapeAsync("untracked-descendant", cancellationToken);

    [Test]
    [Timeout(120_000)]
    public Task shape_ignored_descendant(CancellationToken cancellationToken) =>
        AssertShapeAsync("ignored-descendant", cancellationToken);

    [Test]
    [Timeout(120_000)]
    public Task shape_staged_untracked(CancellationToken cancellationToken) =>
        AssertShapeAsync("staged-untracked", cancellationToken);

    [Test]
    [Timeout(120_000)]
    public Task shape_modified_tracked(CancellationToken cancellationToken) =>
        AssertShapeAsync("modified-tracked", cancellationToken);

    [Test]
    [Timeout(240_000)]
    public Task shape_deleted_tracked(CancellationToken cancellationToken) =>
        AssertShapeAsync("deleted-tracked", cancellationToken);

    [Test]
    [Timeout(240_000)]
    public Task shape_clean_build(CancellationToken cancellationToken) =>
        AssertShapeAsync("clean-build", cancellationToken);

    [Test]
    [Timeout(120_000)]
    public Task shape_regular_user_move(CancellationToken cancellationToken) =>
        AssertShapeAsync("regular-user-move", cancellationToken);

    [Test]
    [Timeout(120_000)]
    public Task shape_deleted_untracked(CancellationToken cancellationToken) =>
        AssertShapeAsync("deleted-untracked", cancellationToken);

    [Test]
    [Timeout(120_000)]
    public Task shape_changed_untracked(CancellationToken cancellationToken) =>
        AssertShapeAsync("changed-untracked", cancellationToken);

    [Test]
    [Timeout(120_000)]
    public Task shape_existing_stamp(CancellationToken cancellationToken) =>
        AssertShapeAsync("existing-stamp", cancellationToken);

    [Test]
    [Timeout(120_000)]
    public Task shape_existing_output_file(CancellationToken cancellationToken) =>
        AssertShapeAsync("existing-output-file", cancellationToken);

    [Test]
    [Timeout(120_000)]
    public Task shape_existing_output_directory(CancellationToken cancellationToken) =>
        AssertShapeAsync("existing-output-directory", cancellationToken);

    [Test]
    [Timeout(120_000)]
    public Task shape_existing_output_symlink(CancellationToken cancellationToken) =>
        AssertShapeAsync("existing-output-symlink", cancellationToken);

    // The sampled mutation fixtures omit the SDK import. The clean-build fixture includes it.
    [Test]
    [Timeout(120_000)]
    public void shape_fixture_sdk_project_text_count()
    {
        var modified = File.ReadAllText(Path.Combine(BeginRepo("modified-tracked"), "App", "App.csproj"));
        var deleted = File.ReadAllText(Path.Combine(BeginRepo("deleted-tracked"), "App", "App.csproj"));
        var clean = File.ReadAllText(Path.Combine(BeginRepo("clean-build"), "App", "App.csproj"));
        var sdk = new[] { modified, deleted }.Count(text => text.Contains("Microsoft.NET.Sdk", StringComparison.Ordinal));
        sdk.ShouldBe(0);
        modified.Contains("DefaultTargets=\"Build\"", StringComparison.Ordinal).ShouldBeTrue();
        deleted.Contains("DefaultTargets=\"Build\"", StringComparison.Ordinal).ShouldBeTrue();
        clean.Contains("Microsoft.NET.Sdk", StringComparison.Ordinal).ShouldBeTrue();
    }

    private async Task AssertShapeAsync(string shape, CancellationToken cancellationToken)
    {
        string? root = null;
        try
        {
            root = BeginRepo(shape);
            PlaceUser(root, shape);
            var head = GitOut(root, "rev-parse", "HEAD").Trim();
            var row = await RunToolAsync(root, shape + "-tool", shape, cancellationToken);
            var receipt = ReadReceipt(Path.Combine(root, ".antiphon/tool-results"), shape + "-tool", row.Exit, head);
            if (receipt.Exit == 2)
            {
                // The receipt the row wrote is refused by the validate verb (validate-checkpoint-receipt.ps1's body since unit 20).
                var validation = await ValidateReceiptAsync(
                    Directory.GetFiles(Path.Combine(root, ".antiphon/tool-results"), "report.json", SearchOption.AllDirectories).Single(), head);
                validation.Exit.ShouldBe(2, validation.Output);
                validation.Output.ShouldContain("CHECKPOINT SOURCE INVALID reason=");
            }
            var note = Judge(shape, row, root, receipt);
            note.ShouldBe("ok", "row: " + note + "\n--- row output ---\n" + row.Output + "\nreceiptExit=" + receipt.Exit + "\n" + receipt.Output);
        }
        finally
        {
            using var phase = TestTiming.BeginPhase(TestPhaseKind.FixtureTeardown, "shape-links");
            // ContainedCleanup refuses a linked root. The assertion already observed the link.
            if (shape == "existing-output-symlink" && root is not null)
                new DirectoryInfo(Path.Combine(root, "App/bin-probe")).Delete();
            if (shape == "symlink-on-file" && root is not null)
            {
                var link = new FileInfo(Path.Combine(root, "tracked.txt"));
                if (link.LinkTarget is not null)
                    link.Delete();
            }
        }
    }

    private string Judge(string shape, RunResult result, string root, RunResult? receipt)
    {
        using var phase = TestTiming.BeginPhase(TestPhaseKind.OurCode, "shape-judge");
        var output = result.Output;
        switch (shape)
        {
            case "directory-on-file":
                if (!Directory.Exists(Path.Combine(root, "tracked.txt"))) return "replacement-directory-missing";
                if (Directory.Exists(Path.Combine(root, "user-dir"))) return "directory-move-source-still-present";
                if (File.ReadAllText(Path.Combine(root, "tracked.txt/unstaged.txt")) != "USER-UNSTAGED") return "unstaged-bytes-lost";
                if (GitOut(root, "ls-files", "--", "tracked.txt/secret.txt").Trim().Length == 0) return "staged-index-changed";
                if (GitOut(root, "show", ":tracked.txt/secret.txt") != "USER-SECRET") return "staged-secret-bytes-changed";
                if (GitOut(root, "ls-files", "--", "tracked.txt").Split('\n').Any(x => x.TrimEnd('\r') == "tracked.txt")) return "old-file-index-entry-retained";
                if (GitOut(root, "ls-files", "--", "tracked.txt/unstaged.txt").Trim().Length != 0) return "unstaged-index-changed";
                return WithMutationMarker(root, FinishConflict(ConflictFile(result, Path.Combine(root, "tracked.txt", "secret.txt"), "USER-SECRET", "tracked.txt", output), receipt));
            case "file-on-directory":
                if (!File.Exists(Path.Combine(root, "dir"))) return "replacement-file-missing";
                if (File.Exists(Path.Combine(root, "payload.dat"))) return "file-move-source-still-present";
                if (GitOut(root, "ls-files", "--", "dir").Trim() != "dir") return "replacement-index-entry-missing-or-old-entry-retained";
                if (GitOut(root, "show", ":dir") != "USER-FILE") return "staged-replacement-bytes-changed";
                return WithMutationMarker(root, FinishConflict(ConflictFile(result, Path.Combine(root, "dir"), "USER-FILE", "dir/a.txt", output), receipt));
            case "symlink-on-file":
            {
                var link = new FileInfo(Path.Combine(root, "tracked.txt"));
                if (link.LinkTarget is null || !link.LinkTarget.Replace('\\', '/').EndsWith("link-target.txt", StringComparison.Ordinal))
                    return "symlink-lost exit=" + result.Exit + " target=" + (link.LinkTarget ?? "<none>");
                var target = Path.Combine(root, "link-target.txt");
                if (!File.Exists(target) || Encoding.ASCII.GetString(File.ReadAllBytes(target)) != "LINK-BYTES")
                    return "link-target-lost";
                if (GitOut(root, "ls-files", "--", "tracked.txt").Trim() != "tracked.txt") return "link-index-entry-missing";
                return WithMutationMarker(root, FinishConflict(ConflictText(result, "tracked.txt", output), receipt));
            }
            case "untracked-descendant":
                return WithMutationMarker(root, FinishConflict(ConflictFile(result, Path.Combine(root, "tracked.txt", "user.txt"), "USER-UNTRACKED", "tracked.txt", output), receipt));
            case "ignored-descendant":
                return WithMutationMarker(root, FinishConflict(ConflictFile(result, Path.Combine(root, "tracked.txt", "user.dat"), "USER-IGNORED", "tracked.txt", output), receipt));
            case "staged-untracked":
            {
                var full = Path.Combine(root, "user-keep.txt");
                if (!File.Exists(full) || Encoding.ASCII.GetString(File.ReadAllBytes(full)) != "USER-KEEP")
                    return "missing-or-changed exit=" + result.Exit;
                if (GitOut(root, "ls-files", "--", "user-keep.txt").Trim().Length == 0)
                    return "index-was-modified";
                if (result.Exit != 2)
                    return "exit=" + result.Exit;
                if (!output.Contains("refused: tampered", StringComparison.Ordinal))
                    return "no-tamper";
                if (!output.Contains("TAMPERED user-keep.txt", StringComparison.Ordinal))
                    return "no-path";
                if (output.Contains("lossless", StringComparison.Ordinal) || output.Contains("restored", StringComparison.Ordinal))
                    return "false-preservation-claim";
                if (output.Contains("buildSource=verified", StringComparison.Ordinal))
                    return "verified";
                return Receipt(receipt);
            }
            case "modified-tracked":
            case "deleted-tracked":
            {
                var full = Path.Combine(root, "tracked.txt");
                if (shape == "modified-tracked" && (!File.Exists(full) || File.ReadAllText(full) != "MUTATED"))
                    return "tool-rewrote-build-bytes exit=" + result.Exit;
                if (shape == "deleted-tracked" && File.Exists(full))
                    return "tool-recreated-deleted-file";
                if (result.Exit != 2)
                    return "exit=" + result.Exit;
                if (!output.Contains("refused: tampered", StringComparison.Ordinal))
                    return "no-tamper";
                if (!output.Contains("TAMPERED tracked.txt", StringComparison.Ordinal))
                    return "no-path";
                if (output.Contains("lossless", StringComparison.Ordinal) || output.Contains("restored", StringComparison.Ordinal))
                    return "false-preservation-claim";
                if (output.Contains("buildSource=verified", StringComparison.Ordinal))
                    return "verified";
                return WithMutationMarker(root, Receipt(receipt));
            }
            case "deleted-untracked":
            case "changed-untracked":
            {
                if (shape == "deleted-untracked" && File.Exists(Path.Combine(root, "user-move.txt"))) return "tool-recreated-user-file";
                if (shape == "changed-untracked" && File.ReadAllText(Path.Combine(root, "user-move.txt")) != "CHANGED-USER") return "tool-rewrote-user-file";
                var tracked = Path.Combine(root, "tracked.txt");
                if (!File.Exists(tracked) || Encoding.ASCII.GetString(File.ReadAllBytes(tracked)) != "MUTATED")
                    return "tracked-not-mutated";
                return WithMutationMarker(root, FinishConflict(ConflictText(result, "user-move.txt", output), receipt));
            }
            case "regular-user-move":
                if (File.Exists(Path.Combine(root, "user-move.txt")))
                    return "move-source-still-present";
                return WithMutationMarker(root, FinishConflict(ConflictFile(result, Path.Combine(root, "tracked.txt"), "USER-MOVED", "tracked.txt", output), receipt));
            case "existing-stamp":
            case "existing-output-file":
            case "existing-output-directory":
            case "existing-output-symlink":
            {
                var file = shape == "existing-stamp" ? "checkpoint-build-source.json" : "App.dll";
                if (shape != "existing-output-directory" && (!File.Exists(Path.Combine(root, "App", "bin-probe", file)) || File.ReadAllText(Path.Combine(root, "App", "bin-probe", file)) != "USER-OUTPUT"))
                    return "pre-existing-output-missing-or-changed";
                if (File.ReadAllText(Path.Combine(root, "tracked.txt")) != TrackedBytes) return "build-changed-source-on-collision";
                var reason = shape == "existing-stamp" ? "pre-existing-build-source" : shape == "existing-output-symlink" ? "reparse-point" : "pre-existing-output";
                var namedRefusal = output.Contains("refused: " + reason, StringComparison.Ordinal)
                    || shape == "existing-output-symlink" && output.Contains("refused: link-component", StringComparison.Ordinal);
                if (result.Exit != 2 || !namedRefusal) return "collision-not-refused-with-reason " + reason;
                if (File.Exists(Path.Combine(root, ".antiphon", "c1199-mutation-reached.txt"))) return "mutation-marker-present";
                if (shape == "existing-output-symlink" && new DirectoryInfo(Path.Combine(root, "App/bin-probe")).LinkTarget is null) return "output-link-changed";
                if (output.Contains("Build succeeded", StringComparison.Ordinal)) return "build-ran-on-collision";
                if (output.Contains("lossless", StringComparison.Ordinal) || output.Contains("restored", StringComparison.Ordinal)) return "false-preservation-claim";
                return Receipt(receipt);
            }
            case "clean-build":
            {
                var side = Path.Combine(root, "side.txt");
                var keep = Path.Combine(root, "keep.txt");
                if (!File.Exists(side) || Encoding.ASCII.GetString(File.ReadAllBytes(side)) != "SIDE-KEEP")
                    return "side-changed";
                if (!File.Exists(keep) || Encoding.ASCII.GetString(File.ReadAllBytes(keep)) != "KEEP")
                    return "keep-changed";
                if (result.Exit != 0)
                    return "exit=" + result.Exit;
                if (output.Contains("refused: tampered", StringComparison.Ordinal)
                    || output.Contains("refused: dirty-tracked", StringComparison.Ordinal)
                    || output.Contains("lossless", StringComparison.Ordinal))
                    return "unexpected-refusal";
                if (!output.Contains("executed=1", StringComparison.Ordinal))
                    return "not-executed";
                return "ok";
            }
            default:
                return "unknown-shape";
        }
    }

    private static string ConflictFile(RunResult result, string path, string expected, string listed, string output)
    {
        if (!File.Exists(path))
            return "missing exit=" + result.Exit;
        if (Encoding.ASCII.GetString(File.ReadAllBytes(path)) != expected)
            return "bytes-changed exit=" + result.Exit;
        return ConflictText(result, listed, output);
    }

    private static string ConflictText(RunResult result, string listed, string output)
    {
        if (result.Exit != 2)
            return "exit=" + result.Exit;
        if (!output.Contains("refused: tampered", StringComparison.Ordinal))
            return "no-tamper";
        if (!output.Contains(listed, StringComparison.Ordinal))
            return "no-path";
        if (!output.Contains("manual restore required", StringComparison.Ordinal))
            return "no-manual";
        if (output.Contains("lossless", StringComparison.Ordinal) || output.Contains("restored", StringComparison.Ordinal))
            return "claimed-lossless";
        if (output.Contains("buildSource=verified", StringComparison.Ordinal))
            return "verified";
        return "ok";
    }

    private static string FinishConflict(string note, RunResult? receipt) =>
        note == "ok" ? Receipt(receipt) : note;

    private static string WithMutationMarker(string root, string note)
    {
        if (note != "ok") return note;
        return File.Exists(Path.Combine(root, ".antiphon", "c1199-mutation-reached.txt"))
            ? "ok"
            : "mutation-marker-absent";
    }

    // F3 control: removing the emitted receipt must not qualify a negative validation.
    [Test]
    public void missing_receipt_is_not_negative_success() { Receipt(null).ShouldNotBe("ok"); }

    private static string Receipt(RunResult? receipt)
    {
        if (receipt is null) return "receipt-missing";
        return receipt.Exit == 2 && receipt.Output == "source_ineligible" ? "ok" : "receipt-invalid: " + receipt.Output;
    }

    private static RunResult ReadReceipt(string directory, string name, int expectedExit, string head)
    {
        using var phase = TestTiming.BeginPhase(TestPhaseKind.OurCode, "shape-receipt");
        var path = name.EndsWith("-tool", StringComparison.Ordinal)
            ? Directory.GetFiles(directory, "report.json", SearchOption.AllDirectories).SingleOrDefault()
            : Path.Combine(directory, "source.json");
        if (path is null || !File.Exists(path)) return new RunResult(66, "receipt missing");
        if (!File.Exists(Path.Combine(Path.GetDirectoryName(path)!, ".checkpoint-output-owner.json"))) return new RunResult(66, "receipt directory not freshly owned");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var receipt = doc.RootElement;
        var source = name.EndsWith("-tool", StringComparison.Ordinal) ? receipt.GetProperty("source") : receipt;
        if (source.GetProperty("start").GetProperty("commit").GetString() != head) return new RunResult(66, "receipt source mismatch");
        if (receipt.GetProperty("exitCode").GetInt32() != expectedExit) return new RunResult(66, "receipt exit mismatch");
        if (name.EndsWith("-tool", StringComparison.Ordinal))
        {
            if (expectedExit == 2)
            {
                if (receipt.GetProperty("verdict").GetString() != "INVALID" || receipt.GetProperty("reason").GetString() != "source_ineligible") return new RunResult(66, "receipt verdict mismatch");
                var model = JsonSerializer.Deserialize<Antiphon.Checkpoints.ReportModel>(File.ReadAllText(path), Antiphon.Checkpoints.ReportWriter.Json)!;
                // A failed run is rejected before source eligibility (CARD-1370).
                // Keep both contracts: the tampered source cannot qualify, and the
                // complete failed report must retain its higher-priority refusal.
                if (Antiphon.Checkpoints.ReportValidator.IsSourceEligible(model.Source, head)) return new RunResult(66, "tampered source qualified");
                if (Antiphon.Checkpoints.ReportValidator.Validate(model, head, [name]) != "report_failed") return new RunResult(66, "negative qualification mismatch");
            }
            if (!receipt.GetProperty("runId").GetString()!.StartsWith(name + "-", StringComparison.Ordinal)
                || receipt.GetProperty("rows")[0].GetProperty("id").GetString() != name)
                return new RunResult(66, "receipt identity mismatch");
        }
        else if (receipt.GetProperty("name").GetString() != name) return new RunResult(66, "receipt identity mismatch");
        return new RunResult(expectedExit, expectedExit == 2 ? "source_ineligible" : "valid");
    }

    private string BeginRepo(string shape)
    {
        using var phase = TestTiming.BeginPhase(TestPhaseKind.FixtureSetup, "shape-repository");
        var scope = TempDir();
        var root = Path.Combine(scope, "repo");
        Directory.CreateDirectory(root);
        _git = CheckpointFixtureGitEnvironment.Create(Path.Combine(scope, "git-isolation"));
        Git(root, "init", "-b", "card1199"); // core.autocrlf=false too (CheckpointFixtureGitEnvironment.Git)
        var ignore = "bin-*/\nobj/\n.antiphon/\n.checkpoint-test-root.json\n";
        if (shape == "ignored-descendant")
            ignore += "user.dat\n";
        Write(root, ".gitignore", ignore);
        if (shape == "clean-build")
        {
            Write(root, "App/App.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net9.0</TargetFramework>
                    <ImplicitUsings>disable</ImplicitUsings>
                    <Nullable>disable</Nullable>
                    <AppendTargetFrameworkToOutputPath>false</AppendTargetFrameworkToOutputPath>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="TUnit" Version="1.44.0" />
                  </ItemGroup>
                </Project>
                """);
            Write(root, "App/ShapeCleanProbe.cs", """
                public sealed class ShapeCleanProbe
                {
                    [TUnit.Core.Test]
                    public void one() { }
                }
                """);
            Write(root, "keep.txt", "KEEP");
        }
        else if (shape == "file-on-directory")
        {
            WriteProject(root);
            Write(root, "dir/a.txt", TrackedBytes);
        }
        else
        {
            if (!Mutations.Contains(shape))
                throw new InvalidOperationException(shape);
            WriteProject(root);
            Write(root, "tracked.txt", TrackedBytes);
        }

        Commit(root);
        return root;
    }

    private static void PlaceUser(string root, string shape)
    {
        using var phase = TestTiming.BeginPhase(TestPhaseKind.Filesystem, "shape-user-inputs");
        switch (shape)
        {
            case "directory-on-file":
                Write(root, "user-dir/secret.txt", "USER-SECRET");
                Write(root, "user-dir/unstaged.txt", "USER-UNSTAGED");
                break;
            case "file-on-directory":
                Write(root, "payload.dat", "USER-FILE");
                break;
            case "symlink-on-file":
                Write(root, "link-target.txt", "LINK-BYTES");
                break;
            case "untracked-descendant":
                Write(root, "user-dir/user.txt", "USER-UNTRACKED");
                break;
            case "ignored-descendant":
                Write(root, "user-dir/user.dat", "USER-IGNORED");
                break;
            case "staged-untracked":
                Write(root, "user-keep.txt", "USER-KEEP");
                break;
            case "deleted-untracked":
            case "changed-untracked":
            case "regular-user-move":
                Write(root, "user-move.txt", "USER-MOVED");
                break;
            case "existing-stamp":
                Write(root, "App/bin-probe/checkpoint-build-source.json", "USER-OUTPUT");
                break;
            case "existing-output-file":
                Write(root, "App/bin-probe/App.dll", "USER-OUTPUT");
                break;
            case "existing-output-directory":
                Directory.CreateDirectory(Path.Combine(root, "App/bin-probe"));
                break;
            case "existing-output-symlink":
                Write(root, "outside/App.dll", "USER-OUTPUT");
                Directory.CreateSymbolicLink(Path.Combine(root, "App/bin-probe"), Path.Combine(root, "outside"));
                break;
            case "clean-build":
                Write(root, "side.txt", "SIDE-KEEP");
                break;
        }
    }

    private static readonly HashSet<string> Mutations =
    [
        "directory-on-file", "symlink-on-file", "untracked-descendant", "ignored-descendant", "staged-untracked",
        "modified-tracked", "deleted-tracked", "regular-user-move", "deleted-untracked", "changed-untracked",
        "existing-stamp", "existing-output-file", "existing-output-directory", "existing-output-symlink",
    ];

    private void WriteProject(string root)
    {
        // The mutation is the build. A classic project, without the Microsoft.NET.Sdk import; the scripted build
        // (MutateAsBuild) performs its target: the reached marker, then the shape's mutation that the Exec ran.
        // clean-build stays on the SDK because it executes a test.
        var xml = """
            <Project DefaultTargets="Build" xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
              <Target Name="Restore" />
              <Target Name="Build">
                <MakeDir Directories="__ROOT__/.antiphon" />
                <WriteLinesToFile File="__ROOT__/.antiphon/c1199-mutation-reached.txt" Lines="reached" Overwrite="true" />
              </Target>
            </Project>
            """;
        xml = xml.Replace("__ROOT__", XmlAttr(root), StringComparison.Ordinal);
        Write(root, "App/App.csproj", xml);
        Write(root, "App/Marker.cs", "namespace App; public static class Marker { public static int Value => 1; }\n");
    }

    private static string XmlAttr(string value) =>
        value.Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal);

    private void Commit(string root)
    {
        Git(root, "add", "-A");
        Git(root, "-c", "user.email=card-1199@example.invalid", "-c", "user.name=card-1199",
            "-c", "commit.gpgsign=false", "commit", "-m", "fixture", "--no-verify");
    }

    private async Task<RunResult> RunToolAsync(string root, string name, string shape, CancellationToken cancellationToken)
    {
        using var phase = TestTiming.BeginPhase(TestPhaseKind.OurCode, "shape-tool-checkpoint");
        var filter = shape == "clean-build" ? "/*/*/ShapeCleanProbe/*" : "/*/*/Unused/*";
        var min = shape == "clean-build" ? "1" : "1";
        var output = new StringWriter();
        var factory = new ScriptedBuildProcessFactory
        {
            Build = child => shape == "clean-build" ? child.StandardBuild() : MutateAsBuild(child, root, shape),
            Run = ScriptedBuildProcessFactory.Passing("ShapeCleanProbe.one"),
        };
        var exit = await Antiphon.Checkpoints.Program.RunAsync(
        [
            "row", "--repo-root", root, "--slots", "off", "--strict-source",
            "--name", name, "--project", "App/App.csproj",
            "--output-path", OutputPath, "--filter", filter,
            "--results-root", ".antiphon/tool-results", "--min-executed", min,
        ], factory.ToolRuntime(_git, output));
        cancellationToken.ThrowIfCancellationRequested();
        return new RunResult(exit, output.ToString());
    }

    // The classic Build target: MakeDir and WriteLinesToFile of the reached marker, then the Exec, reproduced from
    // the Windows mutate-shape.ps1 (with its precondition checks) and the POSIX command it stood for. A failed
    // precondition or operation fails the build (exit 1), as the throwing script failed the Exec.
    private int MutateAsBuild(ScriptedChild child, string root, string shape)
    {
        var tracked = Path.Combine(root, "tracked.txt");
        var userDir = Path.Combine(root, "user-dir");
        var userMove = Path.Combine(root, "user-move.txt");
        void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }
        void Git(params string[] args) => ScriptedBuildProcessFactory.FixtureGitCli(_git, root, args);
        void Ascii(string path, string text) => File.WriteAllBytes(path, Encoding.ASCII.GetBytes(text));
        void ReplaceTrackedWithUserDir()
        {
            Require(File.Exists(tracked), "tracked.txt missing");
            File.Delete(tracked);
            Require(Directory.Exists(userDir), "user-dir missing");
            Directory.Move(userDir, tracked);
        }

        Directory.CreateDirectory(Path.Combine(root, ".antiphon"));
        child.Write(Path.Combine(root, ".antiphon", "c1199-mutation-reached.txt"), "reached" + Environment.NewLine);
        try
        {
            switch (shape)
            {
                case "directory-on-file":
                    ReplaceTrackedWithUserDir();
                    Git("add", "-A", "--", "tracked.txt");
                    Git("restore", "--staged", "--", "tracked.txt/unstaged.txt");
                    break;
                case "file-on-directory":
                {
                    var directory = Path.Combine(root, "dir");
                    var payload = Path.Combine(root, "payload.dat");
                    Require(Directory.Exists(directory), "fixture dir missing");
                    Require(File.Exists(payload), "payload.dat missing");
                    Directory.Delete(directory, recursive: true);
                    File.Move(payload, directory);
                    Require(!File.Exists(payload), "move left payload.dat");
                    Git("add", "-A", "--", "dir");
                    break;
                }
                case "symlink-on-file":
                {
                    Require(File.Exists(tracked), "tracked.txt missing before link");
                    File.Delete(tracked);
                    FileSystemInfo link;
                    try { link = File.CreateSymbolicLink(tracked, "link-target.txt"); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        throw new InvalidOperationException("file-symlink-prerequisite: native file-link creation required; on Windows enable"
                            + " Developer Mode or grant symbolic-link privilege: " + ex.Message, ex);
                    }
                    Require(link.LinkTarget == "link-target.txt", "file-symlink-prerequisite: real file link missing");
                    Git("add", "--", "tracked.txt");
                    break;
                }
                case "untracked-descendant":
                case "ignored-descendant":
                    ReplaceTrackedWithUserDir();
                    break;
                case "staged-untracked":
                    Git("add", "--", "user-keep.txt");
                    break;
                case "modified-tracked":
                case "existing-stamp":
                case "existing-output-file":
                case "existing-output-directory":
                case "existing-output-symlink":
                    Ascii(tracked, "MUTATED");
                    break;
                case "deleted-tracked":
                    Require(File.Exists(tracked), "tracked.txt missing before delete");
                    File.Delete(tracked);
                    Require(!File.Exists(tracked), "tracked.txt still exists");
                    break;
                case "regular-user-move":
                    Require(File.Exists(userMove), "user-move.txt missing");
                    File.Move(userMove, tracked, overwrite: true);
                    Require(!File.Exists(userMove), "move left the source");
                    break;
                case "deleted-untracked":
                    Require(File.Exists(userMove), "user-move.txt missing");
                    File.Delete(userMove);
                    Require(!File.Exists(userMove), "user-move.txt still exists");
                    Ascii(tracked, "MUTATED");
                    break;
                case "changed-untracked":
                    Ascii(userMove, "CHANGED-USER");
                    Ascii(tracked, "MUTATED");
                    break;
                default:
                    throw new InvalidOperationException("Unknown shape: " + shape);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return child.Failed("MSB3073: the shape mutation exited 1: " + ex.Message);
        }
        return child.Succeeded();
    }

    private static async Task<RunResult> ValidateReceiptAsync(string receipt, string head)
    {
        var output = new StringWriter();
        var exit = await Antiphon.Checkpoints.Program.RunAsync(["validate", "--evidence", receipt, "--expected-source-sha", head],
            new Antiphon.Checkpoints.CheckpointApp.Runtime { Output = output });
        return new RunResult(exit, output.ToString());
    }

    private static void Write(string root, string relative, string content)
    {
        var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Encoding.ASCII.GetBytes(content));
    }

    private string GitOut(string root, params string[] args)
    {
        using var phase = TestTiming.BeginPhase(TestPhaseKind.ProcessWait, "shape-git");
        return _git.Git(root, args);
    }

    private void Git(string root, params string[] args) => _ = GitOut(root, args);

    internal sealed record RunResult(int Exit, string Output);
}
