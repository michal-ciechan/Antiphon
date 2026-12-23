using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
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
    /// <summary>
    /// CARD-2535 V-1: with polling off and no check event, the checks refresher (its own fake clock) reads a run waiting on checks again
    /// on its own cadence. At 0 it makes no pass; at 120 s a pass reads the Pending checks and keeps the run parked; once the build
    /// passed, the next cadence's pass completes the wait (<c>checks-passed</c>) and the bot approves.
    /// </summary>
    [Test]
    public async Task C2535_checks_turning_green_with_no_event_approve_within_one_refresh_cadence_with_polling_off()
    {
        const int number = 25351;
        factory.Host.ContainsPullRequest = (target, candidate) => target.Repo == Repo && candidate == number;
        var pr = factory.Host.Open(number, "Tidy the lease names", "dana", BaseSha, HeadSha, Files, Diff);
        ScriptCleanRound();
        using var client = factory.CreateClient();
        var harness = Harness();
        using var snapshot = harness.Snapshot;
        using var poller = harness.Poller;
        var settings = new ReviewPollingSettings { ChecksRefreshSeconds = 0 };
        using var refresher = new ReviewChecksRefresher(poller, Options.Create(settings), harness.Clock, NullLogger<ReviewChecksRefresher>.Instance);
        string? id = null;
        try
        {
            factory.Host.RequiredChecks = ["build"];
            factory.Host.Checks[HeadSha] = [new CodeHostCheck("build", CodeHostCheckState.Pending, "https://ci.example/build/1", "in_progress")];
            id = await StartRunAsync(client, number);
            await WaitForAsync(client, id, "AwaitingChecks", iterations: 1);
            pr.Read(p => p.Approvals.Count).ShouldBe(0);
            snapshot.TrackingChanged();

            // Off: 0 is the kill switch.
            var reads = factory.Host.ChecksReads;
            await refresher.StartAsync(CancellationToken.None);
            await ReviewChecksRefresherTests.WaitUntilAsync(() => refresher.Ticks >= 1, "the first tick");
            refresher.Passes.ShouldBe(0, "no pass while ChecksRefreshSeconds is 0");
            factory.Host.ChecksReads.ShouldBe(reads);
            (await StatusAsync(client, id)).ShouldBe("AwaitingChecks");

            // On, with no restart: a pass reads the Pending checks and keeps the run parked.
            settings.ChecksRefreshSeconds = 120;
            harness.Clock.Advance(ReviewChecksRefresher.IdleTick);
            await ReviewChecksRefresherTests.WaitUntilAsync(() => refresher.Passes >= 1, "the first pass once the refresh is on");
            factory.Host.ChecksReads.ShouldBeGreaterThan(reads, "the pass read this run's checks");
            (await StatusAsync(client, id)).ShouldBe("AwaitingChecks");
            pr.Read(p => p.Approvals.Count).ShouldBe(0, "Pending checks never approve");

            // The build passes with no webhook: the next cadence's pass completes the wait.
            factory.Host.Checks[HeadSha] = [new CodeHostCheck("build", CodeHostCheckState.Passed, "https://ci.example/build/1", "success")];
            harness.Clock.Advance(TimeSpan.FromSeconds(120));
            await ReviewChecksRefresherTests.WaitUntilAsync(() => refresher.Passes >= 2, "the pass one cadence later");
            var run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
            Node(run, 1, "await-checks").GetProperty("outcome").GetString().ShouldBe("checks-passed", "the refresh completed the wait");

            await WaitForAsync(client, id, "AtGate", iterations: 1);
            pr.Read(p => p.Approvals.Contains(HeadSha)).ShouldBeTrue();
            refresher.Passes.ShouldBe(2, "exactly one pass per advanced cadence");
        }
        finally
        {
            await refresher.StopAsync(CancellationToken.None);
            factory.Host.RequiredChecks = null;
            factory.Host.Checks.Clear();
            factory.Host.ContainsPullRequest = null;
            if (id is not null)
                (await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" })).EnsureSuccessStatusCode();
        }
    }

    /// <summary>
    /// CARD-2535 V-2: a run whose checks deadline has passed times out through the checks refresher within one cadence and opens the
    /// human-approve gate with no approval, while a live deadline does not time out. The run listed first fails its PR read on every
    /// pass; its failure is contained and the other run is still refreshed.
    /// </summary>
    [Test]
    public async Task C2535_a_run_past_its_checks_deadline_times_out_to_the_human_approve_gate_within_one_cadence()
    {
        const int first = 25352, second = 25353;
        factory.Host.ContainsPullRequest = (target, candidate) => target.Repo == Repo && candidate is first or second;
        var prs = new Dictionary<int, ScriptedPr>
        {
            [first] = factory.Host.Open(first, "Tidy the lease names", "dana", BaseSha, FixedHeadSha, Files, Diff),
            [second] = factory.Host.Open(second, "Rename the lease fields", "dana", BaseSha, FixedHeadSha, Files, Diff),
        };
        ScriptCleanRound();
        using var client = factory.CreateClient();
        var harness = Harness();
        using var snapshot = harness.Snapshot;
        using var poller = harness.Poller;
        var settings = new ReviewPollingSettings { ChecksRefreshSeconds = 0 };
        using var refresher = new ReviewChecksRefresher(poller, Options.Create(settings), harness.Clock, NullLogger<ReviewChecksRefresher>.Instance);
        var ids = new Dictionary<int, string>();
        try
        {
            factory.Host.RequiredChecks = ["build"];
            factory.Host.Checks[FixedHeadSha] = [new CodeHostCheck("build", CodeHostCheckState.Pending, "https://ci.example/build/2", "in_progress")];
            ids[first] = await StartRunAsync(client, first);
            ids[second] = await StartRunAsync(client, second);
            foreach (var id in ids.Values)
                await WaitForAsync(client, id, "AwaitingChecks", iterations: 1);
            snapshot.TrackingChanged();

            // The poison: the run the store lists first fails its PR read, so it would starve the other if its failure escaped.
            IReadOnlyList<Guid> listed;
            await using (var scope = factory.Services.CreateAsyncScope())
                listed = await scope.ServiceProvider.GetRequiredService<IReviewStore>().AwaitingChecksRunIdsAsync(CancellationToken.None);
            var ours = listed.Where(r => ids.ContainsValue(r.ToString())).ToList();
            ours.Count.ShouldBe(2, "both runs are listed as waiting on checks");
            var poison = ids.Single(p => p.Value == ours[0].ToString()).Key;
            var healthy = ids.Single(p => p.Value == ours[1].ToString()).Key;
            factory.Host.BeforeGetPullRequest = (target, _) => target.PrNumber == poison
                ? Task.FromException(new InvalidOperationException($"CARD-2535 poison: PR {poison} cannot be read"))
                : Task.CompletedTask;

            settings.ChecksRefreshSeconds = 120;
            await refresher.StartAsync(CancellationToken.None);
            await ReviewChecksRefresherTests.WaitUntilAsync(() => refresher.Passes >= 1, "the first pass");
            var run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{ids[healthy]}");
            run.GetProperty("status").GetString().ShouldBe("AwaitingChecks", "a live deadline does not time out");
            Node(run, 1, "await-checks").GetProperty("status").GetString().ShouldBe("Waiting");

            await ExpireChecksDeadlineAsync(Guid.Parse(ids[healthy]));
            harness.Clock.Advance(TimeSpan.FromSeconds(120));
            await ReviewChecksRefresherTests.WaitUntilAsync(() => refresher.Passes >= 2, "the pass one cadence later");
            run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{ids[healthy]}");
            Node(run, 1, "await-checks").GetProperty("outcome").GetString().ShouldBe("checks-timeout", "the refresh applied the passed deadline");

            run = await WaitForAsync(client, ids[healthy], "AtGate", iterations: 1);
            run.GetProperty("gates").EnumerateArray()
                .Where(g => g.GetProperty("kind").GetString() == "ApprovalGate" && g.GetProperty("status").GetString() != "Done")
                .ShouldHaveSingleItem("the human-approve gate is open");
            prs[healthy].Read(p => p.Approvals.Count).ShouldBe(0, "a timed-out wait never approves");
            (await StatusAsync(client, ids[poison])).ShouldBe("AwaitingChecks", "the failing run stays parked");
        }
        finally
        {
            await refresher.StopAsync(CancellationToken.None);
            factory.Host.BeforeGetPullRequest = null;
            factory.Host.RequiredChecks = null;
            factory.Host.Checks.Clear();
            factory.Host.ContainsPullRequest = null;
            foreach (var id in ids.Values)
                (await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" })).EnsureSuccessStatusCode();
        }
    }

    private void ScriptCleanRound()
    {
        factory.Decisions.Categorise(externalContract: 0.1);
        factory.Decisions.Yes("applies_seed_0001", 0.9).Yes("applies_seed_0002", 0.1).Yes("applies_seed_0003", 0.05)
            .Yes("applies_seed_0004", 0.1).Yes("applies_seed_0005", 0.1).Yes("applies_seed_0006", 0.2).Yes("applies_seed_0007", 0.1);
    }

    /// <summary>A test poller and trigger snapshot on a fake clock, over the factory's services (as C282).</summary>
    private (FakeTimeProvider Clock, ReviewTriggerSnapshot Snapshot, ReviewPoller Poller) Harness()
    {
        var scopes = factory.Services.GetRequiredService<IServiceScopeFactory>();
        var polling = factory.Services.GetRequiredService<IOptions<ReviewPollingSettings>>();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var snapshot = new ReviewTriggerSnapshot(scopes, polling, Options.Create(new ReviewTriggerRuleSettings()), clock,
            NullLogger<ReviewTriggerSnapshot>.Instance);
        var poller = new ReviewPoller(scopes, new ReviewPollingState(), polling, clock, NullLogger<ReviewPoller>.Instance, policy: snapshot);
        return (clock, snapshot, poller);
    }

    private static async Task<string?> StatusAsync(HttpClient client, string id) =>
        (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}")).GetProperty("status").GetString();

    /// <summary>
    /// CARD-2535 D-5: moves the parked await-checks wait's deadline to a minute ago, as persisted data, instead of waiting out
    /// ChecksTimeoutMinutes. The stored deadline must have been in the future (the run had not timed out on its own).
    /// </summary>
    private async Task ExpireChecksDeadlineAsync(Guid runId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var node = await db.ReviewNodeExecutions.SingleAsync(n => n.RunId == runId && n.NodeId == "await-checks" && n.Iteration == 1
            && n.ItemKey == null && n.CompletedAt == null);
        var output = ReviewWalk.Output<ReviewChecksWait.Output>(node).ShouldNotBeNull();
        output.Deadline.ShouldBeGreaterThan(DateTime.UtcNow, "the deadline had not passed on its own");
        node.OutputJson = ReviewWalk.ToJson(output with { Deadline = DateTime.UtcNow.AddMinutes(-1) });
        await db.SaveChangesAsync();
    }
}
