using System.Runtime.InteropServices;
using System.Text.Json;
using Antiphon.Checkpoints;
using Antiphon.Tests.Infrastructure;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

// Shared fixture of the head-mode and clean-source row tests (group-110 round 16): CheckpointCleanSourceTests holds the
// scripted and refusal cases, CheckpointCleanSourceBuildContractTests (the checkpoint contracts suite) the one real
// head-mode SDK row. A committed App project, the row verb, the validate verb and hard-link creation.
public abstract class CheckpointCleanSourceFixture : CheckpointTestBase
{
    private protected const string Project = "App/App.csproj";

    private protected static readonly string[] WarmFolders = ["bin", "obj", "bin-foreign"];

    // --clean-outputs is an accepted no-op since 2026-12-21: the build writes the project's standard bin/ and obj/, the
    // run owns no output, and nothing is deleted whether or not it is requested. The row's name is never a folder.
    private protected static void AssertCleanedOnlyWhenRequested(string repo, ReportModel report, bool cleanOutputs)
    {
        report.CleanedOutputs.ShouldBeFalse(cleanOutputs ? "--clean-outputs is a no-op" : "nothing is cleaned");
        Directory.Exists(Path.Combine(repo, "App/bin-clean-source")).ShouldBeFalse("the row's name is never a folder");
        foreach (var folder in WarmFolders)
            File.ReadAllText(Path.Combine(repo, "App", folder, "kept.txt")).ShouldBe("warm");
    }

    // LF on every platform, as a Linux checkout of this file already writes it: under a Windows CRLF checkout the raw
    // strings held CR, so every head-mode source read of a fresh (racy) fixture commit declined to five git children.
    // The racy CR decline itself is CheckpointHeadSourceInProcessTests' autocrlf-racy and ident-racy scenarios.
    private protected static void WriteSdkProject(string repo, string body)
    {
        File.WriteAllText(Path.Combine(repo, Project), $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net9.0</TargetFramework>
                <OutputType>Exe</OutputType>
              </PropertyGroup>
              <ItemGroup><PackageReference Include="TUnit" Version="1.95.10" /></ItemGroup>
              {body}
            </Project>
            """.ReplaceLineEndings("\n"));
        File.WriteAllText(Path.Combine(repo, "App/Fixture.cs"), """
            public class CustodyWitness
            {
                [TUnit.Core.Test]
                public void Passes() { }
            }
            """.ReplaceLineEndings("\n"));
    }

    private protected static Task<(int Exit, string Output, ReportModel Report)> RealRow(
        string repo, string? sha, IDriver? driver, params string[] flags) => RealRowWith(null, repo, sha, driver, flags);

    // The row verb with its git reads answered by <paramref name="git"/> (null: the real adapter).
    private protected static async Task<(int Exit, string Output, ReportModel Report)> RealRowWith(
        ICheckpointGit? git, string repo, string? sha, IDriver? driver, params string[] flags)
    {
        using var output = new StringWriter();
        var results = Path.Combine(repo, ".antiphon/real-row");
        var exit = await Antiphon.Checkpoints.Program.RunAsync(RowArguments(repo, sha, results, flags),
            new CheckpointApp.Runtime { Driver = driver, Output = output, Git = git });
        var report = Directory.GetFiles(results, "report.json", SearchOption.AllDirectories).Single();
        return (exit, output.ToString(), JsonSerializer.Deserialize<ReportModel>(File.ReadAllText(report), CheckpointApp.Json)!);
    }

    private protected static async Task<(int Exit, string Output)> ValidateRow(string repo, string sha)
    {
        using var output = new StringWriter();
        var report = Directory.GetFiles(Path.Combine(repo, ".antiphon/real-row"), "report.json", SearchOption.AllDirectories).Single();
        var exit = await Antiphon.Checkpoints.Program.RunAsync(
            ["validate", "--repo-root", repo, "--evidence", report, "--expected-source-sha", sha],
            new CheckpointApp.Runtime { Output = output });
        return (exit, output.ToString());
    }

    private protected static string[] RowArguments(string repo, string? sha, string results, params string[] flags) =>
        [
            "row", "--repo-root", repo, "--name", "CP-real", "--project", Project, "--output-path", "bin-clean-source/",
            "--filter", "/*/*/CustodyWitness/Passes", "--results-root", results,
            ..(sha is null ? Array.Empty<string>() : new[] { "--expected-source-sha", sha }),
            "--slots", "off", "--row-timeout", "45s", ..flags,
        ];

    private protected (string Root, string Sha) CreateRepository()
    {
        var root = TempDir();
        Directory.CreateDirectory(Path.Combine(root, "App"));
        File.WriteAllText(Path.Combine(root, Project),
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net9.0</TargetFramework></PropertyGroup></Project>");
        File.WriteAllText(Path.Combine(root, ".gitignore"), ".antiphon/\nclient/node_modules/\nbin-*/\n");
        FixtureGit(root, "init", "-b", "fixture");
        return (root, Commit(root));
    }

    private protected static string Commit(string root)
    {
        FixtureGit(root, "add", "-A");
        FixtureGit(root, "-c", "user.email=checkpoint@example.invalid", "-c", "user.name=checkpoint",
            "-c", "commit.gpgsign=false", "commit", "--no-verify", "-m", "fixture");
        return FixtureGit(root, "rev-parse", "HEAD").Trim();
    }

    // Fixture setup (group-110 round 23): the common setup shapes run in process (FixtureGitInProcess), anything else
    // in a git child. The rows and validators under test still read the repository their own way; the setup's
    // fidelity to git is CheckpointFixtureGitEnvironmentTests.fixture_setup_in_process_leaves_what_git_would.
    private protected static string FixtureGit(string root, params string[] args) =>
        FixtureGitInProcess.TryRun(root, args) ?? CheckpointFixtureProcess.Git(root, args);

    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int LinkUnix(string existing, string alias);

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LinkWindows(string alias, string existing, IntPtr reserved);

    internal static void CreateHardLink(string existing, string alias)
    {
        if (OperatingSystem.IsWindows())
            LinkWindows(alias, existing, IntPtr.Zero).ShouldBeTrue(Marshal.GetLastPInvokeError().ToString());
        else if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            LinkUnix(existing, alias).ShouldBe(0, Marshal.GetLastPInvokeError().ToString());
        else
            Skip.Test("hard-link custody qualification requires Linux, macOS or Windows");
    }
}
