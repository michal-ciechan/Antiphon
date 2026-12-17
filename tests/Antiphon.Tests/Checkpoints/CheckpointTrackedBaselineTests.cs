using System.Diagnostics;
using System.Text;
using Antiphon.Checkpoints;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

// Builds through the row verb (scripts/run-checkpoint.ps1's body since unit 20) must detect changes and preserve
// resulting user bytes and index. Group-110 (2026-12-14): the tool-logic cases script the build below ProcessDriver
// (ScriptedBuildProcessFactory: Prepare, Settle and the receipts still run) and perform the build's effect in C#;
// fresh_checkout_run_executes_a_test (the strict-mode SDK and TUnit row) and transitive_reference_tampering_is_reported
// (a real referenced-project OutputPath escape) keep real builds as the MSBuild contracts, in
// CheckpointTrackedBaselineBuildContractTests (the checkpoint contracts suite, group-110 round 16).
[Category("Unit")]
[ParallelLimiter<CheckpointToolSpawnLimit>]
public sealed class CheckpointTrackedBaselineTests : CheckpointTrackedBaselineFixture
{
    [Test]
    [Timeout(60_000)]
    public async Task local_output_property_tampering_is_reported(CancellationToken cancellationToken)
    {
        var root = BeginRepo();
        Write(root, "App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk" TreatAsLocalProperty="OutputPath">
              <PropertyGroup>
                <TargetFramework>net9.0</TargetFramework>
                <AppendTargetFrameworkToOutputPath>false</AppendTargetFrameworkToOutputPath>
                <OutputPath>legacy/</OutputPath>
              </PropertyGroup>
            </Project>
            """);
        Write(root, "App/Marker.cs", "namespace App; public static class Marker { public static int Value => 1; }\n");
        var victim = Plant(root, "App/legacy/App.dll");
        // The project's local OutputPath escapes the confinement: the build writes its assembly over the tracked file.
        await AssertDetectedAsync(root, "local-output", victim, cancellationToken, WritesAssembly(victim));
    }

    [Test]
    [Timeout(60_000)]
    public async Task intermediate_output_path_tampering_is_reported(CancellationToken cancellationToken)
    {
        var root = BeginRepo();
        Write(root, "App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net9.0</TargetFramework>
                <AppendTargetFrameworkToOutputPath>false</AppendTargetFrameworkToOutputPath>
                <IntermediateOutputPath>generated/</IntermediateOutputPath>
              </PropertyGroup>
            </Project>
            """);
        Write(root, "App/Marker.cs", "namespace App; public static class Marker { public static int Value => 1; }\n");
        var victim = Plant(root, "App/generated/App.AssemblyInfo.cs");
        // The project's IntermediateOutputPath escapes the confinement: the build regenerates the tracked AssemblyInfo.
        await AssertDetectedAsync(root, "intermediate", victim, cancellationToken, new ScriptedBuildProcessFactory
        {
            Build = child =>
            {
                child.Write(victim.FullPath, "[assembly: System.Reflection.AssemblyVersionAttribute(\"1.0.0.0\")]\n");
                return child.StandardBuild();
            },
        });
    }

    [Test]
    [Timeout(60_000)]
    public async Task generated_target_file_tampering_is_reported(CancellationToken cancellationToken)
    {
        var root = BeginRepo();
        Write(root, "App/App.csproj", """
            <Project DefaultTargets="Build" xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
              <Target Name="Restore" />
              <Target Name="Build">
                <WriteLinesToFile File="$(MSBuildProjectDirectory)/GeneratedVersion.txt" Lines="generated version 1" Overwrite="true" />
              </Target>
            </Project>
            """);
        Write(root, "App/Marker.cs", "namespace App; public static class Marker { public static int Value => 1; }\n");
        var victim = Plant(root, "App/GeneratedVersion.txt");
        // The classic target's WriteLinesToFile over the tracked file; a classic build writes nothing to the output folder.
        await AssertDetectedAsync(root, "generated", victim, cancellationToken, new ScriptedBuildProcessFactory
        {
            Build = child =>
            {
                child.Write(victim.FullPath, "generated version 1" + Environment.NewLine);
                return child.Succeeded();
            },
        });
    }

