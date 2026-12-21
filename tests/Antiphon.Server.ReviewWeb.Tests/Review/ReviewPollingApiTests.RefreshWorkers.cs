using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Core;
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
    /// <summary>
    /// GitHub #322 through the API: a <c>status</c> event handled the way the Kafka consumer handles it (a receipt open) hands each run
    /// at that commit to its own refresh worker, and the dispatcher returns. The runs move on once their workers are done, which the
    /// receipt (what the consumer waits on before committing the offset) and the workers' status show.
    /// </summary>
    [Test]
    public async Task C322_a_status_event_hands_each_run_at_the_commit_to_a_worker_and_the_runs_move_on_when_they_are_done()
    {
        const int first = 3221, second = 3222;
        factory.Host.ContainsPullRequest = (target, candidate) => target.Repo == Repo && candidate is first or second;
        var firstPr = factory.Host.Open(first, "Split the lease reader", "dana", BaseSha, HeadSha, Files, Diff);
        var secondPr = factory.Host.Open(second, "Split the lease writer", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        factory.Decisions.Yes("applies_seed_0001", 0.9).Yes("applies_seed_0002", 0.1).Yes("applies_seed_0003", 0.05)
            .Yes("applies_seed_0004", 0.1).Yes("applies_seed_0005", 0.1).Yes("applies_seed_0006", 0.2).Yes("applies_seed_0007", 0.1);
        using var client = factory.CreateClient();
        var services = factory.Services;
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var polling = services.GetRequiredService<IOptions<ReviewPollingSettings>>();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var snapshot = new ReviewTriggerSnapshot(scopes, polling, Options.Create(new ReviewTriggerRuleSettings()), clock,
            NullLogger<ReviewTriggerSnapshot>.Instance);
        using var refreshes = new ReviewRefreshQueue(Options.Create(new ReviewTriggerSettings { RefreshConcurrency = 2 }), TimeProvider.System,
            NullLogger<ReviewRefreshQueue>.Instance);
        using var poller = new ReviewPoller(scopes, new ReviewPollingState(), polling, clock, NullLogger<ReviewPoller>.Instance, policy: snapshot,
            refreshes: refreshes);
        var dispatcher = new ReviewTriggerDispatcher(new ReviewTriggerActions(poller, snapshot, services.GetRequiredService<IOptions<ReviewCodeHostSettings>>()),
            services.GetRequiredService<ReviewTriggerHealth>(), NullLogger<ReviewTriggerDispatcher>.Instance);
        var ids = new List<string>();
        try
        {
            factory.Host.RequiredChecks = ["build"];
            factory.Host.Checks[HeadSha] = [new CodeHostCheck("build", CodeHostCheckState.Pending, "https://ci.example/build/3", "in_progress")];
            ids.Add(await StartAsync(first));
            ids.Add(await StartAsync(second));
            foreach (var id in ids)
                await WaitForAsync(client, id, "AwaitingChecks", iterations: 1);
            firstPr.Read(p => p.Approvals.Count).ShouldBe(0);

            factory.Host.Checks[HeadSha] = [new CodeHostCheck("build", CodeHostCheckState.Passed, "https://ci.example/build/3", "success")];
            snapshot.TrackingChanged();
            var evt = new ReviewWebhookEvent("status", null, JsonSerializer.SerializeToElement(new
            {
                repository = new { id = DefaultIdentity.Id, full_name = Repo }, id = 32, sha = HeadSha, context = "build", state = "success",
            }), $"c322-{Guid.NewGuid():N}", false);
            var receipt = new ReviewTriggerReceipt();
            using (receipt.Enter())
                (await dispatcher.HandleAsync(ReviewWebhookEvents.Map(evt, "/antiphon"), default, evt)).ShouldBeTrue();

            await receipt.Completion.WaitAsync(TimeSpan.FromSeconds(60));
            var status = refreshes.ToDto();
            (status.Done, status.Failed, status.Waiting, status.Running).ShouldBe((2L, 0L, 0, 0), "one worker item per run at the commit");
            foreach (var id in ids)
                await WaitForAsync(client, id, "AtGate", iterations: 1);
            firstPr.Read(p => p.Approvals.Contains(HeadSha)).ShouldBeTrue();
            secondPr.Read(p => p.Approvals.Contains(HeadSha)).ShouldBeTrue();
        }
        finally
        {
            factory.Host.RequiredChecks = null;
            factory.Host.Checks.Clear();
            factory.Host.ContainsPullRequest = null;
            foreach (var id in ids)
                (await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" })).EnsureSuccessStatusCode();
        }

        async Task<string> StartAsync(int number)
        {
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = Repo, prNumber = number });
            created.StatusCode.ShouldBe(System.Net.HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            return (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        }
    }
}
