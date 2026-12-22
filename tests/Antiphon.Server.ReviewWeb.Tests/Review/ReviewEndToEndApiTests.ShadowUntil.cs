using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #145 item 4: <c>Review:Policy:Repos:&lt;repo&gt;:ShadowUntil</c> makes a repo's runs dry runs until that moment, and runs
/// started after it are live, with no other change.
/// </summary>
public partial class ReviewEndToEndApiTests
{
    private const string ShadowUntilRepo = "acme/shadow-until";

    [Test]
    public async Task A_repo_shadowed_until_a_date_starts_dry_runs_before_it_and_live_runs_after_it()
    {
        const int before = 2470, after = 2471;
        var beforePr = OpenMajorPr(before);
        var afterPr = OpenMajorPr(after);
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        using var client = factory.CreateClient();
        try
        {
            policy.Repos[ShadowUntilRepo] = new() { ShadowUntil = DateTime.UtcNow.AddDays(1) };
            var shadowed = await StartAsync(client, ShadowUntilRepo, before);
            var dry = await WaitForAsync(client, shadowed, "Closed");
            dry.GetProperty("dryRun").GetBoolean().ShouldBeTrue("the run started before ShadowUntil");
            beforePr.Read(p => p.Reviews.Count).ShouldBe(0);

            policy.Repos[ShadowUntilRepo] = new() { ShadowUntil = DateTime.UtcNow.AddMinutes(-1) };
            var live = await StartAsync(client, ShadowUntilRepo, after);
            (await WaitForAsync(client, live, "AwaitingFixes")).GetProperty("dryRun").GetBoolean().ShouldBeFalse("the run started after ShadowUntil");
            afterPr.Read(p => p.Reviews.Count).ShouldBe(1);
        }
        finally
        {
            policy.Repos.Remove(ShadowUntilRepo);
        }
    }

    [Test]
    public async Task A_request_can_still_ask_for_a_dry_run_after_the_shadow_ends()
    {
        const int number = 2472;
        var pr = OpenMajorPr(number);
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        using var client = factory.CreateClient();
        try
        {
            policy.Repos[ShadowUntilRepo] = new() { ShadowUntil = DateTime.UtcNow.AddDays(-1) };
            var id = await StartDryRunAsync(client, ShadowUntilRepo, number);
            (await WaitForAsync(client, id, "Closed")).GetProperty("dryRun").GetBoolean().ShouldBeTrue();
            pr.Read(p => p.Reviews.Count).ShouldBe(0);
        }
        finally
        {
            policy.Repos.Remove(ShadowUntilRepo);
        }
    }
}