    [Test]
    [Timeout(60_000)]
    public async Task imported_props_reference_tampering_is_reported(CancellationToken cancellationToken)
    {
        var root = BeginRepo();
        Write(root, "Lib/Lib.csproj", """
            <Project Sdk="Microsoft.NET.Sdk" TreatAsLocalProperty="OutputPath">
              <PropertyGroup>
                <TargetFramework>net9.0</TargetFramework>
                <AppendTargetFrameworkToOutputPath>false</AppendTargetFrameworkToOutputPath>
                <OutputPath>legacy/</OutputPath>
              </PropertyGroup>
            </Project>
            """);
        Write(root, "Lib/Marker.cs", "namespace Lib; public static class Marker { public static int Value => 7; }\n");
        Write(root, "App/References.props", """
            <Project>
              <ItemGroup>
                <ProjectReference Include="../Lib/Lib.csproj" />
              </ItemGroup>
            </Project>
            """);
        Write(root, "App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net9.0</TargetFramework>
                <AppendTargetFrameworkToOutputPath>false</AppendTargetFrameworkToOutputPath>
              </PropertyGroup>
              <Import Project="References.props" />
            </Project>
            """);
        Write(root, "App/Marker.cs", "namespace App; public static class Marker { public static int Use() => Lib.Marker.Value; }\n");
        var victim = Plant(root, "Lib/legacy/Lib.dll");
        // The graph walk sees Lib through the imported props (ScriptedGraphs, checked against msbuild by
        // CheckpointScriptedBuildFidelityTests); Lib's local OutputPath escapes and its assembly overwrites the tracked file.
        await AssertDetectedAsync(root, "imported-ref", victim, cancellationToken, WritesAssembly(victim),
            ScriptedGraphs.ImportedPropsReference(root));
    }

    [Test]
    [Timeout(60_000)]
    public async Task dirty_tracked_tree_is_refused_and_unmodified(CancellationToken cancellationToken)
    {
        var root = BeginRepo();
        Write(root, "App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net9.0</TargetFramework>
                <AppendTargetFrameworkToOutputPath>false</AppendTargetFrameworkToOutputPath>
              </PropertyGroup>
            </Project>
            """);
        Write(root, "App/Marker.cs", "namespace App; public static class Marker { public static int Value => 1; }\n");
        Write(root, "keep.txt", OriginalText);
        Commit(root);
        var keep = Path.Combine(root, "keep.txt");
        var marker = Path.Combine(root, "App", "Marker.cs");
        var markerBytes = File.ReadAllBytes(marker);
        File.WriteAllText(keep, "DIRTY-BEFORE-BUILD");
        var dirty = File.ReadAllBytes(keep);

        var factory = new ScriptedBuildProcessFactory();
        var tool = await RunToolAsync(root, "dirty-tool", cancellationToken, factory);
        AssertDirtyRefused(tool.Output, keep, dirty, marker, markerBytes);
        tool.Exit.ShouldBe(2, tool.Output);
        factory.Children.ShouldBeEmpty("a dirty tracked tree is refused before any build child");
    }

