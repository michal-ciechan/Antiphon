using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewPollingApiTests
{
    private const string CheckLink = "https://ci.example/lint/1";

    /// <summary>
    /// CARD-2512 acceptance 1, 3 and 4 through the real dispatcher, service and executor: a clean review whose required build is still
    /// running parks at <c>checks-wait</c> without approving (a failing required <c>antiphon/review</c> never counts), Antiphon's own
    /// status event is ignored, and a <c>check_run</c> completed event with no poll moves the run on to the bot approval.
    /// </summary>
    [Test]
    public async Task C2512_a_clean_review_waits_on_the_running_required_build_and_a_check_run_event_approves_it()
    {
        const int number = 2512;
        var pr = OpenCleanPr(number);
        pr.Checks = new(["build", "antiphon/review"], [
            new CodeHostCheck("build", CodeHostCheckState.Pending, null),
            new CodeHostCheck("antiphon/review", CodeHostCheckState.Failure, null),
        ]);
        using var client = factory.CreateClient();
        var dispatcher = factory.Services.GetRequiredService<ReviewTriggerDispatcher>();
        string? id = null;
        try
        {
            id = await StartRunAsync(client, number);
            var run = await WaitForAsync(client, id, "AwaitingFixes", iterations: 1);
            Node(run, 1, "route").GetProperty("outcome").GetString().ShouldBe("clean");
            var checks = Node(run, 1, "await-checks");
            checks.GetProperty("outcome").GetString().ShouldBe("pending");
            checks.GetProperty("summary").GetString().ShouldBe("CI: 0/1 passed; waiting on CI: build");
            Node(run, 1, "checks-wait").GetProperty("status").GetString().ShouldBe("Waiting");
            pr.Read(p => p.Approvals.Count).ShouldBe(0, "no bot approval while the required build runs");
            var waiting = pr.Status("antiphon/approval", HeadSha).ShouldNotBeNull();
            (waiting.State, waiting.Description).ShouldBe((CodeHostStatusState.Pending, "Waiting on CI: build"));

            // Antiphon's own status event is dropped before it reaches the run.
            (await SendCheckEventAsync(dispatcher, "status", null, number, new { sha = HeadSha, context = "antiphon/approval", state = "pending" }))
                .ShouldBeFalse();

            // The build passes: its check_run completed event (no poll) wakes the wait, and the bot approves.
            factory.Host.BeforeListOpen = (_, _) => throw new InvalidOperationException("A check event must not list PRs.");
            lock (pr)
                pr.Checks = pr.Checks with { Checks = [new CodeHostCheck("build", CodeHostCheckState.Success, null), pr.Checks.Checks[1]] };
            (await SendCheckEventAsync(dispatcher, "check_run", "completed", number, new
            {
                check_run = new
                {
                    id = 77, name = "build", head_sha = HeadSha, status = "completed", conclusion = "success",
                    pull_requests = new[] { new { number } },
                },
            })).ShouldBeTrue();

            run = await WaitForAsync(client, id, "AtGate", iterations: 1);
            Node(run, 1, "checks-wait").GetProperty("outcome").GetString().ShouldBe("checks");
            Node(run, 1, "await-checks").GetProperty("outcome").GetString().ShouldBe("green");
            Node(run, 1, "bot-approve").GetProperty("summary").GetString()!.ShouldContain("not checked: no-open-human-threads");
            pr.Read(p => p.Approvals.ToList()).ShouldBe([HeadSha]);
            pr.Status("antiphon/approval", HeadSha)!.State.ShouldBe(CodeHostStatusState.Success);
        }
        finally
        {
            factory.Host.BeforeListOpen = null;
            if (id is not null)
                (await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" })).EnsureSuccessStatusCode();
        }
    }

    /// <summary>
    /// CARD-2512 acceptance 2 and 5: on a repo without branch protection the policy lists the required checks; a failed one holds the
    /// bot approval, the run page and the approval status name it (with its link), and a later passing <c>status</c> event (no PR number,
    /// found by the head) lets the bot approve.
    /// </summary>
    [Test]
    public async Task C2512_a_failed_policy_required_check_holds_approval_names_the_check_and_a_status_event_releases_it()
    {
        const int number = 2513;
        var pr = OpenCleanPr(number);
        pr.Checks = new(null, [
            new CodeHostCheck("lint", CodeHostCheckState.Failure, CheckLink),
            new CodeHostCheck("build", CodeHostCheckState.Success, null),
        ]);
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        using var client = factory.CreateClient();
        var dispatcher = factory.Services.GetRequiredService<ReviewTriggerDispatcher>();
        string? id = null;
        try
        {
            policy.RequiredChecks = ["build", "lint"];
            id = await StartRunAsync(client, number);
            var run = await WaitForAsync(client, id, "AwaitingFixes", iterations: 1);
            var checks = Node(run, 1, "await-checks");
            checks.GetProperty("outcome").GetString().ShouldBe("failed");
            checks.GetProperty("summary").GetString().ShouldBe($"CI: 1/2 passed, lint failed; required check failed: lint ({CheckLink})");
            pr.Read(p => p.Approvals.Count).ShouldBe(0);
            var failed = pr.Status("antiphon/approval", HeadSha).ShouldNotBeNull();
            (failed.State, failed.Description).ShouldBe((CodeHostStatusState.Failure, "Required check failed: lint"));

            lock (pr)
                pr.Checks = pr.Checks with { Checks = [new CodeHostCheck("lint", CodeHostCheckState.Success, CheckLink), pr.Checks.Checks[1]] };
            (await SendCheckEventAsync(dispatcher, "status", null, number,
                new { sha = HeadSha, context = "lint", state = "success", updated_at = "2026-12-15T10:00:00Z" })).ShouldBeTrue();

            run = await WaitForAsync(client, id, "AtGate", iterations: 1);
            Node(run, 1, "await-checks").GetProperty("outcome").GetString().ShouldBe("green");
            pr.Read(p => p.Approvals.ToList()).ShouldBe([HeadSha]);
        }
        finally
        {
            policy.RequiredChecks = null;
            if (id is not null)
                (await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" })).EnsureSuccessStatusCode();
        }
    }

    private ScriptedPr OpenCleanPr(int number)
    {
        var pr = factory.Host.Open(number, "Tidy the lease names", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        factory.Decisions.Yes("applies_seed_0001", 0.9).Yes("applies_seed_0002", 0.1).Yes("applies_seed_0003", 0.05)
            .Yes("applies_seed_0004", 0.1).Yes("applies_seed_0005", 0.1).Yes("applies_seed_0006", 0.2).Yes("applies_seed_0007", 0.1);
        return pr;
    }

    private static async Task<string> StartRunAsync(HttpClient client, int number)
    {
        using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = Repo, prNumber = number });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        return (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
    }

    private static async Task<bool> SendCheckEventAsync(ReviewTriggerDispatcher dispatcher, string type, string? action, int number, object payload)
    {
        var fields = JsonSerializer.SerializeToElement(payload).EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
        fields["repository"] = JsonSerializer.SerializeToElement(new { id = DefaultIdentity.Id, full_name = Repo });
        if (action is not null)
            fields["action"] = JsonSerializer.SerializeToElement(action);
        var evt = new ReviewWebhookEvent(type, action, JsonSerializer.SerializeToElement(fields), $"c2512-{number}-{Guid.NewGuid():N}", false);
        return await dispatcher.HandleAsync(ReviewWebhookEvents.Map(evt, "/antiphon"), default, evt);
    }
}
