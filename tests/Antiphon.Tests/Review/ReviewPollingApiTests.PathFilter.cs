using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>Path filters on a polled repo (GitHub #85): only PRs touching the team's folders get a run.</summary>
public partial class ReviewPollingApiTests
{
    [Test]
    public void The_path_filter_drops_excluded_files_then_matches_any_or_all()
    {
        var any = new ReviewPollingRepo { IncludePaths = ["tenants/team-a/prod-*/**", "tenants/team-b/**"], ExcludePaths = ["**/README.md"] };
        ReviewPoller.MatchesPaths(any, ["tenants/team-a/prod-eu/values.yaml", "tenants/team-c/values.yaml"]).ShouldBeTrue();
        ReviewPoller.MatchesPaths(any, ["tenants/team-a/dev-eu/values.yaml"]).ShouldBeFalse("dev-* is outside prod-*");
        ReviewPoller.MatchesPaths(any, ["tenants/team-b/README.md"]).ShouldBeFalse("an excluded file is ignored, leaving nothing");
        ReviewPoller.MatchesPaths(any, ["TENANTS/Team-B/x.yaml"]).ShouldBeTrue("matching ignores case");

        var all = new ReviewPollingRepo { IncludePaths = ["tenants/team-b/**"], ExcludePaths = ["**/README.md"], PathMatch = "all" };
        ReviewPoller.MatchesPaths(all, ["tenants/team-b/a.yaml", "README.md"]).ShouldBeTrue();
        ReviewPoller.MatchesPaths(all, ["tenants/team-b/a.yaml", "tenants/team-c/a.yaml"]).ShouldBeFalse();

        ReviewPoller.MatchesPaths(new ReviewPollingRepo { ExcludePaths = ["**"] }, ["anything"]).ShouldBeTrue("no include paths keeps today's behaviour");
    }

    [Test]
    public async Task Only_prs_touching_the_include_paths_get_a_run_and_the_skips_are_reported()
    {
        const string monorepo = "acme/deployments-mono";
        const int teamA = 801;
        const int teamC = 802;
        var settings = factory.Services.GetRequiredService<IOptions<ReviewPollingSettings>>().Value;
        var original = settings.Repos;
        // Its own repository identity: under the shared DefaultIdentity the 801 run would belong to every other
        // case's repository, and their passes would refresh it as a closed PR.
        var monorepoIdentity = new CodeHostRepositoryIdentity(new Uri("https://github.example/api/v3/"), 8085);
        var originalIdentity = factory.Host.RepositoryIdentity;
        factory.Host.RepositoryIdentity = target => target.Repo == monorepo ? monorepoIdentity : originalIdentity?.Invoke(target);
        factory.Host.ContainsPullRequest = (target, number) => target.Repo == monorepo && number is teamA or teamC;
        factory.Host.Open(teamA, "Bump team-a prod", "dana", BaseSha, HeadSha,
            [new("tenants/team-a/prod-eu/values.yaml", CodeHostFileStatus.Modified, 1, 1)], Diff);
        factory.Host.Open(teamC, "Bump team-c", "erin", BaseSha, HeadSha,
            [new("tenants/team-c/prod-eu/values.yaml", CodeHostFileStatus.Modified, 1, 1), new("tenants/team-a/README.md", CodeHostFileStatus.Modified, 1, 0)], Diff);
        using var client = factory.CreateClient();
        try
        {
            settings.Repos = [new ReviewPollingRepo { Repo = monorepo, IncludePaths = ["tenants/team-a/**"], ExcludePaths = ["**/README.md"] }];
            var poller = ActivatorUtilities.CreateInstance<ReviewPoller>(factory.Services);

            var pass = await PassAsync(poller);
            (pass.OpenPullRequests, pass.RunsStarted, pass.PathSkipped).ShouldBe((2, 1, 1));
            var runs = (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs?repo={Uri.EscapeDataString(monorepo)}"))
                .GetProperty("items").EnumerateArray().Select(r => r.GetProperty("subject").GetProperty("prNumber").GetInt32()).ToList();
            runs.ShouldBe([teamA], "802 touches team-c, and its team-a README is excluded");

            pass = await PassAsync(poller);
            (pass.RunsStarted, pass.PathSkipped).ShouldBe((0, 1), "the skipped PR stays skipped while its head is unchanged");

            var polling = await client.GetFromJsonAsync<JsonElement>("/api/review-polling");
            var configured = polling.GetProperty("repos").EnumerateArray().Single();
            configured.GetProperty("includePaths").EnumerateArray().Select(p => p.GetString()).ShouldBe(["tenants/team-a/**"]);
            configured.GetProperty("pathMatch").GetString().ShouldBe("any");
            polling.GetProperty("lastPass").GetProperty("repos").EnumerateArray().Single().GetProperty("pathSkipped").GetInt32().ShouldBe(1);
        }
        finally
        {
            settings.Repos = original;
            factory.Host.ContainsPullRequest = null;
            factory.Host.RepositoryIdentity = originalIdentity;
        }
    }
}
