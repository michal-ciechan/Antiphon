using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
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
    /// GitHub #342: with <c>Session</c> <c>fork</c>, every group of the chain starts at once as a fork of one base session (none waits on
    /// another). The base call's cost goes on the fan-out node, each group's execution keeps its own, the run's cost is the sum of its
    /// nodes, and the collate summary reports the base's cache write and each fork's cache use.
    /// </summary>
    [Test]
    public async Task C342_fork_sessions_start_every_group_at_once_from_one_base_and_charge_the_base_to_the_fan_out()
    {
        const int number = 3420;
        factory.Host.Open(number, "Tidy the lease names", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.9, seed0004: 0.9, seed0006: 0.2);
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        var agents = factory.Services.GetRequiredService<IOptions<ReviewAgentSettings>>().Value;
        var reviewers = factory.Services.GetRequiredService<IOptions<ReviewReviewerSettings>>().Value;
        var (ownChecks, transport, session) = (policy.OwnGroupChecks, agents.Transport, reviewers.Session);
        var charged = 0;
        // Every call is held on its first pass and answered on the next, so a group that waited for another would start a pass later.
        // Only this run's calls: an earlier test's run still polled in the background would otherwise take the one base charge.
        factory.Reviewer.Respond = request =>
        {
            if (request.PrNumber != number)
                return null;
            if (request.Handle is null)
                return ReviewAgentResult.Pending($"cli:fork-{request.GroupKey}");
            var ranBase = Interlocked.Exchange(ref charged, 1) == 0;
            return ReviewAgentResult.Completed(ScriptedReviewer.Document(request.AssignedChecks, []),
                new ReviewAgentUsage("anthropic", "claude-opus-5-5", ReviewTransport.OneShot, 281_000, 300, 0.20m, "api-equivalent")
                {
                    CacheReadTokens = 280_000, CacheWriteTokens = 600, UncachedInputTokens = 400,
                    ForkBase = ranBase
                        ? new ReviewAgentUsage("anthropic", "claude-opus-5-5", ReviewTransport.OneShot, 280_010, 5, 1.75m, "api-equivalent")
                        {
                            CacheReadTokens = 0, CacheWriteTokens = 280_000, UncachedInputTokens = 10,
                        }
                        : null,
                });
        };
        using var client = factory.CreateClient();
        try
        {
            policy.OwnGroupChecks = ["SEED-0002", "SEED-0004"];
            agents.Transport = ReviewAgentTransports.Cli;
            reviewers.Session = ReviewReviewerSettings.SessionFork;
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var id = Guid.Parse((await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!);

            await WaitForGateAsync(client, id.ToString(), "MergeGate");
            var requests = factory.Reviewer.Requests.Where(r => r.RunId == id).ToList();
            requests.Count.ShouldBe(6, "three starts, three polls");
            requests.Take(3).ShouldAllBe(r => r.Handle == null, "every fork started before any finished");
            var baseId = requests[0].Session.ShouldNotBeNull().Id;
            requests.Where(r => r.Handle == null).ShouldAllBe(r => r.Session != null && r.Session.Fork && r.Session.Resume && r.Session.Id == baseId);

            await using var reader = factory.Services.CreateAsyncScope();
            var db = reader.ServiceProvider.GetRequiredService<AppDbContext>();
            var nodes = await db.ReviewNodeExecutions.AsNoTracking().Where(n => n.RunId == id).ToListAsync();
            var fanOut = nodes.Single(n => n.NodeId == "review" && n.ItemKey == null);
            var output = ReviewWalk.Output<FanOutOutput>(fanOut).ShouldNotBeNull();
            output.Groups.ShouldAllBe(g => g.Session == new ReviewerSessionUse(baseId, true, null) { Forked = true });
            (output.SessionResumed, output.SessionFallbacks).ShouldBe((3, 0));
            var chain = output.ForkChains.ShouldNotBeNull().ShouldHaveSingleItem();
            (chain.BaseSession, chain.BaseCacheWriteTokens, chain.BaseCostUsd, chain.Forks.Count).ShouldBe((baseId, 280_000L, 1.75m, 3));
            chain.Forks.ShouldAllBe(f => f.CacheReadTokens == 280_000 && !f.RewrotePack);

            fanOut.CostUsd.ShouldBe(1.75m, "the base call is the chain's, on the fan-out");
            nodes.Where(n => n.NodeId == "reviewer").ShouldAllBe(n => n.CostUsd == 0.20m, "each fork records only its own usage");
            var run = await db.ReviewRuns.AsNoTracking().SingleAsync(r => r.Id == id);
            run.CostUsd.ShouldBe(nodes.Sum(n => n.CostUsd), "the run's cost is the base's plus the forks' plus the other steps'");

            var collate = nodes.Single(n => n.NodeId == "collate" && n.ItemKey == null);
            collate.Summary.ShouldNotBeNull().ShouldContain($"Fork sessions: base {baseId[..8]} wrote 280,000 cache tokens ($1.75); ");
            collate.Summary.ShouldContain("read 280,000, wrote 600, 400 uncached");
            ReviewWalk.Output<CollateOutput>(collate).ShouldNotBeNull().ForkChains.ShouldNotBeNull().ShouldHaveSingleItem();
        }
        finally
        {
            factory.Reviewer.Respond = null;
            (policy.OwnGroupChecks, agents.Transport, reviewers.Session) = (ownChecks, transport, session);
        }
    }

    /// <summary>
    /// GitHub #342: a fork that cannot resume its base runs on its own with the whole pack (a session of its own, not a fork), while the
    /// other forks keep theirs; the fan-out and the collate summary count it.
    /// </summary>
    [Test]
    public async Task C342_a_fork_that_cannot_resume_its_base_runs_on_its_own_and_the_summary_counts_it()
    {
        const int number = 3421;
        factory.Host.Open(number, "Tidy the lease names", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.9, seed0004: 0.9, seed0006: 0.2);
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        var agents = factory.Services.GetRequiredService<IOptions<ReviewAgentSettings>>().Value;
        var reviewers = factory.Services.GetRequiredService<IOptions<ReviewReviewerSettings>>().Value;
        var (ownChecks, transport, session) = (policy.OwnGroupChecks, agents.Transport, reviewers.Session);
        factory.Reviewer.Respond = request => request.PrNumber == number && request is { GroupKey: "seed-0004", Session.Fork: true }
            ? throw new ReviewAgentRunnerException("Reviewer seed-0004 (Claude Code opus) failed: claude -p reported an error (exit 1): session is busy")
            : (ReviewAgentResult?)null;
        using var client = factory.CreateClient();
        try
        {
            policy.OwnGroupChecks = ["SEED-0002", "SEED-0004"];
            agents.Transport = ReviewAgentTransports.Cli;
            reviewers.Session = ReviewReviewerSettings.SessionFork;
            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var id = Guid.Parse((await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!);

            await WaitForGateAsync(client, id.ToString(), "MergeGate");
            var tried = factory.Reviewer.Requests.Where(r => r.RunId == id && r.GroupKey == "seed-0004").ToList();
            tried.Count.ShouldBe(2, "one failed fork, then the group on its own");
            var alone = tried[1].Session.ShouldNotBeNull();
            (alone.Fork, alone.Resume).ShouldBe((false, false), "a session of its own, sent the whole pack");
            alone.Id.ShouldNotBe(tried[0].Session!.Id);

            await using var reader = factory.Services.CreateAsyncScope();
            var db = reader.ServiceProvider.GetRequiredService<AppDbContext>();
            var nodes = await db.ReviewNodeExecutions.AsNoTracking().Where(n => n.RunId == id && n.ItemKey == null).ToListAsync();
            var output = ReviewWalk.Output<FanOutOutput>(nodes.Single(n => n.NodeId == "review")).ShouldNotBeNull();
            (output.SessionResumed, output.SessionFallbacks).ShouldBe((2, 1));
            var groups = output.Groups.ToDictionary(g => g.Key);
            groups["seed-0004"].Session.ShouldNotBeNull().Note.ShouldNotBeNull().ShouldStartWith(ReviewReviewerSessions.ForkNotePrefix);
            groups["correctness"].Session.ShouldNotBeNull().Forked.ShouldBe(true, "the other forks keep their base");
            var collate = nodes.Single(n => n.NodeId == "collate");
            collate.Summary.ShouldNotBeNull().ShouldContain("1 group ran on its own instead (one-shot)");
            ReviewWalk.Output<CollateOutput>(collate).ShouldNotBeNull().ForkFallbacks.ShouldBe(1);
        }
        finally
        {
            factory.Reviewer.Respond = null;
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
        factory.Reviewer.Respond = request => request.PrNumber == number && request.Session is { Resume: true }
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
