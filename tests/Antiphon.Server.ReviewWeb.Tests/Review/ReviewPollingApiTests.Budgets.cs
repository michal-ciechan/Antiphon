using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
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
    public async Task C273_past_the_round_budget_a_push_updates_the_run_and_past_the_spend_budget_new_prs_wait()
    {
        const int first = 8481, second = 8482;
        const string repo = "round-org/widgets";
        var identity = new CodeHostRepositoryIdentity(DefaultIdentity.Issuer, first);
        var originalIdentity = factory.Host.RepositoryIdentity;
        factory.Host.RepositoryIdentity = target => target.Repo == repo ? identity : originalIdentity!(target);
        factory.Host.ContainsPullRequest = (target, number) => target.Repo == repo && number is first or second;
        var pr = factory.Host.Open(first, "Round budget", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Host.Open(second, "Spend budget", "dana", BaseSha, HeadSha, Files, Diff);
        using var client = factory.CreateClient();
        var services = factory.Services;
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var polling = services.GetRequiredService<IOptions<ReviewPollingSettings>>();
        var clock = new FakeTimeProvider(new DateTimeOffset(DateTime.UtcNow.Date.AddHours(12)));
        using var snapshot = new ReviewTriggerSnapshot(scopes, polling, Options.Create(new ReviewTriggerRuleSettings()),
            clock, NullLogger<ReviewTriggerSnapshot>.Instance);
        using var poller = new ReviewPoller(scopes, new ReviewPollingState(), polling, clock, NullLogger<ReviewPoller>.Instance, policy: snapshot);
        var dispatcher = new ReviewTriggerDispatcher(new ReviewTriggerActions(poller, snapshot,
            services.GetRequiredService<IOptions<ReviewCodeHostSettings>>()), services.GetRequiredService<ReviewTriggerHealth>(),
            NullLogger<ReviewTriggerDispatcher>.Instance);
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IReviewTriggerStore>();
        var row = new ReviewTriggerRepository(ReviewHost.GitHub, identity.Key, repo, "round-org", true, "ops", clock.GetUtcNow());
        var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        try
        {
            await store.SetEnrollmentAsync(row, default);
            await store.WriteRuleAsync(ReviewTriggerScope.Org, row.Owner, new() { MaxRoundsPerDay = 1, UpdateDebounceSeconds = 0 }, "ops", clock.GetUtcNow(), default);
            await SendPr("opened", first, HeadSha);
            var runId = (await RunsByPrInRepoAsync(client, repo, first)).ShouldHaveSingleItem().Value;
            (await store.RoundsTodayAsync("Org", row.Owner, today, default)).ShouldBe(1);
            await snapshot.ReloadAsync(default);

            var pushed = new string('f', 40);
            pr.Push(pushed, FixFiles, FixDiff);
            await SendPr("synchronize", first, pushed);
            await SendPr("synchronize", first, pushed);
            var decisions = await store.DecisionsAsync(ReviewRunScope.Instance, identity.Key, first, null, 20, default);
            var held = decisions.Where(d => d.Reason.StartsWith("Daily round budget", StringComparison.Ordinal))
                .ShouldHaveSingleItem(string.Join(" | ", decisions.Select(d => $"{d.Event}:{d.Result}:{d.Reason}")));
            held.Result.ShouldBe("UpdateRun");
            held.Reason.ShouldBe(
                "Daily round budget for org round-org reached (1 round); new commits update the tracked run, and a review command starts the round");
            (await store.RoundsTodayAsync("Org", row.Owner, today, default)).ShouldBe(1);
            await using (var check = scopes.CreateAsyncScope())
            {
                var run = await check.ServiceProvider.GetRequiredService<AppDbContext>().ReviewRuns.SingleAsync(r => r.Id == Guid.Parse(runId));
                run.Round.ShouldBe(1);
                run.BehindHeadSha.ShouldBe(pushed);
            }

            await store.WriteRuleAsync(ReviewTriggerScope.Org, row.Owner, new() { MaxUsdPerDay = 1m, UpdateDebounceSeconds = 0 }, "ops", clock.GetUtcNow(), default);
            await snapshot.ReloadAsync(default);
            await using (var cost = scopes.CreateAsyncScope())
            {
                var db = cost.ServiceProvider.GetRequiredService<AppDbContext>();
                var now = clock.GetUtcNow().UtcDateTime;
                db.ReviewNodeExecutions.Add(new ReviewNodeExecution
                {
                    Id = Guid.NewGuid(), RunId = Guid.Parse(runId), NodeId = "c273-spend", Iteration = 1, Sequence = 9273,
                    Kind = ReviewNodeKind.Code, Status = ReviewNodeStatus.Succeeded, CostUsd = 1.5m, StartedAt = now, CompletedAt = now,
                });
                await db.SaveChangesAsync();
            }
            await SendPr("opened", second, HeadSha);
            (await RunsByPrInRepoAsync(client, repo, second)).ShouldBeEmpty();
            var denied = (await store.DecisionsAsync(ReviewRunScope.Instance, identity.Key, second, null, 10, default)).ShouldHaveSingleItem();
            denied.Result.ShouldBe("Ignore");
            // The run's own reviewers record a little cost too, on top of the 1.50 added here.
            denied.Reason.ShouldStartWith("Daily spend budget for org round-org reached ($1.5");
            denied.Reason.ShouldEndWith(" of $1.00)");
            factory.Host.ConversationReplyTargets.Where(reply => reply.Pr == second).ShouldHaveSingleItem()
                .Body.ShouldContain("`/antiphon review` still starts a review");
        }
        finally
        {
            factory.Host.RepositoryIdentity = originalIdentity;
            factory.Host.ContainsPullRequest = null;
            await store.SetEnrollmentAsync(row with { Enrolled = false }, default);
            await store.WriteRuleAsync(ReviewTriggerScope.Org, row.Owner, null, "ops", clock.GetUtcNow(), default);
            foreach (var id in (await RunsByPrInRepoAsync(client, repo, first, second)).Values)
                (await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" })).EnsureSuccessStatusCode();
        }

        Task SendPr(string action, int number, string head) => Send("pull_request", action, new
        {
            number, repository = new { id = identity.Id, full_name = repo },
            pull_request = new { draft = false, labels = Array.Empty<object>(), user = new { login = "dana" },
                @base = new { @ref = "main" }, head = new { sha = head } },
        });

        async Task Send(string type, string action, object payload)
        {
            var evt = new ReviewWebhookEvent(type, action, JsonSerializer.SerializeToElement(payload), Guid.NewGuid().ToString(), false);
            (await dispatcher.HandleAsync(ReviewWebhookEvents.Map(evt, "/antiphon"), default, evt)).ShouldBeTrue();
        }
    }
}
