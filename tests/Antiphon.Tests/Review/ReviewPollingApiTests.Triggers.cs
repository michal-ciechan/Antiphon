using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Review;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewPollingApiTests
{
    /// <summary>
    /// GitHub #100 (CARD-2213): webhook events run through the production trigger actions to a real run. A synchronize for a PR
    /// with no run falls back to a poll pass that starts the run; after a push, a synchronize under a renamed repository is
    /// matched to the allowlist by repository id and refreshes the run into round 2; an event for an unknown repository is
    /// dropped before any code host call.
    /// </summary>
    [Test]
    public async Task Trigger_events_start_a_run_through_the_poll_fallback_and_refresh_it_by_repository_id_after_a_rename()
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
        var dispatcher = factory.Services.GetRequiredService<ReviewTriggerDispatcher>();
        var health = factory.Services.GetRequiredService<ReviewTriggerHealth>();
        string? id = null;
        try
        {
            // 1. No run yet: the refresh finds none and the poll pass for the repository starts one.
            (await dispatcher.HandleAsync(Synchronize(Repo, DefaultIdentity.Id, number, HeadSha, "card-2213-sync-1"), CancellationToken.None))
                .ShouldBeTrue();
            id = (await RunsByPrAsync(client, number))[number];
            var run = await WaitForAsync(client, id, "AwaitingFixes", iterations: 1);
            Iteration(run, 1).GetProperty("trigger").GetString().ShouldBe("opened");
            factory.Services.GetRequiredService<ReviewPoller>()
                .KnownRepositoryId(new Antiphon.Server.Application.Settings.ReviewPollingRepo { Repo = Repo })
                .ShouldBe(DefaultIdentity.Id, "the fallback pass verified the repository id");

            // 2. The author pushes; the event names the repository by a new full name but the same id.
            factory.Decisions.Yes("still_present_f1", 0.9);
            pr.Push(FixedHeadSha, FixFiles, FixDiff);
            (await dispatcher.HandleAsync(Synchronize("acme/widgets-renamed", DefaultIdentity.Id, number, FixedHeadSha, "card-2213-sync-2"),
                CancellationToken.None)).ShouldBeTrue("allowlisted by repository id");
            run = await WaitForAsync(client, id, "AwaitingFixes", iterations: 2);
            var second = Iteration(run, 2);
            (second.GetProperty("trigger").GetString(), second.GetProperty("round").GetInt32(), second.GetProperty("headSha").GetString())
                .ShouldBe(("push", 2, FixedHeadSha));

            // 3. Neither the name nor the id is configured: dropped.
            (await dispatcher.HandleAsync(Synchronize("acme/elsewhere", 99_999, number, FixedHeadSha, "card-2213-sync-3"), CancellationToken.None))
                .ShouldBeFalse();
            (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}")).GetProperty("iterations").GetArrayLength().ShouldBe(2);
            health.ToDto().Handled["pull_request"].ShouldBeGreaterThanOrEqualTo(2);
        }
        finally
        {
            factory.Host.ContainsPullRequest = null;
            // The class shares one database: close the run so later passes in other tests do not refresh it.
            if (id is not null)
            {
                using var closed = await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" });
                closed.EnsureSuccessStatusCode();
            }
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
