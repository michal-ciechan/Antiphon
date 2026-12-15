using System.Net;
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
    /// GitHub #282 through the API and the webhook receiver: a clean round on a PR whose required build is still running parks at
    /// await-checks (AwaitingChecks, no approval) and a <c>check_run</c> completed event approves it, with no poll. A failed required check
    /// (here required by policy, for a repo without branch protection) keeps the run parked on the author with a PR comment naming the
    /// check and its link; Antiphon's own required status is never awaited and its webhooks are ignored; a <c>status</c> event (no PR
    /// number: the head finds the run) after the re-run passed approves it.
    /// </summary>
    [Test]
    public async Task C282_bot_approval_waits_for_required_checks_a_failed_one_blocks_and_a_check_event_moves_the_run_on()
    {
        const int first = 2821, second = 2822;
        factory.Host.ContainsPullRequest = (target, candidate) => target.Repo == Repo && candidate is first or second;
        var firstPr = factory.Host.Open(first, "Tidy the lease names", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        factory.Decisions.Yes("applies_seed_0001", 0.9).Yes("applies_seed_0002", 0.1).Yes("applies_seed_0003", 0.05)
            .Yes("applies_seed_0004", 0.1).Yes("applies_seed_0005", 0.1).Yes("applies_seed_0006", 0.2).Yes("applies_seed_0007", 0.1);
        using var client = factory.CreateClient();
        var services = factory.Services;
        var policy = services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var polling = services.GetRequiredService<IOptions<ReviewPollingSettings>>();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var snapshot = new ReviewTriggerSnapshot(scopes, polling, Options.Create(new ReviewTriggerRuleSettings()), clock,
            NullLogger<ReviewTriggerSnapshot>.Instance);
        using var poller = new ReviewPoller(scopes, new ReviewPollingState(), polling, clock, NullLogger<ReviewPoller>.Instance, policy: snapshot);
        var dispatcher = new ReviewTriggerDispatcher(new ReviewTriggerActions(poller, snapshot, services.GetRequiredService<IOptions<ReviewCodeHostSettings>>()),
            services.GetRequiredService<ReviewTriggerHealth>(), NullLogger<ReviewTriggerDispatcher>.Instance);
        string? firstId = null, secondId = null;
        try
        {
            factory.Host.RequiredChecks = ["build", "antiphon/review"];
            factory.Host.Checks[HeadSha] = [new CodeHostCheck("build", CodeHostCheckState.Pending, "https://ci.example/build/1", "in_progress")];
            firstId = await StartAsync(first);

            var run = await WaitForAsync(client, firstId, "AwaitingChecks", iterations: 1);
            run.GetProperty("waitingOn").GetString().ShouldBe("Bot");
            // GitHub #283: the list carries the checks as read on the head, and filters by them.
            var listed = (await ListedAsync("checks:pending")).ShouldHaveSingleItem();
            listed.GetProperty("id").GetString().ShouldBe(firstId);
            (listed.GetProperty("checks").GetProperty("passed").GetInt32(), listed.GetProperty("checks").GetProperty("total").GetInt32()).ShouldBe((0, 1));
            listed.GetProperty("clean").GetBoolean().ShouldBeFalse();
            Node(run, 1, "await-checks").GetProperty("summary").GetString().ShouldBe("Waiting on CI: build",
                "Antiphon's own antiphon/review is required by the branch but never awaited");
            firstPr.Read(p => p.Approvals.Count).ShouldBe(0, "no approval while the required build runs");

            factory.Host.Checks[HeadSha] = [new CodeHostCheck("build", CodeHostCheckState.Passed, "https://ci.example/build/1", "success")];
            var reads = factory.Host.ChecksReads;
            await SendAsync("check_run", "completed", new
            {
                action = "completed",
                repository = new { id = DefaultIdentity.Id, full_name = Repo },
                check_run = new { id = 91, name = "build", head_sha = HeadSha, conclusion = "success", pull_requests = new[] { new { number = first } } },
            }, expected: true);
            factory.Host.ChecksReads.ShouldBeGreaterThan(reads, "the event read the checks again");
            run = await WaitUntilAsync(firstId, r => firstPr.Read(p => p.Approvals.Contains(HeadSha)));
            Node(run, 1, "await-checks").GetProperty("outcome").GetString().ShouldBe("checks-passed");
            var approval = Node(run, 1, "bot-approve").GetProperty("summary").GetString()!;
            approval.ShouldContain("not checked: no-open-human-threads;", Case.Sensitive, "CI is checked now");
            approval.ShouldContain("CI: 1/1 passed");

            // A failed required check, required by policy for a repo without branch protection: no approval, the check named with its link.
            factory.Host.RequiredChecks = null;
            policy.RequiredChecks = ["lint"];
            factory.Host.Checks[HeadSha] =
            [
                new CodeHostCheck("build", CodeHostCheckState.Passed, "https://ci.example/build/2", "success"),
                new CodeHostCheck("lint", CodeHostCheckState.Failed, "https://ci.example/lint/7", "failure"),
            ];
            var secondPr = factory.Host.Open(second, "Rename the lease fields", "dana", BaseSha, HeadSha, Files, Diff);
            secondId = await StartAsync(second);
            run = await WaitForAsync(client, secondId, "AwaitingChecks", iterations: 1);
            run.GetProperty("waitingOn").GetString().ShouldBe("Author");
            Node(run, 1, "await-checks").GetProperty("summary").GetString().ShouldBe("CI: 0/1 passed, lint failed");
            var comment = secondPr.Read(p => p.ConversationReplies.Where(c => c.Contains("a required check failed")).ToList()).ShouldHaveSingleItem();
            comment.ShouldContain("- required check failed: [lint](https://ci.example/lint/7)");
            secondPr.Read(p => p.Approvals.Count).ShouldBe(0);
            var red = (await ListedAsync("checks:failed")).ShouldHaveSingleItem();
            red.GetProperty("id").GetString().ShouldBe(secondId);
            var failedCheck = red.GetProperty("checks").GetProperty("checks").EnumerateArray().Single(c => c.GetProperty("state").GetString() == "failed");
            (failedCheck.GetProperty("name").GetString(), failedCheck.GetProperty("url").GetString()).ShouldBe(("lint", "https://ci.example/lint/7"));

            // Antiphon's own statuses wake nothing.
            await SendAsync("status", null, new
            {
                repository = new { id = DefaultIdentity.Id, full_name = Repo }, id = 5, sha = HeadSha, context = "antiphon/approval", state = "success",
            }, expected: false);

            factory.Host.Checks[HeadSha] =
            [
                new CodeHostCheck("build", CodeHostCheckState.Passed, "https://ci.example/build/2", "success"),
                new CodeHostCheck("lint", CodeHostCheckState.Passed, "https://ci.example/lint/8", "success"),
            ];
            await SendAsync("status", null, new
            {
                repository = new { id = DefaultIdentity.Id, full_name = Repo }, id = 6, sha = HeadSha, context = "lint", state = "success",
            }, expected: true);
            run = await WaitUntilAsync(secondId, r => secondPr.Read(p => p.Approvals.Contains(HeadSha)));
            Node(run, 1, "await-checks").GetProperty("outcome").GetString().ShouldBe("checks-passed");
            secondPr.Read(p => p.ConversationReplies.Count(c => c.Contains("a required check failed"))).ShouldBe(1, "the failure was announced once");
            (await ListedAsync("clean:true")).Select(r => r.GetProperty("id").GetString()).ShouldBe([firstId, secondId], ignoreOrder: true,
                "both approved with no open finding and every required check passed");
        }
        finally
        {
            policy.RequiredChecks = null;
            factory.Host.RequiredChecks = null;
            factory.Host.Checks.Clear();
            factory.Host.ContainsPullRequest = null;
            foreach (var id in new[] { firstId, secondId }.OfType<string>())
                (await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" })).EnsureSuccessStatusCode();
        }

        async Task<string> StartAsync(int number)
        {
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = Repo, prNumber = number });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            return (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        }

        async Task SendAsync(string type, string? action, object payload, bool expected)
        {
            snapshot.TrackingChanged();
            var evt = new ReviewWebhookEvent(type, action, JsonSerializer.SerializeToElement(payload), $"c282-{Guid.NewGuid():N}", false);
            (await dispatcher.HandleAsync(ReviewWebhookEvents.Map(evt, "/antiphon"), default, evt)).ShouldBe(expected);
        }

        // GitHub #283: this test's runs in the runs list matching a query (the factory may hold other tests' runs).
        async Task<List<JsonElement>> ListedAsync(string query)
        {
            var list = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs?q={Uri.EscapeDataString(query)}");
            return [.. list.GetProperty("items").EnumerateArray().Where(r => r.GetProperty("id").GetString() is { } id && (id == firstId || id == secondId))];
        }

        async Task<JsonElement> WaitUntilAsync(string id, Func<JsonElement, bool> done)
        {
            var deadline = DateTime.UtcNow + StepTimeout;
            while (true)
            {
                var current = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
                if (done(current))
                    return current;
                if (DateTime.UtcNow > deadline)
                    throw new TimeoutException($"Run {id} did not get there within {StepTimeout}: {current}");
                await Task.Delay(100);
            }
        }
    }

    /// <summary>
    /// CARD-2534 through the API: the branch protection cannot be read (the required list is unknown), RequiredChecks is unset and the
    /// build failed: the run parks at await-checks (AwaitingChecks, on the bot, "CI unknown") and the bot does not approve.
    /// </summary>
    [Test]
    public async Task C2534_a_failed_build_with_an_unknown_required_list_awaits_checks_with_no_approval()
    {
        const int number = 2534;
        factory.Host.ContainsPullRequest = (target, candidate) => target.Repo == Repo && candidate == number;
        var pr = factory.Host.Open(number, "Tidy the lease names", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        factory.Decisions.Yes("applies_seed_0001", 0.9).Yes("applies_seed_0002", 0.1).Yes("applies_seed_0003", 0.05)
            .Yes("applies_seed_0004", 0.1).Yes("applies_seed_0005", 0.1).Yes("applies_seed_0006", 0.2).Yes("applies_seed_0007", 0.1);
        using var client = factory.CreateClient();
        string? id = null;
        try
        {
            factory.Host.RequiredChecks = null;
            factory.Host.Checks[HeadSha] = [new CodeHostCheck("build", CodeHostCheckState.Failed, "https://ci.example/build/9", "failure")];
            using (var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = Repo, prNumber = number }))
            {
                created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
                id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            }

            var run = await WaitForAsync(client, id, "AwaitingChecks", iterations: 1);
            run.GetProperty("waitingOn").GetString().ShouldBe("Bot");
            Node(run, 1, "await-checks").GetProperty("summary").GetString()!.ShouldStartWith("CI unknown: cannot read the required checks");
            pr.Read(p => p.Approvals.Count).ShouldBe(0, "an unknown required list never approves");
        }
        finally
        {
            factory.Host.Checks.Clear();
            factory.Host.ContainsPullRequest = null;
            if (id is not null)
                (await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" })).EnsureSuccessStatusCode();
        }
    }
}
