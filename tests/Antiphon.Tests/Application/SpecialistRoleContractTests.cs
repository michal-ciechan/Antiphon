using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0352 S1: the next specialist cannot be forgotten at one of fifty <c>AgentTaskRole.Check</c>
/// comparison sites. The compiler keeps Check-specific semantics in their owner files
/// (SpecialistRoleAnalyzer, ANT1028/ANT1029, unit-tested in tests/Antiphon.Tests/Analyzers);
/// everything else asks <see cref="AgentTaskRoles"/>, whose specialist set this class pins.
/// </summary>
[Category("Unit")]
public class SpecialistRoleContractTests
{
    [Test]
    public void IsSpecialist_covers_check_distill_and_diagnose_only()
    {
        foreach (var role in Enum.GetValues<AgentTaskRole>())
        {
            var expected = role is AgentTaskRole.Check or AgentTaskRole.Distill or AgentTaskRole.Diagnose;
            AgentTaskRoles.IsSpecialist(role).ShouldBe(expected, role.ToString());
        }
    }
}
