using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.Infrastructure;
using Shouldly;

namespace Antiphon.Tests.Scripts;

// Only immutable inputs and a stateless nsenter helper outlive a world. The strict
// spawn slot owns and joins the whole shard, including failure cleanup. No IO on discovery.
public sealed partial class RecycleDockerEnvironment : IAsyncDisposable
{
    private const string Driver = "scripts/fixtures/c1008-recycle-real-cases.mjs";
    private string? _session;

    private async Task<string> PrepareAsync(CancellationToken token)
    {
        if (_session is null)
        {
            using var setup = TestTiming.BeginPhase(TestPhaseKind.FixtureSetup, "prepare");
            var result = await RunOwnedAsync(Driver, ["--prepare"], "image and Git seed", 120, token);
            _session = result.Root;
        }
        return _session;
    }

    public async Task<JsonNode[]> RunAsync(int shard, string driver, string[] worlds, CancellationToken token)
    {
        var session = await PrepareAsync(token);
        // Start the long worlds first. Task.WhenAll returns in roster order.
        using var slots = new SemaphoreSlim(5);
        async Task<JsonNode[]> World(string world)
        {
            await slots.WaitAsync(token);
            try
            {
                var part = shard.ToString(System.Globalization.CultureInfo.InvariantCulture);
                var (root, output) = await RunOwnedAsync(driver, ["--shard", part, "--session", session, "--world", world],
                    world, world == "RD-2" ? 210 : 165, token);
                try
                {
                    var evidence = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "evidence.json")))!;
                    var rows = evidence["results"]!.AsArray().Select(row => row!).ToArray();
                    rows[0]["name"]!.GetValue<string>().ShouldBe(world);
                    evidence["failure"].ShouldBeNull();
                    evidence["realDf"]!.GetValue<string>().ShouldContain("Filesystem");
                    var baseline = rows.Count(row => row["version"]!.GetValue<string>() == "B");
                    var key = world.StartsWith("RD-", StringComparison.Ordinal) ? "C994_REAL" : "C1008_REAL";
                    output.ShouldContain($"{key} cases={rows.Length} base={baseline} changed={rows.Length-baseline} failures=0 cleanup=absent evidence={root}/evidence.json");
                    return rows;
                }
                finally { Directory.Delete(root, recursive: true); }
            }
            finally { slots.Release(); }
        }

        var results = await Task.WhenAll(worlds.Select(World));
        return results.SelectMany(rows => rows).ToArray();
    }

    public async ValueTask DisposeAsync()
    {
        if (_session is null) return;
        using var teardown = TestTiming.BeginPhase(TestPhaseKind.FixtureTeardown, "cleanup");
        try { await CleanupNativeAsync(); }
        finally { await CleanupAsync(_session); }
    }

    private static async Task CleanupAsync(string root)
    {
        var result = await DockerFixtureProcess.RunAsync("scripts/fixtures/c1008-recycle-cleanup.mjs", [root], "cleanup", 60, CancellationToken.None);
        result.Exit.ShouldBe(0, "owned Docker cleanup: " + result.Output);
        result.Output.ShouldContain(" absent");
        Directory.Delete(root, recursive: true);
    }

    private static async Task<(string Root, string Output)> RunOwnedAsync(string driver, string[] args, string step, int seconds, CancellationToken token)
    {
        var result = await DockerFixtureProcess.RunAsync(driver, args, step, seconds, token);
        var root = Regex.Match(result.Output, @"(?m)^C(?:994|1008)_REAL_ROOT=(/tmp/c(?:994|1008)-real-[A-Za-z0-9]+)$");
        if (result.Exit != 0 && root.Success) await CleanupAsync(root.Groups[1].Value);
        result.Exit.ShouldBe(0, step + " real Docker/Git outcomes: " + result.Output);
        root.Success.ShouldBeTrue(result.Output);
        return (root.Groups[1].Value, result.Output);
    }
}

internal static class DockerFixtureProcess
{
    internal static async Task<(int Exit, string Output)> RunAsync(
        string driver, string[] args, string step, int seconds, CancellationToken token)
    {
        var psi = new ProcessStartInfo("node")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = DockerStackDocuments.RepoRoot
        };
        psi.ArgumentList.Add(driver);
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var span = TestTiming.BeginProcess("node", psi.ArgumentList.Count, "cli");
        using var child = Process.Start(psi)!;
        var stdout = child.StandardOutput.ReadToEndAsync();
        var stderr = child.StandardError.ReadToEndAsync();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(seconds));
        try { await child.WaitForExitAsync(deadline.Token); }
        catch (OperationCanceledException)
        {
            if (!child.HasExited) { child.Kill(true); await child.WaitForExitAsync(); }
            // Preserve the ledger location even on cancellation so the caller can clean up.
            var reason = token.IsCancellationRequested ? "cancelled" : $"exceeded {seconds}s";
            return (-1, await stdout + await stderr + $"\n{step} {reason}");
        }
        return (child.ExitCode, await stdout + await stderr);
    }
}
