using System.Text.Json;
using Antiphon.Checkpoints;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

// The row verb (scripts/run-checkpoint.ps1's body since unit 20 of docs/superpowers/plans/2026-11-22-remaining-ps1-to-csharp.md)
// builds each repeat count into its own fresh output. The 2/1/3 sequence runs against a stand-in dotnet over a temporary
// repository; the one real leg builds and runs tests/Antiphon.Checkpoints.FilterHost in the shared checkout.
[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
[SharedCheckoutChild]
public sealed class CheckpointRepeatBuildIsolationTests : CheckpointTestBase
{
    // Two real FilterHost builds: the repeat, and the ordinary one that puts the host back. A loaded Windows repeat-2 invocation
    // took 251 s and the 300 s limit cancelled the next build. The 2/1/3 sequence
    // keeps the receipt and fresh-output assertions against a stub dotnet.
    // R5 (CARD-1638): 2x the one measured sample, 355.6s on Windows rc run d47848cc.
    // Provisional: n=1.
    [Test]
    [Timeout(712_000)]
    public async Task repeat_two_then_default_then_three_rebuilds_the_same_project(CancellationToken cancellationToken)
    {
        var root = TempDir();
        await AssertRunAsync(root, 2, 4, cancellationToken);
        await AssertRunAsync(root, 1, 2, cancellationToken);
        await AssertRunAsync(root, 3, 6, cancellationToken);
        await AssertRealRepeatAsync(root, cancellationToken);
    }

    // Windows MAX_PATH is 260 including the terminating NUL, so a path string must stay
    // within 259 characters. The deepest file in a UseArtifactsOutput FilterHost build is
    // the generated testing-platform cache under the isolated output directory.
    [Test]
    [Timeout(30_000)]
    public void repeat_output_directory_stays_within_windows_max_path(CancellationToken cancellationToken)
    {
        const string longestRelative =
            @"artifacts\obj\Antiphon.Checkpoints.FilterHost\debug\Antiphon.Checkpoints.FilterHost.gentestingplatformentrypointinputcache.cache";
        var tempName = "c723-" + new string('a', 32);
        var output = CheckpointRepeatFixture.OutputName(tempName) + "-sequence-2";
        foreach (var prefix in new[]
        {
            @"C:\Antiphon\releases\checkout-1873094e\tests\Antiphon.Checkpoints.FilterHost",
            @"C:\Antiphon\worktrees\card-task-0a352e05\tests\Antiphon.Checkpoints.FilterHost",
        })
        {
            var full = prefix + "\\" + output + "\\" + longestRelative;
            full.Length.ShouldBeLessThanOrEqualTo(259, full);
        }
    }

    private async Task AssertRunAsync(string root, int repeat, int expectedExecuted, CancellationToken cancellationToken)
    {
        var template = CheckpointRepeatFixture.WriteTemplate(root, repeat, methods: ["alpha", "beta"]);
        var repo = Path.Combine(root, "repo");
        if (!Directory.Exists(repo)) CheckpointRepeatFixture.WriteRepository(root);
        var results = Path.Combine(root, $"results-{repeat}");
        var outputName = CheckpointRepeatFixture.OutputName(root) + $"-sequence-{repeat}";
        var driver = new FakeDriver();
        driver.When(CheckpointFixtures.IsBuild, (_, _) => Task.FromResult(new DriverResult(0, "", "")));
        driver.When(CheckpointFixtures.IsRun, (request, _) =>
        {
            File.WriteAllText(CheckpointFixtures.TrxFile(request), File.ReadAllText(template)
                .Replace("__NONCE__", request.Environment?.GetValueOrDefault("ANTIPHON_CHECKPOINT_NONCE") ?? "", StringComparison.Ordinal));
            return Task.FromResult(new DriverResult(0, "", ""));
        });
        var output = new StringWriter();
        var exitCode = await Antiphon.Checkpoints.Program.RunAsync(
            [.. Arguments($"CP-repeat-{repeat}", repo, CheckpointRepeatFixture.Project, outputName, results, repeat, "/*/*/SampleTests*/*")],
            new CheckpointApp.Runtime
            {
                Output = output, Driver = driver, Platform = new FakePlatform { IsWindows = true },
                SourceCapture = _ => CheckpointFixtures.CleanSource(), EnvironmentLookup = _ => null, CancellationToken = cancellationToken,
            });
        exitCode.ShouldBe(0, $"sequence-repeat-{repeat}: {output}");
        AssertReceipt(output.ToString(), results, $"CP-repeat-{repeat}", repeat, expectedExecuted, $"sequence-repeat-{repeat}");
        driver.Count(CheckpointFixtures.IsBuild).ShouldBe(1, $"sequence-repeat-{repeat}-one-build");
        driver.Count(CheckpointFixtures.IsRun).ShouldBe(1, $"sequence-repeat-{repeat}-one-run");
        // Every repeat builds the project's standard bin/ and obj/ again (operator, 2026-12-21); the build record carries
        // the repeat properties, so a different repeat never reuses the previous build. The row name is never a folder.
        Directory.Exists(Path.Combine(repo, CheckpointRepeatFixture.Project, outputName)).ShouldBeFalse($"sequence-repeat-{repeat}-no-named-folder");
        using var record = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(repo, CheckpointRepeatFixture.Project, "obj", CheckpointBuildBinding.FileName)));
        var properties = record.RootElement.GetProperty("properties").EnumerateArray().Select(item => item.GetString()).ToList();
        if (repeat > 1)
            properties.ShouldContain("AntiphonCheckpointRepeat=" + repeat, $"sequence-repeat-{repeat}-record");
        else
            properties.ShouldNotContain(item => item!.StartsWith("AntiphonCheckpointRepeat", StringComparison.Ordinal), $"sequence-repeat-{repeat}-record");
    }

    // The real build writes FilterHost's standard bin/ and obj/ in this checkout (operator, 2026-12-21: warm builds), where
    // RerunFilterHostTests starts the host. The second row therefore leaves the host as an ordinary build makes it, whatever
    // the first one did: CheckpointRepeat.targets feeds its generated file to the compile cache, so a build without the
    // repeat compiles the host again.
    private async Task AssertRealRepeatAsync(string root, CancellationToken cancellationToken)
    {
        try
        {
            await AssertRealRowAsync(root, 2, 4, cancellationToken);
        }
        finally
        {
            await AssertRealRowAsync(root, 1, 2, cancellationToken);
        }
    }

    private async Task AssertRealRowAsync(string root, int repeat, int expectedExecuted, CancellationToken cancellationToken)
    {
        var results = Path.Combine(root, $"results-real-{repeat}");
        var outputName = CheckpointRepeatFixture.OutputName(root) + "-real";
        var assembly = Path.Combine(CheckpointFixtures.RepoRoot, "tests", "Antiphon.Checkpoints.FilterHost", "bin", "Debug", "net9.0",
            "Antiphon.Checkpoints.FilterHost.dll");
        var output = new StringWriter();
        var exitCode = await Antiphon.Checkpoints.Program.RunAsync(
            [.. Arguments($"CP-repeat-real-{repeat}", CheckpointFixtures.RepoRoot, "tests/Antiphon.Checkpoints.FilterHost", outputName, results, repeat, "/*/*/FilterHostTests*/*")],
            new CheckpointApp.Runtime
            {
                // In a checkpoint row this row runs in the checkout whose output the outer row holds, so it needs that row's hold.
                Output = output, EnvironmentLookup = name => name == WorktreeOutputLock.Variable ? Environment.GetEnvironmentVariable(name) : null,
                CancellationToken = cancellationToken,
            });
        File.Exists(assembly).ShouldBeTrue($"assembly witness: {output}");
        exitCode.ShouldBe(0, $"real-repeat-{repeat}: {output}");
        AssertReceipt(output.ToString(), results, $"CP-repeat-real-{repeat}", repeat, expectedExecuted, $"real-repeat-{repeat}");
        output.ToString().ShouldContain("Build succeeded", Case.Sensitive, $"real-repeat-{repeat}-build");
    }

    private static IEnumerable<string> Arguments(string name, string repo, string project, string outputName, string results, int repeat, string filter) =>
    [
        "row", "--repo-root", repo, "--name", name, "--project", project, "--output-path", outputName + "/", "--filter", filter,
        "--min-executed", "2", "--results-root", results, "--repeat", repeat.ToString(), "--no-slot",
    ];

    private static void AssertReceipt(string output, string results, string name, int repeat, int expectedExecuted, string label)
    {
        var directory = Directory.GetDirectories(results, $"{name}-*").Single();
        using var receipt = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "report.json")));
        var row = receipt.RootElement.GetProperty("rows")[0];
        row.GetProperty("executed").GetInt32().ShouldBe(expectedExecuted, $"{label}-executed: {output}");
        row.GetProperty("passed").GetInt32().ShouldBe(expectedExecuted, $"{label}-passed: {output}");
        var proof = row.GetProperty("repeat");
        (proof.ValueKind == JsonValueKind.Object).ShouldBe(repeat > 1, $"{label}-receipt-token");
        if (repeat > 1)
        {
            proof.GetProperty("requested").GetInt32().ShouldBe(repeat);
            output.ShouldContain($"repeat={repeat} repetitions={repeat}/{repeat} hostInvocations=1", Case.Sensitive, $"{label}-trailer-token");
        }
        else
            output.ShouldNotContain(" repetitions=", Case.Sensitive, "sequence-default-trailer-token");
    }
}
