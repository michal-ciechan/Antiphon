using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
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
}
