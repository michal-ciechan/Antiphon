using System.Diagnostics;
using Antiphon.Checkpoints;
using Antiphon.TestSupport;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

[Category("Unit")]
[ParallelLimiter<ProcessSpawnLimit>]
[SharedCheckoutChild]
public sealed class RerunFilterHostTests
{
    [Test]
    [Timeout(180_000)]
    public async Task parenthesized_class_filter_runs_both_methods_on_a_real_host()
    {
        var filters = RerunPolicy.MethodFilters([
            "Antiphon.Tests.FilterHost.FilterHostTests.alpha",
            "Antiphon.Tests.FilterHost.FilterHostTests.beta",
        ]);
        filters.ShouldBe(["/*/*/FilterHostTests/(alpha*)|(beta*)"]);

        var staged = TestHelperOutput.PathOf("Antiphon.Checkpoints.FilterHost");
        File.Exists(staged).ShouldBeTrue("filter host must be staged by the parent build");
        // CARD-1272: the host's default report directory is beside its DLL, in its own build
        // output; each run reports into its own owned sandbox instead.
        var own = Path.Combine(Path.GetDirectoryName(staged)!, "TestResults");
        var ownReports = Directory.Exists(own);
        var scope = new CheckpointTestScope();
        var goodSandbox = scope.TempDir();
        var badSandbox = scope.TempDir();
        try
        {
            var good = await RunAsync(staged, filters[0], goodSandbox, scope.Register);
            good.ExitCode.ShouldBe(0, good.Text);
            Count(good.Text, "total:").ShouldBe(2);
            Count(good.Text, "succeeded:").ShouldBe(2);

            // A top-level '|' is not an OR of two paths. TUnit 1.44 ran nothing for
            // /*/*/FilterHostTests/alpha|/*/*/FilterHostTests/beta; TUnit 1.95 runs both methods for it, yet runs nothing
            // when the first path names an unknown class, so the second path never selects on its own (probed 2026-12-28).
            var bad = await RunAsync(staged, "/*/*/NoSuchClass/alpha|/*/*/FilterHostTests/beta",
                badSandbox, scope.Register);
            Count(bad.Text, "total:").ShouldBe(0);

            // A zero-match run creates its results directory and writes no HTML report.
            foreach (var (sandbox, html) in new[] { (goodSandbox, 1), (badSandbox, 0) })
            {
                var reports = Path.Combine(sandbox, "TestResults");
                Directory.Exists(reports).ShouldBeTrue("the child must write reports inside its owned sandbox");
                Directory.GetFiles(reports, "*.html", SearchOption.AllDirectories).Length.ShouldBe(html);
            }
            Directory.Exists(own).ShouldBe(ownReports, "the helper's build output must remain unchanged");
        }
        finally
        {
            await scope.DisposeAsync();
        }
        Directory.Exists(goodSandbox).ShouldBeFalse("scope disposal must reclaim the child report too");
        Directory.Exists(badSandbox).ShouldBeFalse("scope disposal must reclaim the child report too");
    }

    private static async Task<(int ExitCode, string Text)> RunAsync(string staged, string filter, string sandbox,
        Action<Process> registerChild)
    {
        var psi = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = CheckpointFixtures.RepoRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add(staged);
        psi.ArgumentList.Add("--treenode-filter");
        psi.ArgumentList.Add(filter);
        psi.ArgumentList.Add("--results-directory");
        psi.ArgumentList.Add(Path.Combine(sandbox, "TestResults"));
        psi.Environment["TMPDIR"] = sandbox;
        psi.Environment["TEMP"] = sandbox;
        psi.Environment["TMP"] = sandbox;
        // The host puts a socket into its temp directory, and on macOS the path of a socket has at most 103 bytes.
        if (OperatingSystem.IsMacOS()) psi.Environment["TESTINGPLATFORM_PIPE_DIRECTORY"] = "/tmp";
        using var process = Process.Start(psi)!;
        registerChild(process);
        var stdout = await process.StandardOutput.ReadToEndAsync();
        var stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, stdout + "\n" + stderr);
    }

    private static int Count(string text, string label)
    {
        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.Trim();
            if (!trimmed.StartsWith(label, StringComparison.Ordinal))
                continue;
            var rest = trimmed[label.Length..].Trim();
            if (int.TryParse(rest, out var value))
                return value;
        }

        return -1;
    }
}
