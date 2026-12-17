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
    /// GitHub #334 through the webhook receiver: a clean round whose category needs a person parks at the approval gate; a member approves
    /// the reviewed head on GitHub and the <c>pull_request_review</c> event decides the gate as them (approved on GitHub, the review named on
    /// the PR and in <c>antiphon/approval</c>), and the trigger decisions list the approval as its own row, not folded into the head's
    /// UpdateRun.
    /// </summary>
    [Test]
    public async Task GH334_a_github_approval_of_the_reviewed_head_decides_the_open_gate_and_is_its_own_trigger_decision()
    {
        const int number = 3341;
        const string head = "3341334133413341334133413341334133413341";
        using var harness = HostApprovalHarness(number);
        var pr = factory.Host.Open(number, "Name the lease holder", "dana", BaseSha, head, Files, Diff);
        using var client = factory.CreateClient();
        string? id = null;
        try
        {
            id = await StartGatedAsync(client, number, new { humanRequiredCategories = new[] { "bugfix" }, acceptHostApproval = "approve" });
            await WaitForAsync(client, id, "AtGate", iterations: 1);
            pr.Read(p => p.ConversationReplies.ToList()).ShouldContain(c => c.Contains("A human approval is still required"));

            factory.Host.Approval("lee", DateTime.UtcNow, head, "93401", "MEMBER", number);
            await harness.SendAsync(ReviewEvent(number, head, "submitted", "approved", "93401", "lee"));

            var run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
            var gate = run.GetProperty("gates").EnumerateArray().Single(g => g.GetProperty("kind").GetString() == "ApprovalGate");
            (gate.GetProperty("status").GetString(), gate.GetProperty("decision").GetString(), gate.GetProperty("decidedBy").GetString())
                .ShouldBe(("Done", "Approve", "lee"));
            var seen = gate.GetProperty("hostApproval");
            (seen.GetProperty("login").GetString(), seen.GetProperty("reviewId").GetString(), seen.GetProperty("action").GetString())
                .ShouldBe(("lee", "93401", "approved"));
            pr.Read(p => p.ConversationReplies.ToList())
                .ShouldContain(c => c.Contains("approval gate decided: approved by lee on GitHub (review 93401)."));
            await WaitForStatusAsync(pr, head, "Approved by lee on GitHub (review 93401)");

            var decisions = await client.GetFromJsonAsync<JsonElement>($"/api/review-triggers/decisions?pr={number}&limit=50");
            var approval = decisions.EnumerateArray().Single(d => d.GetProperty("event").GetString() == "Approval");
            approval.GetProperty("result").GetString().ShouldBe("UpdateRun");
            approval.GetProperty("reason").GetString().ShouldNotBeNull().ShouldContain("approved on GitHub by lee at `3341334` (review 93401): approves gate");
        }
        finally
        {
            await CloseHostApprovalRunAsync(client, id);
        }
    }

    /// <summary>
    /// GitHub #334: a member approved an earlier head on GitHub and the commits since touch no file with an open finding (a base merge, here
    /// a README edit). When the round's approval gate opens it takes that approval: no "a human approval is still required" summary, the
    /// gate is recorded as approved by them (carried forward) and the run follows the approve edge.
    /// </summary>
    [Test]
    public async Task GH334_a_gate_that_opens_after_an_approval_of_an_earlier_head_with_clean_commits_since_takes_it_without_asking()
    {
        const int number = 3342;
        const string earlier = "3342000033420000334200003342000033420000";
        const string head = "3342334233423342334233423342334233423342";
        using var harness = HostApprovalHarness(number);
        var pr = factory.Host.Open(number, "Rename the lease holder", "dana", BaseSha, head, Files, Diff);
        factory.Host.Approval("lee", DateTime.UtcNow.AddHours(-2), earlier, "93402", "MEMBER", number);
        factory.Host.PrComparisons[(Repo, earlier, head)] = new CodeHostComparison(earlier, head, earlier, AheadBy: 2, BehindBy: 0,
            [new CodeHostChangedFile("README.md", CodeHostFileStatus.Modified, 2, 0)]);
        using var client = factory.CreateClient();
        string? id = null;
        try
        {
            id = await StartGatedAsync(client, number, new { humanRequiredCategories = new[] { "bugfix" }, acceptHostApproval = "approve" });
            await WaitForStatusAsync(pr, head, "Approved by lee on GitHub (review 93402)");

            var replies = pr.Read(p => p.ConversationReplies.ToList());
            replies.ShouldNotContain(c => c.Contains("A human approval is still required"));
            var decided = replies.Where(c => c.Contains("approval gate decided: approved by lee on GitHub (review 93402).")).ToList().ShouldHaveSingleItem();
            decided.ShouldContain("the 2 commits since hold no open finding");
            decided.ShouldContain("A person was needed because:");
            var run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
            var gate = run.GetProperty("gates").EnumerateArray().Single(g => g.GetProperty("kind").GetString() == "ApprovalGate");
            (gate.GetProperty("decidedBy").GetString(), gate.GetProperty("hostApproval").GetProperty("action").GetString()).ShouldBe(("lee", "carried"));
        }
        finally
        {
            factory.Host.PrComparisons.TryRemove((Repo, earlier, head), out _);
            await CloseHostApprovalRunAsync(client, id);
        }
    }

    /// <summary>
    /// GitHub #334, AcceptHostApproval <c>flag</c> (unset: the default, GitHub #333): the approval is shown on the open gate and said on the PR, and the gate still waits for a
    /// decision; when the review is dismissed the gate says so. Each event is its own trigger decision.
    /// </summary>
    [Test]
    public async Task GH334_flag_mode_shows_the_approval_on_the_open_gate_and_a_dismissal_marks_it()
    {
        const int number = 3343;
        const string head = "3343334333433343334333433343334333433343";
        using var harness = HostApprovalHarness(number);
        var pr = factory.Host.Open(number, "Document the lease holder", "dana", BaseSha, head, Files, Diff);
        using var client = factory.CreateClient();
        string? id = null;
        try
        {
            id = await StartGatedAsync(client, number, new { humanRequiredCategories = new[] { "bugfix" } });
            await WaitForAsync(client, id, "AtGate", iterations: 1);

            factory.Host.Approval("lee", DateTime.UtcNow, head, "93403", "MEMBER", number);
            await harness.SendAsync(ReviewEvent(number, head, "submitted", "approved", "93403", "lee"));
            var run = await WaitForAsync(client, id, "AtGate", iterations: 1);
            var gate = run.GetProperty("gates").EnumerateArray().Single(g => g.GetProperty("kind").GetString() == "ApprovalGate");
            gate.GetProperty("status").GetString().ShouldNotBe("Done");
            gate.GetProperty("hostApproval").GetProperty("action").GetString().ShouldBe("flagged");
            pr.Read(p => p.ConversationReplies.ToList()).ShouldContain(c =>
                c.Contains("Already approved on GitHub by lee at `3343334` (review 93403). The gate stays open: Review:Policy:AcceptHostApproval is flag."));

            factory.Host.RemoveApproval("93403");
            await harness.SendAsync(ReviewEvent(number, head, "dismissed", "dismissed", "93403", "lee"));
            run = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}");
            gate = run.GetProperty("gates").EnumerateArray().Single(g => g.GetProperty("kind").GetString() == "ApprovalGate");
            gate.GetProperty("hostApproval").GetProperty("dismissedAt").ValueKind.ShouldBe(JsonValueKind.String);
            pr.Read(p => p.ConversationReplies.ToList()).ShouldContain(c => c.Contains("that review was dismissed. The gate stays open."));

            var decisions = await client.GetFromJsonAsync<JsonElement>($"/api/review-triggers/decisions?pr={number}&limit=50");
            decisions.EnumerateArray().Count(d => d.GetProperty("event").GetString() == "Approval").ShouldBe(2);
        }
        finally
        {
            await CloseHostApprovalRunAsync(client, id);
        }
    }

    private async Task<string> StartGatedAsync(HttpClient client, int number, object overrides)
    {
        factory.Host.ContainsPullRequest = (target, candidate) => target.Repo == Repo && candidate == number;
        factory.Host.RequiredChecks = [];
        factory.Decisions.Categorise(externalContract: 0.1);
        factory.Decisions.Yes("applies_seed_0001", 0.9).Yes("applies_seed_0002", 0.1).Yes("applies_seed_0003", 0.05)
            .Yes("applies_seed_0004", 0.1).Yes("applies_seed_0005", 0.1).Yes("applies_seed_0006", 0.2).Yes("applies_seed_0007", 0.1);
        using var created = await client.PostAsJsonAsync("/api/review-runs",
            new { host = "GitHub", repo = Repo, prNumber = number, policyOverrides = overrides });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        return (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
    }

    private async Task CloseHostApprovalRunAsync(HttpClient client, string? id)
    {
        factory.Host.ContainsPullRequest = null;
        factory.Host.RequiredChecks = null;
        if (id is not null)
            await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" });
    }

    private static async Task WaitForStatusAsync(ScriptedPr pr, string head, string description)
    {
        var deadline = DateTime.UtcNow + StepTimeout;
        while (pr.Status("antiphon/approval", head) is not { State: CodeHostStatusState.Success } status || status.Description != description)
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"antiphon/approval on {head} is {pr.Status("antiphon/approval", head)?.Description ?? "unset"}, not '{description}'");
            await Task.Delay(100);
        }
    }

    private static object ReviewEvent(int number, string head, string action, string state, string reviewId, string login) => new
    {
        action,
        review = new
        {
            id = long.Parse(reviewId, System.Globalization.CultureInfo.InvariantCulture), state, commit_id = head, author_association = "MEMBER",
            submitted_at = DateTime.UtcNow.ToString("O"), user = new { login },
        },
        pull_request = new { number, updated_at = DateTime.UtcNow.ToString("O"), head = new { sha = head } },
        repository = new { id = DefaultIdentity.Id, full_name = Repo },
    };

    private HostApprovalTriggers HostApprovalHarness(int number)
    {
        var services = factory.Services;
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var polling = services.GetRequiredService<IOptions<ReviewPollingSettings>>();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var snapshot = new ReviewTriggerSnapshot(scopes, polling, Options.Create(new ReviewTriggerRuleSettings()), clock,
            NullLogger<ReviewTriggerSnapshot>.Instance);
        var poller = new ReviewPoller(scopes, new ReviewPollingState(), polling, clock, NullLogger<ReviewPoller>.Instance, policy: snapshot);
        var dispatcher = new ReviewTriggerDispatcher(new ReviewTriggerActions(poller, snapshot, services.GetRequiredService<IOptions<ReviewCodeHostSettings>>()),
            services.GetRequiredService<ReviewTriggerHealth>(), NullLogger<ReviewTriggerDispatcher>.Instance);
        return new HostApprovalTriggers(snapshot, poller, dispatcher, $"gh334-{number}");
    }

    /// <summary>GitHub #334: a trigger dispatcher of the test's own, as the Kafka consumer would hand it a webhook.</summary>
    private sealed class HostApprovalTriggers(ReviewTriggerSnapshot snapshot, ReviewPoller poller, ReviewTriggerDispatcher dispatcher, string prefix)
        : IDisposable
    {
        public async Task SendAsync(object payload)
        {
            snapshot.TrackingChanged();
            var action = JsonSerializer.SerializeToElement(payload).GetProperty("action").GetString();
            var evt = new ReviewWebhookEvent("pull_request_review", action, JsonSerializer.SerializeToElement(payload), $"{prefix}-{Guid.NewGuid():N}", false);
            (await dispatcher.HandleAsync(ReviewWebhookEvents.Map(evt, "/antiphon"), default, evt)).ShouldBeTrue();
        }

        public void Dispose()
        {
            poller.Dispose();
            snapshot.Dispose();
        }
    }
}
