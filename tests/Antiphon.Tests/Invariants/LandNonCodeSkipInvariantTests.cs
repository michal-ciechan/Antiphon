using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;
using Antiphon.Tests.Application;
using Antiphon.Tests.Infrastructure;

namespace Antiphon.Tests.Invariants;

[Category("Integration")]
[Category("Slow")]
[Category("RepositoryInvariant")]
[ParallelLimiter<RepositoryReaderSpawnLimit>]
public sealed class LandNonCodeSkipInvariantTests
{
    // The only child is `git ls-tree -r -z HEAD` in the checkout. The real land-graph-audit check of the committed
    // repository (MSBuild evaluation, about 60 s) is not repeated here: LandGraphEvaluationTests runs it once per test
    // process (AuditRepo.RealRepositoryCheckAsync, asserted by C1483_S5_CheckRequiresEvaluationRecord), and every Merge
    // runs `scripts/antiphon land-graph-audit --check`. A --check that exits 0 has compared the evaluated graph with
    // this manifest's digest and count; this test ties the C# selector to that same manifest.
    [Test]
    public async Task C1385_RegistryMatchesNarrowGraph()
    {
        var root = DockerStackDocuments.RepoRoot;
        var raw = await ReadHeadTreeAsync(root);
        raw.EndsWith('\0').ShouldBeTrue();
        var graph = new LandVerificationBuildGraph();
        var selected = new List<string>();
        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in raw.Split('\0').SkipLast(1))
        {
            var tab = row.IndexOf('\t');
            tab.ShouldBeGreaterThanOrEqualTo(0);
            var metadata = row[..tab].Split(' ');
            var path = row[(tab + 1)..];
            metadata.Length.ShouldBe(3);
            paths.Add(path).ShouldBeTrue(path);
            if (!graph.Includes(path)) continue;
            (metadata[0] is "100644" or "100755").ShouldBeTrue(path);
            metadata[1].ShouldBe("blob", path);
            selected.Add(row);
        }

        var digest = LandVerificationBuildGraph.FingerprintOf(selected);
        digest.ShouldBe(LandVerificationBuildGraph.Fingerprint,
            $"selected definitions={selected.Count}; audited definitions={LandVerificationBuildGraph.AuditedCount}; " +
            "run scripts/antiphon land-graph-audit --check to capture the admission refusal");
        LandVerificationBuildGraph.AuditedCount.ShouldBe(selected.Count);

        var manifestLines = await File.ReadAllLinesAsync(Path.Combine(root, "server", "Application", "Services",
            "LandVerificationBuildGraph.manifest.txt"));
        manifestLines.Length.ShouldBe(2);
        manifestLines[0].ShouldBe(digest);
        int.Parse(manifestLines[1], CultureInfo.InvariantCulture).ShouldBe(selected.Count);
    }

    private static async Task<string> ReadHeadTreeAsync(string root)
    {
        var start = new ProcessStartInfo("git", "ls-tree -r -z HEAD")
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
        };
        using var process = Process.Start(start) ?? throw new InvalidOperationException("git did not start.");
        var stdout = await process.StandardOutput.ReadToEndAsync();
        var stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        process.ExitCode.ShouldBe(0, stderr);
        return stdout;
    }
}
