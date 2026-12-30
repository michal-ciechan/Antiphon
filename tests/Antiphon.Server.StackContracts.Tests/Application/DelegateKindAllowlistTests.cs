using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// The kinds that the delegate command offers against the kinds that the server accepts. The other cases of the command are
/// DelegateScriptKindTests in Antiphon.OperatorCli.Tests, which builds no server project.
/// </summary>
[Category("Unit")]
public sealed class DelegateKindAllowlistTests
{
    [Test]
    public void the_commands_kind_choices_are_exactly_the_servers_allowlist()
    {
        // The two halves are separate projects, and CARD-0099 is the second time they had to move
        // together. A choice list narrower than the server silently makes a kind undispatchable; one
        // wider than it turns a clean refusal into a 422 round trip.
        var kinds = Antiphon.Nightly.DelegateCliOptions.Kinds;

        foreach (var kind in AgentTaskService.DelegatableKinds)
            kinds.ShouldContain(kind.ToString());
        foreach (var kind in Enum.GetValues<AgentKind>())
        {
            if (AgentTaskService.DelegatableKinds.Contains(kind))
                continue;
            kinds.ShouldNotContain(kind.ToString());
        }
    }
}
