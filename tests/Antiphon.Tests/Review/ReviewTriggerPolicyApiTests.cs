using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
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
    [Arguments(false)]
    [Arguments(true)]
    public async Task Debounce_writes_enforce_the_limit_and_legacy_rules_remain_readable(bool pathRule)
    {
        const int maxSeconds = 60 * 24 * 60 * 60;
        var org = pathRule ? "path-debounce-limit-test" : "debounce-limit-test";
        var path = $"/api/review-triggers/rules/org/{org}";
        using var client = factory.CreateClient();
        await using var scope = factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IReviewTriggerStore>();
        var snapshot = factory.Services.GetRequiredService<ReviewTriggerSnapshot>();

        try
        {
            using var allowed = await client.PutAsJsonAsync(path, Settings(maxSeconds));
            allowed.EnsureSuccessStatusCode();
            (await ReadSeconds()).ShouldBe(maxSeconds);

            using var refused = await client.PutAsJsonAsync(path, Settings(maxSeconds + 1));
            refused.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
            var message = await refused.Content.ReadAsStringAsync();
            message.ShouldContain("updateDebounceSeconds");
            message.ShouldContain("5184000");
            (await ReadSeconds()).ShouldBe(maxSeconds);

            await store.WriteRuleAsync(ReviewTriggerScope.Org, org, Settings(int.MaxValue), "ops", DateTimeOffset.UtcNow, default);
            await snapshot.ReloadAsync(default);
            (await ReadSeconds()).ShouldBe(int.MaxValue);
        }
        finally
        {
            using var removed = await client.DeleteAsync(path);
            removed.EnsureSuccessStatusCode();
        }

        ReviewTriggerRuleSettings Settings(int seconds) => pathRule
            ? new() { Paths = [new() { Match = ["src/**"], UpdateDebounceSeconds = seconds }] }
            : new() { UpdateDebounceSeconds = seconds };

        async Task<int> ReadSeconds()
        {
            var rule = await client.GetFromJsonAsync<JsonElement>(path);
            var settings = rule.GetProperty("settings");
            return (pathRule ? settings.GetProperty("paths")[0] : settings).GetProperty("updateDebounceSeconds").GetInt32();
        }
    }

    [Test]
    public async Task Path_policy_validates_explains_renames_and_shares_owner_reads_by_base()
    {
        const string repo = "acme/file-policy-test", baseSha = "file-policy-base", head = "file-policy-head";
        const int first = 8461, second = 8462;
        var identity = new CodeHostRepositoryIdentity(new Uri("https://github.example/api/v3/"), first);
        var originalIdentity = factory.Host.RepositoryIdentity;
        var originalCapabilities = factory.Host.Capabilities;
        var originalReadFailure = factory.Host.ReadFailure;
        var ownerReads = 0;
        factory.Host.RepositoryIdentity = target => target.Repo == repo ? identity : originalIdentity?.Invoke(target);
        factory.Host.Capabilities = originalCapabilities with { CanReadFiles = true };
        factory.Host.ReadFailure = path =>
        {
            if (ReviewCodeOwners.Locations.Contains(path))
                Interlocked.Increment(ref ownerReads);
            return originalReadFailure?.Invoke(path);
        };
        factory.Host.FileContents[(baseSha, ".github/CODEOWNERS")] = "docs/** @acme/payments alice";
        factory.Host.Open(first, "Rename docs", "bob", baseSha, head,
            [new("moved/guide.md", CodeHostFileStatus.Renamed, 0, 0, "docs/guide.md")], "");
        factory.Host.Open(second, "Change docs", "bob", baseSha, head,
            [new("docs/other.md", CodeHostFileStatus.Modified, 1, 1)], "");
        using var client = factory.CreateClient();
        var key = Uri.EscapeDataString(identity.Key);
        var enrollment = $"/api/review-triggers/repos/{key}/enrollment";
        var path = $"/api/review-triggers/rules/repo/{key}";
        try
        {
            (await client.PutAsJsonAsync(enrollment, new { enrolled = true, repo })).EnsureSuccessStatusCode();
            (await Explain(first)).GetProperty("result").GetString().ShouldBe("StartRun");
            ownerReads.ShouldBe(0);
            factory.Host.ChangedFileListings.GetValueOrDefault(first).ShouldBe(0);

            using var bad = await client.PutAsJsonAsync(path, new { paths = new[] { new { match = new[] { "!docs/**" }, start = "off" } } });
            bad.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            (await bad.Content.ReadAsStringAsync()).ShouldContain("!docs/**");
            using var disallowed = await client.PutAsJsonAsync(path,
                new { paths = new[] { new { match = new[] { "docs/**" }, includeDrafts = true } } });
            disallowed.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            (await disallowed.Content.ReadAsStringAsync()).ShouldContain("includeDrafts");
            (await client.PutAsJsonAsync(path,
                new { paths = new[] { new { owners = new[] { "@acme/payments" }, start = "off" } } })).EnsureSuccessStatusCode();

            var mixed = await Explain(first);
            mixed.GetProperty("result").GetString().ShouldBe("StartRun");
            mixed.GetProperty("decidingFile").GetString().ShouldBe("moved/guide.md");
            mixed.GetProperty("changedFileCount").GetInt32().ShouldBe(1);
            mixed.GetProperty("evaluatedPathCount").GetInt32().ShouldBe(2);
            var owned = mixed.GetProperty("files").EnumerateArray().Single(row => row.GetProperty("file").GetString() == "docs/guide.md");
            owned.GetProperty("owners").GetProperty("source").GetString().ShouldBe("CODEOWNERS (.github/CODEOWNERS)");
            owned.GetProperty("matchedPathRuleIndex").GetInt32().ShouldBe(0);
            owned.GetProperty("start").GetString().ShouldBe("Off");
            (await Explain(second)).GetProperty("result").GetString().ShouldBe("Ignore");
            await Explain(first);
            ownerReads.ShouldBe(1);
            factory.Host.ChangedFileListings[first].ShouldBe(1);
            factory.Host.ChangedFileListings[second].ShouldBe(1);

            var evt = new ReviewWebhookEvent("push", null, JsonSerializer.SerializeToElement(new
            {
                @ref = "refs/heads/main", after = "new-default",
                repository = new { id = identity.Id, full_name = repo, default_branch = "main" },
                head_commit = new { modified = new[] { ".github/CODEOWNERS" } },
            }), Guid.NewGuid().ToString(), false);
            await factory.Services.GetRequiredService<ReviewTriggerDispatcher>()
                .HandleAsync(ReviewWebhookEvents.Map(evt, "/antiphon"), default, evt);
            await Explain(second);
            ownerReads.ShouldBe(2);
            factory.Host.ChangedFileListings[second].ShouldBe(1);
        }
        finally
        {
            await client.DeleteAsync(path);
            await client.PutAsJsonAsync(enrollment, new { enrolled = false });
            factory.Host.RepositoryIdentity = originalIdentity;
            factory.Host.Capabilities = originalCapabilities;
            factory.Host.ReadFailure = originalReadFailure;
            factory.Host.Pr(first).Close();
            factory.Host.Pr(second).Close();
        }

        async Task<JsonElement> Explain(int pr)
        {
            using var response = await client.PostAsJsonAsync("/api/review-triggers/explain", new { repo, pr });
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }
    }

    [Test]
    public async Task Selectors_manage_only_their_enrollments_and_default_branch_pushes_reload_policy()
    {
        using var client = factory.CreateClient();
        const string owner = "selector-org";
        const string repo = owner + "/widget";
        const string explicitRepo = owner + "/explicit";
        var issuer = new Uri("https://github.example/api/v3/");
        var id = new CodeHostRepositoryIdentity(issuer, 8341).Key;
        var manualId = new CodeHostRepositoryIdentity(issuer, 8342).Key;
        var rulePath = $"/api/review-triggers/rules/org/{owner}";
        var dispatcher = factory.Services.GetRequiredService<ReviewTriggerDispatcher>();
        await using var scope = factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IReviewTriggerStore>();
        var originalCapabilities = factory.Host.Capabilities;
        var originalTemplate = factory.Host.TemplateEvidence;
        var originalBranch = factory.Host.RepositoryBranch;
        var originalFailure = factory.Host.ReadFailure;
        var reads = 0;
        var head = new string('a', 40);
        factory.Host.Capabilities = originalCapabilities with { CanReadFiles = true };
        factory.Host.TemplateEvidence = (target, kind, _) => target.Repo == repo && kind == CodeHostTemplateEvidence.DefaultBranch
            ? ["main"] : originalTemplate?.Invoke(target, kind, "");
        factory.Host.RepositoryBranch = (target, branch) => target.Repo == repo && branch == "main"
            ? new(head, head, 0, 0) : originalBranch!(target, branch);
        factory.Host.ReadFailure = path =>
        {
            if (path == ReviewTriggerRepoFile.Path)
                Interlocked.Increment(ref reads);
            return originalFailure?.Invoke(path);
        };
        factory.Host.FileContents[(head, ReviewTriggerRepoFile.Path)] = "triggers: { start: command }";
        try
        {
            await store.SetEnrollmentAsync(new(ReviewHost.GitHub, manualId, explicitRepo, owner, true, "ops", DateTimeOffset.UtcNow), default);
            await Send("repository", "edited", new { repository = Repository(repo, 8341) });
            var facts = new ReviewTriggerFacts("dana", false, "main", [], "head");
            using (var explain = await client.PostAsJsonAsync("/api/review-triggers/explain", new { repo, facts }))
            {
                explain.EnsureSuccessStatusCode();
                (await explain.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("result").GetString().ShouldBe("Ignore");
            }
            reads.ShouldBe(0);
            (await client.PutAsJsonAsync(rulePath, new { start = "label", enrollBySelector = true,
                selector = new { topic = "review", customProperty = new { name = "tier", value = "gold" } } })).EnsureSuccessStatusCode();

            using (var explain = await client.PostAsJsonAsync("/api/review-triggers/explain", new { repo, facts }))
            {
                explain.EnsureSuccessStatusCode();
                var decision = await explain.Content.ReadFromJsonAsync<JsonElement>();
                decision.GetProperty("effective").GetProperty("start").GetString().ShouldBe("Command");
                decision.GetProperty("contributions").EnumerateArray().Any(rule =>
                    rule.GetProperty("settings").TryGetProperty("selector", out var selector) && selector.ValueKind == JsonValueKind.Object)
                    .ShouldBeTrue();
            }
            (await store.RepositoriesAsync(default)).Single(row => row.RepositoryId == id).EnrolledBy.ShouldBe("selector:" + owner);
            var previousReads = reads;
            head = new string('b', 40);
            factory.Host.FileContents[(head, ReviewTriggerRepoFile.Path)] = "triggers: [";
            await Send("push", null, new { @ref = "refs/heads/main", after = head, repository = Repository(repo, 8341),
                head_commit = new { modified = new[] { ReviewTriggerRepoFile.Path } } });
            reads.ShouldBeGreaterThan(previousReads);
            var inherited = await client.GetFromJsonAsync<JsonElement>(
                $"/api/review-triggers/rules/repo/{Uri.EscapeDataString(id)}/inherited");
            var file = inherited.GetProperty("repoFile");
            file.GetProperty("error").GetString().ShouldNotBeNullOrWhiteSpace();
            file.GetProperty("triggers").GetProperty("start").GetString().ShouldBe("Command");

            foreach (var (name, key) in new[] { (repo, 8341), (explicitRepo, 8342) })
                await Send("custom_property_values", "updated", new
                {
                    repository = new { id = key, full_name = name },
                    new_property_values = new[] { new { property_name = "tier", value = "silver" } },
                });
            var rows = await store.RepositoriesAsync(default);
            rows.Single(row => row.RepositoryId == id).Enrolled.ShouldBeFalse();
            rows.Single(row => row.RepositoryId == manualId).EnrolledBy.ShouldBe("ops");
        }
        finally
        {
            factory.Host.Capabilities = originalCapabilities;
            factory.Host.TemplateEvidence = originalTemplate;
            factory.Host.RepositoryBranch = originalBranch;
            factory.Host.ReadFailure = originalFailure;
            await client.DeleteAsync(rulePath);
            await store.SetEnrollmentAsync(new(ReviewHost.GitHub, manualId, explicitRepo, owner, false, "ops", DateTimeOffset.UtcNow), default);
        }

        static object Repository(string name, int key) => new { id = key, full_name = name, default_branch = "main",
            topics = new[] { "review" }, custom_properties = new { tier = "gold" } };

        async Task Send(string type, string? action, object payload)
        {
            var evt = new ReviewWebhookEvent(type, action, JsonSerializer.SerializeToElement(payload), Guid.NewGuid().ToString(), false);
            (await dispatcher.HandleAsync(ReviewWebhookEvents.Map(evt, "/antiphon"), default, evt)).ShouldBeTrue();
        }
    }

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

    [Test]
    [Arguments(false, 731)]
    [Arguments(true, 732)]
    public async Task Pr_policy_commands_are_claimed_once_and_expose_the_override(bool kafka, int pr)
    {
        var repo = $"acme/trigger-commands-{pr}";
        var identity = new CodeHostRepositoryIdentity(new Uri("https://github.example/api/v3/"), pr);
        var original = factory.Host.RepositoryIdentity;
        factory.Host.RepositoryIdentity = target => target.Repo == repo ? identity : original!(target);
        factory.Host.ContainsPullRequest = (target, number) => target.Repo == repo && number == pr;
        var subject = factory.Host.Open(pr, "Trigger policy commands", "bob", "base", "head", [], "");
        subject.Labels.Add("antiphon:skip");
        using var client = factory.CreateClient();
        var key = Uri.EscapeDataString(identity.Key);
        var layer = $"/api/review-triggers/repos/{key}/layer-team";
        var enrollment = $"/api/review-triggers/repos/{key}/enrollment";
        var slug = $"acme/payments-{pr}";
        var rule = $"/api/review-triggers/rules/team/{Uri.EscapeDataString(slug)}";
        var poller = factory.Services.GetRequiredService<ReviewPoller>();
        var dispatcher = factory.Services.GetRequiredService<ReviewTriggerDispatcher>();
        try
        {
            (await client.PutAsJsonAsync(enrollment, new { enrolled = true, repo })).EnsureSuccessStatusCode();
            (await client.PutAsJsonAsync(layer, new { team = slug })).EnsureSuccessStatusCode();
            (await client.PutAsJsonAsync(rule, new { allowSkipLabel = false, lockedFields = new[] { "allowSkipLabel" } }))
                .EnsureSuccessStatusCode();
            using var bob = factory.CreateClient();
            bob.DefaultRequestHeaders.Add(ReviewViewer.HeaderName, "bob");
            var user = "/api/review-triggers/rules/user/bob";
            (await bob.PutAsJsonAsync(user, new { allowSkipLabel = true })).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            (await bob.PutAsJsonAsync(user, new { allowSkipLabel = true, reason = "Paired review" })).EnsureSuccessStatusCode();
            (await bob.DeleteAsync(user)).EnsureSuccessStatusCode();

            await CommandAsync(1, "skip");
            await CommandAsync(2, "skip hotfix, reviewed in pairing");
            await using var dbScope = factory.Services.CreateAsyncScope();
            var db = dbScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var history = await client.GetFromJsonAsync<JsonElement>(rule + "/overrides");
            var skip = history.EnumerateArray().ShouldHaveSingleItem();
            skip.GetProperty("reason").GetString().ShouldBe("hotfix, reviewed in pairing");
            skip.GetProperty("actor").GetString().ShouldBe("bob");
            var query = await client.GetFromJsonAsync<JsonElement>($"/api/review-triggers/decisions?repositoryId={key}&pr={pr}");
            query.EnumerateArray().Any(row => row.TryGetProperty("overrides", out var overrides)
                && overrides.ValueKind == JsonValueKind.Array && overrides.GetArrayLength() == 1).ShouldBeTrue();
            if (kafka)
                (await db.ReviewRuns.AnyAsync(run => run.GitHubRepositoryKey == identity.Key)).ShouldBeFalse();

            await CommandAsync(3, "unskip");
            var after = await client.GetFromJsonAsync<JsonElement>(rule + "/overrides");
            after.EnumerateArray().ShouldHaveSingleItem().GetProperty("removedBy").GetString().ShouldBe("bob");
            var run = await db.ReviewRuns.AsNoTracking().SingleAsync(run => run.GitHubRepositoryKey == identity.Key);

            await CommandAsync(4, "pause");
            var paused = await client.PostAsJsonAsync("/api/review-triggers/explain", new { repo, pr, @event = "Synchronize" });
            paused.EnsureSuccessStatusCode();
            (await paused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("result").GetString().ShouldBe("UpdateRun");
            (await db.ReviewRuns.AsNoTracking().SingleAsync(row => row.Id == run.Id)).TriggerPolicyReason!
                .ShouldContain("updates paused by bob");
            await CommandAsync(5, "resume");
            (await db.ReviewRuns.AsNoTracking().SingleAsync(row => row.Id == run.Id)).TriggerPolicyReason.ShouldBeNull();

            foreach (var id in Enumerable.Range(1, 5))
                subject.ConversationReplies.Count(reply => reply.Contains(ReviewCommand.AnswerTag($"{pr}{id}"))).ShouldBe(1);
            subject.ConversationReplies.ShouldContain(reply => reply.Contains("Give a reason"));
            subject.ConversationReplies.ShouldContain(reply => reply.Contains("Review skipped: hotfix"));
        }
        finally
        {
            await client.DeleteAsync(rule);
            await client.PutAsJsonAsync(enrollment, new { enrolled = false });
            factory.Host.RepositoryIdentity = original;
            factory.Host.ContainsPullRequest = null;
        }

        async Task CommandAsync(int id, string command)
        {
            var body = "/antiphon " + command;
            if (!kafka)
            {
                factory.Host.Comment(pr, $"{pr}{id}", "bob", "NONE", body);
                for (var pass = 0; pass < 2; pass++)
                    (await poller.PollRepositoryAsync(new() { Repo = repo }, "test", default)).Error.ShouldBeNull();
                return;
            }

            var payload = JsonSerializer.SerializeToElement(new
            {
                repository = new { id = identity.Id, full_name = repo },
                issue = new { number = pr, pull_request = new { } },
                comment = new { id = pr * 10 + id, body, author_association = "NONE", user = new { login = "bob" } },
            });
            var evt = new ReviewWebhookEvent("issue_comment", "created", payload, $"{pr}{id}", false);
            (await dispatcher.HandleAsync(ReviewWebhookEvents.Map(evt, "/antiphon"), default, evt)).ShouldBeTrue();
            evt = evt with { DeliveryId = $"{pr}{id}-redelivered" };
            (await dispatcher.HandleAsync(ReviewWebhookEvents.Map(evt, "/antiphon"), default, evt)).ShouldBeTrue();
        }
    }

    [Test]
    public async Task Team_permissions_and_cache_follow_codeowners_and_webhooks()
    {
        const string repo = "acme/layer-team";
        const string slug = "acme/handoffs";
        var identity = new CodeHostRepositoryIdentity(new Uri("https://github.example/api/v3/"), 733);
        var originalIdentity = factory.Host.RepositoryIdentity;
        var originalCapabilities = factory.Host.Capabilities;
        var tip = "tip-one";
        var calls = 0;
        var member = true;
        factory.Host.RepositoryIdentity = target => target.Repo == repo ? identity : originalIdentity!(target);
        factory.Host.Capabilities = originalCapabilities with { CanReadFiles = true, CanReadTeamMembership = true };
        factory.Host.TemplateEvidence = (target, kind, _) => target.Repo == repo && kind == CodeHostTemplateEvidence.DefaultBranch ? ["main"] : null;
        factory.Host.RepositoryBranch = (_, branch) => new(tip, tip, 0, 0);
        factory.Host.FileContents[(tip, ".github/CODEOWNERS")] = "* @user\n* @acme/handoffs\n/docs @acme/docs";
        factory.Host.TeamMembership = (org, team, login) =>
        {
            Interlocked.Increment(ref calls);
            return member && org == "acme" && team == "handoffs" && login == "contributor";
        };
        using var ops = factory.CreateClient();
        using var contributor = factory.CreateClient();
        contributor.DefaultRequestHeaders.Add(ReviewViewer.HeaderName, "contributor");
        var key = Uri.EscapeDataString(identity.Key);
        var enrollment = $"/api/review-triggers/repos/{key}/enrollment";
        var rule = $"/api/review-triggers/rules/team/{Uri.EscapeDataString(slug)}";
        var layer = $"/api/review-triggers/repos/{key}/layer-team";
        var dispatcher = factory.Services.GetRequiredService<ReviewTriggerDispatcher>();
        try
        {
            (await ops.PutAsJsonAsync(enrollment, new { enrolled = true, repo })).EnsureSuccessStatusCode();
            var snapshot = factory.Services.GetRequiredService<ReviewTriggerSnapshot>();
            var target = new ReviewPollingRepo { Repo = repo };
            var current = await snapshot.GetAsync(default);
            var detected = await snapshot.LayerTeamAsync(current, target, identity.Key, default);
            detected.ShouldBe(new ReviewTriggerSnapshot.LayerTeam(slug, ".github/CODEOWNERS"));
            (await snapshot.RulesAsync(current, target, identity.Key, "contributor", default))
                .ShouldNotContain(item => item.Origin.Scope == ReviewTriggerScope.Team);
            calls.ShouldBe(0);
            (await contributor.PutAsJsonAsync(rule, new { start = "label", appliesTo = "authors" })).EnsureSuccessStatusCode();
            (await contributor.PutAsJsonAsync(enrollment, new { enrolled = true })).EnsureSuccessStatusCode();
            (await contributor.PutAsJsonAsync($"/api/review-triggers/rules/repo/{key}", new { start = "auto" })).EnsureSuccessStatusCode();
            calls.ShouldBe(1);

            (await ops.PutAsJsonAsync(layer, new { team = "acme/explicit" })).EnsureSuccessStatusCode();
            current = await snapshot.GetAsync(default);
            (await snapshot.LayerTeamAsync(current, target, identity.Key, default)).Team.ShouldBe("acme/explicit");
            (await snapshot.RulesAsync(current, target, identity.Key, "contributor", default))
                .ShouldContain(item => item.Origin.Key == slug && !item.IsLayerTeam);
            calls.ShouldBe(1);

            member = false;
            await SendAsync("membership", "removed", new { organization = new { login = "acme" },
                team = new { slug = "handoffs" }, member = new { login = "contributor" } });
            (await contributor.PutAsJsonAsync(rule, new { start = "off" })).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
            calls.ShouldBe(2);
            (await snapshot.RulesAsync(current, target, identity.Key, "contributor", default))
                .ShouldNotContain(item => item.Origin.Key == slug);
            calls.ShouldBe(2);

            (await ops.PutAsJsonAsync(layer, new { team = (string?)null })).EnsureSuccessStatusCode();
            tip = "tip-two";
            factory.Host.FileContents[(tip, ".github/CODEOWNERS")] = "* @acme/next";
            await SendAsync("push", null, new
            {
                repository = new { id = identity.Id, full_name = repo, default_branch = "main" },
                @ref = "refs/heads/main", after = tip, commits = new[] { new { modified = new[] { ".github/CODEOWNERS" } } },
            });
            (await snapshot.LayerTeamAsync(await snapshot.GetAsync(default), target, identity.Key, default)).Team.ShouldBe("acme/next");
        }
        finally
        {
            await ops.DeleteAsync(rule);
            await ops.DeleteAsync($"/api/review-triggers/rules/repo/{key}");
            await ops.PutAsJsonAsync(enrollment, new { enrolled = false });
            factory.Host.RepositoryIdentity = originalIdentity;
            factory.Host.Capabilities = originalCapabilities;
            factory.Host.TemplateEvidence = null;
            factory.Host.RepositoryBranch = null;
            factory.Host.TeamMembership = null;
        }

        async Task SendAsync(string type, string? action, object body)
        {
            var evt = new ReviewWebhookEvent(type, action, JsonSerializer.SerializeToElement(body), Guid.NewGuid().ToString(), false);
            (await dispatcher.HandleAsync(ReviewWebhookEvents.Map(evt, "/antiphon"), default, evt)).ShouldBeTrue();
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
