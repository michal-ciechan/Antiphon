using Antiphon.Server.Application.Settings;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0672 D-8 (review 3488192e (3)): the land yield budget is validated with the other
/// Delegation options, 0 (disabled) through 600 seconds, and a failure names the key.
/// </summary>
[Category("Unit")]
public sealed class DelegationLeaseSettingsTests
{
    private const string Key = "Delegation:LandYieldToDispatchMaxSeconds";

    [Test]
    [Arguments(-1)]
    [Arguments(601)]
    [Arguments(int.MaxValue)]
    public void LandYieldToDispatchMaxSeconds_outside_zero_to_600_is_a_failure_naming_the_key(int seconds)
    {
        var result = new DelegationSettingsValidator().Validate(null, new DelegationSettings { LandYieldToDispatchMaxSeconds = seconds });

        result.Succeeded.ShouldBeFalse();
        result.Failures.ShouldNotBeNull().ShouldContain(f => f.Contains(Key));
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(90)]
    [Arguments(600)]
    public void LandYieldToDispatchMaxSeconds_from_zero_to_600_validates(int seconds)
    {
        var result = new DelegationSettingsValidator().Validate(null, new DelegationSettings { LandYieldToDispatchMaxSeconds = seconds });

        result.Succeeded.ShouldBeTrue(string.Join("; ", result.Failures ?? []));
    }

    [Test]
    public void The_default_budget_is_90_seconds()
    {
        new DelegationSettings().LandYieldToDispatchMaxSeconds.ShouldBe(90);
    }

    /// <summary>CARD-2878. Old withheld notes are folded after a day; 0 turns it off.</summary>
    [Test]
    [Arguments(-1, false)]
    [Arguments(0, true)]
    [Arguments(8760, true)]
    [Arguments(8761, false)]
    public void C2878_FoldWithheldNotesAfterHours_defaults_to_24_and_is_validated(int hours, bool valid)
    {
        new DelegationSettings().FoldWithheldNotesAfterHours.ShouldBe(24);
        var result = new DelegationSettingsValidator().Validate(null, new DelegationSettings { FoldWithheldNotesAfterHours = hours });

        (result.Failures ?? []).Any(f => f.Contains("Delegation:FoldWithheldNotesAfterHours")).ShouldBe(!valid);
    }

    /// <summary>CARD-1076 D-2. The remote-prep push budget defaults to 20 minutes and rejects 0.</summary>
    [Test]
    [Arguments(0, false)]
    [Arguments(1, true)]
    [Arguments(20, true)]
    public void C1076_RemotePrepPushBudgetMinutes_defaults_to_20_and_rejects_below_1(int minutes, bool valid)
    {
        new DelegationSettings().RemotePrepPushBudgetMinutes.ShouldBe(20);
        var result = new DelegationSettingsValidator().Validate(
            null, new DelegationSettings { RemotePrepPushBudgetMinutes = minutes });
        if (valid)
        {
            result.Succeeded.ShouldBeTrue(string.Join("; ", result.Failures ?? []));
            return;
        }

        result.Succeeded.ShouldBeFalse();
        result.Failures.ShouldNotBeNull()
            .ShouldContain("Delegation:RemotePrepPushBudgetMinutes must be at least 1.");
    }

    /// <summary>CARD-1082 D-1/V-30. Sync debt defaults on; the attention age rejects 0.</summary>
    [Test]
    [Arguments(0, false)]
    [Arguments(1, true)]
    [Arguments(30, true)]
    public void C1082_RunnerSyncDebtSettingsDefaultOnAndAttentionFloor(int minutes, bool valid)
    {
        var defaults = new DelegationSettings();
        defaults.RunnerSyncDebtOnSettlement.ShouldBeTrue();
        defaults.RunnerSyncDebtAttentionMinutes.ShouldBe(30);
        var result = new DelegationSettingsValidator().Validate(
            null, new DelegationSettings { RunnerSyncDebtAttentionMinutes = minutes });
        if (valid)
        {
            result.Succeeded.ShouldBeTrue(string.Join("; ", result.Failures ?? []));
            return;
        }

        result.Succeeded.ShouldBeFalse();
        result.Failures.ShouldNotBeNull()
            .ShouldContain("Delegation:RunnerSyncDebtAttentionMinutes must be at least 1.");
    }
}
