using System.Text.Json;
using Antiphon.Checkpoints;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

// The row verb (scripts/run-checkpoint.ps1's body since unit 20 of docs/superpowers/plans/2026-11-22-remaining-ps1-to-csharp.md)
// builds each repeat count into its own fresh output. The 2/1/3 sequence runs against a stand-in dotnet over a temporary
// repository; the real one builds and runs a small TUnit project in its own repository, through this checkout's real
// Directory.Build.props and .targets.
[Category("Integration")]
[ParallelLimiter<CheckpointToolSpawnLimit>]
public sealed class CheckpointRepeatBuildIsolationTests : CheckpointTrackedBaselineFixture
{
    [Test]
    [Timeout(60_000)]
    public async Task repeat_two_then_default_then_three_rebuilds_the_same_project(CancellationToken cancellationToken)
    {
        var root = TempDir();
        await AssertRunAsync(root, 2, 4, cancellationToken);
        await AssertRunAsync(root, 1, 2, cancellationToken);
        await AssertRunAsync(root, 3, 6, cancellationToken);
    }

    // The second row is the point of the second build: CheckpointRepeat.targets feeds its generated file to the compile
    // cache, so a build without the repeat compiles the host again instead of keeping the repeated one.
    [Test]
    [Timeout(180_000)]
    public async Task a_real_repeat_runs_twice_and_the_next_ordinary_build_once(CancellationToken cancellationToken)
    {
        var root = BeginRepo();
        foreach (var name in new[] { "Directory.Build.props", "Directory.Build.targets" })
            Write(root, name, $"""<Project><Import Project="{Path.Combine(CheckpointFixtures.RepoRoot, name)}" /></Project>""");
        Write(root, "App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net9.0</TargetFramework>
                <OutputType>Exe</OutputType>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="TUnit" Version="1.95.10" />
              </ItemGroup>
            </Project>
            """);
        Write(root, "App/RepeatedTests.cs",
            "public sealed class RepeatedTests { [TUnit.Core.Test] public void alpha() { } [TUnit.Core.Test] public void beta() { } }");
        Commit(root);
        await AssertRealRowAsync(root, 2, 4, cancellationToken);
        await AssertRealRowAsync(root, 1, 2, cancellationToken);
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

    private async Task AssertRealRowAsync(string root, int repeat, int expectedExecuted, CancellationToken cancellationToken)
    {
        var results = Path.Combine(root, ".antiphon", $"results-real-{repeat}");
        var output = new StringWriter();
        var exitCode = await Antiphon.Checkpoints.Program.RunAsync(
            [.. Arguments($"CP-repeat-real-{repeat}", root, "App/App.csproj", "bin-real", results, repeat, "/*/*/RepeatedTests*/*")],
            CheckpointWarmCompiler.ToolRuntime(_git, output));
        cancellationToken.ThrowIfCancellationRequested();
        File.Exists(Path.Combine(root, "App", "bin", "Debug", "net9.0", "App.dll")).ShouldBeTrue($"assembly witness: {output}");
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
