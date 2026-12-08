using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Learn;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    private const string LearnReply = "Not temporary: add label X only with a documented reason that names the firewall needing the fixed IP.";
    private const string LearnRule = "Add label X only with a documented reason naming the firewall; never suggest marking it temporary.";
    private const string LearnDoNotFlag = "Lease releases inside a finally block are fine.";
    private const string RejectedSuggestion = "Mark the label as temporary and remove it after the migration.";
    private const string FollowedSuggestion = "Keep the label only with a documented reason that names the firewall needing the fixed IP.";

    /// <summary>
    /// GitHub #192 acceptance, and the learn loop (#189) end to end with fakes: reply -> signal -> proposal -> case -> A/B -> PR or gate ->
    /// provenance. dana's wrong-direction reply on F1 (the bot suggested marking the label temporary) is classified (#190) and becomes a
    /// context-note proposal on SEED-0001 (#191) opened as a pull request, and a learn case for the PR: a must-find naming her direction plus
    /// a must-not-suggest on the rejected text. The A/B replays the golden set and that case without and with the patch (the candidate
    /// variant's runs read the patch in the repo layer): the case fails on the original prompts and passes with the patch, nothing regresses,
    /// so the table is posted on the proposal's pull request, which is merged without a person, and the result is in the provenance. Then two
    /// false positives on another PR give a do-not-flag patch that also drops the golden case's must-find: it is not merged but gated with the
    /// diff, and merged only when a person approves the gate.
    /// </summary>
    [Test]
    public async Task A_wrong_direction_reply_becomes_a_case_whose_ab_merges_its_proposal_and_a_patch_that_drops_a_golden_must_find_is_gated()
    {
        const int learnPr = 19200, goldenPr = 19201, droppedPr = 19202;
        factory.Host.OpenedPullRequests.Clear();
        foreach (var number in new[] { learnPr, goldenPr, droppedPr })
            factory.Host.Open(number, "Add the deploy label", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        // The reviewer reads its pack: with the context note it takes dana's direction; with the do-not-flag line it flags nothing.
        factory.Reviewer.Answer = request =>
        {
            if (!request.AssignedChecks.Contains("SEED-0001"))
                return [];
            if (request.Pack.Contains(LearnDoNotFlag, StringComparison.Ordinal))
                return [];
            return request.PrNumber == learnPr
                ? [new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Label X added without a reason", "The label is added with no reason.",
                    request.Pack.Contains(LearnRule, StringComparison.Ordinal) ? FollowedSuggestion : RejectedSuggestion)]
                : [new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Released before the save", "The lease is released early.")];
        };
        factory.Completions.Prompted = (request, options, _) =>
        {
            if (request.Instructions != CompletionReviewLearnAgent.Guidance)
                return Task.FromResult<CompletionResult?>(null);
            var answer = request.Inputs.Single(i => i.Name == "signals").Body.Contains("false_positive", StringComparison.Ordinal)
                ? $$"""{"kind":"do-not-flag","text":"{{LearnDoNotFlag}}","summary":"stop flagging finally releases","why":"two false positives","normalized":"finally releases"}"""
                : $$"""{"kind":"context-note","text":"{{LearnRule}}","summary":"label X needs a documented reason","why":"a wrong direction with a standing instruction","normalized":"label x needs documented reason"}""";
            return Task.FromResult<CompletionResult?>(new CompletionResult(answer, new DecisionUsage(900, 120), 0.01m, "actual",
                new DecisionServedBy(options.ProviderId, "Http", "learn-scripted")));
        };
        var settings = EvalSettings;
        var capabilities = factory.Host.Capabilities;
        using var root = new EvalRoot(settings);
        root.Write("golden", "lease-golden", $"""
            host: GitHub
            repo: acme/widgets
            prNumber: {goldenPr}
            expect:
              mustFind:
                - file: src/Lease.cs
                  phrases: [released before the save]
                  minSeverity: major
            """);
        using var client = factory.CreateClient();
        try
        {
            factory.Host.Capabilities = capabilities with { CanReadFiles = true, CanOpenPullRequests = true };
            settings.Layers = new ReviewLayerSettings { RepoBundle = true };
            // GitHub #204: auto-merge is an explicit opt-in.
            // The A/B on the opened pull request (GitHub #192): BeforePullRequest off (it is on by default since GitHub #204); no scheduled pass here.
            settings.Learn = new ReviewLearnSettings
            {
                Chain = "completions-cheap",
                IntervalMinutes = 0,
                Eval = new ReviewLearnEvalSettings { Enabled = true, AutoMerge = true, BeforePullRequest = false },
            };

            // 1. Reply -> signal: dana's reply on Antiphon's F1 thread, read by the decisions chain as a wrong direction with a repo instruction.
            var learnRun = await LiveRunAsync(client, learnPr);
            var f1 = Guid.Parse((await FindingsAsync(client, learnRun))["F1"].GetProperty("id").GetString()!);
            factory.Decisions.Pick("reply_1_intent", "wrong_direction", DecisionQuestionKind.Choice).Yes("reply_1_standing", 0.9)
                .Pick("reply_1_scope", "repo", DecisionQuestionKind.Choice);
            factory.Host.Threads[learnPr] =
            [
                new CodeHostReviewThread("T1", IsResolved: false, IsOutdated: false, "src/Lease.cs", 13,
                [
                    new CodeHostThreadComment("c1", "antiphon-bot", "**F1** Label X added without a reason", DateTime.UtcNow.AddMinutes(-3), null),
                    new CodeHostThreadComment("7001", "dana", LearnReply, DateTime.UtcNow, null),
                ]),
            ];
            (await client.PostAsync($"/api/review-runs/{learnRun}/refresh", null)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var signal = await db.ReviewLearnSignals.AsNoTracking().SingleAsync(s => s.FindingId == f1);
                (signal.Outcome, signal.StandingInstruction, signal.Instruction).ShouldBe((ReviewReplyIntent.WrongDirection, true, LearnReply));
                await db.ReviewLearnProposals.ExecuteDeleteAsync();
            }

            // 2. Signal -> proposal and case: a context note on SEED-0001 in a pull request, and the PR's learn case.
            var proposal = await LearnAsync(client, f1);
            (Field(proposal, "status"), Field(proposal, "kind")).ShouldBe(("awaiting-eval", "context-note"), proposal.ToString());
            var caseName = ReviewLearnCases.CaseName(ReviewHost.GitHub, "acme/widgets", learnPr, null);
            var caseText = await File.ReadAllTextAsync(Path.Combine(root.Path, "learn", caseName + ".yaml"));
            var learnCase = Antiphon.Server.Application.Review.ReviewEvals.Parse(caseText);
            learnCase.Expect.MustNotSuggest.ShouldHaveSingleItem().Text.ShouldBe(RejectedSuggestion);
            learnCase.Expect.MustFind.ShouldHaveSingleItem().Direction.ShouldBe(LearnReply);

            // 3. The A/B: the case fails on the original prompts and passes with the patch; nothing regresses: merged without a person.
            var started = await EvalAsync(client, proposal);
            (Field(started, "status"), Field(started, "evalSuite")).ShouldBe(("evaluating", $"ab-{Field(proposal, "id")![..8]}"), started.ToString());
            started.GetProperty("evalCases").EnumerateArray().Single().GetString().ShouldBe(caseName);
            var decided = await EvalSettledAsync(client, proposal);
            Field(decided, "status").ShouldBe("merged", decided.ToString());
            Field(decided, "evalResult")!.ShouldStartWith("A/B passed (merge): new case fails -> passes;");
            var fresh = decided.GetProperty("eval").GetProperty("cases").EnumerateArray().Single(c => c.GetProperty("new").GetBoolean());
            (fresh.GetProperty("baselinePassed").GetBoolean(), fresh.GetProperty("candidatePassed").GetBoolean()).ShouldBe((false, true), fresh.ToString());
            decided.GetProperty("provenance").GetProperty("eval").GetString().ShouldBe(Field(decided, "evalResult"));
            factory.Reviewer.Requests.ShouldContain(r => r.PrNumber == learnPr && r.Pack.Contains(LearnRule, StringComparison.Ordinal),
                "the candidate variant's runs read the patch in the repo layer");
            var opened = factory.Host.Opened(decided.GetProperty("pullRequestNumber").GetInt32());
            var table = opened.Read(p => p.ConversationReplies.ToList()).ShouldHaveSingleItem();
            table.ShouldContain("**Decision: merge without a person.**");
            table.ShouldContain("| Variant | Eval | Cases passed | Must-find recall | Must-not-post failures | Noise | Placement | Cost |");
            table.ShouldContain($"| `{caseName}` (new) | fails | passes |");
            opened.Read(p => (p.State, p.Merges.Count)).ShouldBe((CodeHostPullRequestState.Merged, 1));

            // 4. A do-not-flag patch from two false positives also drops the golden case's must-find: gated with the diff, not merged.
            var droppedRun = await LiveRunAsync(client, droppedPr);
            var f2 = Guid.Parse((await FindingsAsync(client, droppedRun))["F1"].GetProperty("id").GetString()!);
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                foreach (var actor in new[] { "erin", "frank" })
                    db.ReviewLearnSignals.Add(new ReviewLearnSignal
                    {
                        Id = Guid.NewGuid(), Kind = "reply-intent", RunId = Guid.Parse(droppedRun), FindingId = f2, FindingKey = "F1", Repo = "acme/widgets",
                        PrNumber = droppedPr, CheckId = "SEED-0001", Outcome = ReviewReplyIntent.FalsePositive, Confidence = 0.88,
                        SourceUrl = $"https://github.com/acme/widgets/pull/{droppedPr}#discussion_r{actor}", ActorLogin = actor, Classifier = "model",
                        Chain = "decisions-default", Model = "jev-1", CreatedAt = DateTime.UtcNow,
                    });
                await db.SaveChangesAsync();
            }

            var doNotFlag = await LearnAsync(client, f2);
            (Field(doNotFlag, "status"), Field(doNotFlag, "kind")).ShouldBe(("awaiting-eval", "do-not-flag"), doNotFlag.ToString());
            await EvalAsync(client, doNotFlag);
            var gated = await EvalSettledAsync(client, doNotFlag);
            Field(gated, "status").ShouldBe("gated", gated.ToString());
            Field(gated, "evalResult")!.ShouldStartWith("A/B gated: The golden case lease-golden regresses: must find src/Lease.cs");
            var gateId = Guid.Parse(Field(gated, "gateId")!);
            var dropped = factory.Host.Opened(gated.GetProperty("pullRequestNumber").GetInt32());
            dropped.Read(p => p.ConversationReplies.Single()).ShouldContain("| `lease-golden` | passes | fails | regressed: must find src/Lease.cs");
            dropped.Read(p => p.Merges.Count).ShouldBe(0, "a patch that drops a golden must-find is not merged without a person");
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var gate = await scope.ServiceProvider.GetRequiredService<AppDbContext>().ReviewGates.AsNoTracking().SingleAsync(g => g.Id == gateId);
                (gate.Kind, gate.RunId, gate.Status).ShouldBe((ReviewGateKind.LearnProposal, Guid.Parse(droppedRun), ReviewQueueItemStatus.Unassigned));
                gate.Reasons.ShouldContain(r => r.StartsWith("Diff lease-golden: regressed must find src/Lease.cs", StringComparison.Ordinal));
            }

            // 5. A person approves the gate: the proposal's pull request is merged.
            using var approved = await client.PostAsJsonAsync($"/api/review-gates/{gateId}/decision", new { decision = "Approve" });
            approved.StatusCode.ShouldBe(HttpStatusCode.OK, await approved.Content.ReadAsStringAsync());
            var listed = (await client.GetFromJsonAsync<JsonElement>("/api/review-learn/proposals?repo=acme/widgets")).EnumerateArray()
                .Single(p => Field(p, "id") == Field(doNotFlag, "id"));
            Field(listed, "status").ShouldBe("merged");
            dropped.Read(p => p.Merges.Count).ShouldBe(1);
        }
        finally
        {
            settings.Layers = new ReviewLayerSettings();
            settings.Learn = new ReviewLearnSettings();
            factory.Host.Capabilities = capabilities;
            factory.Completions.Prompted = null;
            factory.Reviewer.Answer = null;
        }
    }

    private static string? Field(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static async Task<string> LiveRunAsync(HttpClient client, int number)
    {
        using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        await WaitForAsync(client, id, "AwaitingFixes");
        return id;
    }

    private static async Task<JsonElement> LearnAsync(HttpClient client, Guid findingId)
    {
        using var learned = await client.PostAsJsonAsync("/api/review-learn/runs", new { findingId });
        learned.StatusCode.ShouldBe(HttpStatusCode.OK, await learned.Content.ReadAsStringAsync());
        return (await learned.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("proposals").EnumerateArray().ShouldHaveSingleItem();
    }

    private static async Task<JsonElement> EvalAsync(HttpClient client, JsonElement proposal)
    {
        using var response = await client.PostAsync($"/api/review-learn/proposals/{Field(proposal, "id")}/eval", null);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    /// <summary>Asks the A/B gate again until both evals are scored and it decided.</summary>
    private static async Task<JsonElement> EvalSettledAsync(HttpClient client, JsonElement proposal)
    {
        var deadline = DateTime.UtcNow + StepTimeout;
        while (true)
        {
            var current = await EvalAsync(client, proposal);
            if (Field(current, "status") != "evaluating")
                return current;
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"The A/B of proposal {Field(proposal, "id")} did not settle within {StepTimeout}: {current}");
            await Task.Delay(250);
        }
    }
}
