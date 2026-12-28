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
            // Smaller builds group 3b: the pty, runner and fake agent classes that came from Antiphon.Tests.
            typeof(Antiphon.Tests.Agents.Card1277PtyHostFixtureTests),
            typeof(Antiphon.Tests.Agents.ClaudeAdapterEffortPromptTests),
            typeof(Antiphon.Tests.Agents.DirectSessionRunnerClientDisposalTests),
            typeof(Antiphon.Tests.Agents.SessionRunnerRuntimeTests),
            typeof(Antiphon.Tests.Application.Codex.CodexCliObservationGapTests),
            typeof(Antiphon.Tests.Application.Codex.CodexCliObservationTests),
            typeof(Antiphon.Tests.Application.DelegationBriefCeilingPtyTests),
            typeof(Antiphon.Tests.Application.GrokDelegateEndToEndTests),
            typeof(Antiphon.Tests.Application.GrokSignInRuntimeTests),
            typeof(Antiphon.Tests.Application.RunnerCodexCliEvidenceTests),
            typeof(Antiphon.Tests.Application.UnixDelegateLaunchArgvTests),
        ];
        foreach (var type in expected)
        {
            Attribute.GetCustomAttribute(type, typeof(ParallelLimiterAttribute<ProcessSpawnLimit>))
                .ShouldNotBeNull($"{type.Name} must carry [ParallelLimiter<ProcessSpawnLimit>]");
        }
    }
}