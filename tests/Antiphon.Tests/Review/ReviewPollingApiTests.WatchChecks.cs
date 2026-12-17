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
    private const string ApprovalBotCheck = "approval-bot/bot-review";
    private const string TwoApprovalsDescription = "Bot PR by renovate requires 2 approvals (1 so far)";

    /// <summary>
    /// GitHub #337 through the API and the webhook receiver: under <c>WaitForChecks: watch</c> a clean PR whose required build and approval
    /// bot status still run is approved in the same walk (no AwaitingChecks), and the run keeps reading the checks: the approval bot's
    /// description is kept, a build that then fails is announced once with <c>antiphon/approval</c> set to failure
    /// (<c>WatchOnFailure: status</c>), and once every check passed the status is success again and the approval's summary says so.
    /// </summary>
    [Test]
    public async Task GH337_watch_approves_while_checks_run_and_a_later_failure_is_announced_once_with_the_approval_status_failed()
    {
        const int number = 3371;
        var (pr, client, policy, send, owned) = WatchSetup(number);
        string? id = null;
        try
        {
            policy.WaitForChecks = "watch";
            policy.WatchOnFailure = "status";
            factory.Host.RequiredChecks = ["build", ApprovalBotCheck];
            factory.Host.Checks[HeadSha] =
            [
                new CodeHostCheck("build", CodeHostCheckState.Pending, "https://ci.example/build/1", "in_progress"),
                new CodeHostCheck(ApprovalBotCheck, CodeHostCheckState.Pending, "https://bot.example/pr/3371", "pending", TwoApprovalsDescription),
            ];
            id = await StartRunAsync(client, number);

            var run = await WaitForAsync(client, id, "AtGate", iterations: 1);
            pr.Read(p => p.Approvals.Contains(HeadSha)).ShouldBeTrue("approved while the checks still run");
            var wait = Node(run, 1, "await-checks");
            wait.GetProperty("outcome").GetString().ShouldBe("checks-passed");
            wait.GetProperty("summary").GetString()!.ShouldContain($"CI watched after approval: Waiting on CI: build, {ApprovalBotCheck}");
            Node(run, 1, "bot-approve").GetProperty("summary").GetString()!
                .ShouldEndWith($"\nCI watched after approval: Waiting on CI: build, {ApprovalBotCheck}");
            var checks = run.GetProperty("checks");
            checks.GetProperty("watching").GetBoolean().ShouldBeTrue();
            var bot = checks.GetProperty("checks").EnumerateArray().Single(c => c.GetProperty("name").GetString() == ApprovalBotCheck);
            (bot.GetProperty("description").GetString(), bot.GetProperty("waitsForApprovals").GetBoolean()).ShouldBe((TwoApprovalsDescription, true));

            factory.Host.Checks[HeadSha] =
            [
                new CodeHostCheck("build", CodeHostCheckState.Failed, "https://ci.example/build/1", "failure"),
                new CodeHostCheck(ApprovalBotCheck, CodeHostCheckState.Pending, "https://bot.example/pr/3371", "pending", TwoApprovalsDescription),
            ];
            await send("check_run", "completed", CheckRun(number, "build", "failure"));
            var comment = pr.Read(p => p.ConversationReplies.Where(c => c.Contains("after Antiphon approved it")).ToList()).ShouldHaveSingleItem();
            comment.ShouldContain("- required check failed: [build](https://ci.example/build/1)");
            comment.ShouldContain("set `antiphon/approval` to failure");
            pr.Status("antiphon/approval", HeadSha)!.State.ShouldBe(CodeHostStatusState.Failure);
            await send("check_run", "completed", CheckRun(number, "build", "failure"));
            pr.Read(p => p.ConversationReplies.Count(c => c.Contains("after Antiphon approved it"))).ShouldBe(1, "one failure is announced once");
            run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
            run.GetProperty("checks").GetProperty("state").GetString().ShouldBe("failed");

            factory.Host.Checks[HeadSha] =
            [
                new CodeHostCheck("build", CodeHostCheckState.Passed, "https://ci.example/build/2", "success"),
                new CodeHostCheck(ApprovalBotCheck, CodeHostCheckState.Passed, "https://bot.example/pr/3371", "success", "2 approvals"),
            ];
            await send("check_run", "completed", CheckRun(number, "build", "success"));
            var status = pr.Status("antiphon/approval", HeadSha)!;
            (status.State, status.Description).ShouldBe((CodeHostStatusState.Success, "Approved by Antiphon; the required checks passed"));
            run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
            Node(run, 1, "bot-approve").GetProperty("summary").GetString()!.ShouldEndWith("\nCI watched after approval: CI: 2/2 passed");
            run.GetProperty("checks").GetProperty("state").GetString().ShouldBe("passed");
            pr.Read(p => p.Approvals.Contains(HeadSha)).ShouldBeTrue("the approval stood throughout");
        }
        finally
        {
            await WatchCleanupAsync(client, id, owned);
        }
    }

    /// <summary>
    /// GitHub #337: <c>WatchOnFailure: dismiss</c> dismisses the bot's approval when a check fails after it, and with the merge gate off the
    /// merge step does not merge while the awaited checks have not passed (the PR is left to merge once they pass).
    /// </summary>
    [Test]
    public async Task GH337_watch_dismisses_the_approval_on_a_later_failure_and_the_merge_waits_for_green_checks()
    {
        const int number = 3372;
        var (pr, client, policy, send, owned) = WatchSetup(number);
        string? id = null;
        try
        {
            policy.WaitForChecks = "watch";
            policy.WatchOnFailure = "dismiss";
            policy.GatesOff["merge-gate"] = [Repo];
            factory.Host.RequiredChecks = ["build"];
            factory.Host.Checks[HeadSha] = [new CodeHostCheck("build", CodeHostCheckState.Pending, "https://ci.example/build/5", "in_progress")];
            id = await StartRunAsync(client, number);

            var run = await WaitForAsync(client, id, "AwaitingMerge", iterations: 1);
            pr.Read(p => p.Approvals.Contains(HeadSha)).ShouldBeTrue();
            var merge = Node(run, 1, "merge");
            merge.GetProperty("summary").GetString()!.ShouldContain("the awaited checks have not all passed (Waiting on CI: build)");
            pr.Read(p => p.Merges.Count).ShouldBe(0, "no merge before the checks pass");

            factory.Host.Checks[HeadSha] = [new CodeHostCheck("build", CodeHostCheckState.Failed, "https://ci.example/build/5", "failure")];
            await send("check_run", "completed", CheckRun(number, "build", "failure"));
            pr.Read(p => p.Dismissals.Select(d => d.Sha).ToList()).ShouldBe([HeadSha]);
            pr.Read(p => p.Approvals.Contains(HeadSha)).ShouldBeFalse();
            pr.Read(p => p.ConversationReplies.Single(c => c.Contains("after Antiphon approved it"))).ShouldContain("dismissed its approval");
        }
        finally
        {
            policy.GatesOff.Remove("merge-gate");
            await WatchCleanupAsync(client, id, owned);
        }
    }

    private static object CheckRun(int number, string name, string conclusion) => new
    {
        action = "completed",
        repository = new { id = DefaultIdentity.Id, full_name = Repo },
        check_run = new { id = 337, name, head_sha = HeadSha, conclusion, pull_requests = new[] { new { number } } },
    };

    private (ScriptedPr Pr, HttpClient Client, ReviewPolicySettings Policy, Func<string, string?, object, Task> Send, IDisposable[] Owned) WatchSetup(
        int number)
    {
        factory.Host.ContainsPullRequest = (target, candidate) => target.Repo == Repo && candidate == number;
        var pr = factory.Host.Open(number, "Bump the lease config", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        factory.Decisions.Yes("applies_seed_0001", 0.9).Yes("applies_seed_0002", 0.1).Yes("applies_seed_0003", 0.05)
            .Yes("applies_seed_0004", 0.1).Yes("applies_seed_0005", 0.1).Yes("applies_seed_0006", 0.2).Yes("applies_seed_0007", 0.1);
        var client = factory.CreateClient();
        var services = factory.Services;
        var policy = services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var polling = services.GetRequiredService<IOptions<ReviewPollingSettings>>();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var snapshot = new ReviewTriggerSnapshot(scopes, polling, Options.Create(new ReviewTriggerRuleSettings()), clock,
            NullLogger<ReviewTriggerSnapshot>.Instance);
        var poller = new ReviewPoller(scopes, new ReviewPollingState(), polling, clock, NullLogger<ReviewPoller>.Instance, policy: snapshot);
        var dispatcher = new ReviewTriggerDispatcher(new ReviewTriggerActions(poller, snapshot, services.GetRequiredService<IOptions<ReviewCodeHostSettings>>()),
            services.GetRequiredService<ReviewTriggerHealth>(), NullLogger<ReviewTriggerDispatcher>.Instance);
        return (pr, client, policy, async (type, action, payload) =>
        {
            snapshot.TrackingChanged();
            var evt = new ReviewWebhookEvent(type, action, JsonSerializer.SerializeToElement(payload), $"gh337-{Guid.NewGuid():N}", false);
            (await dispatcher.HandleAsync(ReviewWebhookEvents.Map(evt, "/antiphon"), default, evt)).ShouldBeTrue();
        }, [poller, snapshot, client]);
    }

    private static async Task<string> StartRunAsync(HttpClient client, int number)
    {
        using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = Repo, prNumber = number });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        return (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
    }

    private async Task WatchCleanupAsync(HttpClient client, string? id, IDisposable[] owned)
    {
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        policy.WaitForChecks = null;
        policy.WatchOnFailure = null;
        factory.Host.RequiredChecks = null;
        factory.Host.Checks.Clear();
        factory.Host.ContainsPullRequest = null;
        if (id is not null)
            (await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" })).EnsureSuccessStatusCode();
        foreach (var item in owned)
            item.Dispose();
    }
}
