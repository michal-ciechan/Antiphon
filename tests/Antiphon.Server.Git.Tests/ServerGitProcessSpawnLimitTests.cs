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
