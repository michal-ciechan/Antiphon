using Antiphon.Server.Domain.Enums;
using Shouldly;

namespace Antiphon.Tests.Application;

internal static class GrokRulesLaunchReadAssertions
{
    public static async Task RefusedAsync(GrokRulesReadSite site)
    {
        await using var fx = await GrokRulesLaunchReadRefusalFixture.CreateAsync(site, limiter: true);
        fx.Enqueue();
        var mid = await fx.WaitForRetryOrFailureAsync();
        fx.AdmissionDeferred.ShouldBeTrue();
        mid.FailureReason.ShouldBeNull();
        mid.Status.ShouldNotBe(SessionStatus.Failed);
        await fx.StopSessionAsync();
        await fx.IdleAsync();

        var final = await fx.ReadSessionAsync();
        final.FailureReason.ShouldBeNull();
        final.Status.ShouldNotBe(SessionStatus.Failed);
        fx.CapabilityReads.ShouldBeGreaterThanOrEqualTo(6);
        fx.SessionPosts.ShouldBe(0);
        fx.Killed.ShouldBeFalse();
        if (site == GrokRulesReadSite.PrepareLaunch)
        {
            fx.StartAttempts.ShouldBe(0);
            final.RulesGeneration.ShouldBeNull();
        }
        else
        {
            fx.StartAttempts.ShouldBeGreaterThanOrEqualTo(2);
        }
    }

    public static async Task MissingAsync(GrokRulesReadSite site)
    {
        await using var fx = await GrokRulesLaunchReadRefusalFixture.CreateAsync(site, limiter: false);
        fx.Enqueue();
        await fx.IdleAsync();

        var row = await fx.ReadSessionAsync();
        row.Status.ShouldBe(SessionStatus.Failed);
        row.FailureReason.ShouldNotBeNull();
        row.FailureReason.ShouldContain("does not advertise");
        fx.AdmissionDeferred.ShouldBeFalse();
        fx.CapabilityReads.ShouldBe(1);
        fx.SessionPosts.ShouldBe(0);
        if (site == GrokRulesReadSite.PrepareLaunch)
        {
            fx.Killed.ShouldBeFalse();
            fx.StartAttempts.ShouldBe(0);
            row.RulesGeneration.ShouldBeNull();
        }
        else
        {
            fx.Killed.ShouldBeTrue();
            fx.StartAttempts.ShouldBe(1);
        }
    }
}
