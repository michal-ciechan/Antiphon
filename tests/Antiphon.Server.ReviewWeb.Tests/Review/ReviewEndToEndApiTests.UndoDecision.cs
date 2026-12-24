using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>
    /// GitHub #370: undoing an approval opens its gate again in the same round, takes the approval back on the code host and says so on the
    /// PR; it can be approved again, and once the PR merged nothing can be undone.
    /// </summary>
    [Test]
    public async Task An_approval_can_be_undone_until_the_pull_request_is_merged()
    {
        const int number = 3700;
        var pr = OpenContractPr(number);
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        var configured = policy.GateApprovePostsReview;
        using var client = factory.CreateClient();
        try
        {
            policy.GateApprovePostsReview = ReviewGateApprovalReview.Review;
            var id = await StartRunAsync(client, number);
            var first = OpenGate(await WaitForGateAsync(client, id, "ApprovalGate"), "ApprovalGate");
            (await UndoAsync(client, first, "lee")).Code.ShouldBe("review_gate_cannot_undo", "nothing is decided yet");
            await DecideAsync(client, first, "lee");
            var approved = await WaitForGateAsync(client, id, "MergeGate");
            Gate(approved, first).GetProperty("canUndo").GetBoolean().ShouldBeTrue();
            pr.Read(p => p.Approvals.Count).ShouldBe(1);
            (await UndoAsync(client, first, pr.Author)).Status.ShouldBe(HttpStatusCode.Forbidden, "the author does not decide");
            (await UndoAsync(client, OpenGate(approved, "MergeGate"), "lee")).Code.ShouldBe("review_gate_cannot_undo");

            (await UndoAsync(client, first, "kim")).Status.ShouldBe(HttpStatusCode.OK);
            var again = await WaitForGateAsync(client, id, "ApprovalGate");
            var second = OpenGate(again, "ApprovalGate");
            second.GetProperty("id").GetString().ShouldNotBe(first.GetProperty("id").GetString());
            Reasons(second).ShouldBe(Reasons(first));
            again.GetProperty("round").GetInt32().ShouldBe(approved.GetProperty("round").GetInt32(), "the same round");
            again.GetProperty("gates").EnumerateArray().ShouldNotContain(g => IsOpen(g, "MergeGate"));
            var undone = Gate(again, first);
            (undone.GetProperty("decidedBy").GetString(), undone.GetProperty("undoneBy").GetString(), undone.GetProperty("canUndo").GetBoolean())
                .ShouldBe(("lee", "kim", false));
            pr.Status("antiphon/approval", HeadSha).ShouldNotBeNull().State.ShouldBe(CodeHostStatusState.Pending);
            pr.Read(p => p.Approvals.Count).ShouldBe(0, "the bot's approving review is dismissed");
            pr.Read(p => p.Dismissals.ShouldHaveSingleItem()).ShouldBe((HeadSha, "kim undid the approval in Antiphon."));
            pr.Read(p => p.ConversationReplies.Last()).ShouldContain("kim undid the approval by lee");
            (await UndoAsync(client, first, "lee")).Code.ShouldBe("review_gate_cannot_undo", "it is undone already");

            await DecideAsync(client, second, "lee");
            await WaitForGateAsync(client, id, "MergeGate");
            pr.Read(p => p.Approvals.ToList()).ShouldBe([HeadSha], "approved again, once");
            pr.Status("antiphon/approval", HeadSha).ShouldNotBeNull().State.ShouldBe(CodeHostStatusState.Success);

            // The run has not heard of the merge yet: the code host is asked before anything changes.
            lock (pr)
                pr.State = CodeHostPullRequestState.Merged;
            (await UndoAsync(client, second, "lee")).Code.ShouldBe("review_gate_cannot_undo");
            pr.Read(p => p.Dismissals.Count).ShouldBe(1);
        }
        finally
        {
            policy.GateApprovePostsReview = configured;
        }
    }

    private static JsonElement Gate(JsonElement run, JsonElement gate) =>
        run.GetProperty("gates").EnumerateArray().Single(g => g.GetProperty("id").GetString() == gate.GetProperty("id").GetString());

    private static List<string?> Reasons(JsonElement gate) => gate.GetProperty("reasons").EnumerateArray().Select(r => r.GetString()).ToList();

    private static async Task<(HttpStatusCode Status, string? Code)> UndoAsync(HttpClient client, JsonElement gate, string by)
    {
        using var request = Request(HttpMethod.Post, $"/api/review-gates/{gate.GetProperty("id").GetString()}/undo", by, new { });
        using var response = await client.SendAsync(request);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return (response.StatusCode, body.TryGetProperty("code", out var code) ? code.GetString() : null);
    }
}
