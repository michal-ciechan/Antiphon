using System.Net;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #371: with <c>SmallPushLines</c> set, a small push after a person's approval is reviewed and the approval stands at the new head;
/// small pushes add up, and past the limit the person is asked again with the reason. Off, any push asks again as before.
/// </summary>
public sealed partial class ReviewEndToEndApiTests
{
    [Test]
    public async Task A_small_push_keeps_a_persons_approval_and_small_pushes_add_up()
    {
        const int number = 3710;
        var pr = OpenContractPr(number);
        var third = new string('4', 40);
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        var (posts, lines) = (policy.GateApprovePostsReview, policy.SmallPushLines);
        using var client = factory.CreateClient();
        try
        {
            (policy.GateApprovePostsReview, policy.SmallPushLines) = (ReviewGateApprovalReview.Review, 3);
            var id = await StartRunAsync(client, number);
            var first = await WaitForGateAsync(client, id, "ApprovalGate");
            first.GetProperty("smallPushLines").GetInt32().ShouldBe(3, "the page can say what an approval covers");
            await DecideAsync(client, OpenGate(first, "ApprovalGate"), "lee");
            await WaitForGateAsync(client, id, "MergeGate");

            pr.Commits.AddRange([new(BaseSha, [], "Base"), new(HeadSha, [BaseSha], "Release the lease"), new(FixedHeadSha, [HeadSha], "Say why")]);
            PushLines(pr, HeadSha, FixedHeadSha, 1, before: 0);
            (await client.PostAsync($"/api/review-runs/{id}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
            var kept = await WaitForMergeGateAtAsync(client, id, 2);
            var gate = LastApproval(kept);
            (gate.GetProperty("decidedBy").GetString(), gate.GetProperty("decision").GetString()).ShouldBe(("lee", "Approve"));
            var note = gate.GetProperty("earlierApproval");
            (note.GetProperty("action").GetString(), note.GetProperty("approvedHead").GetString(), note.GetProperty("lines").GetInt32())
                .ShouldBe(("kept", HeadSha, 1));
            var status = pr.Status("antiphon/approval", FixedHeadSha).ShouldNotBeNull();
            (status.State, status.Description).ShouldBe((CodeHostStatusState.Success, $"Approved by lee (kept from {HeadSha[..7]})"));
            pr.Read(p => p.Approvals.ToList()).ShouldBe([HeadSha, FixedHeadSha], "GitHub needs the approving review at the new head too");
            pr.Read(p => p.ConversationReplies.Last()).ShouldContain("1 line changed since, and up to 3 keep an approval");

            pr.Commits.Add(new(third, [FixedHeadSha], "Rework it"));
            PushLines(pr, FixedHeadSha, third, 3, before: 1);
            (await client.PostAsync($"/api/review-runs/{id}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
            var asked = OpenGate(await WaitForGateAsync(client, id, "ApprovalGate"), "ApprovalGate");
            asked.GetProperty("earlierApproval").GetProperty("action").GetString().ShouldBe("withdrawn");
            Reasons(asked).ShouldContain($"the approval by lee at {HeadSha[..7]} no longer covers this change: 4 lines changed since, and up to 3 keep an approval");
            pr.Status("antiphon/approval", third).ShouldNotBeNull().State.ShouldBe(CodeHostStatusState.Pending);
        }
        finally
        {
            (policy.GateApprovePostsReview, policy.SmallPushLines) = (posts, lines);
        }
    }

    [Test]
    public async Task Without_the_rule_any_push_asks_a_person_again()
    {
        const int number = 3711;
        var pr = OpenContractPr(number);
        using var client = factory.CreateClient();
        var id = await StartRunAsync(client, number);
        var first = await WaitForGateAsync(client, id, "ApprovalGate");
        first.GetProperty("smallPushLines").ValueKind.ShouldBe(JsonValueKind.Null);
        await DecideAsync(client, OpenGate(first, "ApprovalGate"), "lee");
        await WaitForGateAsync(client, id, "MergeGate");
        pr.Commits.AddRange([new(BaseSha, [], "Base"), new(HeadSha, [BaseSha], "Release the lease"), new(FixedHeadSha, [HeadSha], "Say why")]);
        PushLines(pr, HeadSha, FixedHeadSha, 1, before: 0);
        (await client.PostAsync($"/api/review-runs/{id}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);

        var asked = OpenGate(await WaitForGateAsync(client, id, "ApprovalGate"), "ApprovalGate");
        asked.GetProperty("earlierApproval").ValueKind.ShouldBe(JsonValueKind.Null);
        Reasons(asked).ShouldNotContain(r => r!.Contains("no longer covers"));
    }

    /// <summary>A push that adds <paramref name="count"/> comment lines to the new test file, after the <paramref name="before"/> earlier ones.</summary>
    private static void PushLines(ScriptedPr pr, string from, string to, int count, int before)
    {
        static string Comments(int first, int count) => string.Concat(Enumerable.Range(first, count).Select(i => $"+// note {i}\n"));
        IReadOnlyList<CodeHostChangedFile> files = [Files[0], Files[1] with { Additions = 2 + before + count }];
        lock (pr)
        {
            pr.Heads[from] = (pr.Files, pr.Diff);
            pr.Ranges[(from, to)] = ([new("tests/LeaseTests.cs", CodeHostFileStatus.Modified, count, 0)],
                $"diff --git a/tests/LeaseTests.cs b/tests/LeaseTests.cs\n--- a/tests/LeaseTests.cs\n+++ b/tests/LeaseTests.cs\n@@ -{2 + before},1 +{2 + before},{1 + count} @@\n"
                + $" {(before == 0 ? "public class LeaseTests { }" : $"// note {before - 1}")}\n" + Comments(before, count));
            pr.Diff = Diff.Replace("@@ -0,0 +1,2 @@", $"@@ -0,0 +1,{2 + before + count} @@").TrimEnd('\n') + "\n" + Comments(0, before + count);
            pr.Files = files;
            pr.HeadSha = to;
        }
    }

    private static JsonElement LastApproval(JsonElement run) => run.GetProperty("gates").EnumerateArray()
        .Where(g => g.GetProperty("kind").GetString() == "ApprovalGate").MaxBy(g => g.GetProperty("openedAt").GetDateTime());

    private static async Task<JsonElement> WaitForMergeGateAtAsync(HttpClient client, string id, int round)
    {
        for (var tries = 0; ; tries++)
        {
            var run = await WaitForGateAsync(client, id, "MergeGate");
            if (run.GetProperty("round").GetInt32() == round)
                return run;
            if (tries > 200)
                throw new TimeoutException($"Run {id} did not reach the merge gate of round {round}.");
            await Task.Delay(100);
        }
    }
}
