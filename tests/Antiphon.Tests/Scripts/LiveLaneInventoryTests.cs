using Antiphon.Nightly;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// CARD-1545 S1a. The live lane's census witnesses (W2-nightly S25, LiveLaneCensus.cs), run in-process; they run git in
/// scratch under .antiphon/live-lane-capture. The gate matrix is LiveLaneInventoryInvariantTests, and the roster of the six
/// live identities is LiveClaudeCoreRosterTests (Antiphon.Tests.AssemblyCensus), which builds and lists the live project.
/// </summary>
[Category("Unit")]
public sealed class LiveLaneInventoryTests
{
    /// <summary>CARD-1645 item 2: a declared additive identity is project, namespace, class and method together.</summary>
    [Test]
    public void CensusAdditiveIdentity()
    {
        var failures = LiveLaneCensus.AdditiveIdentityWitness(LiveLaneProcess.FindRepo());
        failures.ShouldBeEmpty(string.Join('\n', failures));
    }

    /// <summary>CARD-1645 items 1 and 4: the pre-S1 base must be on the landing target; a later tree is refused.</summary>
    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public void CensusTargetScope()
    {
        var failures = LiveLaneCensus.TargetScopeWitness(LiveLaneProcess.FindRepo());
        failures.ShouldBeEmpty(string.Join('\n', failures));
    }

    internal static class LiveLaneProcess
    {
        internal static string FindRepo()
        {
            foreach (var start in new[] { Directory.GetCurrentDirectory(), Path.GetDirectoryName(typeof(LiveLaneInventoryTests).Assembly.Location) })
            {
                if (string.IsNullOrWhiteSpace(start))
                    continue;
                var dir = new DirectoryInfo(start);
                while (dir is not null)
                {
                    if (File.Exists(Path.Combine(dir.FullName, "Antiphon.sln")))
                        return dir.FullName;
                    dir = dir.Parent;
                }
            }

            throw new InvalidOperationException("C1545 repo-root-missing");
        }
    }
}
