using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #387: eval cases that test the reply classifier, end to end.</summary>
public partial class ReviewEndToEndApiTests
{
    private const string PromiseReply = "Sure, that will be in the next push.";
    private const string FixedWording = "the change is in a commit already, not promised for later";

    // Reads a promise as a fix until the option's own text says a promise is not one.
    private static DecisionAnswer? ReadByWording(DecisionRequest request, DecisionQuestion question)
    {
        if (question.Name.StartsWith("reply_", StringComparison.Ordinal) && question.Name.EndsWith("_intent", StringComparison.Ordinal))
        {
            var worded = question.Options.Any(o => o is { Value: "fixed", Description: FixedWording });
            return new DecisionAnswer(question.Name, question.Kind, worded ? "will_fix" : "fixed", worded ? 0.9 : 0.6, null, false);
        }

        if (question.Name.StartsWith("reply_", StringComparison.Ordinal) && question.Name.EndsWith("_scope", StringComparison.Ordinal))
            return new DecisionAnswer(question.Name, question.Kind, "pr", 0.9, null, false);
        return question.Name.EndsWith("_standing", StringComparison.Ordinal)
            ? new DecisionAnswer(question.Name, question.Kind, "no", 0.9, new Dictionary<string, double> { ["yes"] = 0.1, ["no"] = 0.9 }, false) : null;
    }

