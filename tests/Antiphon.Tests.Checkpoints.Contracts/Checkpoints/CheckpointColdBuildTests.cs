using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;
using Antiphon.Checkpoints;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

[Category("Integration")]
[Category("Slow")]
[ParallelLimiter<CheckpointToolSpawnLimit>]
public sealed class CheckpointColdBuildTests : CheckpointTestBase
{
    private const string Project = "tests/Antiphon.SessionRunner.Tests/Probe.csproj";
    private const string Filter = "/*/*/ColdBuildProbe/*";

    // A build that changes a tracked file (the Tamper target's WriteLinesToFile of keep.txt, scripted below ProcessDriver)
    // is caught by the tracked-status re-read after the build (2026-12-21: source_changed) and leaves a red terminal
    // report; the file keeps the build's bytes.
    [Test]
    [Timeout(180_000)]
    public async Task C1734_Real_tampering_keeps_a_red_terminal_report(CancellationToken cancellationToken)
    {
        var fixture = CreateFixture(tamper: true);
        var factory = new ScriptedBuildProcessFactory
        {
            Build = child =>
            {
                child.Write(Path.Combine(fixture.Root, "keep.txt"), "CHANGED" + Environment.NewLine);
                return child.StandardBuild();
            },
        };
        var result = await RunToolAsync(fixture, cancellationToken, factory);
        factory.Builds.Count.ShouldBe(1, result.Detail);
        result.Exit.ShouldBe(2, result.Detail);
        result.Report!.Builds.Single().SlotReason.ShouldBe("source_changed");
        File.ReadAllText(Path.Combine(fixture.Root, "keep.txt")).Trim().ShouldBe("CHANGED");
    }

    // A null factory builds for real.
    private async Task<(int Exit, string Detail, ReportModel? Report)> RunToolAsync(Fixture fixture, CancellationToken cancellationToken,
        ScriptedBuildProcessFactory? factory = null)
    {
        var output = new StringWriter();
        var isolated = factory is null ? fixture.Git.ToolRuntime(output) : factory.ToolRuntime(fixture.Git, output);
        var runtime = new CheckpointApp.Runtime
        {
            Driver = isolated.Driver, Output = output, EnvironmentLookup = _ => null,
            Slots = new FixedSlotClient("off"),
        };
        var manifest = new CheckpointManifest
        {
            ResultsRoot = ".antiphon/cold-tool",
            Builds = [new BuildSpec { Id = "bin-c1734", Project = Project, OutputPath = "bin-c1734/" }],
            Checkpoints = [new CheckpointSpec
            {
                Id = "CP-1", After = ["all"], Build = "bin-c1734", Filter = Filter,
                MinExecuted = 1, Expect = ["ColdBuildProbe"],
            }],
        };
        var sha = fixture.Git.Git(fixture.Root, "rev-parse", "HEAD").Trim();
        var run = CheckpointApp.CreateRun(manifest, new RunRequest
        {
            ExpectedSourceSha = sha, Slots = "off",
        }, fixture.Root, runtime);
        var exit = await CheckpointApp.ExecuteAsync(run, cancellationToken, runtime);
        var state = new RunStateStore().TryRead(Path.Combine(run, "state.json"));
        state.ShouldNotBeNull(output.ToString());
        state.Phase.ShouldBe("done", output.ToString());
        state.ExitCode.ShouldBe(exit);
        ReportWriter.RequiredReceiptRefusal(run, state).ShouldBeNull(output.ToString());
        var report = JsonSerializer.Deserialize<ReportModel>(File.ReadAllText(Path.Combine(run, "report.json")), CheckpointApp.Json)!;
        report.Commit.ShouldBe(sha);
        report.ExitCode.ShouldBe(exit);
        report.Rows.Count.ShouldBe(1);
        var detail = File.ReadAllText(Path.Combine(run, "report.md"));
        Console.WriteLine(detail);
        return (exit, detail, report);
    }

    private Fixture CreateFixture(bool tamper = false)
    {
        var scope = TempDir();
        var root = Path.Combine(scope, "repo");
        Directory.CreateDirectory(root);
        var git = CheckpointFixtureGitEnvironment.Create(Path.Combine(scope, "git-isolation"));
        git.Git(root, "init", "-b", "card1734");
        Write(".gitignore", "bin/\nobj/\nbin-*/\n.antiphon/\n");
        Write("keep.txt", "ORIGINAL\n");
        Write("Directory.Build.props", "<Project><PropertyGroup><DefaultItemExcludes>$(DefaultItemExcludes);bin-*/**</DefaultItemExcludes></PropertyGroup></Project>");
        Write("src/Antiphon.PtyHost/Antiphon.PtyHost.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net9.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup>
              <Target Name="NativePayload" AfterTargets="Build">
                <WriteLinesToFile File="$(TargetDir)libporta_pty.so" Lines="C1734 native payload" Overwrite="true" />
              </Target>
            </Project>
            """);
        Write("src/Antiphon.PtyHost/Program.cs", "System.Console.WriteLine(1734);");
        var app = XDocument.Parse("""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net9.0</TargetFramework><OutputType>Exe</OutputType>
                <IsTestProject>true</IsTestProject><EnableMicrosoftTestingPlatformRunner>true</EnableMicrosoftTestingPlatformRunner>
              </PropertyGroup>
              <ItemGroup><PackageReference Include="TUnit" Version="1.95.10" /></ItemGroup>
            </Project>
            """);
        // Execute the shipped target verbatim, including its OS selection and child command.
        var shipped = XDocument.Load(Path.Combine(CheckpointFixtures.RepoRoot,
            "tests/Antiphon.PtyHost.Tests/Antiphon.PtyHost.Tests.csproj"));
        app.Root!.Add(new XElement(shipped.Root!.Elements("Target").Single(target =>
            (string?)target.Attribute("Name") == "CopyOwnedPtyHostAppHost")));
        if (tamper) app.Root.Add(XElement.Parse("""
            <Target Name="Tamper" AfterTargets="Build"><WriteLinesToFile File="$(MSBuildThisFileDirectory)../../keep.txt" Lines="CHANGED" Overwrite="true" /></Target>
            """));
        Write(Project, app.ToString());
        Write("tests/Antiphon.SessionRunner.Tests/Probe.cs", """
            public sealed class ColdBuildProbe
            {
                [TUnit.Core.Test]
                public void Native_payload_is_staged()
                {
                    var root = System.AppContext.BaseDirectory;
                    if (!System.IO.File.Exists(System.IO.Path.Combine(root, "Antiphon.PtyHost")))
                        throw new System.Exception("native apphost was not staged");
                    if (System.IO.File.ReadAllText(System.IO.Path.Combine(root, "libporta_pty.so")).Trim() != "C1734 native payload")
                        throw new System.Exception("native payload was not staged");
                }
            }
            """);
        git.Git(root, "add", "-A");
        git.Git(root, "-c", "user.email=card1734@example.invalid", "-c", "user.name=card1734",
            "-c", "commit.gpgsign=false", "commit", "--no-verify", "-m", "fixture");
        return new Fixture(root, git);

        void Write(string relative, string text)
        {
            var path = Path.Combine(root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // LF on every platform: a committed CR sends every source reading of the run to git (sixty children).
            File.WriteAllText(path, text.ReplaceLineEndings("\n"));
        }
    }

    private sealed record Fixture(string Root, CheckpointFixtureGitEnvironment Git);
}
