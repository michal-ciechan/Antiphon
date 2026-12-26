using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public class BootWedgeContractTests
{
    [Test]
    public void boot_wedged_is_appended_after_queued_input_never_converted()
    {
        ((int)AgentIncidentKind.QueuedInputNeverConverted).ShouldBe(43);
        ((int)AgentIncidentKind.BootWedged).ShouldBe(44);
        ((int)AgentIncidentKind.ProviderSignInRequired).ShouldBe(45);
        ((int)AttentionKind.UnmarkedWaiting).ShouldBe(23);
    }

    [Test]
    public void boot_wedge_relaunch_limit_defaults_to_one()
    {
        new DelegationSettings().BootWedgeRelaunchLimit.ShouldBe(1);
    }
}
