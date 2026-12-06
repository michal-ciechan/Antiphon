using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

[Category("Integration")]
[NotInParallel("ReviewEndToEnd")]
[ClassDataSource<ReviewTriggerPolicyApiTests.Factory>(Shared = SharedType.PerClass)]
public sealed class ReviewTriggerPolicyApiTests(ReviewTriggerPolicyApiTests.Factory factory)
{
    [Test]
    public async Task Enrollment_and_rule_drive_polling_and_explain_without_repeated_decisions()
    {
        const string repo = "acme/db-enrolled";
        const int pr = 724;
        var identity = new Antiphon.Server.Application.Interfaces.CodeHostRepositoryIdentity(new Uri("https://github.example/api/v3/"), 724);
        var originalIdentity = factory.Host.RepositoryIdentity;
        factory.Host.RepositoryIdentity = target => target.Repo == repo ? identity : originalIdentity!(target);
        factory.Host.ContainsPullRequest = (target, number) => target.Repo == repo && number == pr;
        factory.Host.Open(pr, "Test trigger policy", "alice", "base", "head", [], "");
        using var client = factory.CreateClient();
        var key = Uri.EscapeDataString(identity.Key);
        var enrollment = $"/api/review-triggers/repos/{key}/enrollment";
        var rule = $"/api/review-triggers/rules/repo/{key}";
        try
        {
            (await client.PutAsJsonAsync(enrollment, new { enrolled = true, repo })).StatusCode.ShouldBe(HttpStatusCode.OK);
            var enrolled = await client.GetFromJsonAsync<JsonElement>("/api/review-triggers/repos?state=enrolled");
            enrolled.EnumerateArray().ShouldContain(r => r.GetProperty("fullName").GetString() == repo);
            (await client.PutAsJsonAsync(rule, new { start = "label" })).StatusCode.ShouldBe(HttpStatusCode.OK);
            (await client.GetAsync(rule)).StatusCode.ShouldBe(HttpStatusCode.OK);
            var inherited = await client.GetFromJsonAsync<JsonElement>($"{rule}/inherited");
            inherited.GetProperty("effective").GetProperty("start").GetString().ShouldBe("Auto");
            inherited.GetProperty("provenance").GetProperty("start").GetProperty("source").GetString().ShouldBe("default");
            var refreshed = await client.GetFromJsonAsync<JsonElement>("/api/review-triggers/repos?state=enrolled");
            var enrolledRepo = refreshed.EnumerateArray().Single(r => r.GetProperty("fullName").GetString() == repo);
            enrolledRepo.GetProperty("start").GetString().ShouldBe("Label");
            var history = await client.GetFromJsonAsync<JsonElement>($"{rule}/revisions");
            history.GetArrayLength().ShouldBe(1);

            var reads = 0;
            factory.Host.BeforeGetPullRequest = (_, _) => { reads++; return Task.CompletedTask; };
            var explain = await client.PostAsJsonAsync("/api/review-triggers/explain", new { repo, pr });
            explain.StatusCode.ShouldBe(HttpStatusCode.OK);
            var outcome = await explain.Content.ReadFromJsonAsync<JsonElement>();
            outcome.GetProperty("result").GetString().ShouldBe("Ignore");
            outcome.GetProperty("provenance").GetProperty("start").GetProperty("source").GetString().ShouldBe("database");
            reads.ShouldBe(1);
            var hypothetical = await client.PostAsJsonAsync("/api/review-triggers/explain", new
            {
                repo, facts = new { authorLogin = "alice", baseRef = "main", headSha = "head", labels = new[] { "antiphon:review" } },
            });
            hypothetical.StatusCode.ShouldBe(HttpStatusCode.OK);
            (await hypothetical.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("result").GetString().ShouldBe("StartRun");
            reads.ShouldBe(1);

            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var poller = factory.Services.GetRequiredService<ReviewPoller>();
            for (var pass = 0; pass < 2; pass++)
            {
                var result = await poller.PollOnceAsync("test", default);
                var repository = result.Repos.Single(r => r.Repo == repo);
                repository.Error.ShouldBeNull();
                repository.OpenPullRequests.ShouldBe(1);
                repository.RunsStarted.ShouldBe(0);
            }

            (await db.Set<ReviewTriggerStore.DecisionRow>().Where(d => d.RepositoryId == identity.Key).ToListAsync())
                .ShouldHaveSingleItem().Result.ShouldBe("Ignore");
            (await db.ReviewRuns.AnyAsync(r => r.GitHubRepositoryKey == identity.Key)).ShouldBeFalse();

            var query = $"/api/review-triggers/decisions?repositoryId={key}&pr={pr}";
            var initial = (await client.GetFromJsonAsync<JsonElement>(query)).EnumerateArray().ShouldHaveSingleItem();
            initial.GetProperty("result").GetString().ShouldBe("Ignore");
            initial.GetProperty("decidingScope").GetString().ShouldBe("Repo");
            var now = DateTimeOffset.UtcNow;
            db.AddRange(Enumerable.Range(0, 102).Select(i => new ReviewTriggerStore.DecisionRow
            {
                Id = Guid.NewGuid(), Host = "GitHub", RepositoryId = identity.Key, Repo = repo, Pr = pr,
                CreatedAt = now.AddSeconds(i + 1), HeadSha = $"head-{i}", Event = "Synchronize",
                Result = "UpdateRun", Reason = "PR is tracked",
            }));
            await db.SaveChangesAsync();
            var decisions = await client.GetFromJsonAsync<JsonElement>(query + "&limit=1000");
            decisions.GetArrayLength().ShouldBe(100);
            decisions[0].GetProperty("headSha").GetString().ShouldBe("head-101");
            decisions[99].GetProperty("headSha").GetString().ShouldBe("head-2");
            (await client.GetFromJsonAsync<JsonElement>(query + "&limit=1")).GetArrayLength().ShouldBe(1);
            (await client.GetFromJsonAsync<JsonElement>($"/api/review-triggers/decisions?repositoryId={key}&pr={pr + 1}"))
                .GetArrayLength().ShouldBe(0);
            (await client.GetAsync(query + "&limit=0")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            (await client.GetAsync(query + $"&runId={Guid.NewGuid()}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);

            var run = new ReviewRun
            {
                Id = Guid.NewGuid(), GitHubRepositoryKey = identity.Key, GitHubPrNumber = pr,
                StartedAt = now.UtcDateTime, UpdatedAt = now.UtcDateTime, Status = ReviewRunStatus.Merged,
                Subject = new ReviewSubject
                {
                    Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = repo, PrNumber = pr,
                    ProviderRepositoryKey = identity.Key, HeadSha = "current", CreatedAt = now.UtcDateTime,
                },
                Iterations = [new ReviewIteration
                {
                    Id = Guid.NewGuid(), Iteration = 1, Round = 1, HeadSha = "initial", Trigger = "opened",
                    StartedAt = now.UtcDateTime,
                }],
            };
            db.Add(run);
            db.Add(new ReviewTriggerStore.DecisionRow
            {
                Id = Guid.NewGuid(), Host = "GitHub", RepositoryId = identity.Key, Repo = repo, Pr = pr,
                CreatedAt = now.AddMilliseconds(1), HeadSha = "initial", Event = "Opened",
                Result = "StartRun", Reason = "Review started", DecidingRevision = 3,
            });
            await db.SaveChangesAsync();
            var runQuery = query + $"&runId={run.Id}";
            var start = (await client.GetFromJsonAsync<JsonElement>(runQuery)).EnumerateArray().ShouldHaveSingleItem();
            start.GetProperty("headSha").GetString().ShouldBe("initial");
            start.GetProperty("decidingRevision").GetInt32().ShouldBe(3);

            (await client.PutAsJsonAsync("/api/review-triggers/rules/user/alice", new { start = "off" }))
                .StatusCode.ShouldBe(HttpStatusCode.Forbidden);
            (await client.PutAsJsonAsync("/api/review-triggers/rules/user/ops", new { updates = "command" }))
                .StatusCode.ShouldBe(HttpStatusCode.OK);
            (await client.DeleteAsync("/api/review-triggers/rules/user/ops")).StatusCode.ShouldBe(HttpStatusCode.NoContent);

            using var contributor = factory.CreateClient();
            contributor.DefaultRequestHeaders.Add(ReviewViewer.HeaderName, "contributor");
            (await contributor.GetAsync(query)).StatusCode.ShouldBe(HttpStatusCode.OK);
            (await contributor.PutAsJsonAsync(rule, new { start = "off" })).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
            (await contributor.PutAsJsonAsync(enrollment, new { enrolled = false })).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
            (await contributor.PutAsJsonAsync("/api/review-triggers/rules/org/acme", new { start = "off" }))
                .StatusCode.ShouldBe(HttpStatusCode.Forbidden);

            using var maintainer = factory.CreateClient();
            maintainer.DefaultRequestHeaders.Add(ReviewViewer.HeaderName, "maintainer");
            (await maintainer.PutAsJsonAsync(rule, new { start = "off" })).StatusCode.ShouldBe(HttpStatusCode.OK);
            (await client.DeleteAsync(rule)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
            (await client.PutAsJsonAsync(enrollment, new { enrolled = false })).StatusCode.ShouldBe(HttpStatusCode.OK);
            var seen = await client.GetFromJsonAsync<JsonElement>("/api/review-triggers/repos?state=seen");
            seen.EnumerateArray().ShouldContain(r => r.GetProperty("fullName").GetString() == repo);

            var settings = scope.ServiceProvider.GetRequiredService<IOptions<ReviewSettings>>().Value;
            var monitored = scope.ServiceProvider.GetRequiredService<IOptionsMonitor<ReviewSettings>>().CurrentValue;
            var previousMode = settings.Auth.Mode;
            var previousMonitoredMode = monitored.Auth.Mode;
            try
            {
                settings.Auth.Mode = monitored.Auth.Mode = ReviewAuthModes.GitHub;
                (await client.GetAsync(query)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
                using var restricted = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
                var cookie = scope.ServiceProvider.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
                    .Get(ReviewViewer.AuthScheme);
                var principal = new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim(ClaimTypes.Name, "contributor"), new Claim(ReviewViewer.RepoClaim, "another-repo"),
                        new Claim(ReviewViewer.IssuerClaim, settings.Auth.Issuer().AbsoluteUri)],
                    ReviewViewer.AuthScheme));
                var ticket = new AuthenticationTicket(principal, ReviewViewer.AuthScheme);
                restricted.DefaultRequestHeaders.Add("Cookie", $"{cookie.Cookie.Name}={cookie.TicketDataFormat.Protect(ticket)}");
                (await restricted.GetFromJsonAsync<JsonElement>(query)).GetArrayLength().ShouldBe(0);
                (await restricted.GetAsync(runQuery)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            }
            finally
            {
                settings.Auth.Mode = previousMode;
                monitored.Auth.Mode = previousMonitoredMode;
            }
        }
        finally
        {
            factory.Host.BeforeGetPullRequest = null;
            factory.Host.RepositoryIdentity = originalIdentity;
            factory.Host.ContainsPullRequest = null;
        }
    }

    public sealed class Factory : ReviewPollingApiTests.Factory
    {
        protected override void ApplyTestOverrides(IServiceCollection services)
        {
            base.ApplyTestOverrides(services);
            services.PostConfigure<ReviewSettings>(s => s.WorkflowEditors = ["ops"]);
            services.RemoveAll<IReviewRepoAccess>();
            services.AddSingleton<IReviewRepoAccess, Permissions>();
        }
    }

    private sealed class Permissions : IReviewRepoAccess
    {
        public Task<ReviewRepositoryPermission?> GetPermissionAsync(string repo, GitHubSignInUser user, CancellationToken ct) =>
            Task.FromResult<ReviewRepositoryPermission?>(null);

        public Task<string?> GetLoginPermissionAsync(string repo, string repositoryKey, string login, CancellationToken ct) =>
            Task.FromResult<string?>(login == "maintainer" && repo == "acme/db-enrolled" ? "maintain" : "triage");
    }
}
