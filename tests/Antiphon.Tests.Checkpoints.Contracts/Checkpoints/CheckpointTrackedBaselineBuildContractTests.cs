using System.Diagnostics;
using System.Text;
using Antiphon.Checkpoints;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

// MSBuild contract half of CheckpointTrackedBaselineTests (group-110 round 16): the strict-mode SDK and TUnit row from
// a fresh checkout, and a real referenced-project OutputPath over a tracked file the source re-read must catch. Real builds on the warm
// compiler. It runs in the checkpoint contracts suite, selected when the build driver changes, and in rc Full.
[Category("Unit")]
[Category("Slow")]
[ParallelLimiter<CheckpointToolSpawnLimit>]
public sealed class CheckpointTrackedBaselineBuildContractTests : CheckpointTrackedBaselineFixture
{
    [Test]
    [Timeout(300_000)]
    public async Task transitive_reference_tampering_is_reported(CancellationToken cancellationToken)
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
        Write(root, "Mid/Mid.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net9.0</TargetFramework>
                <AppendTargetFrameworkToOutputPath>false</AppendTargetFrameworkToOutputPath>
              </PropertyGroup>
              <ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /></ItemGroup>
            </Project>
            """);
        Write(root, "Mid/M.cs", "namespace Mid; public static class M { public static int Use() => Lib.Marker.Value; }\n");
        Write(root, "App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net9.0</TargetFramework>
                <AppendTargetFrameworkToOutputPath>false</AppendTargetFrameworkToOutputPath>
              </PropertyGroup>
              <ItemGroup><ProjectReference Include="../Mid/Mid.csproj" /></ItemGroup>
            </Project>
            """);
        Write(root, "App/Marker.cs", "namespace App; public static class Marker { public static int Use() => Mid.M.Use(); }\n");
        var victim = Plant(root, "Lib/legacy/Lib.dll");
        await AssertDetectedAsync(root, "transitive", victim, cancellationToken);
    }

    [Test]
    [Timeout(420_000)]
    public async Task fresh_checkout_run_executes_a_test(CancellationToken cancellationToken)
    {
        var root = BeginRepo();
        Write(root, "App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net9.0</TargetFramework>
                <ImplicitUsings>disable</ImplicitUsings>
                <Nullable>disable</Nullable>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="TUnit" Version="1.95.10" />
              </ItemGroup>
            </Project>
            """);
        Write(root, "App/FreshProbe.cs", "public sealed class FreshProbe { [TUnit.Core.Test] public void one() { } }");
        Commit(root);
        Directory.Exists(Path.Combine(root, "App", "obj")).ShouldBeFalse("a fresh checkout has no normal obj cache");

        var tool = await RunToolAsync(root, "fresh-tool", "/*/*/FreshProbe/*", "1", cancellationToken);
        tool.Exit.ShouldBe(0, tool.Output);
        tool.Output.ShouldContain("executed=1", Case.Sensitive);
        tool.Output.ShouldContain("buildSource=verified", Case.Sensitive);
        var report = Directory.GetFiles(Path.Combine(root, ".antiphon", "tool-results"), "report.json", SearchOption.AllDirectories).Single();
        (await ValidateReceiptAsync(report, GitOut(root, "rev-parse", "HEAD").Trim())).Exit.ShouldBe(0, "a fresh green row qualifies");
    }
}
