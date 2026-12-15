using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>
    /// GitHub #270: with <c>Review:Reviewers:Session</c> <c>shared</c>, a run's groups on the claude-code CLI profile run one after the other in
    /// one session: the bin-packed group starts it, the <c>own</c> group resumes it, and the fan-out records each group's part in it.
    /// </summary>
    [Test]
    public async Task C270_a_shared_reviewer_session_runs_the_bin_packed_group_first_and_the_own_group_resumes_it()
    {
        const int number = 2700;
        factory.Host.Open(number, "Tidy the lease names", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.9, seed0006: 0.2);
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        var agents = factory.Services.GetRequiredService<IOptions<ReviewAgentSettings>>().Value;
        var reviewers = factory.Services.GetRequiredService<IOptions<ReviewReviewerSettings>>().Value;
        var (ownChecks, transport, session) = (policy.OwnGroupChecks, agents.Transport, reviewers.Session);
        using var client = factory.CreateClient();
        try
        {
            policy.OwnGroupChecks = ["SEED-0004"];
            agents.Transport = ReviewAgentTransports.Cli;
            reviewers.Session = ReviewReviewerSettings.SessionShared;
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var id = Guid.Parse((await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!);

            var run = await WaitForGateAsync(client, id.ToString(), "MergeGate");
            Reviewers(run, 1).ShouldBe(["correctness", "seed-0004"]);
            var requests = factory.Reviewer.Requests.Where(r => r.RunId == id).ToList();
            requests.Select(r => r.GroupKey).ShouldBe(["correctness", "seed-0004"], "the bin-packed group first, then the own group");
            var start = requests[0].Session.ShouldNotBeNull();
            start.Resume.ShouldBeFalse("the first group starts the session with the whole pack");
            var followUp = requests[1].Session.ShouldNotBeNull();
            (followUp.Id, followUp.Resume).ShouldBe((start.Id, true), "the own group resumes the same session");

            await using var reader = factory.Services.CreateAsyncScope();
            var fanOut = await reader.ServiceProvider.GetRequiredService<AppDbContext>().ReviewNodeExecutions.AsNoTracking()
                .SingleAsync(n => n.RunId == id && n.NodeId == "review" && n.ItemKey == null);
            var groups = ReviewWalk.Output<FanOutOutput>(fanOut).ShouldNotBeNull().Groups.ToDictionary(g => g.Key);
            groups["correctness"].Session.ShouldNotBeNull().ShouldBe(new ReviewerSessionUse(start.Id, Resumed: false));
            groups["seed-0004"].Session.ShouldNotBeNull().ShouldBe(new ReviewerSessionUse(start.Id, Resumed: true, After: "correctness"));
        }
        finally
        {
            (policy.OwnGroupChecks, agents.Transport, reviewers.Session) = (ownChecks, transport, session);
        }
    }

    /// <summary>
    /// CARD-2522 (GitHub #292): a resume that finds no conversation means the CLI keeps no session store. The group that tried runs on its
    /// own, the rest of the chain stops waiting and runs on its own too (no session, as per-group), and the run warns once; the fan-out
    /// counts no resumed group and every fallback.
    /// </summary>
    [Test]
    public async Task C2522_a_resume_that_finds_no_conversation_stops_chaining_for_the_rest_of_the_run()
    {
        const int number = 2522;
        factory.Host.Open(number, "Tidy the lease names", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.9, seed0004: 0.9, seed0006: 0.2);
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        var agents = factory.Services.GetRequiredService<IOptions<ReviewAgentSettings>>().Value;
        var reviewers = factory.Services.GetRequiredService<IOptions<ReviewReviewerSettings>>().Value;
        var (ownChecks, transport, session) = (policy.OwnGroupChecks, agents.Transport, reviewers.Session);
        // The CLI keeps no session store: every resume fails as Claude Code does, with the public reason the CLI process gives it.
        factory.Reviewer.Respond = request => request.Session is { Resume: true }
            ? throw new ReviewAgentRunnerException($"Reviewer {request.GroupKey} (Claude Code opus) failed: claude -p reported an error (exit 1): "
                + ReviewReviewerSessions.NoConversationDiagnostic)
            : (ReviewAgentResult?)null;
        using var client = factory.CreateClient();
        try
        {
            policy.OwnGroupChecks = ["SEED-0002", "SEED-0004"];
            agents.Transport = ReviewAgentTransports.Cli;
            reviewers.Session = ReviewReviewerSettings.SessionShared;
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var id = Guid.Parse((await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!);

            await WaitForGateAsync(client, id.ToString(), "MergeGate");
            var requests = factory.Reviewer.Requests.Where(r => r.RunId == id).ToList();
            var order = requests.Select(r => r.GroupKey).Distinct().ToList();
            order.Count.ShouldBe(3, string.Join(", ", order));
            var (first, second, third) = (order[0], order[1], order[2]);
            requests.Where(r => r.GroupKey == first).ShouldHaveSingleItem().Session.ShouldNotBeNull().Resume.ShouldBeFalse("the chain's first group starts it");
            var tried = requests.Where(r => r.GroupKey == second).ToList();
            tried.Count.ShouldBe(2, "one failed resume, then the group on its own");
            tried[0].Session.ShouldNotBeNull().Resume.ShouldBeTrue();
            tried[1].Session.ShouldBeNull("after no conversation was found the group runs on its own, as per-group does");
            requests.Where(r => r.GroupKey == third).ShouldHaveSingleItem().Session
                .ShouldBeNull("the rest of the run neither waits for nor resumes a session");
            requests.Count(r => r.Session is { Resume: true }).ShouldBe(1, "one failed resume stops chaining for the whole run");

            await using var reader = factory.Services.CreateAsyncScope();
            var fanOut = await reader.ServiceProvider.GetRequiredService<AppDbContext>().ReviewNodeExecutions.AsNoTracking()
                .SingleAsync(n => n.RunId == id && n.NodeId == "review" && n.ItemKey == null);
            var output = ReviewWalk.Output<FanOutOutput>(fanOut).ShouldNotBeNull();
            (output.SessionResumed, output.SessionFallbacks).ShouldBe((0, 2));
            var groups = output.Groups.ToDictionary(g => g.Key);
            groups[first].Session.ShouldNotBeNull().StoreUnusable.ShouldBeNull();
            groups[second].Session.ShouldNotBeNull().StoreUnusable.ShouldBe(true);
            groups[second].Session!.Note.ShouldNotBeNull().ShouldContain("no conversation");
            groups[third].Session.ShouldNotBeNull().StoreUnusable.ShouldBe(true);
            (fanOut.Warnings ?? []).Count(w => w.Contains("found no conversation to resume", StringComparison.Ordinal))
                .ShouldBe(1, "one warning for the run, not one per group");
        }
        finally
        {
            factory.Reviewer.Respond = null;
            (policy.OwnGroupChecks, agents.Transport, reviewers.Session) = (ownChecks, transport, session);
        }
    }
}
