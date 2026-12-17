using System.Text;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

[Category("Unit")]
[ParallelLimiter<CheckpointToolSpawnLimit>]
public sealed class CheckpointFixtureGitEncodingTests : CheckpointTestBase
{
    [Test]
    [Arguments(437)]
    [Arguments(850)]
    [Timeout(30_000)]
    public void fixture_git_stdout_keeps_utf8_under_an_oem_default(int codePage, CancellationToken cancellationToken)
    {
        var root = Directory.CreateDirectory(Path.Combine(TempDir(), "repo")).FullName;
        // Group-110 round 39: the repository is set up in process (FixtureGitInProcess, git only where it declines);
        // the git child this test proves is the ls-files read below and how its stdout is decoded.
        _ = FixtureGitInProcess.TryRun(root, ["init", "-q", "-b", "main"]) ?? CheckpointFixtureProcess.Git(root, "init", "-q", "-b", "main");
        const string path = "dir/caf\u00e9.txt";
        Directory.CreateDirectory(Path.Combine(root, "dir"));
        File.WriteAllText(Path.Combine(root, path), "fixture");
        _ = FixtureGitInProcess.TryRun(root, ["add", "-A"]) ?? CheckpointFixtureProcess.Git(root, "add", "-A");

        var start = CheckpointFixtureProcess.CreateGitStartInfo(root, environment: null, "ls-files", "-z");
        // Simulate the decoder .NET would pick for an unset encoding on a legacy console.
        var oemEncoding = CodePagesEncodingProvider.Instance.GetEncoding(codePage)
            ?? throw new InvalidOperationException($"Code page {codePage} is required for the console encoding witness");
        start.StandardOutputEncoding ??= oemEncoding;
        var output = CheckpointFixtureProcess.Run(start, 10_000, cancellationToken);
        output.Exit.ShouldBe(0, output.Stderr);
        output.Stdout.ShouldBe(path + "\0");
    }
}
