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

    /// <summary>
    /// CARD-2489 D-1: a person's short thread ("released?") on line 13 before round one, and the run's reviewer finds a blocker
    /// there. The blocker is not dropped as the thread's twin: it is stored as an open Antiphon finding flagged as also raised, kept
    /// out of an inline thread of its own (the summary lists it), and the review status fails. The thread sync then links the
    /// person's thread to it instead of importing a never-blocking minor external finding.
    /// </summary>
    [Test]
    public async Task C2489_A_blocker_near_a_short_external_thread_is_kept_and_the_status_fails()
    {
        const int number = 24890;
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Host.Threads[number] =
        [
            new CodeHostReviewThread("T24890", IsResolved: false, IsOutdated: false, "src/Lease.cs", 13,
                [new CodeHostThreadComment("24890", "erin", "released?", DateTime.UtcNow.AddMinutes(-8), HumanThreadUrl + "0")]),
        ];
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "blocker", 0.9, "src/Lease.cs", LeaseAnchor, "Lease released before the save completes",
                "SaveChangesAsync can still be running when the lock is released."));
        using var client = factory.CreateClient();

        var id = await StartAsync(client, "acme/widgets", number);
        await WaitForAsync(client, id, "AwaitingFixes");

        var status = pr.Status("antiphon/review", HeadSha).ShouldNotBeNull();
        (status.State, status.Description).ShouldBe((CodeHostStatusState.Failure, "1 findings (1 blocker)"));
        pr.Read(p => p.Reviews.SelectMany(r => r.Comments).ToList()).ShouldNotContain(c => c.Line == 13, "no second thread on the person's line");
        var dropped = (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/findings/dropped")).GetProperty("items")
            .EnumerateArray().Select(d => d.GetProperty("reason").GetString()!).ToList();
        dropped.ShouldNotContain(r => r.StartsWith("duplicate of an external thread", StringComparison.Ordinal));
        var blocker = (await FindingsAsync(client, id)).Values.ShouldHaveSingleItem("the blocker is stored");
        (blocker.GetProperty("checkId").GetString(), blocker.GetProperty("severity").GetString(), blocker.GetProperty("status").GetString(),
            blocker.GetProperty("lineStart").GetInt32()).ShouldBe(("SEED-0001", "Blocker", "Open", 13));
        blocker.GetProperty("flags").EnumerateArray().Select(f => f.GetString()).ShouldContain("also-raised");

        (await client.PostAsync($"/api/review-runs/{id}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var findings = await FindingsAsync(client, id);
        findings.Values.ShouldNotContain(f => f.GetProperty("checkId").GetString() == "external:erin" && f.GetProperty("status").GetString() == "Open",
            "the person's thread is linked to the blocker, not imported as a minor");
        findings.Values.Single(f => f.GetProperty("checkId").GetString() == "SEED-0001").GetProperty("status").GetString().ShouldBe("Open");
    }

    /// <summary>
    /// CARD-2489 D-1 (Review 36291e94): round one drops a major as the twin of a person's thread ("released?", line 13), and the
    /// refresh imports that thread as a Minor external finding. In "deferred" the author then defers that imported finding. After a
    /// push, round two finds the same defect as a blocker one line away. The CARD-2202 open-twin (or GitHub #268 deferred-twin) near
    /// rule must not drop it for the imported thread: the blocker is stored, flagged also raised, and the status counts it.
    /// </summary>
    [Test]
    [Arguments("open")]
    [Arguments("deferred")]
    public async Task C2489_A_later_round_blocker_near_an_imported_external_thread_is_kept(string twin)
    {
        var number = twin == "open" ? 24891 : 24892;
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Host.Threads[number] =
        [
            new CodeHostReviewThread($"T{number}", IsResolved: false, IsOutdated: false, "src/Lease.cs", 13,
                [new CodeHostThreadComment($"{number}", "erin", "released?", DateTime.UtcNow.AddMinutes(-8), HumanThreadUrl + number)]),
        ];
        factory.Decisions.Categorise(externalContract: 0.1).Yes("still_present_f1", 0.9).Yes("still_present_f2", 0.9);
        Applies(seed0001: 0.9, seed0002: 0.6, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Lease released before the save completes", "Round one."),
            new ScriptedFinding("SEED-0002", "major", 0.9, "tests/LeaseTests.cs", TestsAnchor, "The lease test asserts nothing", "Unrelated."));
        factory.Reviewer.Script(number, 2, "correctness",
            new ScriptedFinding("SEED-0001", "blocker", 0.95, "src/Lease.cs", TryAnchor, "Lease released before the save completes",
                "Round two: SaveChangesAsync can still be running when the lock is released."));
        using var client = factory.CreateClient();

        var id = await StartAsync(client, "acme/widgets", number);
        await WaitForAsync(client, id, "AwaitingFixes");
        (await client.PostAsync($"/api/review-runs/{id}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var imported = (await FindingsAsync(client, id)).Single(f => f.Value.GetProperty("checkId").GetString() == "external:erin");
        (imported.Value.GetProperty("severity").GetString(), imported.Value.GetProperty("status").GetString()).ShouldBe(("Minor", "Open"));
        if (twin == "deferred")
        {
            using var defer = Request(HttpMethod.Post, $"/api/review-findings/{imported.Value.GetProperty("id").GetString()}/responses", "dana",
                new { action = "Defer", text = "Later." });
            using var deferred = await client.SendAsync(defer);
            deferred.StatusCode.ShouldBe(HttpStatusCode.OK, await deferred.Content.ReadAsStringAsync());
        }

        pr.Push(FixedHeadSha, [new("src/Lease.cs", CodeHostFileStatus.Modified, 1, 1)], FixDiff);
        (await client.PostAsync($"/api/review-runs/{id}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        await WaitForNodeAsync(client, id, 2, "publish");

        var dropped = (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/findings/dropped")).GetProperty("items").EnumerateArray()
            .Where(d => d.GetProperty("iteration").GetInt32() == 2).Select(d => d.GetProperty("reason").GetString()!).ToList();
        dropped.ShouldNotContain(r => r.Contains($"finding {imported.Key}", StringComparison.Ordinal), "the blocker is not dropped for the imported thread");
        var blocker = (await FindingsAsync(client, id)).Values.Where(f => f.GetProperty("severity").GetString() == "Blocker").ShouldHaveSingleItem("the round-2 blocker is stored");
        (blocker.GetProperty("checkId").GetString(), blocker.GetProperty("status").GetString()).ShouldBe(("SEED-0001", "Open"));
        blocker.GetProperty("flags").EnumerateArray().Select(f => f.GetString()).ShouldContain("also-raised");
        var status = pr.Status("antiphon/review", FixedHeadSha).ShouldNotBeNull();
        status.State.ShouldBe(CodeHostStatusState.Failure);
        status.Description.ShouldNotBeNull().ShouldContain("1 blocker");
    }
}
