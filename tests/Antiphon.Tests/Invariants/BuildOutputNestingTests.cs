using System.Runtime.InteropServices;
using Antiphon.TestSupport;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

// CARD-1238: helper programs once built into this assembly's own output and were copied into folders below it, each copy
// with the earlier ones inside: 97,818 files, 38 GB. Since 2026-12-25 nothing is copied: a helper runs from its own output
// folder (tests/Shared/TestHelpers.targets, TestHelperOutput), so the old folders must be gone. The CARD-2082 roster pins
// the method names and case numbers of this class; they keep the names from when helpers were staged.
[Category("Unit")]
[Category("RepositoryInvariant")]
public sealed class BuildOutputNestingTests
{
    // Folders below this output that helpers were staged in until 2026-12-25. Only ptyhost-native is still built there.
    internal static readonly string[] HelperFolders =
    [
        "nightly-owned-child", "custody-child", "script-harness-host", "channel-outbound-probe",
        "checkpoint-lifecycle-host", "checkpoint-filter-host", "checkpoint-repeat-host", "timing-probe",
        "fakeclaude", "fakegrok", "fakecodex", "fake-native-claude", "fake-native-grok", "fake-native-codex", "ptyhost-native",
        "antiphon-scripts", "derived-impact-index", "file-use-child", "host-load-probe", "checkpoint-git-fixture",
        "native-linux-probe", "land-graph-audit",
    ];

    // Measured 2026-10-14 on server2: 1,468 files for a relative OutputPath build, 2,228 for the
    // checkpoint tool's layout (artifacts/ included) and 97,673 when nested.
    // Raised to 15,000 by operator decision on 2026-12-23 after clean builds reached 9,564–10,311 files (settings census staging). This still catches the 97,673-file nested-helper bug.
    internal const int FileCeiling = 15_000;

    [Test]
    public void Own_output_has_no_nested_helper_copy()
    {
        var found = BuildOutputNesting.Find(AppContext.BaseDirectory, HelperFolders);
        found.Count.ShouldBe(0, string.Join(Environment.NewLine, found.Take(20)));
        HelperFolders.Where(folder => folder != "ptyhost-native" && Directory.Exists(Path.Combine(AppContext.BaseDirectory, folder)))
            .ShouldBeEmpty("helpers run from their own output folders; TestHelpers.targets removes the old copies");
    }

    [Test]
    [Arguments("OwnedChild", "OwnedChild")]
    [Arguments("Antiphon.CustodyTestChild", "Antiphon.CustodyTestChild")]
    [Arguments("Antiphon.ScriptHarnessHost", "Antiphon.ScriptHarnessHost")]
    [Arguments("Antiphon.ChannelOutbound.Probe", "Antiphon.ChannelOutbound.Probe")]
    [Arguments("Antiphon.HostLoad.Probe", "Antiphon.HostLoad.Probe")]
    [Arguments("Antiphon.Checkpoints.FilterHost", "Antiphon.Checkpoints.FilterHost")]
    [Arguments("Antiphon.LandGraphAudit", "Antiphon.LandGraphAudit")]
    [Arguments("Antiphon.TestTiming.Probe", "Antiphon.TestTiming.Probe")]
    [Arguments("Antiphon.FakeClaude", "fakeclaude")]
    [Arguments("Antiphon.FakeGrok", "fakegrok")]
    [Arguments("Antiphon.Scripts", "Antiphon.Scripts")]
    public void Own_output_stages_helper_program(string project, string assembly)
    {
        // The program and the two files dotnet needs to start it, in the helper's own output folder.
        var dll = TestHelperOutput.PathOf(project);
        Path.GetFileNameWithoutExtension(dll).ShouldBe(assembly);
        File.Exists(Path.ChangeExtension(dll, ".runtimeconfig.json")).ShouldBeTrue(dll);
        File.Exists(Path.ChangeExtension(dll, ".deps.json")).ShouldBeTrue(dll);
        Path.GetRelativePath(AppContext.BaseDirectory, dll).ShouldStartWith("..", customMessage: "not below this output");
    }

    [Test]
    public void Own_output_stays_under_file_ceiling()
    {
        var count = Directory.EnumerateFiles(AppContext.BaseDirectory, "*", SearchOption.AllDirectories).Count();
        count.ShouldBeLessThan(FileCeiling, $"{AppContext.BaseDirectory} holds {count} files");
    }

