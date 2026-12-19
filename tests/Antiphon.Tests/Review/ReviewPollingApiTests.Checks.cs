using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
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
            // The merge gate reads CI again after approval. Let it finish before changing the shared check policy.
            run = await WaitForAsync(client, firstId, "AtGate", iterations: 1);
            firstPr.Read(p => p.Approvals.Contains(HeadSha)).ShouldBeTrue();
            Node(run, 1, "await-checks").GetProperty("outcome").GetString().ShouldBe("checks-passed");
            var approval = Node(run, 1, "bot-approve").GetProperty("summary").GetString().ShouldNotBeNull();
            approval.ShouldContain("not checked: no-open-human-threads;", Case.Sensitive, "CI is checked now");
            approval.ShouldContain("CI: 1/1 passed");

            // A failed required check, required by policy for a repo without branch protection: no approval, the check named with its link.
            factory.Host.RequiredChecks = null;
            policy.RequiredChecks = ["lint"];
            factory.Host.Checks[FixedHeadSha] =
            [
                new CodeHostCheck("build", CodeHostCheckState.Passed, "https://ci.example/build/2", "success"),
                new CodeHostCheck("lint", CodeHostCheckState.Failed, "https://ci.example/lint/7", "failure"),
            ];
            var secondPr = factory.Host.Open(second, "Rename the lease fields", "dana", BaseSha, FixedHeadSha, Files, Diff);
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
                repository = new { id = DefaultIdentity.Id, full_name = Repo }, id = 5, sha = FixedHeadSha, context = "antiphon/approval", state = "success",
            }, expected: false);

            factory.Host.Checks[FixedHeadSha] =
            [
                new CodeHostCheck("build", CodeHostCheckState.Passed, "https://ci.example/build/2", "success"),
                new CodeHostCheck("lint", CodeHostCheckState.Passed, "https://ci.example/lint/8", "success"),
            ];
            await SendAsync("status", null, new
            {
                repository = new { id = DefaultIdentity.Id, full_name = Repo }, id = 6, sha = FixedHeadSha, context = "lint", state = "success",
            }, expected: true);
            run = await WaitForAsync(client, secondId, "AtGate", iterations: 1);
            secondPr.Read(p => p.Approvals.Contains(FixedHeadSha)).ShouldBeTrue();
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

    /// <summary>
    /// CARD-2534 (Review 40574444 D-2) through the API and the webhook receiver: the code host refuses the checks read (a 403
    /// <see cref="CodeHostException"/>): the run parks at await-checks as <c>CI unknown: cannot read the checks</c>, on the bot, with no
    /// approval; a <c>check_run</c> event reads them again and, still refused, leaves it there with no approval. Once the read answers
    /// with the required build passed, the next event approves (the world can approve: the refusal is what holds it).
    /// </summary>
    [Test]
    public async Task C2534_a_refused_checks_read_parks_the_run_as_ci_unknown_and_a_check_event_does_not_approve()
    {
        const int number = 25342;
        var pr = OpenCleanPr(number);
        using var client = factory.CreateClient();
        using var events = new CheckEvents(factory.Services);
        string? id = null;
        try
        {
            factory.Host.RequiredChecks = ["build"];
            factory.Host.Checks[HeadSha] = [new CodeHostCheck("build", CodeHostCheckState.Passed, "https://ci.example/build/3", "success")];
            factory.Host.ChecksFailure = sha => string.Equals(sha, HeadSha, StringComparison.OrdinalIgnoreCase)
                ? new CodeHostException(CodeHostFailureKind.Rejected,
                    $"GitHub GET repos/{Repo}/commits/{sha}/check-runs: HTTP 403: Resource not accessible by integration", 403)
                : null;
            id = await StartRunAsync(client, number);

            var run = await WaitForAsync(client, id, "AwaitingChecks", iterations: 1);
            run.GetProperty("waitingOn").GetString().ShouldBe("Bot");
            Node(run, 1, "await-checks").GetProperty("summary").GetString()!.ShouldStartWith("CI unknown: cannot read the checks (GitHub GET");
            pr.Read(p => p.Approvals.Count).ShouldBe(0, "a refused checks read never approves");

            var reads = factory.Host.ChecksReads;
            await events.CheckRunAsync(number, expected: true);
            factory.Host.ChecksReads.ShouldBeGreaterThan(reads, "the event read the checks again");
            run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
            run.GetProperty("status").GetString().ShouldBe("AwaitingChecks", "still refused after the event: the run stays parked");
            Node(run, 1, "await-checks").GetProperty("summary").GetString()!.ShouldStartWith("CI unknown: cannot read the checks (GitHub GET");
            pr.Read(p => p.Approvals.Count).ShouldBe(0, "a refused refresh never approves");

            factory.Host.ChecksFailure = null;
            await events.CheckRunAsync(number, expected: true);
            run = await UntilRunAsync(client, id, _ => pr.Read(p => p.Approvals.Contains(HeadSha)));
            Node(run, 1, "await-checks").GetProperty("outcome").GetString().ShouldBe("checks-passed");
        }
        finally
        {
            factory.Host.ChecksFailure = null;
            factory.Host.RequiredChecks = null;
            factory.Host.Checks.Clear();
            factory.Host.ContainsPullRequest = null;
            if (id is not null)
                (await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" })).EnsureSuccessStatusCode();
        }
    }

    /// <summary>
    /// CARD-2534 (Review 40574444 D-1) through the API: the branch protection answers 403 and the rulesets are readable and empty, the
    /// build failed, and policy RequiredChecks names only Antiphon's own <c>antiphon/review</c> (never awaited): that list declares
    /// nothing, so the required list is still unknown and the run parks as <c>CI unknown</c> with no approval.
    /// </summary>
    [Test]
    public async Task C2534_required_checks_naming_only_ignored_checks_do_not_approve_an_unknown_required_list()
    {
        const int number = 25343;
        var pr = OpenCleanPr(number);
        using var client = factory.CreateClient();
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        string? id = null;
        try
        {
            policy.RequiredChecks = ["antiphon/review"];
            factory.Host.RequiredChecks = [];
            factory.Host.RequiredIncomplete = "the branch protection of main could not be read: HTTP 403";
            factory.Host.Checks[HeadSha] = [new CodeHostCheck("build", CodeHostCheckState.Failed, "https://ci.example/build/4", "failure")];
            id = await StartRunAsync(client, number);

            var run = await WaitForAsync(client, id, "AwaitingChecks", iterations: 1);
            run.GetProperty("waitingOn").GetString().ShouldBe("Bot");
            Node(run, 1, "await-checks").GetProperty("summary").GetString()!
                .ShouldStartWith("CI unknown: cannot read the required checks (the branch protection of main could not be read: HTTP 403)");
            pr.Read(p => p.Approvals.Count).ShouldBe(0, "RequiredChecks naming only an ignored check never approves an unknown list");
        }
        finally
        {
            policy.RequiredChecks = null;
            factory.Host.RequiredChecks = null;
            factory.Host.RequiredIncomplete = null;
            factory.Host.Checks.Clear();
            factory.Host.ContainsPullRequest = null;
            if (id is not null)
                (await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" })).EnsureSuccessStatusCode();
        }
    }

    /// <summary>
    /// CARD-2534 (Review 40574444 D-4, PC-8) through the API: with FailedChecksBlock off and the only awaited check failed, the wait passes
    /// over it and the bot approves, but CI was not seen green: the approval keeps <c>ci-green</c> in its "not checked" list.
    /// </summary>
    [Test]
    public async Task C2534_bot_approval_keeps_ci_green_not_checked_when_the_only_awaited_check_failed_and_failures_do_not_block()
    {
        const int number = 25344;
        var pr = OpenCleanPr(number);
        using var client = factory.CreateClient();
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        string? id = null;
        try
        {
            policy.FailedChecksBlock = false;
            factory.Host.RequiredChecks = ["build"];
            factory.Host.Checks[HeadSha] = [new CodeHostCheck("build", CodeHostCheckState.Failed, "https://ci.example/build/5", "failure")];
            id = await StartRunAsync(client, number);

            // The scripted PR records the approval inside bot-approve, before its node (and summary) is saved: wait for the saved summary.
            var run = await UntilRunAsync(client, id, r => pr.Read(p => p.Approvals.Contains(HeadSha)) && Summary(r, "bot-approve") is not null);
            Node(run, 1, "await-checks").GetProperty("outcome").GetString().ShouldBe("checks-passed");
            var approval = Summary(run, "bot-approve")!;
            approval.ShouldContain("not checked: ci-green, no-open-human-threads;", Case.Sensitive, "no awaited check passed: CI was not seen green");
            approval.ShouldContain("CI: 0/1 passed, build failed (FailedChecksBlock off)");
        }
        finally
        {
            policy.FailedChecksBlock = null;
            factory.Host.RequiredChecks = null;
            factory.Host.Checks.Clear();
            factory.Host.ContainsPullRequest = null;
            if (id is not null)
                (await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" })).EnsureSuccessStatusCode();
        }
    }

    /// <summary>
    /// CARD-2536 (R-3, D-1): a <c>check_run</c> that names a PR with no tracked run, and a <c>status</c> at its head (no PR), on an enrolled
    /// repo are handled (routed as enrolled) but start no run and record no trigger decision. Two guards keep this right: the per-PR path
    /// with no tracked run needs no head SHA, and a check event refreshes only an open tracked run. Green by design; its red is PC-1.
    /// </summary>
    [Test]
    public async Task C2536_a_check_event_on_an_untracked_pr_of_an_enrolled_repo_starts_no_run_and_records_no_decision()
    {
        const string repo = "acme/c2536-checks";
        const int number = 25360;
        var identity = new CodeHostRepositoryIdentity(DefaultIdentity.Issuer, 2536);
        var originalIdentity = factory.Host.RepositoryIdentity;
        factory.Host.RepositoryIdentity = target => target.Repo == repo ? identity : originalIdentity?.Invoke(target);
        factory.Host.ContainsPullRequest = (target, candidate) => target.Repo == repo && candidate == number;
        factory.Host.Open(number, "Tidy the lease names", "dana", BaseSha, HeadSha, Files, Diff);
        using var client = factory.CreateClient();
        var services = factory.Services;
        var snapshot = services.GetRequiredService<ReviewTriggerSnapshot>();
        var dispatcher = services.GetRequiredService<ReviewTriggerDispatcher>();
        await using var scope = services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IReviewTriggerStore>();
        var row = new ReviewTriggerRepository(ReviewHost.GitHub, identity.Key, repo, "acme", true, "ops", DateTimeOffset.UtcNow);
        try
        {
            await store.SetEnrollmentAsync(row, default);
            await snapshot.ReloadAsync(default);

            await SendAsync("check_run", "completed", new
            {
                repository = new { id = identity.Id, full_name = repo },
                check_run = new { id = 25360, name = "build", head_sha = HeadSha, conclusion = "success", pull_requests = new[] { new { number } } },
            });
            await SendAsync("status", null, new
            {
                repository = new { id = identity.Id, full_name = repo }, id = 25362, sha = HeadSha, context = "ci/lint", state = "failure",
            });

            (await RunsByPrInRepoAsync(client, repo, number)).ShouldBeEmpty("a check event never starts a run for an untracked PR");
            (await store.DecisionsAsync(ReviewRunScope.Instance, identity.Key, number, null, 10, default))
                .ShouldBeEmpty("a check event is not a start trigger: no decision is recorded for the untracked PR");
        }
        finally
        {
            await store.SetEnrollmentAsync(row with { Enrolled = false }, default);
            await snapshot.ReloadAsync(default);
            factory.Host.ContainsPullRequest = null;
            factory.Host.RepositoryIdentity = originalIdentity;
            factory.Host.Pr(number).Close();
        }

        async Task SendAsync(string type, string? action, object payload)
        {
            var evt = new ReviewWebhookEvent(type, action, JsonSerializer.SerializeToElement(payload), $"c2536-{Guid.NewGuid():N}", false);
            (await dispatcher.HandleAsync(ReviewWebhookEvents.Map(evt, "/antiphon"), default, evt))
                .ShouldBeTrue($"the {type} event routes to the enrolled repo (not vacuous)");
        }
    }

    /// <summary>
    /// CARD-2536 (R-4(a), D-2): with FailedChecksBlock off, one awaited check passed beside one that failed: the wait passes and the bot
    /// approves, but CI was not green, so the approval keeps <c>ci-green</c> in its "not checked" list.
    /// </summary>
    [Test]
    public async Task C2536_bot_approval_keeps_ci_green_not_checked_when_a_check_failed_beside_a_passed_one_and_failures_do_not_block()
    {
        const int number = 25361;
        var pr = OpenCleanPr(number);
        using var client = factory.CreateClient();
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        string? id = null;
        try
        {
            policy.FailedChecksBlock = false;
            factory.Host.RequiredChecks = ["build", "lint"];
            factory.Host.Checks[HeadSha] =
            [
                new CodeHostCheck("build", CodeHostCheckState.Passed, "https://ci.example/build/6", "success"),
                new CodeHostCheck("lint", CodeHostCheckState.Failed, "https://ci.example/lint/6", "failure"),
            ];
            id = await StartRunAsync(client, number);

            var run = await UntilRunAsync(client, id, r => pr.Read(p => p.Approvals.Contains(HeadSha)) && Summary(r, "bot-approve") is not null);
            Node(run, 1, "await-checks").GetProperty("outcome").GetString().ShouldBe("checks-passed");
            var approval = Summary(run, "bot-approve")!;
            approval.ShouldContain("not checked: ci-green, no-open-human-threads;", Case.Sensitive, "lint failed: CI was not seen green");
            approval.ShouldContain("CI: 1/2 passed, lint failed (FailedChecksBlock off)");
            pr.Read(p => p.Approvals.Contains(HeadSha)).ShouldBeTrue("the waiver still approves");
        }
        finally
        {
            policy.FailedChecksBlock = null;
            factory.Host.RequiredChecks = null;
            factory.Host.Checks.Clear();
            factory.Host.ContainsPullRequest = null;
            if (id is not null)
                (await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" })).EnsureSuccessStatusCode();
        }
    }

    /// <summary>CARD-2534: a PR on this test's number whose review round is clean, so the run walks to await-checks.</summary>
    private ScriptedPr OpenCleanPr(int number, string repo = Repo)
    {
        factory.Host.ContainsPullRequest = (target, candidate) => target.Repo == repo && candidate == number;
        var pr = factory.Host.Open(number, "Tidy the lease names", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        factory.Decisions.Yes("applies_seed_0001", 0.9).Yes("applies_seed_0002", 0.1).Yes("applies_seed_0003", 0.05)
            .Yes("applies_seed_0004", 0.1).Yes("applies_seed_0005", 0.1).Yes("applies_seed_0006", 0.2).Yes("applies_seed_0007", 0.1);
        return pr;
    }

    /// <summary>The saved summary of iteration 1's top-level <paramref name="nodeId"/> execution; null while it has none.</summary>
    private static string? Summary(JsonElement run, string nodeId) =>
        run.GetProperty("nodes").EnumerateArray()
            .LastOrDefault(n => n.GetProperty("iteration").GetInt32() == 1 && n.GetProperty("nodeId").GetString() == nodeId
                && n.GetProperty("itemKey").ValueKind == JsonValueKind.Null) is { ValueKind: JsonValueKind.Object } node
            && node.GetProperty("summary") is { ValueKind: JsonValueKind.String } summary
            ? summary.GetString()
            : null;

    private static async Task<string> StartRunAsync(HttpClient client, int number, string repo = Repo)
    {
        using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo, prNumber = number });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        return (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
    }

    private static async Task<JsonElement> UntilRunAsync(HttpClient client, string id, Func<JsonElement, bool> done)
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

    private static ReviewWebhookEvent CompletedCheck(int number)
    {
        var payload = new
        {
            action = "completed",
            repository = new { id = DefaultIdentity.Id, full_name = Repo },
            check_run = new { id = 92, name = "build", head_sha = HeadSha, conclusion = "success", pull_requests = new[] { new { number } } },
        };
        return new ReviewWebhookEvent("check_run", "completed", JsonSerializer.SerializeToElement(payload), $"c2534-{Guid.NewGuid():N}", false);
    }

    /// <summary>CARD-2534: the webhook receiver's dispatcher over the real services, with polling's timer off, to send check events.</summary>
    private sealed class CheckEvents : IDisposable
    {
        private readonly ReviewTriggerSnapshot snapshot;
        private readonly ReviewPoller poller;
        private readonly ReviewTriggerDispatcher dispatcher;

        public CheckEvents(IServiceProvider services)
        {
            var scopes = services.GetRequiredService<IServiceScopeFactory>();
            var polling = services.GetRequiredService<IOptions<ReviewPollingSettings>>();
            var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
            snapshot = new ReviewTriggerSnapshot(scopes, polling, Options.Create(new ReviewTriggerRuleSettings()), clock,
                NullLogger<ReviewTriggerSnapshot>.Instance);
            poller = new ReviewPoller(scopes, new ReviewPollingState(), polling, clock, NullLogger<ReviewPoller>.Instance, policy: snapshot);
            dispatcher = new ReviewTriggerDispatcher(new ReviewTriggerActions(poller, snapshot, services.GetRequiredService<IOptions<ReviewCodeHostSettings>>()),
                services.GetRequiredService<ReviewTriggerHealth>(), NullLogger<ReviewTriggerDispatcher>.Instance);
        }

        /// <summary>A <c>check_run</c> completed event for <c>build</c> on the head of PR <paramref name="number"/>.</summary>
        public async Task CheckRunAsync(int number, bool expected)
        {
            snapshot.TrackingChanged();
            var evt = CompletedCheck(number);
            (await dispatcher.HandleAsync(ReviewWebhookEvents.Map(evt, "/antiphon"), default, evt)).ShouldBe(expected);
        }

        public void Dispose()
        {
            poller.Dispose();
            snapshot.Dispose();
        }
    }
}
