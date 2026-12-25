using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests;

/// <summary>
/// CARD-1729 phase 6: the PTY classes that moved here from Antiphon.Tests keep the 1-wide process-spawn lane of this
/// assembly. The roster is a floor, not a census (as in Antiphon.Tests and Antiphon.SessionRunner.Tests). Its own name keeps the class-name selectors' ProcessSpawnLimitTests rows on the other projects.
/// </summary>
[Category("Unit")]
public class TuiProcessSpawnLimitTests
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
            typeof(Antiphon.Tests.Agents.RawPtyAdapterTests),
            // Herdr/Codex extraction slice 2: CodexAdapterLocalShellTests moved to Antiphon.Agents.Codex.Tests.
            typeof(Antiphon.Tests.Agents.ClaudeAdapterLocalShellTests),
        ];
        foreach (var type in expected)
        {
            Attribute.GetCustomAttribute(type, typeof(ParallelLimiterAttribute<ProcessSpawnLimit>))
                .ShouldNotBeNull($"{type.Name} must carry [ParallelLimiter<ProcessSpawnLimit>]");
        }
    }
}