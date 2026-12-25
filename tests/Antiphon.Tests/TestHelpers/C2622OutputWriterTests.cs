using System.Diagnostics;
using Antiphon.Tests.Agents;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// CARD-2622 (follows CARD-2491): a test writer that puts output beside the test assembly leaves an unsealed entry in a
/// checkpoint build output, and a later --no-build row refuses it (output_custody_unverified). The timing-probe discovery
/// keeps its results in its own diagnostic folder; the C698 and C449 evidence writers use the temp folder.
/// </summary>
[Category("Unit")]
public sealed class C2622OutputWriterTests
{
    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public void Probe_discovery_leaves_no_results_directory_beside_the_probe()
    {
        var staged = Path.GetDirectoryName(C1514Support.StagedProbe())!;
        File.Exists(C1514Support.StagedProbe()).ShouldBeTrue("timing probe must be staged by the parent build");
        var scratch = OwnedTempRoot.CreateOwned();
        try
        {
            var host = Path.Combine(scratch, "host");
            foreach (var file in Directory.EnumerateFiles(staged, "*", SearchOption.AllDirectories))
            {
                var destination = Path.Combine(host, Path.GetRelativePath(staged, file));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination);
            }
            var before = Directory.EnumerateFileSystemEntries(host).Order(StringComparer.Ordinal).ToArray();
            var diag = Path.Combine(scratch, "discovery");
            Directory.CreateDirectory(diag);
            var start = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = scratch, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            };
            foreach (var argument in C1514NativeProbe.DiscoveryArguments(Path.Combine(host, Path.GetFileName(C1514Support.StagedProbe())), diag))
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(60000))
            {
                process.Kill(entireProcessTree: true);
                throw new TimeoutException("probe discovery did not exit within 60 s");
            }
            process.ExitCode.ShouldBe(0, stdout.Result + stderr.Result);

            Directory.EnumerateFileSystemEntries(host).Order(StringComparer.Ordinal).ToArray()
                .ShouldBe(before, "the probe listing must not write beside the probe assembly");
        }
        finally
        {
            OwnedTempRoot.Release(scratch);
        }
    }

    [Test]
    public void Transcript_hot_path_evidence_defaults_outside_the_test_output()
    {
        var root = TranscriptHotPathFixture.EvidenceRoot(null);
        Inside(root, AppContext.BaseDirectory).ShouldBeFalse(root);
        Inside(root, Path.GetTempPath()).ShouldBeTrue(root);
        TranscriptHotPathFixture.EvidenceRoot("/explicit/c698").ShouldBe("/explicit/c698");
    }

    [Test]
    public void Effort_canary_evidence_is_written_outside_the_test_output()
    {
        var path = ClaudeEffortPromptCanaryTests.EvidencePath();
        Inside(path, AppContext.BaseDirectory).ShouldBeFalse(path);
        Inside(path, Path.GetTempPath()).ShouldBeTrue(path);
    }

    private static bool Inside(string path, string root)
    {
        var relative = Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(path));
        return relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !Path.IsPathRooted(relative);
    }
}
