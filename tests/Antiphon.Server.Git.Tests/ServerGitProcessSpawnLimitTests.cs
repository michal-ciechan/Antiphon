using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests;

/// <summary>
/// CARD-1729 phase 7: the Git classes that moved here from Antiphon.Tests keep this assembly's process-spawn lanes:
/// the 1-wide strict lane and the CARD-1421 git-only lane. The rosters are floors, not a census (as in Antiphon.Tests
/// and Antiphon.Tests.Tui). Its own name keeps the class-name selectors' ProcessSpawnLimitTests rows on the other projects.
/// </summary>
[Category("Unit")]
public class ServerGitProcessSpawnLimitTests
{
    [Test]
    public void Caps_concurrent_process_spawning_tests_at_one()
    {
        new ProcessSpawnLimit().Limit.ShouldBe(1);
    }

    [Test]
    public void Process_spawning_classes_carry_the_limiter()
    {
        Type[] expected =
        [
            typeof(Antiphon.Tests.Infrastructure.WorktreeManagerFilterChildTests),
            typeof(Antiphon.Tests.Infrastructure.LinuxOwnedGitProcessTests),
            typeof(Antiphon.Tests.Infrastructure.OwnedProcessTreeTests),
            typeof(Antiphon.Tests.Infrastructure.RepositoryLeaseWindowsBoundaryTests),
            typeof(Antiphon.Tests.Infrastructure.RepositoryChildLockTests),
            typeof(Antiphon.Tests.Infrastructure.ServerGitProcessTests),
            typeof(Antiphon.Tests.Infrastructure.WorktreeLockDiagnosticsWindowsTests),
        ];
        foreach (var type in expected)
        {
            Attribute.GetCustomAttribute(type, typeof(ParallelLimiterAttribute<ProcessSpawnLimit>))
                .ShouldNotBeNull($"{type.Name} must carry [ParallelLimiter<ProcessSpawnLimit>]");
        }
    }

    [Test]
    public void Git_only_classes_carry_the_git_lane_limiter()
    {
        Type[] expected =
        [
            typeof(Antiphon.Tests.Infrastructure.GitDiffSpikeTests),
            typeof(Antiphon.Tests.Infrastructure.GitServiceTests),
            typeof(Antiphon.Tests.Infrastructure.WorktreeManagerGitIntegrationTests),
            typeof(Antiphon.Tests.Application.GitIndexLockPathTests),
            typeof(Antiphon.Tests.Application.LandSourceIdentityTests),
            typeof(Antiphon.Tests.Infrastructure.LandingGitTests),
            typeof(Antiphon.Tests.Infrastructure.LandingRegistrationFreshnessTests),
            typeof(Antiphon.Tests.Infrastructure.LandRecoveryCheckoutTests),
            typeof(Antiphon.Tests.Infrastructure.LandRecoveryIgnoredNestedRepositoryTests),
            typeof(Antiphon.Tests.Infrastructure.LandRecoveryIgnoredObstructionTests),
            typeof(Antiphon.Tests.Infrastructure.RepositoryFenceObserverTests),
            typeof(Antiphon.Tests.Infrastructure.RepositoryMutationLeaseDescribeTests),
            typeof(Antiphon.Tests.Infrastructure.StartRefGitDirectoryCleanupTests),
            typeof(Antiphon.Tests.Infrastructure.WorktreeManagerStartRefLocalOnlyTests),
        ];
        foreach (var type in expected)
        {
            Attribute.GetCustomAttribute(type, typeof(ParallelLimiterAttribute<GitProcessSpawnLimit>))
                .ShouldNotBeNull($"{type.Name} must carry [ParallelLimiter<GitProcessSpawnLimit>]");
            Attribute.GetCustomAttribute(type, typeof(ParallelLimiterAttribute<ProcessSpawnLimit>))
                .ShouldBeNull($"{type.Name} belongs to one lane");
        }
    }
}
