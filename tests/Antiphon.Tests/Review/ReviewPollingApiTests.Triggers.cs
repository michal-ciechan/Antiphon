using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Confluent.Kafka;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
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
    public Task Trigger_events_start_one_run_and_refresh_it_by_repository_id_after_a_rename() =>
        VerifyDebouncedTriggerRefreshAsync(331, firstDelay: 10, replacementAfter: 5, replacementDelay: 10);

    [Test]
    public Task Shorter_debounce_replaces_an_armed_week_slice_and_refreshes_once() =>
        VerifyDebouncedTriggerRefreshAsync(334, firstDelay: 8 * 24 * 60 * 60, replacementAfter: 1, replacementDelay: 11);

    [Test]
    [Arguments(336, true, false, false)]
    [Arguments(337, false, false, false)]
    [Arguments(338, true, true, false)]
    [Arguments(341, true, false, true)]
    public Task Polling_an_overdue_head_during_another_debounce_refreshes_each_required_round_once(
        int number, bool firing, bool sameHead, bool returnsToFirstHead) =>
        WithDebouncedRunAsync(number, async (client, id, poller, actions, _, clock, pr, ct) =>
        {
            factory.Decisions.Yes("still_present_f1", 0.9);
            var firstHead = new string('d', 40);
            pr.Push(firstHead, FixFiles, FixDiff);
            var captured = await factory.Host.GetPullRequestAsync(
                new CodeHostTarget(ReviewCodeHostSettings.DefaultGitHubHostId, ReviewHost.GitHub, Repo, number), ct);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            // Observe the worker's intake reads independently of the hosted workflow executor's reads.
            var refreshedHeads = new List<string>();
            pr.ChangedFileReadHeads.Value = refreshedHeads;
            var worker = poller.QueueRefresh(Guid.Parse(id), firstHead, 10, fromEvent: false, async token =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
                await using var scope = factory.Services.CreateAsyncScope();
                var service = ActivatorUtilities.CreateInstance<ReviewService>(scope.ServiceProvider,
                    new ReviewViewer(ReviewPoller.PollerActor, null, []));
                await service.RefreshAsync(Guid.Parse(id), null, token, fresh: captured);
                await WaitForAsync(client, id, "AwaitingFixes", iterations: 2);
                if (!sameHead && !returnsToFirstHead)
                    pr.Push(FixedHeadSha, FixFiles, FixDiff);
            });
            pr.ChangedFileReadHeads.Value = null;
            var completion = worker.Worker.ShouldNotBeNull();

            (await clock.Timers.Reader.ReadAsync(ct)).ShouldBe(TimeSpan.FromSeconds(10));
            try
            {
                if (firing)
                {
                    clock.Advance(TimeSpan.FromSeconds(10));
                    await entered.Task.WaitAsync(ct);
                }
                if (!sameHead)
                    pr.Push(FixedHeadSha, FixFiles, FixDiff);
                await PollOverdueHeadAsync();
                if (returnsToFirstHead)
                {
                    pr.Push(firstHead, FixFiles, FixDiff);
                    await PollOverdueHeadAsync();
                }
                if (firing)
                    refreshedHeads.ShouldBeEmpty("the overdue refresh cannot run ahead of the firing request");

                // Intake reads the live PR. Let the first round settle at A before
                // exposing B to the executor, after B's admission has already been observed.
                if (firing && !sameHead && !returnsToFirstHead)
                    pr.Push(firstHead, FixFiles, FixDiff);
            }
            finally
            {
                release.TrySetResult();
            }
            if (!firing)
                clock.Advance(TimeSpan.FromSeconds(10));
            await completion.WaitAsync(ct);

            string[] expected = sameHead || returnsToFirstHead ? [firstHead] : firing ? [firstHead, FixedHeadSha] : [FixedHeadSha];
            var run = await WaitForAsync(client, id, "AwaitingFixes", alternateStatus: "AtGate");
            run.GetProperty("iterations").GetArrayLength().ShouldBe(expected.Length + 1,
                "only the initial and still-authoritative refresh heads may create iterations");
            run.GetProperty("subject").GetProperty("headSha").GetString().ShouldBe(expected[^1]);
            run.GetProperty("iterations").EnumerateArray().Select(iteration => iteration.GetProperty("headSha").GetString())
                .ShouldBe([HeadSha, .. expected], ignoreOrder: false);
            run.GetProperty("status").GetString().ShouldBe(expected.Length == 2 ? "AtGate" : "AwaitingFixes");
            refreshedHeads.ShouldBe(expected, ignoreOrder: false,
                customMessage: "the worker must refresh the overdue head exactly once without another poll");
            entered.Task.IsCompleted.ShouldBe(firing);

            async Task PollOverdueHeadAsync()
            {
                pr.UpdatedAt = clock.GetUtcNow().UtcDateTime.AddSeconds(-10);
                var pass = await actions.PollFallbackAsync(new ReviewPollingRepo { Repo = Repo }, ct);
                pass.Error.ShouldBeNull();
                pass.RunsRefreshed.ShouldBe(1);
            }
        });

    [Test]
    [Arguments(339, false)]
    [Arguments(340, true)]
    public Task Kafka_leaves_the_offset_uncommitted_when_the_poller_has_stopped(int number, bool fallback) =>
        WithDebouncedRunAsync(number, async (_, _, poller, _, dispatcher, clock, pr, ct) =>
        {
            using var consumer = new ReviewKafkaTriggerConsumer(Options.Create(new ReviewTriggerSettings()),
                factory.Services.GetRequiredService<IOptions<ReviewPollingSettings>>(), new ConfigurationBuilder().Build(),
                dispatcher, factory.Services.GetRequiredService<ReviewTriggerHealth>(), NullLogger<ReviewKafkaTriggerConsumer>.Instance);
            var committed = 0;
            pr.Push(FixedHeadSha, FixFiles, FixDiff);
            await consumer.HandleMessageAsync(SynchronizeMessage(Repo, DefaultIdentity.Id, number, FixedHeadSha, "accepted"),
                new ReviewKafkaEnvelopeSettings(), null, () => committed++, ct);
            (await clock.Timers.Reader.ReadAsync(ct)).ShouldBe(TimeSpan.FromSeconds(10));
            committed.ShouldBe(1, "an admitted enqueue commits its Kafka message");

            await poller.StopAsync(ct);
            var rejectedHead = new string('d', 40);
            var rejected = SynchronizeMessage(Repo, DefaultIdentity.Id, number, fallback ? null : rejectedHead, "rejected");
            pr.Push(rejectedHead, FixFiles, FixDiff);
            var ordinaryPass = await poller.PollRepositoryAsync(new ReviewPollingRepo { Repo = Repo }, "timer", ct);
            ordinaryPass.Error.ShouldNotBeNull().ShouldStartWith($"#{number}:",
                customMessage: "ordinary polls must retain the per-PR error");
            var listed = 0;
            factory.Host.BeforeListOpen = (_, _) =>
            {
                listed++;
                return Task.CompletedTask;
            };
            var stopped = false;
            try
            {
                await consumer.HandleMessageAsync(rejected, new ReviewKafkaEnvelopeSettings(), null, () => committed++, ct);
            }
            catch (ReviewPoller.RefreshAdmissionClosedException ex)
            {
                stopped = ex.CancellationToken.IsCancellationRequested;
            }
            finally
            {
                factory.Host.BeforeListOpen = null;
            }
            listed.ShouldBe(fallback ? 1 : 0, "only a record without a head SHA takes the fallback poll route");
            committed.ShouldBe(1, "a rejected enqueue must leave its Kafka offset uncommitted");
            stopped.ShouldBeTrue("the rejection must leave the consume loop");
        });

    private async Task WithDebouncedRunAsync(int number,
        Func<HttpClient, string, ReviewPoller, ReviewTriggerActions, ReviewTriggerDispatcher, PollingDebounceClock,
            ScriptedPr, CancellationToken, Task> exercise, ReviewTriggerRuleSettings? rule = null, bool atGate = false)
    {
        using var client = factory.CreateClient();
        var services = factory.Services;
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var polling = services.GetRequiredService<IOptions<ReviewPollingSettings>>();
        var clock = new PollingDebounceClock(DateTimeOffset.UtcNow);
        using var snapshot = new ReviewTriggerSnapshot(scopes, polling, Options.Create(new ReviewTriggerRuleSettings()),
            clock, NullLogger<ReviewTriggerSnapshot>.Instance);
        using var poller = new ReviewPoller(scopes, new ReviewPollingState(), polling, clock,
            services.GetRequiredService<ILogger<ReviewPoller>>(), policy: snapshot);
        var actions = new ReviewTriggerActions(poller, snapshot, services.GetRequiredService<IOptions<ReviewCodeHostSettings>>());
        var triggers = Options.Create(new ReviewTriggerSettings());
        var health = new ReviewTriggerHealth(triggers, polling, clock);
        var coverage = new ReviewTriggerCoverage(scopes, health, clock, NullLogger<ReviewTriggerCoverage>.Instance);
        var ledger = new ReviewTriggerLedger(triggers, health, coverage, clock);
        var dispatcher = new ReviewTriggerDispatcher(actions, health, NullLogger<ReviewTriggerDispatcher>.Instance, ledger, coverage);
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IReviewTriggerStore>();
        var pr = factory.Host.Open(number, "Debounced heads", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Host.ContainsPullRequest = (target, candidate) => target.Repo == Repo && candidate == number;
        factory.Decisions.Categorise(externalContract: 0.2);
        factory.Decisions.Yes("applies_seed_0001", 0.9).Yes("applies_seed_0002", 0.6).Yes("applies_seed_0003", 0.05)
            .Yes("applies_seed_0004", 0.8).Yes("applies_seed_0005", 0.2).Yes("applies_seed_0006", 0.7).Yes("applies_seed_0007", 0.1);
        if (!atGate)
            factory.Reviewer.Script(number, 1, MixedGroup,
                new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Incomplete flush",
                    "The release runs while the save's flush is still pending."));
        string? id = null;
        try
        {
            await store.WriteRuleAsync(ReviewTriggerScope.Repo, DefaultIdentity.Key,
                rule ?? new() { Updates = ReviewUpdateMode.Auto, UpdateDebounceSeconds = 10 }, "ops", clock.GetUtcNow(), default);
            snapshot.Identify(new ReviewPollingRepo { Repo = Repo }, DefaultIdentity.Key);
            (await dispatcher.HandleAsync(Synchronize(Repo, DefaultIdentity.Id, number, HeadSha, $"initial-{number}"), default)).ShouldBeTrue();
            id = (await RunsByPrAsync(client, number))[number];
            await WaitForAsync(client, id, atGate ? "AtGate" : "AwaitingFixes", iterations: 1);
            using var deadline = new CancellationTokenSource(StepTimeout);
            await exercise(client, id, poller, actions, dispatcher, clock, pr, deadline.Token);
        }
        finally
        {
            await poller.StopAsync(default);
            await store.WriteRuleAsync(ReviewTriggerScope.Repo, DefaultIdentity.Key, null, "ops", clock.GetUtcNow(), default);
            factory.Host.ContainsPullRequest = null;
            pr.Close();
            if (id is not null)
            {
                using var closed = await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" });
                closed.EnsureSuccessStatusCode();
            }
        }
    }

    private async Task VerifyDebouncedTriggerRefreshAsync(int number, int firstDelay, int replacementAfter, int replacementDelay)
    {
        factory.Host.ContainsPullRequest = (target, candidate) => target.Repo == Repo && candidate == number;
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
        var clock = new PollingDebounceClock(DateTimeOffset.UtcNow);
        using var snapshot = new ReviewTriggerSnapshot(scopes, polling, Options.Create(new ReviewTriggerRuleSettings()),
            clock, NullLogger<ReviewTriggerSnapshot>.Instance);
        using var poller = new ReviewPoller(scopes, new ReviewPollingState(), polling, clock,
            services.GetRequiredService<ILogger<ReviewPoller>>(), policy: snapshot);
        var health = services.GetRequiredService<ReviewTriggerHealth>();
        var actions = new ReviewTriggerActions(poller, snapshot, services.GetRequiredService<IOptions<ReviewCodeHostSettings>>());
        var dispatcher = new ReviewTriggerDispatcher(actions, health, NullLogger<ReviewTriggerDispatcher>.Instance);
        await using var policyScope = scopes.CreateAsyncScope();
        var store = policyScope.ServiceProvider.GetRequiredService<IReviewTriggerStore>();
        string? id = null;
        try
        {
            await WriteDebounceRuleAsync(firstDelay);
            var pollingRepo = new ReviewPollingRepo { Repo = Repo };
            snapshot.Identify(pollingRepo, DefaultIdentity.Key);
            factory.Host.BeforeListOpen = (_, _) => throw new InvalidOperationException("Kafka must not list PRs.");
            (await dispatcher.HandleAsync(Synchronize(Repo, DefaultIdentity.Id, number, HeadSha, $"card-2213-{number}-sync-1"), CancellationToken.None))
                .ShouldBeTrue();
            id = (await RunsByPrAsync(client, number))[number];
            var run = await WaitForAsync(client, id, "AwaitingFixes", iterations: 1);
            Iteration(run, 1).GetProperty("trigger").GetString().ShouldBe("opened");

            // 2. The author pushes; the event names the repository by a new full name but the same id.
            using var timerWatch = new CancellationTokenSource(StepTimeout);
            factory.Decisions.Yes("still_present_f1", 0.9);
            var intermediate = new string('d', 40);
            pr.Push(intermediate, FixFiles, FixDiff);
            (await dispatcher.HandleAsync(Synchronize("acme/widgets-renamed", DefaultIdentity.Id, number, intermediate, $"card-2213-{number}-sync-2"),
                CancellationToken.None)).ShouldBeTrue("tracked by repository id");
            (await clock.Timers.Reader.ReadAsync(timerWatch.Token))
                .ShouldBe(TimeSpan.FromSeconds(Math.Min(firstDelay, 7 * 24 * 60 * 60)));
            clock.Advance(TimeSpan.FromSeconds(replacementAfter));
            if (firstDelay != replacementDelay)
            {
                await WriteDebounceRuleAsync(replacementDelay);
                await snapshot.ReloadAsync(default);
            }
            pr.Push(FixedHeadSha, FixFiles, FixDiff);
            (await dispatcher.HandleAsync(Synchronize(Repo, DefaultIdentity.Id, number, FixedHeadSha, $"card-2213-{number}-sync-3"), default)).ShouldBeTrue();
            (await clock.Timers.Reader.ReadAsync(timerWatch.Token)).ShouldBe(TimeSpan.FromSeconds(replacementDelay));
            clock.Advance(TimeSpan.FromSeconds(replacementDelay - 1));
            var before = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
            before.GetProperty("iterations").GetArrayLength().ShouldBe(1);
            clock.Advance(TimeSpan.FromSeconds(1));
            run = await WaitForAsync(client, id, "AwaitingFixes", iterations: 2);
            var second = Iteration(run, 2);
            (second.GetProperty("trigger").GetString(), second.GetProperty("round").GetInt32(), second.GetProperty("headSha").GetString())
                .ShouldBe(("push", 2, FixedHeadSha));

            if (firstDelay > replacementDelay)
                clock.Advance(TimeSpan.FromDays(7));

            // 3. Neither the name nor the id is configured: dropped.
            (await dispatcher.HandleAsync(Synchronize("acme/elsewhere", 99_999, number, FixedHeadSha, $"card-2213-{number}-sync-4"), CancellationToken.None))
                .ShouldBeFalse();
            (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}")).GetProperty("iterations").GetArrayLength().ShouldBe(2);
            health.ToDto().Handled["pull_request"].ShouldBeGreaterThanOrEqualTo(2);
        }
        finally
        {
            await store.WriteRuleAsync(ReviewTriggerScope.Repo, DefaultIdentity.Key, null, "ops", clock.GetUtcNow(), default);
            factory.Host.BeforeListOpen = null;
            factory.Host.ContainsPullRequest = null;
            pr.Close();
            // The class shares one database: close the run so later passes in other tests do not refresh it.
            if (id is not null)
            {
                using var closed = await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" });
                closed.EnsureSuccessStatusCode();
            }
        }

        Task WriteDebounceRuleAsync(int seconds) => store.WriteRuleAsync(ReviewTriggerScope.Repo, DefaultIdentity.Key, new()
        {
            Updates = ReviewUpdateMode.Command,
            // The shortest debounce across all changed files wins, including those outside src/.
            UpdateDebounceSeconds = seconds,
            Paths = [new() { Match = ["src/**"], Updates = ReviewUpdateMode.Auto, UpdateDebounceSeconds = seconds }],
        }, "ops", clock.GetUtcNow(), default);
    }

    private sealed class PollingDebounceClock(DateTimeOffset start) : FakeTimeProvider(start)
    {
        public Channel<TimeSpan> Timers { get; } = Channel.CreateUnbounded<TimeSpan>();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            Timers.Writer.TryWrite(dueTime);
            return timer;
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
            var pass = await factory.Services.GetRequiredService<ReviewPoller>().PollOnceAsync("test", default);
            pass.Repos.Single(r => r.Repo == repo).Error.ShouldBeNull();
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

    private static ReviewTriggerAction Synchronize(string repo, long repositoryId, int number, string head, string delivery)
    {
        var message = SynchronizeMessage(repo, repositoryId, number, head, delivery);
        var headers = message.Headers.ToDictionary(header => header.Key, header => Encoding.UTF8.GetString(header.GetValueBytes()));
        var (evt, error) = ReviewWebhookEvents.Decode(null, headers, message.Value, new ReviewKafkaEnvelopeSettings());
        evt.ShouldNotBeNull(error);
        return ReviewWebhookEvents.Map(evt, "/antiphon");
    }

    private static Message<string, string> SynchronizeMessage(string repo, long repositoryId, int number, string? head, string delivery) =>
        new()
        {
            Headers = new Headers { { "X-GitHub-Event", "pull_request"u8.ToArray() }, { "X-GitHub-Delivery", Encoding.UTF8.GetBytes(delivery) } },
            Value = JsonSerializer.Serialize(new
            {
                action = "synchronize",
                number,
                pull_request = new { number, state = "open", head = head is null ? null : new { sha = head } },
                repository = new { id = repositoryId, full_name = repo },
            }),
        };
}