    // CARD-2707: a RID-less build copied every platform's runtimes/<rid>/native libraries into every output,
    // 0.75 GB in this folder and again in each staged copy. Only the running platform's RID and RIDs without
    // an architecture (win, linux, unix) may hold native files.
    [Test]
    public void Own_output_carries_only_current_platform_native_libraries()
    {
        var found = ForeignNativeDirectories(AppContext.BaseDirectory, RuntimeInformation.RuntimeIdentifier);
        found.ShouldBeEmpty(string.Join(Environment.NewLine, found.Take(20)));
    }

    // CARD-2707: each staged test host or probe copy was 0.77 to 0.86 GB (measured on server2 at 9e1128a85), of
    // which about 0.65 GB were other platforms' native libraries; with them gone a copy is about 0.16 GB.
    internal const long StagedFolderCeilingBytes = 320L * 1024 * 1024;

    [Test]
    public void Own_output_folders_stay_under_size_ceiling()
    {
        var large = Directory.EnumerateDirectories(AppContext.BaseDirectory)
            .Select(dir => (Name: Path.GetFileName(dir), Bytes: Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
                .Sum(file => new FileInfo(file).Length)))
            .Where(folder => folder.Bytes > StagedFolderCeilingBytes)
            .Select(folder => $"{folder.Name}: {folder.Bytes / (1024 * 1024)} MB")
            .ToArray();
        large.ShouldBeEmpty(string.Join(Environment.NewLine, large));
    }

    [Test]
    public void Finds_foreign_native_directory_beside_current_one()
    {
        var root = Directory.CreateTempSubdirectory("c2707-native-").FullName;
        try
        {
            foreach (var rid in new[] { "linux-x64", "win-arm64", "win" })
            {
                var native = Directory.CreateDirectory(Path.Combine(root, "probe", "runtimes", rid, "native")).FullName;
                File.WriteAllText(Path.Combine(native, "lib.so"), "x");
            }
            Directory.CreateDirectory(Path.Combine(root, "runtimes", "osx-x64", "native"));
            var managed = Directory.CreateDirectory(Path.Combine(root, "runtimes", "osx-x64", "lib")).FullName;
            File.WriteAllText(Path.Combine(managed, "a.dll"), "x");

            ForeignNativeDirectories(root, "linux-x64").ShouldBe([Path.Combine("probe", "runtimes", "win-arm64", "native")]);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // An empty runtimes/<rid>/native folder is what IncrementalClean leaves after the files go.
    internal static IReadOnlyList<string> ForeignNativeDirectories(string root, string rid) =>
        Directory.EnumerateDirectories(root, "native", SearchOption.AllDirectories)
            .Where(native => Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(native))) == "runtimes")
            .Where(native => Path.GetFileName(Path.GetDirectoryName(native)) is { } nativeRid
                && nativeRid.Contains('-') && nativeRid != rid && Directory.EnumerateFiles(native).Any())
            .Select(native => Path.GetRelativePath(root, native))
            .ToArray();

    [Test]
    public void Finds_test_assembly_and_helper_copied_into_helper_folder()
    {
        var root = Directory.CreateTempSubdirectory("c1238-nest-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(root, "Antiphon.Tests.dll"), "x");
            Directory.CreateDirectory(Path.Combine(root, "fakeclaude", "script-harness-host"));
            File.WriteAllText(Path.Combine(root, "fakeclaude", "Antiphon.Tests.dll"), "x");

            var found = BuildOutputNesting.Find(root, HelperFolders);

            found.ShouldBe(
            [
                Path.Combine("fakeclaude", "Antiphon.Tests.dll"),
                Path.Combine("fakeclaude", "script-harness-host"),
            ], ignoreOrder: true);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public void Accepts_helper_folders_side_by_side()
    {
        var root = Directory.CreateTempSubdirectory("c1238-flat-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(root, "Antiphon.Tests.dll"), "x");
            Directory.CreateDirectory(Path.Combine(root, "fakeclaude", "runtimes"));
            Directory.CreateDirectory(Path.Combine(root, "script-harness-host"));

            BuildOutputNesting.Find(root, HelperFolders).ShouldBeEmpty();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
