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

    /// <summary>
    /// GitHub #85: a skipped PR's files are listed once per head (the call count, not the pass totals); a new head or a
    /// changed filter is judged again; a rename whose old path matches passes; and a listing failure is neither counted as
    /// skipped nor remembered.
    /// </summary>
    [Test]
    public async Task The_path_verdict_is_listed_once_per_head_and_judged_again_on_a_new_head_or_filter()
    {
        const string repo = "acme/deployments-filter";
        const int teamA = 811, teamC = 812, docs = 813, renamed = 814, failing = 815;
        var settings = factory.Services.GetRequiredService<IOptions<ReviewPollingSettings>>().Value;
        var original = settings.Repos;
        var identity = new CodeHostRepositoryIdentity(new Uri("https://github.example/api/v3/"), 8086);
        var originalIdentity = factory.Host.RepositoryIdentity;
        var listed = new HashSet<int> { teamA, teamC, docs, renamed };
        factory.Host.RepositoryIdentity = target => target.Repo == repo ? identity : originalIdentity?.Invoke(target);
        factory.Host.ContainsPullRequest = (target, number) => target.Repo == repo && listed.Contains(number);
        factory.Host.Open(teamA, "Bump team-a", "dana", BaseSha, HeadSha, [new("tenants/team-a/prod-eu/values.yaml", CodeHostFileStatus.Modified, 1, 1)], Diff);
        factory.Host.Open(teamC, "Bump team-c", "erin", BaseSha, HeadSha, [new("tenants/team-c/prod-eu/values.yaml", CodeHostFileStatus.Modified, 1, 1)], Diff);
        var docsPr = factory.Host.Open(docs, "Docs", "erin", BaseSha, HeadSha, [new("docs/readme.md", CodeHostFileStatus.Modified, 1, 1)], Diff);
        factory.Host.Open(renamed, "Archive a team-a file", "erin", BaseSha, HeadSha,
            [new("archive/old.yaml", CodeHostFileStatus.Renamed, 0, 0, "tenants/team-a/old.yaml")], Diff);
        factory.Host.Open(failing, "Listing fails", "erin", BaseSha, HeadSha, [new("docs/other.md", CodeHostFileStatus.Modified, 1, 1)], Diff);
        int Listings(int number) => factory.Host.ChangedFileListings.GetValueOrDefault(number);
        using var http = factory.CreateClient();
        try
        {
            settings.Repos = [new ReviewPollingRepo { Repo = repo, IncludePaths = ["tenants/team-a/**"] }];
            var poller = ActivatorUtilities.CreateInstance<ReviewPoller>(factory.Services);

            var pass = await PassAsync(poller);
            (pass.OpenPullRequests, pass.RunsStarted, pass.PathSkipped).ShouldBe((4, 2, 2), "813 and 812 are skipped; 814's old path matches");
            (Listings(teamC), Listings(docs)).ShouldBe((1, 1));

            pass = await PassAsync(poller);
            (pass.RunsStarted, pass.PathSkipped).ShouldBe((0, 2));
            (Listings(teamC), Listings(docs)).ShouldBe((1, 1), "an unchanged head is not listed again");

            lock (docsPr)
            {
                docsPr.HeadSha = new string('f', 40);
                docsPr.Files = [new("tenants/team-a/docs.yaml", CodeHostFileStatus.Added, 3, 0)];
            }

            pass = await PassAsync(poller);
            (pass.RunsStarted, pass.PathSkipped).ShouldBe((1, 1), "813's new head touches team-a");
            Listings(teamC).ShouldBe(1);

            settings.Repos = [new ReviewPollingRepo { Repo = repo, IncludePaths = ["tenants/team-a/**", "tenants/team-c/**"] }];
            pass = await PassAsync(poller);
            (pass.RunsStarted, pass.PathSkipped).ShouldBe((1, 0), "a changed filter judges 812 again");

            var runs = (await http.GetFromJsonAsync<JsonElement>($"/api/review-runs?repo={Uri.EscapeDataString(repo)}"))
                .GetProperty("items").EnumerateArray().Select(r => r.GetProperty("subject").GetProperty("prNumber").GetInt32()).Order().ToList();
            runs.ShouldBe([teamA, teamC, docs, renamed]);

            listed.Add(failing);
            factory.Host.ListChangedFilesFailure = number => number == failing
                ? new CodeHostException(CodeHostFailureKind.Unavailable, "502 from the host", 502)
                : null;
            var failed = (await poller.PollOnceAsync("test", CancellationToken.None)).Repos.ShouldHaveSingleItem();
            (failed.RunsStarted, failed.PathSkipped).ShouldBe((0, 0), "a failed listing is not a skip");
            failed.Error.ShouldNotBeNull().ShouldContain($"#{failing}");

            factory.Host.ListChangedFilesFailure = null;
            pass = await PassAsync(poller);
            (pass.RunsStarted, pass.PathSkipped).ShouldBe((0, 1), "the failure left no verdict, so 815 is listed and judged now");
            Listings(failing).ShouldBe(2);
        }
        finally
        {
            settings.Repos = original;
            factory.Host.ContainsPullRequest = null;
            factory.Host.RepositoryIdentity = originalIdentity;
            factory.Host.ListChangedFilesFailure = null;
            foreach (var number in new[] { teamA, teamC, docs, renamed, failing })
                factory.Host.Pr(number).Close();
        }
    }

    /// <summary>
    /// GitHub #85 acceptance: a comment command starts a run whatever the path filter says. The filter only decides which
    /// PRs get a run on their own; a trusted <c>/antiphon review</c> on a PR the filter skipped still starts one.
    /// </summary>
    [Test]
    public async Task A_review_comment_starts_a_run_on_a_pr_the_path_filter_skipped()
    {
        const string repo = "acme/deployments-comment";
        const int teamC = 821;
        var settings = factory.Services.GetRequiredService<IOptions<ReviewPollingSettings>>().Value;
        var original = settings.Repos;
        var identity = new CodeHostRepositoryIdentity(new Uri("https://github.example/api/v3/"), 8087);
        var originalIdentity = factory.Host.RepositoryIdentity;
        factory.Host.RepositoryIdentity = target => target.Repo == repo ? identity : originalIdentity?.Invoke(target);
        factory.Host.ContainsPullRequest = (target, number) => target.Repo == repo && number == teamC;
        factory.Host.Open(teamC, "Bump team-c", "erin", BaseSha, HeadSha, [new("tenants/team-c/prod-eu/values.yaml", CodeHostFileStatus.Modified, 1, 1)], Diff);
        using var http = factory.CreateClient();
        try
        {
            settings.Repos = [new ReviewPollingRepo { Repo = repo, IncludePaths = ["tenants/team-a/**"] }];
            var poller = ActivatorUtilities.CreateInstance<ReviewPoller>(factory.Services);

            var pass = await PassAsync(poller);
            (pass.OpenPullRequests, pass.RunsStarted, pass.PathSkipped).ShouldBe((1, 0, 1), "821 touches only team-c");

            factory.Host.Comment(teamC, "8211", "lee", "COLLABORATOR", "/antiphon review");
            pass = await PassAsync(poller);
            (pass.CommandsHandled, pass.RunsStarted, pass.PathSkipped).ShouldBe((1, 1, 0), "the command starts a run; the PR then has one, so it is not judged");

            var runs = (await http.GetFromJsonAsync<JsonElement>($"/api/review-runs?repo={Uri.EscapeDataString(repo)}"))
                .GetProperty("items").EnumerateArray().Select(r => r.GetProperty("subject").GetProperty("prNumber").GetInt32()).ToList();
            runs.ShouldBe([teamC]);
        }
        finally
        {
            settings.Repos = original;
            factory.Host.ContainsPullRequest = null;
            factory.Host.RepositoryIdentity = originalIdentity;
            factory.Host.Pr(teamC).Close();
        }
    }
}

/// <summary>GitHub #85: the path filter matcher on its own.</summary>
[Category("Unit")]
public class ReviewPollingPathMatchTests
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
}