    [Test]
    public async Task Another_option_wording_is_compared_on_reply_cases_beside_a_review_case_without_reading_a_pull_request()
    {
        const int number = 9387;
        factory.Host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Decisions.Answering = ReadByWording;
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Released before the save", "The lease is released early."));
        using var client = factory.CreateClient();
        using var root = new EvalRoot(EvalSettings);
        // The pull request of the reply case does not exist on the host: nothing may ask for it.
        root.Write("wording", "promise", $"""
            host: GitHub
            repo: acme/not-there
            replyIntent:
              finding: {"{"} key: F1, file: src/Lease.cs, line: 12, title: Released before the save, body: The lease is released early. {"}"}
              replies:
                - author: dana
                  role: author
                  body: {PromiseReply}
                  outcomeIn: [will_fix]
            """);
        root.Write("wording", "lease", $"""
            host: GitHub
            repo: acme/widgets
            prNumber: {number}
            expect:
              mustFind:
                - file: src/Lease.cs
                  phrases: [released before the save]
            """);
        using (var created = await client.PostAsJsonAsync("/api/review-evals/variants",
                   new { name = "worded", policyOverrides = new { replyIntent = new { options = new { @fixed = FixedWording } } } }))
            created.StatusCode.ShouldBe(HttpStatusCode.OK, await created.Content.ReadAsStringAsync());

        async Task<(string Id, JsonElement Score)> RunAsync(object request)
        {
            using var start = await client.PostAsJsonAsync("/api/review-evals/runs", request);
            start.StatusCode.ShouldBe(HttpStatusCode.Accepted, await start.Content.ReadAsStringAsync());
            var body = await start.Content.ReadFromJsonAsync<JsonElement>();
            body.GetProperty("cases").EnumerateArray().Where(c => c.GetProperty("case").GetString() == "promise")
                .ShouldAllBe(c => c.GetProperty("runId").ValueKind == JsonValueKind.Null);
            var id = body.GetProperty("evalId").GetString()!;
            return (id, await ScoreWhenSettledAsync(client, $"/api/review-evals/runs/{id}"));
        }

        var (baselineId, baseline) = await RunAsync(new { suite = "wording" });
        var (wordedId, worded) = await RunAsync(new { suite = "wording", variant = "worded", repeats = 2 });

        static JsonElement Promise(JsonElement score) => score.GetProperty("cases").EnumerateArray().Single(c => c.GetProperty("case").GetString() == "promise");
        Promise(baseline).GetProperty("checks").EnumerateArray().Single(c => c.GetProperty("expectation").GetString() == "reply 1 (dana) means will_fix")
            .GetProperty("detail").GetString()!.ShouldStartWith("read as fixed at p=0.60");
        (baseline.GetProperty("passed").GetInt32(), worded.GetProperty("passed").GetInt32()).ShouldBe((1, 2), $"{baseline}\n{worded}");
        var figures = baseline.GetProperty("replyIntent");
        (figures.GetProperty("judged").GetInt32(), figures.GetProperty("right").GetInt32(), figures.GetProperty("wrongCloses").GetInt32(), figures.GetProperty("calls").GetInt32())
            .ShouldBe((1, 0, 1, 1));
        figures.GetProperty("costUsd").GetDecimal().ShouldBeGreaterThan(0);

        // One A/B: accuracy, wrong closes and confusion per variant, the repeats as mean and range.
        var comparison = await client.GetFromJsonAsync<JsonElement>($"/api/review-evals/compare?evals={baselineId},{wordedId}");
        var stats = comparison.GetProperty("columns").EnumerateArray().Select(c => c.GetProperty("replyIntent")).ToList();
        stats.Select(s => s.GetProperty("accuracy").GetProperty("mean").GetDouble()).ShouldBe([0.0, 1.0]);
        stats.Select(s => s.GetProperty("wrongCloses").GetProperty("mean").GetDouble()).ShouldBe([1.0, 0.0]);
        stats[1].GetProperty("accuracy").GetProperty("n").GetInt32().ShouldBe(2);
        stats[1].GetProperty("confusion").EnumerateArray().Single().GetProperty("count").GetInt32().ShouldBe(2);

        // The trace diff and the artifact bundle hold review runs only.
        (await client.GetFromJsonAsync<JsonElement>($"/api/review-evals/compare/trace-diff?evals={baselineId},{wordedId}"))
            .GetProperty("cases").EnumerateArray().Single().GetProperty("case").GetString().ShouldBe("lease");
        (await client.GetFromJsonAsync<JsonElement>("/api/review-evals/runs?suite=wording")).EnumerateArray()
            .Single(e => e.GetProperty("evalId").GetString() == wordedId).GetProperty("runs").GetInt32().ShouldBe(4);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.ReviewRuns.CountAsync(r => r.EvalCase == "promise")).ShouldBe(0, "a reply case makes no review run");
            var rows = await db.ReviewEvalReplyRuns.AsNoTracking().Where(r => r.EvalId == wordedId).ToListAsync();
            rows.ShouldAllBe(r => r.Status == ReviewRunStatus.Closed && r.SettingsJson.Contains(FixedWording));
        }

        using var noChain = await client.PostAsJsonAsync("/api/review-evals/runs",
            new { suite = "wording", policyOverrides = new { replyIntent = new { chain = "no-such-chain" } } });
        noChain.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        (await client.DeleteAsync("/api/review-evals/variants/worded")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    [Test]
    public async Task A_corrected_reading_becomes_a_reply_case_and_an_unchanged_one_is_left_as_edited()
    {
        using var root = new EvalRoot(EvalSettings);
        var (now, eventId) = (DateTime.UtcNow, Guid.NewGuid());
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var finding = new ReviewFinding
        {
            Id = Guid.NewGuid(), Key = "F1", FilePath = "src/Lease.cs", LineStart = 12, Title = "Released early", Body = "why", CreatedAt = now, UpdatedAt = now,
        };
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(), StartedAt = now, UpdatedAt = now, DryRun = true, Status = ReviewRunStatus.Closed, Stage = ReviewStage.Done,
            Subject = new ReviewSubject { Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = "acme/widgets", PrNumber = 9388, AuthorLogin = "dana", CreatedAt = now },
            Findings = [finding],
        };
        db.ReviewRuns.Add(run);
        db.ReviewFindingEvents.Add(new ReviewFindingEvent { Id = eventId, FindingId = finding.Id, ActorLogin = "dana", Action = ReviewFindingAction.Reply, Text = PromiseReply, CreatedAt = now });
        await db.SaveChangesAsync();
        ReviewLearnSignal Correction(ReviewReplyIntent outcome, DateTime at) => new()
        {
            Id = Guid.NewGuid(), Kind = ReviewReplyIntents.CorrectionKind, RunId = run.Id, FindingId = finding.Id, FindingEventId = eventId, FindingKey = "F1",
            Repo = "acme/widgets", PrNumber = 9388, Outcome = outcome, CreatedAt = at,
        };
        var store = scope.ServiceProvider.GetRequiredService<Antiphon.Server.Application.Review.Learn.ReviewLearnCaseStore>();

        (await store.EnsureReplyCasesAsync([Correction(ReviewReplyIntent.Question, now), Correction(ReviewReplyIntent.WillFix, now.AddMinutes(1))], default)).ShouldBeEmpty();

        var file = Directory.GetFiles(Path.Combine(root.Path, "reply-intent")).ShouldHaveSingleItem();
        var reply = ReviewEvals.Parse(await File.ReadAllTextAsync(file)).ReplyIntent!.Replies.ShouldHaveSingleItem();
        (reply.Body, reply.Role, reply.OutcomeIn.Single()).ShouldBe((PromiseReply, "author", "will_fix"), "the latest correction counts");

        var edited = "# checked by erin\n" + await File.ReadAllTextAsync(file);
        await File.WriteAllTextAsync(file, edited);
        await store.EnsureReplyCasesAsync([Correction(ReviewReplyIntent.WillFix, now.AddMinutes(1))], default);
        (await File.ReadAllTextAsync(file)).ShouldBe(edited);
        await store.EnsureReplyCasesAsync([Correction(ReviewReplyIntent.Deferred, now.AddMinutes(2))], default);
        ReviewEvals.Parse(await File.ReadAllTextAsync(file)).ReplyIntent!.Replies.Single().OutcomeIn.ShouldBe(["deferred"]);

        EvalSettings.Learn = new ReviewLearnSettings { Eval = new ReviewLearnEvalSettings { ReplyIntentSuite = "" } };
        try
        {
            File.Delete(file);
            await store.EnsureReplyCasesAsync([Correction(ReviewReplyIntent.WillFix, now)], default);
            File.Exists(file).ShouldBeFalse("an empty suite writes none");
        }
        finally
        {
            EvalSettings.Learn = null;
        }
    }
}
