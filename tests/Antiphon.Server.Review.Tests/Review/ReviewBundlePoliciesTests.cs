using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #302: the org and team bundles' top-level <c>policy</c>, read from the layer repo as a run reads its bundles, for the keys read per
/// viewer or per team (queue chips and sections, chasers), and kept for <c>Review:Layers:PolicyCacheSeconds</c>.
/// </summary>
[Category("Unit")]
public sealed class ReviewBundlePoliciesTests
{
    private const string Tip = "b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2";
    private const string Next = "c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3";

    [Test]
    public async Task GH302_the_org_and_team_bundles_policy_is_read_from_the_layer_repo_and_kept_for_the_cache_time()
    {
        var host = new ScriptedCodeHost();
        host.Capabilities = host.Capabilities with { CanReadFiles = true };
        host.FileContents[(Tip, "company/policy.yaml")] = "policy:\n  queueFilters:\n    - name: Stale\n      query: age:>7d\n";
        host.FileContents[(Tip, "teams/payments/policy.yaml")] = "policy:\n  chasers:\n    team:\n      channel: slack:CPAY\n";
        host.FileContents[(Tip, "infra/prompts/reviewer.md")] = "Infra rules.";
        var settings = new ReviewSettings
        {
            Layers = new ReviewLayerSettings
            {
                Org = new ReviewBundleSourceSettings { Repo = "acme/review-config", Path = "company", Sha = Tip },
                Teams = new(StringComparer.OrdinalIgnoreCase)
                {
                    [ReviewLayerSettings.DefaultTeam] = new ReviewBundleSourceSettings { Repo = "acme/review-config", Path = "teams/{team}", Sha = Tip },
                    ["acme/infra"] = new ReviewBundleSourceSettings { Repo = "acme/review-config", Path = "infra", Sha = Tip },
                    ["mobile"] = new ReviewBundleSourceSettings { Repo = "acme/review-config", Path = "mobile", Sha = Tip },
                },
            },
        };
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 16, 9, 0, 0, TimeSpan.Zero));
        await using var services = Services(host, settings);
        var policies = new ReviewBundlePolicies(services.GetRequiredService<IServiceScopeFactory>(), Options.Create(settings), time,
            NullLogger<ReviewBundlePolicies>.Instance);

        (await policies.OrgAsync(CancellationToken.None))!["queueFilters"]![0]!["query"]!.GetValue<string>().ShouldBe("age:>7d");
        (await policies.TeamAsync("@Acme/Payments", CancellationToken.None))!["chasers"]!["team"]!["channel"]!.GetValue<string>()
            .ShouldBe("slack:CPAY", "a team without its own entry reads the default template, {team} being its slug");
        (await policies.TeamAsync("acme/infra", CancellationToken.None)).ShouldBeNull("a bundle without policy.yaml sets nothing");
        (await policies.TeamAsync("not-a-team", CancellationToken.None)).ShouldBeNull("a key that is not org/team names no team");
        policies.NamedTeams().ShouldBe(["acme/infra"], "the default template and slug-only entries name no team");

        host.FileContents[(Tip, "company/policy.yaml")] = "policy:\n  queueFilters:\n    - name: Stale\n      query: age:>30d\n";
        time.Advance(TimeSpan.FromSeconds(299));
        (await policies.OrgAsync(CancellationToken.None))!["queueFilters"]![0]!["query"]!.GetValue<string>()
            .ShouldBe("age:>7d", "kept for PolicyCacheSeconds (300 by default)");
        time.Advance(TimeSpan.FromSeconds(1));
        (await policies.OrgAsync(CancellationToken.None))!["queueFilters"]![0]!["query"]!.GetValue<string>().ShouldBe("age:>30d");

        host.FileContents[(Next, "company/policy.yaml")] = "policy:\n  queueSections:\n    - name: Mine\n      query: waiting:me\n";
        settings.Layers!.Org!.Sha = Next;
        var moved = await policies.OrgAsync(CancellationToken.None);
        moved!.ContainsKey("queueSections").ShouldBeTrue("a changed source (here the pinned commit) is read again at once");

        var held = await policies.OrgAsync(CancellationToken.None);
        held!.Remove("queueSections");
        (await policies.OrgAsync(CancellationToken.None))!.ContainsKey("queueSections").ShouldBeTrue("each caller gets its own copy");
    }

    private static ServiceProvider Services(ScriptedCodeHost host, ReviewSettings settings) =>
        new ServiceCollection()
            .AddSingleton<ICodeHost>(host)
            .AddSingleton(Options.Create(new ReviewCodeHostSettings
            {
                Hosts = new(StringComparer.OrdinalIgnoreCase) { [ReviewCodeHostSettings.DefaultGitHubHostId] = new ReviewCodeHost() },
            }))
            .AddSingleton(Options.Create(settings))
            .AddScoped<CodeHostRouter>()
            .AddScoped<ReviewLayerResolver>()
            .BuildServiceProvider();
}
