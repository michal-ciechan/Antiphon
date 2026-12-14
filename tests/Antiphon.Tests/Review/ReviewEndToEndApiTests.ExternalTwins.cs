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
    private const string HumanThreadUrl = "https://github.example/acme/widgets/pull/262#discussion_r9262";

    /// <summary>
    /// GitHub #262: a person's thread on line 13 opened before round one. The run's reviewer finds the same defect there: it is not
    /// posted as a second thread, findings/dropped names the person's thread, and the publish summary says it was also raised by
    /// them. With ExternalTwin reply, Antiphon's evidence goes on that thread as a reply. The thread sync then imports the person's
    /// thread, so the run holds one open finding for the defect.
    /// </summary>
    [Test]
    [Arguments("drop")]
    [Arguments("reply")]
    public async Task A_defect_another_reviewer_raised_before_round_one_gets_no_second_thread(string mode)
    {
        var number = mode == "drop" ? 2620 : 2621;
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Host.Threads[number] =
        [
            new CodeHostReviewThread("T9262", IsResolved: false, IsOutdated: false, "src/Lease.cs", 13,
                [new CodeHostThreadComment("9262", "erin", "The lease is released before the save completes.\nThe write can be lost.",
                    DateTime.UtcNow.AddMinutes(-8), HumanThreadUrl)]),
        ];
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.6, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Lease released before the save completes",
                "SaveChangesAsync can still be running when the lock is released."),
            new ScriptedFinding("SEED-0002", "major", 0.9, "src/Lease.cs", TryAnchor, "A timer callback can observe a disposed cache", "The cache is closed."));
        var policy = factory.Services.GetRequiredService<IOptions<ReviewPolicySettings>>().Value;
        using var client = factory.CreateClient();
        try
        {
            policy.ExternalTwin = mode;
            var id = await StartAsync(client, "acme/widgets", number);
            var run = await WaitForAsync(client, id, "AwaitingFixes");

            var comments = pr.Read(p => p.Reviews.SelectMany(r => r.Comments).ToList());
            comments.ShouldHaveSingleItem("only the unrelated finding is posted").Body.ShouldContain("A timer callback can observe a disposed cache");
            comments.ShouldNotContain(c => c.Line == 13);
            var dropped = (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/findings/dropped")).GetProperty("items")
                .EnumerateArray().Select(d => d.GetProperty("reason").GetString()!).ToList();
            dropped.ShouldContain(r => r.StartsWith($"duplicate of an external thread {HumanThreadUrl} (raised by @erin at src/Lease.cs:13", StringComparison.Ordinal));
            Node(run, 1, "publish").GetProperty("summary").GetString()!.ShouldContain(
                "Not posted, already raised on the PR by other reviewers (GitHub #262): Lease released before the save completes (also raised by @erin at src/Lease.cs:13)");

            var replies = pr.Read(p => p.Replies.Where(r => r.CommentId == "9262").ToList());
            if (mode == "reply")
            {
                var reply = replies.ShouldHaveSingleItem();
                reply.Body.ShouldStartWith("Antiphon's review found the same defect (major, check SEED-0001), so it is not opening a second thread:");
                reply.Body.ShouldContain("SaveChangesAsync can still be running when the lock is released.");
            }
            else
            {
                replies.ShouldBeEmpty();
            }

            (await client.PostAsync($"/api/review-runs/{id}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
            var findings = await FindingsAsync(client, id);
            var open = findings.Values.Where(f => f.GetProperty("filePath").GetString() == "src/Lease.cs" && f.GetProperty("lineStart").GetInt32() == 13
                && f.GetProperty("status").GetString() == "Open").ToList();
            open.ShouldHaveSingleItem("one open finding for the defect").GetProperty("checkId").GetString().ShouldBe("external:erin");
            (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}")).GetProperty("foundByOthers").GetInt32().ShouldBe(1);
        }
        finally
        {
            policy.ExternalTwin = "drop";
        }
    }
}
