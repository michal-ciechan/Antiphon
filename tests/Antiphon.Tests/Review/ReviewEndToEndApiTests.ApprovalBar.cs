using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    private const string AdviceTitle = "The released flag is set after the release";

    /// <summary>
    /// GitHub #91 end to end through the real steps: with <c>Approval: BlockAtLeast major</c>, round 1 posts a minor inline,
    /// the run routes clean, the bot approves over it naming it as advice, and <c>antiphon/review</c> is Success.
    /// </summary>
    [Test]
    public async Task A_minor_below_the_approval_bar_is_posted_and_the_bot_approves_over_it_as_advice()
    {
        const int number = 2340;
        var pr = OpenMinorPr(number);
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        using var client = factory.CreateClient();
        try
        {
            policy.Approval = new() { BlockAtLeast = "major" };
            var id = await StartAsync(client, "acme/widgets", number);
            var run = await WaitForGateAsync(client, id, "MergeGate");

            pr.Read(p => p.Reviews.ShouldHaveSingleItem().Comments.ShouldHaveSingleItem()).Body.ShouldContain(AdviceTitle);
            Node(run, 1, "route").GetProperty("outcome").GetString().ShouldBe("clean");
            Node(run, 1, "bot-approve").GetProperty("summary").GetString()!.ShouldContain("approved over advice: F1 minor");
            pr.Read(p => p.Approvals.ToList()).ShouldBe([HeadSha]);
            var body = pr.Read(p => p.ApprovalBodies.ShouldHaveSingleItem());
            body.ShouldEndWith(
                "Approved over these open findings, below the approval bar (advice, not blocking):\n- F1 minor · `src/Lease.cs:14`: " + AdviceTitle);
            // GitHub #198: the default structured rationale names the reviewed change, its checks, the gate rules and the advice.
            body.ShouldStartWith("Approved by Antiphon: round 1 is clean and no rule needs a human.\n\n<details>\n<summary>Why Antiphon approved: ");
            body.ShouldContain("checks passed · no human-gate rule fired</summary>");
            body.ShouldContain("): none fired: no earlier round needed a person; no human&#45;required category; contract ");
            body.ShouldContain("- **Advice:** approved over 1 open finding below the approval bar (F1 minor), listed above\n");
            var status = pr.Status("antiphon/review", HeadSha).ShouldNotBeNull();
            (status.State, status.Description).ShouldBe((CodeHostStatusState.Success, "No findings above the bar"));
            (await FindingsAsync(client, id))["F1"].GetProperty("status").GetString().ShouldBe("Open");
        }
        finally
        {
            policy.Approval = null;
        }
    }

    /// <summary>
    /// GitHub #91: the repo's own approval bar wins over the instance's in route, publish and bot-approve (a repo override of
    /// minor blocks the same minor), and an unparseable <c>BlockAtLeast</c> fails safe: everything blocks.
    /// </summary>
    [Test]
    public async Task A_repo_approval_bar_of_minor_or_an_unparseable_one_blocks_the_minor()
    {
        const string strictRepo = "acme/strictapproval";
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        using var client = factory.CreateClient();
        try
        {
            policy.Approval = new() { BlockAtLeast = "major" };
            policy.Repos[strictRepo] = new() { Approval = new() { BlockAtLeast = "minor" } };
            var strict = OpenMinorPr(2341);
            var id = await StartAsync(client, strictRepo, 2341);
            await AssertBlockedAsync(client, id, strict);

            policy.Approval = new() { BlockAtLeast = "not-a-severity" };
            var garbled = OpenMinorPr(2342);
            id = await StartAsync(client, "acme/widgets", 2342);
            await AssertBlockedAsync(client, id, garbled);
        }
        finally
        {
            policy.Approval = null;
            policy.Repos.Remove(strictRepo);
        }

        async Task AssertBlockedAsync(HttpClient http, string runId, ScriptedPr pr)
        {
            var run = await WaitForAsync(http, runId, "AwaitingFixes");
            Node(run, 1, "route").GetProperty("outcome").GetString().ShouldBe("findings");
            pr.Read(p => p.Approvals.Count).ShouldBe(0);
            var status = pr.Status("antiphon/review", HeadSha).ShouldNotBeNull();
            (status.State, status.Description).ShouldBe((CodeHostStatusState.Failure, "1 findings (1 minor)"));
        }
    }

    /// <summary>
    /// GitHub #249 end to end: with <c>Approval: BlockAtLeast none</c> an open blocker is still posted, the run routes clean (the
    /// round summary says no finding blocks approval), and the bot approves over the blocker as advice, saying why.
    /// </summary>
    [Test]
    public async Task With_the_approval_bar_none_the_bot_approves_over_an_open_blocker_as_advice()
    {
        const int number = 2343;
        var pr = OpenMinorPr(number, "blocker");
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        using var client = factory.CreateClient();
        try
        {
            policy.Approval = new() { BlockAtLeast = "none" };
            var id = await StartAsync(client, "acme/widgets", number);
            var run = await WaitForGateAsync(client, id, "MergeGate");

            pr.Read(p => p.Reviews.ShouldHaveSingleItem().Comments.ShouldHaveSingleItem()).Body.ShouldContain(AdviceTitle);
            Node(run, 1, "route").GetProperty("outcome").GetString().ShouldBe("clean");
            Node(run, 1, "route").GetProperty("summary").GetString()!.ShouldContain("no finding blocks approval (approval.blockAtLeast: none)");
            pr.Read(p => p.Approvals.ToList()).ShouldBe([HeadSha]);
            var body = pr.Read(p => p.ApprovalBodies.ShouldHaveSingleItem());
            body.ShouldEndWith("No finding blocks approval here (approval.blockAtLeast: none). Approved over these open findings (advice):\n"
                + "- F1 blocker · `src/Lease.cs:14`: " + AdviceTitle);
            body.ShouldContain("- **Advice:** approved over 1 open finding as advice, since approval.blockAtLeast is none (F1 blocker), listed above\n");
            (await FindingsAsync(client, id))["F1"].GetProperty("status").GetString().ShouldBe("Open");
        }
        finally
        {
            policy.Approval = null;
        }
    }

    private ScriptedPr OpenMinorPr(int number, string severity = "minor")
    {
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", severity, 0.9, "src/Lease.cs", "_released = true;", AdviceTitle, "Set it before the release."));
        return pr;
    }

    private static async Task<string> StartAsync(HttpClient client, string repo, int number)
    {
        using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo, prNumber = number });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        return (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
    }
}
