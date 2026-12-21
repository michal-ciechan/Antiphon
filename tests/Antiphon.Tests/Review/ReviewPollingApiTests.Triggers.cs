using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewPollingApiTests
{
    [Test]
    public async Task Automatic_starts_share_the_daily_budget_and_commands_bypass_it()
    {
        const int first = 8471, second = 8472, tomorrow = 8473, nextExcess = 8474;
        const string repo = "budget-org/widgets";
        var identity = new CodeHostRepositoryIdentity(DefaultIdentity.Issuer, first);
        var originalIdentity = factory.Host.RepositoryIdentity;
        factory.Host.RepositoryIdentity = target => target.Repo == repo ? identity : originalIdentity!(target);
        factory.Host.ContainsPullRequest = (target, number) => target.Repo == repo && number is >= first and <= nextExcess;
        foreach (var number in new[] { first, second, tomorrow, nextExcess })
            factory.Host.Open(number, "Budget test", "dana", BaseSha, HeadSha, Files, Diff);
        using var client = factory.CreateClient();
        var services = factory.Services;
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var polling = services.GetRequiredService<IOptions<ReviewPollingSettings>>();
        var clock = new FakeTimeProvider(new DateTimeOffset(DateTime.UtcNow.Date.AddHours(23).AddMinutes(59)));
        using var snapshot = new ReviewTriggerSnapshot(scopes, polling, Options.Create(new ReviewTriggerRuleSettings()),
            clock, NullLogger<ReviewTriggerSnapshot>.Instance);
        using var poller = new ReviewPoller(scopes, new ReviewPollingState(), polling, clock, NullLogger<ReviewPoller>.Instance, policy: snapshot);
        var dispatcher = new ReviewTriggerDispatcher(new ReviewTriggerActions(poller, snapshot,
            services.GetRequiredService<IOptions<ReviewCodeHostSettings>>()), services.GetRequiredService<ReviewTriggerHealth>(),
            NullLogger<ReviewTriggerDispatcher>.Instance);
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IReviewTriggerStore>();
        var row = new ReviewTriggerRepository(ReviewHost.GitHub, identity.Key, repo, "budget-org", true, "ops", clock.GetUtcNow());
        try
        {
            await store.SetEnrollmentAsync(row, default);
            await store.WriteRuleAsync(ReviewTriggerScope.Org, row.Owner, new() { MaxRunsPerDay = 1 }, "ops", clock.GetUtcNow(), default);
            await SendPr(first);
            await SendPr(second);
            await SendPr(second);
            (await RunsByPrInRepoAsync(client, repo, first, second)).Keys.ShouldBe([first]);
            var denied = (await store.DecisionsAsync(ReviewRunScope.Instance, identity.Key, second, null, 10, default)).ShouldHaveSingleItem();
            denied.Result.ShouldBe("Ignore");
            denied.Reason.ShouldBe("Daily review budget for org budget-org reached");
            var comments = factory.Host.ConversationReplyTargets.Where(reply => reply.Pr == second).ToArray();
            comments.ShouldHaveSingleItem().Body.ShouldContain("`/antiphon review` still starts a review");

            await Send("issue_comment", "created", new
            {
                repository = new { id = identity.Id, full_name = repo },
                issue = new { number = second, pull_request = new { } },
                comment = new { id = 90008472, body = "/antiphon review", user = new { login = "lee" }, author_association = "COLLABORATOR" },
            });
            (await RunsByPrInRepoAsync(client, repo, second)).Keys.ShouldBe([second]);

            clock.Advance(TimeSpan.FromMinutes(2));
            await SendPr(tomorrow);
            await SendPr(nextExcess);
            (await RunsByPrInRepoAsync(client, repo, tomorrow, nextExcess)).Keys.ShouldBe([tomorrow]);
            (await store.RunsTodayAsync("Org", row.Owner, DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime), default)).ShouldBe(1);
        }
        finally
        {
            factory.Host.RepositoryIdentity = originalIdentity;
            factory.Host.ContainsPullRequest = null;
            await store.SetEnrollmentAsync(row with { Enrolled = false }, default);
            await store.WriteRuleAsync(ReviewTriggerScope.Org, row.Owner, null, "ops", clock.GetUtcNow(), default);
            foreach (var id in (await RunsByPrInRepoAsync(client, repo, first, second, tomorrow)).Values)
                (await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" })).EnsureSuccessStatusCode();
        }

        Task SendPr(int number) => Send("pull_request", "opened", new
        {
            number, repository = new { id = identity.Id, full_name = repo },
            pull_request = new { draft = false, labels = Array.Empty<object>(), user = new { login = "dana" },
                @base = new { @ref = "main" }, head = new { sha = HeadSha } },
        });

        async Task Send(string type, string action, object payload)
        {
            var evt = new ReviewWebhookEvent(type, action, JsonSerializer.SerializeToElement(payload), Guid.NewGuid().ToString(), false);
            (await dispatcher.HandleAsync(ReviewWebhookEvents.Map(evt, "/antiphon"), default, evt)).ShouldBeTrue();
        }
    }

    [Test]
    public async Task Polling_and_events_record_the_file_that_disables_automatic_start()
    {
        const string repo = "acme/docs-trigger-test";
        const int polled = 8463, pushed = 8464;
        var identity = new CodeHostRepositoryIdentity(DefaultIdentity.Issuer, polled);
        var originalIdentity = factory.Host.RepositoryIdentity;
        factory.Host.RepositoryIdentity = target => target.Repo == repo ? identity : originalIdentity?.Invoke(target);
        factory.Host.ContainsPullRequest = (target, number) => target.Repo == repo && number is polled or pushed;
        foreach (var number in new[] { polled, pushed })
            factory.Host.Open(number, "Only docs changed", "dana", BaseSha, HeadSha,
                [new("docs/guide.md", CodeHostFileStatus.Modified, 1, 1)], "");
        using var client = factory.CreateClient();
        var services = factory.Services;
        var snapshot = services.GetRequiredService<ReviewTriggerSnapshot>();
        var dispatcher = services.GetRequiredService<ReviewTriggerDispatcher>();
        await using var scope = services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IReviewTriggerStore>();
        var now = DateTimeOffset.UtcNow;
        var row = new ReviewTriggerRepository(ReviewHost.GitHub, identity.Key, repo, "acme", true, "ops", now);
        try
        {
            await store.SetEnrollmentAsync(row, default);
            await store.WriteRuleAsync(ReviewTriggerScope.Repo, identity.Key,
                new() { Paths = [new() { Match = ["docs/**"], Start = ReviewStartMode.Off }] }, "ops", now, default);
            await snapshot.ReloadAsync(default);

            (await dispatcher.HandleAsync(Synchronize(repo, identity.Id, pushed, HeadSha, "phase-4a-docs"), default)).ShouldBeTrue();
            var pass = await services.GetRequiredService<ReviewPoller>().PollRepositoryAsync(new ReviewPollingRepo { Repo = repo }, "test", default);
            pass.RunsStarted.ShouldBe(0);
            (await RunsByPrInRepoAsync(client, repo, polled, pushed)).ShouldBeEmpty();

            foreach (var number in new[] { polled, pushed })
            {
                var decision = (await store.DecisionsAsync(ReviewRunScope.Instance, identity.Key, number, null, 10, default))
                    .ShouldHaveSingleItem();
                decision.Result.ShouldBe("Ignore");
                decision.DecidingFile.ShouldBe("docs/guide.md");
                factory.Host.ChangedFileListings[number].ShouldBe(1);
            }
        }
        finally
        {
            await store.WriteRuleAsync(ReviewTriggerScope.Repo, identity.Key, null, "ops", now, default);
            await store.SetEnrollmentAsync(row with { Enrolled = false }, default);
            await snapshot.ReloadAsync(default);
            factory.Host.ContainsPullRequest = null;
            factory.Host.RepositoryIdentity = originalIdentity;
            factory.Host.Pr(polled).Close();
            factory.Host.Pr(pushed).Close();
        }
    }

    [Test]
    public async Task Trigger_events_start_one_run_and_refresh_it_by_repository_id_after_a_rename()
    {
        const int number = 331;
        factory.Host.ContainsPullRequest = (target, candidate) => target.Repo == Repo && candidate is number;
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.2);
        factory.Decisions.Yes("applies_seed_0001", 0.9).Yes("applies_seed_0002", 0.6).Yes("applies_seed_0003", 0.05)
            .Yes("applies_seed_0004", 0.8).Yes("applies_seed_0005", 0.2).Yes("applies_seed_0006", 0.7).Yes("applies_seed_0007", 0.1);
        factory.Reviewer.Script(number, 1, MixedGroup,
            new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, "The lock is released before the flush completes",
                "The release runs while the save's flush is still pending."));
        using var client = factory.CreateClient();
        var services = factory.Services;
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var polling = services.GetRequiredService<IOptions<ReviewPollingSettings>>();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var snapshot = new ReviewTriggerSnapshot(scopes, polling, Options.Create(new ReviewTriggerRuleSettings()),
            clock, NullLogger<ReviewTriggerSnapshot>.Instance);
        using var poller = new ReviewPoller(scopes, new ReviewPollingState(), polling, clock, NullLogger<ReviewPoller>.Instance, policy: snapshot);
        var health = services.GetRequiredService<ReviewTriggerHealth>();
        var actions = new ReviewTriggerActions(poller, snapshot, services.GetRequiredService<IOptions<ReviewCodeHostSettings>>());
        var dispatcher = new ReviewTriggerDispatcher(actions, health, NullLogger<ReviewTriggerDispatcher>.Instance);
        await using var policyScope = scopes.CreateAsyncScope();
        var store = policyScope.ServiceProvider.GetRequiredService<IReviewTriggerStore>();
        string? id = null;
        try
        {
            await store.WriteRuleAsync(ReviewTriggerScope.Repo, DefaultIdentity.Key, new()
            {
                Updates = ReviewUpdateMode.Command,
                Paths = [new() { Match = ["src/**"], Updates = ReviewUpdateMode.Auto, UpdateDebounceSeconds = 10 }],
            }, "ops", clock.GetUtcNow(), default);
            var pollingRepo = new ReviewPollingRepo { Repo = Repo };
            snapshot.Identify(pollingRepo, DefaultIdentity.Key);
            factory.Host.BeforeListOpen = (_, _) => throw new InvalidOperationException("Kafka must not list PRs.");
            (await dispatcher.HandleAsync(Synchronize(Repo, DefaultIdentity.Id, number, HeadSha, "card-2213-sync-1"), CancellationToken.None))
                .ShouldBeTrue();
            id = (await RunsByPrAsync(client, number))[number];
            var run = await WaitForAsync(client, id, "AwaitingFixes", iterations: 1);
            Iteration(run, 1).GetProperty("trigger").GetString().ShouldBe("opened");

            // 2. The author pushes; the event names the repository by a new full name but the same id.
            factory.Decisions.Yes("still_present_f1", 0.9);
            var intermediate = new string('d', 40);
            pr.Push(intermediate, FixFiles, FixDiff);
            (await dispatcher.HandleAsync(Synchronize("acme/widgets-renamed", DefaultIdentity.Id, number, intermediate, "card-2213-sync-2"),
                CancellationToken.None)).ShouldBeTrue("tracked by repository id");
            clock.Advance(TimeSpan.FromSeconds(5));
            pr.Push(FixedHeadSha, FixFiles, FixDiff);
            (await dispatcher.HandleAsync(Synchronize(Repo, DefaultIdentity.Id, number, FixedHeadSha, "card-2213-sync-3"), default)).ShouldBeTrue();
            clock.Advance(TimeSpan.FromSeconds(5));
            var before = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
            before.GetProperty("iterations").GetArrayLength().ShouldBe(1);
            clock.Advance(TimeSpan.FromSeconds(5));
            run = await WaitForAsync(client, id, "AwaitingFixes", iterations: 2);
            var second = Iteration(run, 2);
            (second.GetProperty("trigger").GetString(), second.GetProperty("round").GetInt32(), second.GetProperty("headSha").GetString())
                .ShouldBe(("push", 2, FixedHeadSha));

            // 3. Neither the name nor the id is configured: dropped.
            (await dispatcher.HandleAsync(Synchronize("acme/elsewhere", 99_999, number, FixedHeadSha, "card-2213-sync-4"), CancellationToken.None))
                .ShouldBeFalse();
            (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}")).GetProperty("iterations").GetArrayLength().ShouldBe(2);
            health.ToDto().Handled["pull_request"].ShouldBeGreaterThanOrEqualTo(2);
        }
        finally
        {
            await store.WriteRuleAsync(ReviewTriggerScope.Repo, DefaultIdentity.Key, null, "ops", clock.GetUtcNow(), default);
            factory.Host.BeforeListOpen = null;
            factory.Host.ContainsPullRequest = null;
            // The class shares one database: close the run so later passes in other tests do not refresh it.
            if (id is not null)
            {
                using var closed = await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" });
                closed.EnsureSuccessStatusCode();
            }
        }
    }

    [Test]
    public async Task Unenrolled_command_starts_tracking_and_reconciliation_marks_behind_then_recheck_clears_it()
    {
        const int number = 335;
        const string repo = "acme/unpolled";
        var identity = new CodeHostRepositoryIdentity(DefaultIdentity.Issuer, number);
        var originalIdentity = factory.Host.RepositoryIdentity;
        factory.Host.RepositoryIdentity = target => target.Repo == repo ? identity : originalIdentity!(target);
        factory.Host.ContainsPullRequest = (target, candidate) => target.Repo == repo && candidate == number;
        var listed = 0;
        factory.Host.BeforeListOpen = (target, _) =>
        {
            if (target.Repo == repo)
                listed++;
            return Task.CompletedTask;
        };
        var pr = factory.Host.Open(number, "Track an unenrolled PR", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.2);
        factory.Decisions.Yes("applies_seed_0001", 0.9).Yes("applies_seed_0002", 0.6).Yes("applies_seed_0003", 0.05)
            .Yes("applies_seed_0004", 0.8).Yes("applies_seed_0005", 0.7).Yes("applies_seed_0006", 0.1);
        using var client = factory.CreateClient();
        var dispatcher = factory.Services.GetRequiredService<ReviewTriggerDispatcher>();
        var snapshots = factory.Services.GetRequiredService<ReviewTriggerSnapshot>();
        var key = Uri.EscapeDataString(identity.Key);
        var rule = $"/api/review-triggers/rules/repo/{key}";
        string? id = null;
        try
        {
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var now = DateTimeOffset.UtcNow;
                await scope.ServiceProvider.GetRequiredService<IReviewTriggerStore>().FlushSeenAsync(
                    [new(identity.Key, repo, "acme", now, now, 1)], now.AddDays(-7), default);
            }
            await snapshots.ReloadAsync(default);
            (await client.PutAsJsonAsync(rule, new { updates = "command" })).EnsureSuccessStatusCode();
            await SendAsync("issue_comment", "created", "review", new
            {
                repository = new { id = identity.Id, full_name = repo },
                issue = new { number, pull_request = new { } },
                comment = Command(1001, "/antiphon review"),
            });
            var tracked = (await snapshots.GetAsync(default)).TrackedRuns.Single(r => r.RepositoryId == identity.Key && r.Pr == number);
            tracked.State.ShouldBe(ReviewTrackedState.Open);
            id = tracked.RunId.ToString();
            await WaitForAsync(client, id, "AtGate", iterations: 1);

            var firstComment = new CodeHostThreadComment("700", "erin", "The flush needs a comment.", DateTime.UtcNow, null);
            factory.Host.Threads[number] =
                [new CodeHostReviewThread("T1", false, false, "src/Lease.cs", 13, [firstComment])];
            await SendAsync("pull_request_review_comment", "created", "thread", PrPayload(HeadSha));
            factory.Host.Threads[number] =
                [new CodeHostReviewThread("T1", false, false, "src/Lease.cs", 13,
                    [firstComment, new CodeHostThreadComment("701", "dana", "I will document the flush.", DateTime.UtcNow, null)])];
            await SendAsync("pull_request_review_comment", "created", "reply", PrPayload(HeadSha));
            var findings = (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/findings")).GetProperty("items");
            var review = findings.EnumerateArray().Single(f => f.GetProperty("title").GetString() == firstComment.Body);
            review.GetProperty("events").EnumerateArray().ShouldContain(e => e.GetProperty("action").GetString() == "Reply");

            var pushed = new string('e', 40);
            pr.Push(pushed, FixFiles, FixDiff);
            await SendAsync("pull_request", "synchronize", "push", PrPayload(pushed));
            pr.Status("antiphon/approval", pushed).ShouldNotBeNull().Description.ShouldBe(ReviewService.BehindDescription);

            pr.Push(FixedHeadSha, FixFiles, FixDiff);
            // CARD-2588: the tracked reconcile's reads of this run carry its run ID and keep the poll caller.
            var reads = new ConcurrentQueue<CodeHostCallContext>();
            factory.Host.BeforeGetPullRequest = (target, _) =>
            {
                if (target.Repo == repo && target.PrNumber == number)
                    reads.Enqueue(CodeHostCallContext.Current);
                return Task.CompletedTask;
            };
            var pass = await factory.Services.GetRequiredService<ReviewPoller>().PollOnceAsync("test", default);
            factory.Host.BeforeGetPullRequest = null;
            pass.Repos.Single(r => r.Repo == repo).Error.ShouldBeNull();
            var polled = reads.Where(c => c.Caller == "poll").ToList();
            polled.ShouldNotBeEmpty();
            polled.ShouldAllBe(c => c.RunId == tracked.RunId);
            listed.ShouldBe(0);
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var run = await db.ReviewRuns.SingleAsync(r => r.Id == Guid.Parse(id));
                run.BehindHeadSha.ShouldBe(FixedHeadSha);
                run.BehindSince.ShouldNotBeNull();
                run.Round.ShouldBe(1);
            }
            var status = pr.Status("antiphon/approval", FixedHeadSha).ShouldNotBeNull();
            status.State.ShouldBe(CodeHostStatusState.Pending);
            status.Description.ShouldBe(ReviewService.BehindDescription);
            // Two pushes while behind: the status moves to each new head, but the PR gets one comment, not one per push.
            pr.Read(x => x.ConversationReplies.ToArray()).Count(body => body.Contains("Antiphon review is behind")).ShouldBe(1);

            await SendAsync("issue_comment", "created", "recheck", new
            {
                repository = new { id = identity.Id, full_name = repo },
                issue = new { number, pull_request = new { } },
                comment = Command(1002, "/antiphon recheck"),
            });
            await using var after = factory.Services.CreateAsyncScope();
            var updated = await after.ServiceProvider.GetRequiredService<AppDbContext>().ReviewRuns.SingleAsync(r => r.Id == Guid.Parse(id));
            updated.BehindHeadSha.ShouldBeNull();
            updated.BehindSince.ShouldBeNull();

            pr.Close();
            await SendAsync("pull_request", "closed", "close", PrPayload(FixedHeadSha));
            (await snapshots.GetAsync(default)).Tracked[(identity.Key, number)].ShouldBe(ReviewTrackedState.ClosedWithPr);
            lock (pr)
                pr.State = CodeHostPullRequestState.Open;
            await SendAsync("pull_request", "reopened", "reopen", PrPayload(FixedHeadSha));
            (await snapshots.GetAsync(default)).Tracked[(identity.Key, number)].ShouldBe(ReviewTrackedState.Open);
            listed.ShouldBe(0);
        }
        finally
        {
            factory.Host.BeforeListOpen = null;
            factory.Host.BeforeGetPullRequest = null;
            factory.Host.Threads.TryRemove(number, out _);
            factory.Host.ContainsPullRequest = null;
            factory.Host.RepositoryIdentity = originalIdentity;
            await client.DeleteAsync(rule);
            if (id is not null)
                (await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" })).EnsureSuccessStatusCode();
        }

        object PrPayload(string sha) => new
        {
            repository = new { id = identity.Id, full_name = repo },
            number, pull_request = new { number, head = new { sha } },
        };

        static object Command(long id, string body) => new { id, body, author_association = "MEMBER", user = new { login = "dana" } };

        async Task SendAsync(string type, string action, string id, object payload)
        {
            var evt = new ReviewWebhookEvent(type, action, JsonSerializer.SerializeToElement(payload), $"unpolled-{id}", false);
            (await dispatcher.HandleAsync(ReviewWebhookEvents.Map(evt, "/antiphon"), default, evt)).ShouldBeTrue();
        }
    }

    [Test]
    public async Task Routes_enrollment_tracking_base_pushes_and_commands_and_batches_seen_repositories()
    {
        using var client = factory.CreateClient();
        var services = factory.Services;
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var polling = services.GetRequiredService<IOptions<ReviewPollingSettings>>();
        var hosts = services.GetRequiredService<IOptions<ReviewCodeHostSettings>>();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var snapshot = new ReviewTriggerSnapshot(scopes, polling, Options.Create(new ReviewTriggerRuleSettings()),
            clock, NullLogger<ReviewTriggerSnapshot>.Instance);
        using var disabled = new ReviewTriggerSnapshot(scopes, polling,
            Options.Create(new ReviewTriggerRuleSettings { CommandsOnUnenrolledRepos = false }), clock, NullLogger<ReviewTriggerSnapshot>.Instance);
        var poller = services.GetRequiredService<ReviewPoller>();
        var actions = new ReviewTriggerActions(poller, snapshot, hosts);
        const int trackedId = 9671;
        const int enrolledId = 9672;
        const int seenId = 9673;
        const int number = 1;
        string Key(int id) => new CodeHostRepositoryIdentity(DefaultIdentity.Issuer, id).Key;
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IReviewTriggerStore>();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await store.SetEnrollmentAsync(new(ReviewHost.GitHub, Key(enrolledId), "acme/enrolled", "acme", true), default);
        var run = new Antiphon.Server.Domain.Entities.ReviewRun
        {
            Id = Guid.NewGuid(), GitHubRepositoryKey = Key(trackedId), GitHubPrNumber = number, Status = ReviewRunStatus.Approved,
            StartedAt = clock.GetUtcNow().UtcDateTime, UpdatedAt = clock.GetUtcNow().UtcDateTime,
            Subject = new()
            {
                Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = "acme/tracked", BaseRef = "main",
                ProviderRepositoryKey = Key(trackedId), PrNumber = number, CreatedAt = clock.GetUtcNow().UtcDateTime,
            },
        };
        db.ReviewRuns.Add(run);
        await db.SaveChangesAsync();
        try
        {
            (await actions.RouteAsync(Hint(enrolledId), null, default)).ShouldNotBeNull().Enrolled.ShouldBeTrue();
            (await actions.RouteAsync(Hint(trackedId), null, default)).ShouldNotBeNull().Tracked.ShouldHaveSingleItem().RunId.ShouldBe(run.Id);
            var push = Hint(trackedId) with { EventType = "push", Kind = ReviewTriggerKind.BaseMoved, PrNumber = null, Branch = "main" };
            (await actions.RouteAsync(push, null, default)).ShouldNotBeNull().Tracked.ShouldHaveSingleItem().RunId.ShouldBe(run.Id);
            var comment = Hint(seenId) with { Kind = ReviewTriggerKind.Command, EventType = "issue_comment" };
            (await actions.RouteAsync(comment, null, default)).ShouldNotBeNull().Enrolled.ShouldBeFalse();
            (await new ReviewTriggerActions(poller, disabled, hosts).RouteAsync(comment, null, default)).ShouldBeNull();

            var health = services.GetRequiredService<ReviewTriggerHealth>();
            var dispatcher = new ReviewTriggerDispatcher(actions, health, NullLogger<ReviewTriggerDispatcher>.Instance);
            (await dispatcher.HandleAsync(Hint(seenId), default)).ShouldBeFalse();
            (await dispatcher.HandleAsync(Hint(seenId) with { DedupeKey = "seen-again" }, default)).ShouldBeFalse();
            health.ToDto().Ignored["not-enrolled"].ShouldBeGreaterThanOrEqualTo(2);
            var seenKey = Key(seenId);
            (await store.RepositoriesAsync(default)).ShouldNotContain(row => row.RepositoryId == seenKey);
            await snapshot.FlushSeenAsync(default);
            var seen = (await store.RepositoriesAsync(default)).Single(row => row.RepositoryId == Key(seenId));
            (seen.Enrolled, seen.FullName, seen.Owner, seen.PrEvents7d).ShouldBe((false, "acme/seen", "acme", 2));

            snapshot.Identify(new ReviewPollingRepo { Repo = Repo }, seenKey);
            await snapshot.ReloadAsync(default);
            (await actions.RouteAsync(Hint(seenId), null, default)).ShouldNotBeNull().Enrolled.ShouldBeTrue();
            await store.SetEnrollmentAsync(seen with { EnrolledBy = "ops", EnrolledAt = clock.GetUtcNow() }, default);
            await snapshot.ReloadAsync(default);
            (await actions.RouteAsync(Hint(seenId), null, default)).ShouldBeNull();
        }
        finally
        {
            db.ReviewRuns.Remove(run);
            await db.SaveChangesAsync();
            await store.SetEnrollmentAsync(new(ReviewHost.GitHub, Key(enrolledId), "acme/enrolled", "acme", false), default);
        }

        static ReviewTriggerAction Hint(int id) => new(ReviewTriggerKind.RefreshPullRequest, "pull_request",
            "acme/seen", id, number, null, "head moved", $"seen-{id}", "synchronize");
    }

    [Test]
    public async Task Timer_starts_runs_and_reports_only_the_PR_with_no_opened_event()
    {
        const int uncovered = 332;
        const int covered = 333;
        factory.Host.ContainsPullRequest = (target, candidate) => target.Repo == Repo && candidate is uncovered or covered;
        factory.Host.Open(uncovered, "Uncovered pull request", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Host.Open(covered, "Covered pull request", "dana", BaseSha, HeadSha, Files, Diff);
        using var client = factory.CreateClient();
        var scopes = factory.Services.GetRequiredService<IServiceScopeFactory>();
        var polling = factory.Services.GetRequiredService<IOptions<ReviewPollingSettings>>();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow.AddSeconds(-1));
        var triggers = Options.Create(new ReviewTriggerSettings { Kafka = new() { Enabled = true } });
        var health = new ReviewTriggerHealth(triggers, polling, clock);
        var coverage = new ReviewTriggerCoverage(scopes, health, clock, NullLogger<ReviewTriggerCoverage>.Instance);
        var ledger = new ReviewTriggerLedger(triggers, health, coverage, clock);
        using var poller = new ReviewPoller(scopes, new ReviewPollingState(), polling, clock, NullLogger<ReviewPoller>.Instance, health, ledger);
        health.Started();
        var evt = new ReviewWebhookEvent("pull_request", "opened", JsonSerializer.SerializeToElement(new
        {
            number = covered, pull_request = new { head = new { sha = HeadSha } },
            repository = new { full_name = Repo },
        }), "timer-covered", false);

        try
        {
            await ledger.EventAsync(Repo, evt, ReviewWebhookEvents.Map(evt, polling.Value.Prefix), default);
            var pass = await poller.PollOnceAsync("timer", default);
            pass.Repos.ShouldHaveSingleItem().RunsStarted.ShouldBe(2);
            health.ToDto().Missed.ShouldBe(0);
            clock.Advance(TimeSpan.FromSeconds(301));
            await ledger.FlushAsync(default);
            health.ToDto().Missed.ShouldBe(1);

            using var scope = scopes.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<IReviewTriggerCoverageStore>();
            var rows = await store.ReportAsync(clock.GetUtcNow().AddMinutes(-10), "missed", default);
            rows.ShouldHaveSingleItem().Samples.ShouldHaveSingleItem().Pr.ShouldBe(uncovered);
        }
        finally
        {
            factory.Host.ContainsPullRequest = null;
            foreach (var id in (await RunsByPrAsync(client, uncovered, covered)).Values)
            {
                using var closed = await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" });
                closed.EnsureSuccessStatusCode();
            }
        }
    }

    /// <summary>
    /// GitHub #277: a push the trigger policy refuses (updates: command) posts one "behind" notice that names the rule, the author's
    /// review comment afterwards does not repeat it, and the next round's intake edits it to name that round. (A debounced round that
    /// starts by itself posts no notice: ReviewPollingApiTests.RoundComing.)
    /// </summary>
    [Test]
    public async Task C277_a_refused_push_names_the_rule_in_one_behind_notice_and_the_next_round_edits_it()
    {
        const int number = 337;
        factory.Host.ContainsPullRequest = (target, candidate) => target.Repo == Repo && candidate is number;
        var pr = factory.Host.Open(number, "Flush before release", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.2);
        factory.Decisions.Yes("applies_seed_0001", 0.9).Yes("applies_seed_0002", 0.6).Yes("applies_seed_0003", 0.05)
            .Yes("applies_seed_0004", 0.8).Yes("applies_seed_0005", 0.2).Yes("applies_seed_0006", 0.7).Yes("applies_seed_0007", 0.1);
        factory.Reviewer.Script(number, 1, MixedGroup,
            new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, "The lock is released before the flush completes",
                "The release runs while the save's flush is still pending."));
        using var client = factory.CreateClient();
        var services = factory.Services;
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var polling = services.GetRequiredService<IOptions<ReviewPollingSettings>>();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var snapshot = new ReviewTriggerSnapshot(scopes, polling, Options.Create(new ReviewTriggerRuleSettings()),
            clock, NullLogger<ReviewTriggerSnapshot>.Instance);
        using var poller = new ReviewPoller(scopes, new ReviewPollingState(), polling, clock, NullLogger<ReviewPoller>.Instance, policy: snapshot);
        var health = services.GetRequiredService<ReviewTriggerHealth>();
        var actions = new ReviewTriggerActions(poller, snapshot, services.GetRequiredService<IOptions<ReviewCodeHostSettings>>());
        var dispatcher = new ReviewTriggerDispatcher(actions, health, NullLogger<ReviewTriggerDispatcher>.Instance);
        await using var policyScope = scopes.CreateAsyncScope();
        var store = policyScope.ServiceProvider.GetRequiredService<IReviewTriggerStore>();
        string[] Notices() => pr.Read(x => x.ConversationReplies.Where(body => body.Contains("Antiphon review is behind")).ToArray());
        string? id = null;
        try
        {
            snapshot.Identify(new ReviewPollingRepo { Repo = Repo }, DefaultIdentity.Key);
            (await dispatcher.HandleAsync(Synchronize(Repo, DefaultIdentity.Id, number, HeadSha, "c277-sync-1"), default)).ShouldBeTrue();
            id = (await RunsByPrAsync(client, number))[number];
            await WaitForAsync(client, id, "AwaitingFixes", iterations: 1);

            // Updates by command only: the push is refused, and one notice names the rule; a later review comment does not repeat it.
            await store.WriteRuleAsync(ReviewTriggerScope.Repo, DefaultIdentity.Key,
                new() { Updates = ReviewUpdateMode.Command }, "ops", clock.GetUtcNow(), default);
            await snapshot.ReloadAsync(default);
            pr.Push(FixedHeadSha, FixFiles, FixDiff);
            await SendAsync("pull_request", "synchronize", "c277-sync-2");
            await SendAsync("pull_request_review_comment", "created", "c277-comment-1");
            var notice = Notices().ShouldHaveSingleItem();
            // CARD-2555: the host counts the commits since the last review, so the notice says how many.
            notice.ShouldContain($"1 new commit since the last review (`{FixedHeadSha[..7]}`). No round starts by itself: New commits update the tracked run");
            notice.ShouldContain("; updates: Command. Comment `/antiphon recheck` to review them.");
            pr.Status("antiphon/approval", FixedHeadSha).ShouldNotBeNull().Description.ShouldBe(ReviewService.BehindDescription);
            var runId = Guid.Parse(id);
            string commentId;
            await using (var scope = services.CreateAsyncScope())
                commentId = (await scope.ServiceProvider.GetRequiredService<AppDbContext>().ReviewRuns.SingleAsync(r => r.Id == runId))
                    .BehindNoticeCommentId.ShouldNotBeNull();

            // A round requested by hand: its intake edits the notice to name the round, and clears the id.
            factory.Decisions.Yes("still_present_f1", 0.9);
            (await client.PostAsJsonAsync($"/api/review-runs/{id}/rounds", new { })).EnsureSuccessStatusCode();
            await WaitForAsync(client, id, "AwaitingFixes", iterations: 2);
            var caughtUp = $"~~**Antiphon review is behind**~~\n\nRound 2 is reviewing the new commits (`{FixedHeadSha[..7]}`)";
            pr.Read(x => x.ConversationEdits.ToArray()).ShouldContain(e => e.CommentId == commentId && e.Body.StartsWith(caughtUp));
            Notices().ShouldHaveSingleItem().ShouldStartWith(caughtUp);
            await using (var scope = services.CreateAsyncScope())
                (await scope.ServiceProvider.GetRequiredService<AppDbContext>().ReviewRuns.SingleAsync(r => r.Id == runId))
                    .BehindNoticeCommentId.ShouldBeNull();
        }
        finally
        {
            await store.WriteRuleAsync(ReviewTriggerScope.Repo, DefaultIdentity.Key, null, "ops", clock.GetUtcNow(), default);
            factory.Host.ContainsPullRequest = null;
            if (id is not null)
            {
                using var closed = await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" });
                closed.EnsureSuccessStatusCode();
            }
        }

        // As the Kafka consumer sends it: the action with its webhook event.
        async Task SendAsync(string type, string action, string delivery)
        {
            var payload = new
            {
                action,
                repository = new { id = DefaultIdentity.Id, full_name = Repo },
                number,
                pull_request = new { number, state = "open", head = new { sha = FixedHeadSha } },
                comment = new { id = 7001, body = "Thanks, fixed.", user = new { login = "dana" } },
            };
            var evt = new ReviewWebhookEvent(type, action, JsonSerializer.SerializeToElement(payload), delivery, false);
            (await dispatcher.HandleAsync(ReviewWebhookEvents.Map(evt, "/antiphon"), default, evt)).ShouldBeTrue();
        }
    }

    private static ReviewTriggerAction Synchronize(string repo, long repositoryId, int number, string head, string delivery)
    {
        var body = JsonSerializer.Serialize(new
        {
            action = "synchronize",
            number,
            pull_request = new { number, state = "open", head = new { sha = head } },
            repository = new { id = repositoryId, full_name = repo },
        });
        var (evt, error) = ReviewWebhookEvents.Decode(null,
            new Dictionary<string, string> { ["X-GitHub-Event"] = "pull_request", ["X-GitHub-Delivery"] = delivery }, body,
            new Antiphon.Server.Application.Settings.ReviewKafkaEnvelopeSettings());
        evt.ShouldNotBeNull(error);
        return ReviewWebhookEvents.Map(evt, "/antiphon");
    }
}
