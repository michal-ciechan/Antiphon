using System.Diagnostics;
using Antiphon.Nightly;
using Antiphon.Tests.Infrastructure;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

/// <summary>
/// CARD-1545 S1a. Ordinary Unit roster for the six live identities. Since unit 60 they live in tests/Antiphon.LiveClaude.Tests,
/// which this project builds only so the roster can list its discovery; nothing here runs it.
/// Classification is Unit, not Integration: the method is parameterless inventory and does not host a session.
/// The roster (W2-nightly S24, LiveLaneRoster.cs) runs in-process; it lists the live assembly's tests in a child
/// (dotnet exec --list-tests) with its capture under .antiphon/live-lane-capture, hence the strict lane.
/// </summary>
[Category("Unit")]
[Category("RepositoryInvariant")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class LiveClaudeCoreRosterTests
{
    [Test]
    public void ExactCoreRoster()
    {
        var repo = DockerStackDocuments.RepoRoot;
        var clock = Stopwatch.StartNew();
        var result = LiveLaneRoster.RunCase(repo, LiveLaneRoster.LiveClaudeProject, CensusAssemblies.PathOf(LiveLaneRoster.LiveClaudeProject));
        var phase = ReadPhase(repo);
        result.ExitCode.ShouldBe(0, $"C1545 ExactCoreRoster discovery exit error={result.Error} elapsedMs={clock.ElapsedMilliseconds} phase={phase}");
        result.DiscoveryOk.ShouldBeTrue($"C1545 ExactCoreRoster discoveryOk error={result.Error} elapsedMs={clock.ElapsedMilliseconds} phase={phase}");
        result.Failures.ShouldBeEmpty(string.Join('\n', result.Failures));
    }

    private static string ReadPhase(string repo)
    {
        var path = Path.Combine(repo, ".antiphon", "live-lane-capture", "phase.log");
        if (!File.Exists(path))
            return "";
        var text = File.ReadAllText(path).Trim();
        return text.Length <= 800 ? text : text[^800..];
    }
}
