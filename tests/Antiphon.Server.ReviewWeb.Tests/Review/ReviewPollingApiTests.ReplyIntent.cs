using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewPollingApiTests
{
    /// <summary>
    /// GitHub #190: a correction-plus-rule reply on Antiphon's thread is classified by the decisions chain (scripted) as a wrong
    /// direction with a repo standing instruction, shown on the finding with its instruction, stored as a learn signal, and a
    /// person's correction of it is a learn signal of its own that names the one it corrects.
    /// </summary>
    [Test]
    public async Task A_reply_is_classified_by_the_decisions_chain_shown_on_the_finding_and_a_correction_is_a_signal()
    {
        const int number = 311;
        const string reply = "This is not temporary; only add this label when there is a reason, document the reason in a comment, "
            + "and make sure that is in a future check.";
        factory.Host.ContainsPullRequest = (target, candidate) => target.Repo == Repo && candidate is number;
        factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.2);
        factory.Decisions.Yes("applies_seed_0001", 0.9).Yes("applies_seed_0002", 0.6).Yes("applies_seed_0003", 0.05)
            .Yes("applies_seed_0004", 0.8).Yes("applies_seed_0005", 0.2).Yes("applies_seed_0006", 0.7).Yes("applies_seed_0007", 0.1);
        factory.Reviewer.Script(number, 1, MixedGroup,
            new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, "The lock is released before the flush completes",
                "The release runs while the save's flush is still pending."));
        using var client = factory.CreateClient();
        var poller = factory.Services.GetRequiredService<ReviewPoller>();

        await PassAsync(poller);
        var id = (await RunsByPrAsync(client, number))[number];
        await WaitForAsync(client, id, "AwaitingFixes", iterations: 1);
        factory.Decisions.Pick("reply_1_intent", "wrong_direction", DecisionQuestionKind.Choice).Yes("reply_1_standing", 0.9)
            .Pick("reply_1_scope", "repo", DecisionQuestionKind.Choice);
        factory.Host.Threads[number] =
        [
            new CodeHostReviewThread("T1", IsResolved: false, IsOutdated: false, "src/Lease.cs", 13,
            [
                new CodeHostThreadComment("c1", "antiphon-bot", "**F1** The lock is released", DateTime.UtcNow.AddMinutes(-3), null),
                new CodeHostThreadComment("702", "dana", reply, DateTime.UtcNow, null),
            ]),
        ];

        await PassAsync(poller);
        var f1 = await FindingAsync(client, id, "F1");
        f1.GetProperty("status").GetString().ShouldBe("Open", "a wrong direction keeps the finding open");
        var evt = f1.GetProperty("events").EnumerateArray().Single(e => e.GetProperty("actorLogin").GetString() == "dana");
        evt.GetProperty("action").GetString().ShouldBe("Reply");
        var intent = evt.GetProperty("intent");
        intent.GetProperty("outcome").GetString().ShouldBe("WrongDirection");
        intent.GetProperty("standingInstruction").GetBoolean().ShouldBeTrue();
        intent.GetProperty("scope").GetString().ShouldBe("Repo");
        intent.GetProperty("instruction").GetString().ShouldBe(reply);
        intent.GetProperty("classifier").GetString().ShouldBe("model");

        var eventId = evt.GetProperty("id").GetGuid();
        var findingId = f1.GetProperty("id").GetGuid();
        using var corrected = await client.PostAsJsonAsync($"/api/review-findings/{findingId}/events/{eventId}/intent",
            new { outcome = "StandingInstruction", standingInstruction = true, scope = "Path", scopePath = "deploy/**" });
        corrected.EnsureSuccessStatusCode();
        var shown = (await corrected.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("events").EnumerateArray()
            .Single(e => e.GetProperty("id").GetGuid() == eventId).GetProperty("intent");
        (shown.GetProperty("outcome").GetString(), shown.GetProperty("classifier").GetString(), shown.GetProperty("scopePath").GetString())
            .ShouldBe(("StandingInstruction", "user", "deploy/**"));
        shown.GetProperty("classified").GetProperty("outcome").GetString().ShouldBe("WrongDirection");
        (await FindingAsync(client, id, "F1")).GetProperty("events").EnumerateArray().Single(e => e.GetProperty("id").GetGuid() == eventId)
            .GetProperty("intent").GetProperty("classifier").GetString().ShouldBe("user", "the run page reads the correction");

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var signals = await scope.ServiceProvider.GetRequiredService<AppDbContext>().ReviewLearnSignals.AsNoTracking()
                .Where(s => s.FindingEventId == eventId).OrderBy(s => s.CreatedAt).ToListAsync();
            signals.Select(s => (s.Kind, s.Outcome, s.Classifier)).ShouldBe([
                ("reply-intent", ReviewReplyIntent.WrongDirection, "model"),
                ("reply-intent-correction", ReviewReplyIntent.StandingInstruction, "user"),
            ]);
            signals[1].CorrectsSignalId.ShouldBe(signals[0].Id);
            (signals[0].Repo, signals[0].PrNumber, signals[0].CheckId, signals[0].Scope)
                .ShouldBe((Repo, (int?)number, "SEED-0004", (ReviewInstructionScope?)ReviewInstructionScope.Repo));
        }

        using var notClassified = await client.PostAsJsonAsync($"/api/review-findings/{findingId}/events/{Guid.NewGuid()}/intent",
            new { outcome = "Other" });
        ((int)notClassified.StatusCode).ShouldBe(404);

        using var closed = await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" });
        closed.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// GitHub #382: "fixed" is recorded as fixed only when the reply names a commit of the pull request that changes the finding's
    /// file; the poll reads the commits from the code host. Another "fixed" waits for the fix check as a claim.
    /// </summary>
    [Test]
    public async Task GH382_a_fixed_reply_needs_a_commit_of_the_pull_request_that_changes_the_file()
    {
        const int number = 382;
        factory.Host.ContainsPullRequest = (target, candidate) => target.Repo == Repo && candidate is number;
        var pr = factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        pr.Commits.Add(new CodeHostCommit(HeadSha, [BaseSha], "Release the lease after the save"));
        pr.Ranges[(BaseSha, HeadSha)] = (Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.2);
        factory.Decisions.Yes("applies_seed_0001", 0.9).Yes("applies_seed_0002", 0.6).Yes("applies_seed_0003", 0.05)
            .Yes("applies_seed_0004", 0.8).Yes("applies_seed_0005", 0.2).Yes("applies_seed_0006", 0.7).Yes("applies_seed_0007", 0.1);
        factory.Reviewer.Script(number, 1, MixedGroup,
            new ScriptedFinding("SEED-0004", "major", 0.9, "src/Lease.cs", LeaseAnchor, "The lock is released before the flush completes",
                "The release runs while the save's flush is still pending."));
        using var client = factory.CreateClient();
        var poller = factory.Services.GetRequiredService<ReviewPoller>();

        await PassAsync(poller);
        var id = (await RunsByPrAsync(client, number))[number];
        await WaitForAsync(client, id, "AwaitingFixes", iterations: 1);
        var opening = new CodeHostThreadComment("c1", "antiphon-bot", "**F1** The lock is released", DateTime.UtcNow.AddMinutes(-3), null);
        var claim = new CodeHostThreadComment("721", "dana", "Fixed, thanks", DateTime.UtcNow.AddMinutes(-2), null);
        var backed = new CodeHostThreadComment("722", "dana", $"Fixed in {HeadSha[..8]}", DateTime.UtcNow.AddMinutes(-1), null);
        factory.Host.Threads[number] = [new CodeHostReviewThread("T1", IsResolved: false, IsOutdated: false, "src/Lease.cs", 13, [opening, claim, backed])];

        await PassAsync(poller);
        var f1 = await FindingAsync(client, id, "F1");
        f1.GetProperty("status").GetString().ShouldBe("WillFix");
        var replies = f1.GetProperty("events").EnumerateArray().Where(e => e.GetProperty("actorLogin").GetString() == "dana").ToList();
        replies.Select(e => (e.GetProperty("action").GetString(), e.GetProperty("intent").GetProperty("outcome").GetString()))
            .ShouldBe([("Reply", "FixClaimed"), ("Fixed", "Fixed")]);
        replies[0].GetProperty("intent").GetProperty("pick").GetString().ShouldBe("Fixed");
        replies[1].GetProperty("intent").GetProperty("note").GetString()!.ShouldContain("changes `src/Lease.cs`");

        using var closed = await client.PostAsJsonAsync($"/api/review-runs/{id}/close", new { reason = "test done" });
        closed.EnsureSuccessStatusCode();
    }

    private static async Task<JsonElement> FindingAsync(HttpClient client, string id, string key) =>
        (await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/findings")).GetProperty("items").EnumerateArray()
            .Single(f => f.GetProperty("key").GetString() == key);
}