    [Test]
    [Timeout(60_000)]
    public async Task clean_untracked_output_build_exits_zero(CancellationToken cancellationToken)
    {
        var root = BeginRepo();
        Write(root, "App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net9.0</TargetFramework>
                <AppendTargetFrameworkToOutputPath>false</AppendTargetFrameworkToOutputPath>
              </PropertyGroup>
            </Project>
            """);
        Write(root, "App/Marker.cs", "namespace App; public static class Marker { public static int Value => 1; }\n");
        Write(root, "keep.txt", OriginalText);
        Commit(root);
        var keep = File.ReadAllBytes(Path.Combine(root, "keep.txt"));

        // The standard library build (ScriptedBuildLayout, CheckpointScriptedBuildFidelityTests) and the library's
        // run step, which writes no TRX.
        var factory = new ScriptedBuildProcessFactory();
        var tool = await RunToolAsync(root, "clean-tool", cancellationToken, factory);
        var build = factory.Builds.ShouldHaveSingleItem();
        build.OutputRoot.ShouldBe(Path.GetFullPath(Path.Combine(root, "App", "bin-probe")) + Path.DirectorySeparatorChar);
        // Group-110 round 40: the scripted build still names the isolated NuGet.Config, and nothing wrote it (no real
        // dotnet child, so no listing of the user's NuGet sources).
        build.Arguments.ShouldContain("--property:RestoreConfigFile=" + _git.PlannedRestoreConfigPath);
        _git.RestoreConfigWritten.ShouldBeFalse("a scripted build never readies the restore config");
        File.ReadAllBytes(Path.Combine(root, "keep.txt")).ShouldBe(keep, tool.Output);
        tool.Output.ShouldNotContain("refused: tampered", Case.Sensitive);
        tool.Output.ShouldNotContain("refused: dirty-tracked", Case.Sensitive);
        tool.Output.ShouldContain("no TRX", Case.Sensitive);
        Directory.Exists(Path.Combine(root, "App", "bin-probe")).ShouldBeTrue(tool.Output);
        tool.Output.ShouldContain("Build succeeded", Case.Sensitive, "the build's own output reaches the row's console");
    }


    // The confined build's baseline is the whole tracked set, not the project's folder (BuildConfinement.Prepare).
    [Test]
    [Timeout(60_000)]
    public void tracked_snapshot_contains_committed_files(CancellationToken cancellationToken)
    {
        var root = BeginRepo();
        foreach (var relative in new[] { "App/Marker.cs", "App/keep.txt", "outside.txt", "notes/readme.txt" })
            Write(root, relative, relative + "\n");
        Write(root, "App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net9.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        Commit(root);
        var prepared = Antiphon.Checkpoints.BuildConfinement.Prepare(root, ["build", "App/App.csproj", "--property:OutputPath=" + OutputPath],
            null, cancellationToken, graphEvaluator: new ScriptedGraphEvaluator());
        prepared.Baseline.ShouldNotBeNull(prepared.Refusal + " " + prepared.Detail);
        foreach (var relative in new[] { "App/App.csproj", "App/Marker.cs", "App/keep.txt", "outside.txt", "notes/readme.txt", ".gitignore" })
            prepared.Baseline!.Entries.Keys.ShouldContain(relative);
    }

    [Test]
    [Timeout(60_000)]
    public async Task staged_untracked_file_is_kept_and_indexed(CancellationToken cancellationToken)
    {
        // case: the build runs git add on user-keep.txt, which is absent from HEAD.
        // mutation: restore that staged path with --worktree, deleting a path HEAD does not contain.
        // red: user-keep.txt is missing or its bytes differ after the tool or the script row.
        var root = BeginRepo();
        WriteStageProject(root, "git --git-dir=.git --work-tree=. add -- user-keep.txt");
        var bytes = Encoding.ASCII.GetBytes("USER-KEEP");
        await AssertStagedUserFileSurvivesAsync(root, "untracked", "user-keep.txt", bytes, cancellationToken, "add", "--", "user-keep.txt");
    }

    [Test]
    [Timeout(60_000)]
    public async Task staged_ignored_file_is_kept_and_indexed(CancellationToken cancellationToken)
    {
        // case: the build runs git add -f on user-ignored.dat, an ignored path absent from HEAD.
        // mutation: restore that staged path with --worktree, deleting a path HEAD does not contain.
        // red: user-ignored.dat is missing or its bytes differ after the tool or the script row.
        var root = BeginRepo();
        File.AppendAllText(Path.Combine(root, ".gitignore"), "user-ignored.dat\n");
        WriteStageProject(root, "git --git-dir=.git --work-tree=. add -f -- user-ignored.dat");
        var bytes = Encoding.ASCII.GetBytes("IGNORED-KEEP");
        await AssertStagedUserFileSurvivesAsync(root, "ignored", "user-ignored.dat", bytes, cancellationToken, "add", "-f", "--", "user-ignored.dat");
    }

    [Test]
    [Timeout(60_000)]
    public async Task index_added_file_is_kept_and_indexed(CancellationToken cancellationToken)
    {
        // case: the build runs git update-index --add on fresh-user.txt, a path absent from HEAD.
        // mutation: restore that index path with --worktree, deleting a path HEAD does not contain.
        // red: fresh-user.txt is missing or its bytes differ after the tool or the script row.
        var root = BeginRepo();
        WriteStageProject(root, "git --git-dir=.git --work-tree=. update-index --add -- fresh-user.txt");
        var bytes = Encoding.ASCII.GetBytes("INDEX-KEEP");
        await AssertStagedUserFileSurvivesAsync(root, "indexed", "fresh-user.txt", bytes, cancellationToken, "update-index", "--add", "--", "fresh-user.txt");
    }

    // The sampled staged-user fixture project texts omit the SDK import.
    [Test]
    [Timeout(60_000)]
    public void baseline_staged_fixture_sdk_project_text_count()
    {
        var untracked = BeginRepo();
        WriteStageProject(untracked, "git --git-dir=.git --work-tree=. add -- user-keep.txt");
        var ignored = BeginRepo();
        WriteStageProject(ignored, "git --git-dir=.git --work-tree=. add -f -- user-ignored.dat");
        var projects = new[]
        {
            File.ReadAllText(Path.Combine(untracked, "App", "App.csproj")),
            File.ReadAllText(Path.Combine(ignored, "App", "App.csproj")),
        };
        projects.Count(text => text.Contains("Microsoft.NET.Sdk", StringComparison.Ordinal)).ShouldBe(0);
        projects.All(text => text.Contains("DefaultTargets=\"Build\"", StringComparison.Ordinal)).ShouldBeTrue();
    }

    // The staging is the build: the project text's Exec command, run by the scripted build through the fixture's
    // isolated git CLI (`git --git-dir=.git --work-tree=. <stage>` in the repository root), as the classic target did.
    private async Task AssertStagedUserFileSurvivesAsync(string root, string name, string relative, byte[] bytes, CancellationToken cancellationToken,
        params string[] stage)
    {
        Commit(root);
        var full = WriteBytes(root, relative, bytes);
        var head = GitOut(root, "rev-parse", "HEAD").Trim();
        var factory = new ScriptedBuildProcessFactory
        {
            Build = child =>
            {
                ScriptedBuildProcessFactory.FixtureGitCli(_git, root, stage);
                return child.Succeeded();
            },
        };
        var tool = await RunToolAsync(root, name + "-tool", cancellationToken, factory);
        factory.Builds.Count.ShouldBe(1, tool.Output);
        var toolNote = DescribeKept(tool, full, bytes, root, relative);
        var receipt = Directory.GetFiles(Path.Combine(root, ".antiphon", "tool-results"), "report.json", SearchOption.AllDirectories).Single();
        var validation = await ValidateReceiptAsync(receipt, head);
        var report = "row: " + toolNote + "\nreceiptExit=" + validation.Exit + "\n" + validation.Output;
        toolNote.ShouldBe("kept", report);
        validation.Exit.ShouldBe(2, report);
        validation.Output.ShouldContain("CHECKPOINT SOURCE INVALID reason=report_failed");
    }

    private string DescribeKept(RunResult result, string full, byte[] bytes, string root, string relative)
    {
        if (!File.Exists(full))
            return "missing exit=" + result.Exit + "\n" + result.Output;
        if (!File.ReadAllBytes(full).AsSpan().SequenceEqual(bytes))
            return "bytes-changed exit=" + result.Exit + "\n" + result.Output;
        var listed = GitOut(root, "ls-files", "--", relative).Trim();
        if (listed.Length == 0)
            return "index-was-modified " + listed + "\n" + result.Output;
        if (result.Exit != 2)
            return "exit=" + result.Exit + "\n" + result.Output;
        if (!result.Output.Contains("refused: tampered", StringComparison.Ordinal))
            return "no-tamper\n" + result.Output;
        if (!result.Output.Contains("TAMPERED " + relative, StringComparison.Ordinal))
            return "no-path\n" + result.Output;
        if (result.Output.Contains("lossless", StringComparison.Ordinal) || result.Output.Contains("restored", StringComparison.Ordinal))
            return "false-preservation-claim\n" + result.Output;
        if (result.Output.Contains("buildSource=verified", StringComparison.Ordinal))
            return "verified\n" + result.Output;
        return "kept";
    }

    private void WriteStageProject(string root, string command)
    {
        // Staging is the build. The classic target runs the same Exec without the SDK import.
        var xml = """
            <Project DefaultTargets="Build" xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
              <Target Name="Restore" />
              <Target Name="Build">
                <Exec WorkingDirectory="__ROOT__" Command="__CMD__" />
              </Target>
            </Project>
            """;
        xml = xml.Replace("__ROOT__", XmlAttr(root), StringComparison.Ordinal)
            .Replace("__CMD__", XmlAttr(command), StringComparison.Ordinal);
        Write(root, "App/App.csproj", xml);
        Write(root, "App/Marker.cs", "namespace App; public static class Marker { public static int Value => 1; }\n");
    }

    private static string XmlAttr(string value) =>
        value.Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal);



    // What a real build of the project writes over the tracked victim: an assembly (MZ header).
    private static ScriptedBuildProcessFactory WritesAssembly(Victim victim) => new()
    {
        Build = child =>
        {
            child.WriteBytes(victim.FullPath, [(byte)'M', (byte)'Z', 0x90, 0x00, .. Encoding.ASCII.GetBytes("scripted assembly")]);
            return child.StandardBuild();
        },
    };


    // case: report.json collides with a directory made during a passing build;
    // mutation: log receipt failure but preserve exit 0; red: missing receipt reports green.
    // The name is the CARD-1199 roster's (C1323 c1199-roster-37, CP-10/CP-20 filters); the row verb is the script's body.
    [Test]
    [Timeout(60_000)]
    public async Task passing_script_requires_writable_source_receipt(CancellationToken cancellationToken)
    {
        var root = BeginRepo();
        Write(root, "App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net9.0</TargetFramework></PropertyGroup>
              <ItemGroup><PackageReference Include="TUnit" Version="1.44.0" /></ItemGroup>
              <Target Name="ReceiptCollision" BeforeTargets="Build">
                <MakeDir Directories="$(MSBuildProjectDirectory)/../.antiphon/tool-results/receipt-row-fixed/report.json" />
              </Target>
            </Project>
            """);
        Write(root, "App/Probe.cs", "public sealed class ReceiptProbe { [TUnit.Core.Test] public void one() {} }");
        Commit(root);
        // The ReceiptCollision target's MakeDir before the build, then the build and a passing test run.
        var factory = new ScriptedBuildProcessFactory
        {
            Build = child =>
            {
                Directory.CreateDirectory(Path.Combine(root, ".antiphon/tool-results/receipt-row-fixed/report.json"));
                return child.StandardBuild();
            },
            Run = ScriptedBuildProcessFactory.Passing("ReceiptProbe.one"),
        };
        var result = await RunToolAsync(root, "receipt-row", "/*/*/ReceiptProbe/*", "1", cancellationToken, stamp: "fixed", factory: factory);
        factory.Runs.Count.ShouldBe(1, result.Output);
        result.Exit.ShouldBe(2, result.Output);
        result.Output.ShouldContain("refused: report.json receipt-write-failed", Case.Sensitive);
        result.Output.ShouldContain("CHECKPOINT receipt-row EXIT CODE: 2", Case.Sensitive);
        File.Exists(Path.Combine(root, ".antiphon/tool-results/receipt-row-fixed/report.json")).ShouldBeFalse();
    }

    private static void AssertDirtyRefused(string output, string keep, byte[] dirty, string marker, byte[] markerBytes)
    {
        File.ReadAllBytes(keep).ShouldBe(dirty, output);
        File.ReadAllBytes(marker).ShouldBe(markerBytes, output);
        output.ShouldContain("refused: dirty-tracked", Case.Sensitive);
        output.ShouldNotContain("Build succeeded", Case.Sensitive);
        output.ShouldNotContain("buildSource=verified", Case.Sensitive);
    }

}
