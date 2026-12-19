using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewPollingApiTests
{
    /// <summary>
    /// GitHub #324: an event-enrolled repository is not polled, so the daily reconcile reads each tracked pull request again, compares it
    /// with the state events and reads keep, and repairs what a missed event left behind: a push nobody announced leaves the run behind,
    /// a second push is drift of the held head, a close ends the run. A pull request with nothing new is not reported.
    /// </summary>
    [Test]
    public async Task C324_the_daily_reconcile_repairs_missed_events_and_reports_what_drifted()
    {
        const int number = 3241;
        const string repo = "acme/reconciled";
        var identity = new CodeHostRepositoryIdentity(DefaultIdentity.Issuer, number);
        var originalIdentity = factory.Host.RepositoryIdentity;
        factory.Host.RepositoryIdentity = target => target.Repo == repo ? identity : originalIdentity!(target);
        factory.Host.ContainsPullRequest = (target, candidate) => target.Repo == repo && candidate == number;
        var pr = factory.Host.Open(number, "Reconcile a missed push", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.2);
        factory.Decisions.Yes("applies_seed_0001", 0.9).Yes("applies_seed_0002", 0.6).Yes("applies_seed_0003", 0.05)
            .Yes("applies_seed_0004", 0.8).Yes("applies_seed_0005", 0.7).Yes("applies_seed_0006", 0.1);
        using var client = factory.CreateClient();
        var services = factory.Services;
        var dispatcher = services.GetRequiredService<ReviewTriggerDispatcher>();
        var snapshots = services.GetRequiredService<ReviewTriggerSnapshot>();
        var states = services.GetRequiredService<ReviewPrStates>();
        using var poller = new ReviewPoller(services.GetRequiredService<IServiceScopeFactory>(), new ReviewPollingState(),
            services.GetRequiredService<IOptions<ReviewPollingSettings>>(), TimeProvider.System, NullLogger<ReviewPoller>.Instance,
            policy: snapshots, prStates: states,
            callSettings: Options.Create(new ReviewCodeHostCallSettings { Reconcile = new ReviewPrReconcileSettings { PauseMs = 0 } }));
        var key = Uri.EscapeDataString(identity.Key);
        var enrollment = $"/api/review-triggers/repos/{key}/enrollment";
        var rule = $"/api/review-triggers/rules/repo/{key}";
        string? id = null;
        try
        {
            await using (var scope = services.CreateAsyncScope())
            {
                var now = DateTimeOffset.UtcNow;
                await scope.ServiceProvider.GetRequiredService<IReviewTriggerStore>().FlushSeenAsync(
                    [new(identity.Key, repo, "acme", now, now, 1)], now.AddDays(-7), default);
            }
            (await client.PutAsJsonAsync(enrollment, new { enrolled = true, repo })).EnsureSuccessStatusCode();
            (await client.PutAsJsonAsync(rule, new { updates = "command" })).EnsureSuccessStatusCode();
            await snapshots.ReloadAsync(default);
            await SendAsync("issue_comment", "created", "review", new
            {
                repository = new { id = identity.Id, full_name = repo },
                issue = new { number, pull_request = new { } },
                comment = new { id = 3241001L, body = "/antiphon review", author_association = "MEMBER", user = new { login = "dana" } },
            });
            var snapshot = await snapshots.GetAsync(default);
            var tracked = snapshot.TrackedRuns.Single(r => r.RepositoryId == identity.Key && r.Pr == number);
            snapshots.IsEventEnrolled(snapshot, identity.Key).ShouldBeTrue("events, not polls, keep this repository");
            id = tracked.RunId.ToString();
            await WaitForAsync(client, id, "AtGate", iterations: 1);

            // 1. A push whose event never arrives: the pass finds the run behind the pull request's head and leaves it behind.
            var pushed = new string('e', 40);
            pr.Push(pushed, FixFiles, FixDiff);
            var first = await poller.ReconcileDailyAsync("test", default);
            var item = first.Items.Single(i => i.Pr == number);
            item.Drift.ShouldBe(["run head"]);
            item.Action.ShouldBe("refreshed");
            first.Checked.ShouldBeGreaterThanOrEqualTo(1);
            first.Fixed.ShouldBeGreaterThanOrEqualTo(1);
            (await RunAsync()).BehindHeadSha.ShouldBe(pushed);
            (await states.GetAsync(identity.Key, number, default)).ShouldNotBeNull().HeadSha.ShouldBe(pushed);

            // 2. Nothing new: the pull request is read (and its state kept) but not reported.
            var quiet = await poller.ReconcileDailyAsync("test", default);
            quiet.Items.ShouldNotContain(i => i.Pr == number);
            (await RunAsync()).BehindHeadSha.ShouldBe(pushed);

            // 3. Another unannounced push: the held head drifted too.
            pr.Push(FixedHeadSha, FixFiles, FixDiff);
            var second = await poller.ReconcileDailyAsync("test", default);
            second.Items.Single(i => i.Pr == number).Drift.ShouldBe(["head", "run head"]);
            (await RunAsync()).BehindHeadSha.ShouldBe(FixedHeadSha);

            // 4. Closed with no event: the run ends.
            pr.Close();
            var closed = await poller.ReconcileDailyAsync("test", default);
            var closedItem = closed.Items.Single(i => i.Pr == number);
            closedItem.Drift.ShouldBe(["state", "run state"]);
            closedItem.Action.ShouldBe("refreshed");
            (await RunAsync()).Status.ShouldBe(ReviewRunStatus.Closed);

            // The last report is kept, and decides when the next pass is due.
            var last = (await poller.LastReconcileAsync(default)).ShouldNotBeNull();
            last.StartedAt.ShouldBe(closed.StartedAt);
            (await states.ReadAsync<ReviewPrReconcileReport>(ReviewPoller.ReconcileReportKey, default)).ShouldNotBeNull()
                .StartedAt.ShouldBe(closed.StartedAt);
            (await poller.NextReconcileAsync(DateTimeOffset.UtcNow, default)).ShouldBe(closed.StartedAt.AddHours(24));
            id = null;
        }
        finally
        {
            factory.Host.ContainsPullRequest = null;
            factory.Host.RepositoryIdentity = originalIdentity;
            await client.DeleteAsync(rule);
            await client.PutAsJsonAsync(enrollment, new { enrolled = false });
            if (id is not null)
                (await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" })).EnsureSuccessStatusCode();
        }

        async Task<Antiphon.Server.Domain.Entities.ReviewRun> RunAsync()
        {
            await using var scope = services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<AppDbContext>().ReviewRuns.AsNoTracking().SingleAsync(r => r.Id == Guid.Parse(id!));
        }

        async Task SendAsync(string type, string action, string delivery, object payload)
        {
            var evt = new ReviewWebhookEvent(type, action, JsonSerializer.SerializeToElement(payload), $"reconciled-{delivery}", false);
            (await dispatcher.HandleAsync(ReviewWebhookEvents.Map(evt, "/antiphon"), default, evt)).ShouldBeTrue();
        }
    }
}
