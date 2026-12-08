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
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>
    /// GitHub #191 acceptance over HTTP. A standing instruction on a deployment config finding ("only add label X when a firewall needs a
    /// fixed IP, and say which") becomes, on request from that finding, a proposal that edits the check for the repo: an anchored patch
    /// on <c>check:SEED-0001</c> in the repo's <c>.antiphon/review</c> carrying its provenance, checked against the layers as if merged, and
    /// opened as the repo layer's pull request on the scripted code host with the thread linked and the A/B result awaiting the eval gate
    /// (#192). Two false positives on a locked check (<c>lockChecks SEED-0002</c>) would disable it in part: the proposal is refused,
    /// naming the guard, and routed to a <c>LearnProposal</c> gate on the run; nothing is opened for it. A second pass proposes nothing new.
    /// </summary>
    [Test]
    public async Task A_standing_instruction_becomes_a_check_patch_pull_request_and_a_change_to_a_locked_check_goes_to_a_gate()
    {
        const int number = 19100;
        const string rule = "Only add label X to a deploy config when a firewall needs a fixed IP, and say which firewall.";
        const string thread = "https://github.com/acme/widgets/pull/19100#discussion_r7001";
        factory.Host.OpenedPullRequests.Clear();
        factory.Host.Open(number, "Add the deploy label", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Label X added without a reason", "Say why label X is added."));
        // The learn agent, through the completion chain: a context note on SEED-0001, a do-not-flag line on SEED-0002.
        var asked = new List<string>();
        factory.Completions.Prompted = (request, options, _) =>
        {
            if (request.Instructions != CompletionReviewLearnAgent.Guidance)
                return Task.FromResult<CompletionResult?>(null);
            var check = request.Inputs.Single(i => i.Name == "check").Body;
            asked.Add(check);
            var answer = check.StartsWith("SEED-0001", StringComparison.Ordinal)
                ? $$"""{"kind":"context-note","text":"{{rule}}","summary":"label X only for a fixed-IP firewall","why":"a standing instruction for this repo","normalized":"label x only for fixed ip firewall"}"""
                : """{"kind":"do-not-flag","text":"Lease releases inside a finally block.","summary":"stop flagging finally releases","why":"two false positives","normalized":"finally releases"}""";
            return Task.FromResult<CompletionResult?>(new CompletionResult(answer, new DecisionUsage(900, 120), 0.01m, "actual",
                new DecisionServedBy(options.ProviderId, "Http", "learn-scripted")));
        };
        var settings = factory.Services.GetRequiredService<IOptions<ReviewSettings>>().Value;
        var capabilities = factory.Host.Capabilities;
        using var client = factory.CreateClient();
        try
        {
            factory.Host.Capabilities = capabilities with { CanReadFiles = true, CanOpenPullRequests = true };
            settings.Layers = new ReviewLayerSettings
            {
                RepoBundle = true,
                Guards = new ReviewLayerGuardSettings { LockChecks = ["SEED-0002"] },
            };
            // The pull request at once, waiting for the A/B (GitHub #204 turned the gate on by default; this test is about the learn pass alone).
            settings.Learn = new ReviewLearnSettings { Chain = "completions-cheap", IntervalMinutes = 0, Eval = new ReviewLearnEvalSettings { Enabled = false } };

            using var created = await client.PostAsJsonAsync("/api/review-runs", new { host = "GitHub", repo = "acme/widgets", prNumber = number });
            created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            var id = Guid.Parse((await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!);
            await WaitForAsync(client, id.ToString(), "AwaitingFixes");
            var f1 = Guid.Parse((await FindingsAsync(client, id.ToString()))["F1"].GetProperty("id").GetString()!);

            // The learn signals #190 records: dana's standing instruction on F1, and two false positives on a SEED-0002 finding.
            var f2 = Guid.NewGuid();
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.ReviewLearnProposals.ExecuteDeleteAsync();
                // Other tests in this class leave unproposed signals on acme/widgets; the repo-wide pass below must see only these.
                await db.ReviewLearnSignals.ExecuteDeleteAsync();
                var now = DateTime.UtcNow;
                db.ReviewFindings.Add(new ReviewFinding
                {
                    Id = f2, RunId = id, Key = "F90", CheckId = "SEED-0002", Severity = ReviewSeverity.Minor, FilePath = "src/Lease.cs",
                    Title = "The release is not awaited", Body = "The lease is released in a finally block.", CreatedAt = now, UpdatedAt = now,
                });
                ReviewLearnSignal Signal(Guid finding, string key, string check, ReviewReplyIntent outcome, string actor, string? instruction = null) => new()
                {
                    Id = Guid.NewGuid(), Kind = "reply-intent", RunId = id, FindingId = finding, FindingKey = key, Repo = "acme/widgets", PrNumber = number,
                    CheckId = check, Outcome = outcome, StandingInstruction = instruction is not null, Confidence = 0.88, Instruction = instruction,
                    Scope = instruction is null ? null : ReviewInstructionScope.Repo, SourceUrl = finding == f1 ? thread : $"{thread}-{actor}",
                    ActorLogin = actor, Classifier = "model", Chain = "decisions-default", Provider = "jev", Model = "jev-1", CreatedAt = now,
                };
                db.ReviewLearnSignals.AddRange(
                    Signal(f1, "F1", "SEED-0001", ReviewReplyIntent.WrongDirection, "dana", rule),
                    Signal(f2, "F90", "SEED-0002", ReviewReplyIntent.FalsePositive, "erin"),
                    Signal(f2, "F90", "SEED-0002", ReviewReplyIntent.FalsePositive, "frank"));
                await db.SaveChangesAsync();
            }

            // On request from F1: a context note on SEED-0001 in the repo layer, opened as the repo layer's pull request.
            using var learned = await client.PostAsJsonAsync("/api/review-learn/runs", new { findingId = f1 });
            learned.StatusCode.ShouldBe(HttpStatusCode.OK, await learned.Content.ReadAsStringAsync());
            var pass = await learned.Content.ReadFromJsonAsync<JsonElement>();
            string? Field(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var proposal = pass.GetProperty("proposals").EnumerateArray().ShouldHaveSingleItem();
            (Field(proposal, "status"), Field(proposal, "kind"), Field(proposal, "layerKind"), Field(proposal, "layerRepo")).ShouldBe(
                ("awaiting-eval", "context-note", "repo", "acme/widgets"), proposal.ToString());
            (Field(proposal, "target"), Field(proposal, "anchor")).ShouldBe(("check:SEED-0001", "prompt"));
            Field(proposal, "filePath")!.ShouldStartWith(".antiphon/review/prompts/learn-");
            var patch = Field(proposal, "patchText")!;
            patch.ShouldStartWith("---\npatches: check:SEED-0001\nprovenance:\n");
            patch.ShouldContain($"@append prompt\nContext: {rule}");
            patch.ShouldContain(thread);
            patch.ShouldContain("F1 by dana: wrong_direction, standing, scope repo (model jev-1 via decisions-default, p=0.88)");
            Field(proposal, "promptVersion").ShouldBe(CompletionReviewLearnAgent.Version);
            Field(proposal, "model").ShouldBe("learn-scripted");
            proposal.GetProperty("provenance").GetProperty("threads").EnumerateArray().Single().GetString().ShouldBe(thread);
            asked.ShouldHaveSingleItem().ShouldContain("# @model: Prompt");

            var (target, draft) = factory.Host.OpenedPullRequests.ShouldHaveSingleItem();
            target.Repo.ShouldBe("acme/widgets");
            draft.Branch.ShouldStartWith("antiphon/learn-");
            draft.Files.ShouldHaveSingleItem().ShouldBe(new KeyValuePair<string, string>(Field(proposal, "filePath")!, patch));
            draft.Body.ShouldContain(thread);
            draft.Body.ShouldContain(ReviewLearnProposals.AwaitingEvalText);
            proposal.GetProperty("pullRequestNumber").GetInt32().ShouldBeGreaterThan(0);
            var pullRequest = pass.GetProperty("pullRequests").EnumerateArray().ShouldHaveSingleItem();
            Field(pullRequest, "url").ShouldBe(Field(proposal, "pullRequestUrl"));

            // On request from the SEED-0002 finding: the do-not-flag line would weaken a locked check: refused and routed to a gate.
            using var guarded = await client.PostAsJsonAsync("/api/review-learn/runs", new { findingId = f2 });
            guarded.StatusCode.ShouldBe(HttpStatusCode.OK, await guarded.Content.ReadAsStringAsync());
            var refused = (await guarded.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("proposals").EnumerateArray().ShouldHaveSingleItem();
            (Field(refused, "status"), Field(refused, "kind")).ShouldBe(("refused", "do-not-flag"), refused.ToString());
            Field(refused, "guard").ShouldBe("lockChecks SEED-0002 (set by instance)");
            var gateId = Guid.Parse(Field(refused, "gateId")!);
            factory.Host.OpenedPullRequests.Count.ShouldBe(1, "a refused change is not opened");
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var gate = await scope.ServiceProvider.GetRequiredService<AppDbContext>().ReviewGates.AsNoTracking().SingleAsync(g => g.Id == gateId);
                (gate.RunId, gate.Kind, gate.Status).ShouldBe((id, ReviewGateKind.LearnProposal, ReviewQueueItemStatus.Unassigned));
                gate.Reasons[0].ShouldContain("lockChecks SEED-0002");
            }

            // The signals are proposed for once; both proposals are listed for the repo.
            using var again = await client.PostAsJsonAsync("/api/review-learn/runs", new { repo = "acme/widgets" });
            again.StatusCode.ShouldBe(HttpStatusCode.OK, await again.Content.ReadAsStringAsync());
            (await again.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("proposals").GetArrayLength().ShouldBe(0);
            var listed = await client.GetFromJsonAsync<JsonElement>("/api/review-learn/proposals?repo=acme/widgets");
            listed.EnumerateArray().Select(p => Field(p, "status")).ShouldBe(["refused", "awaiting-eval"]);
        }
        finally
        {
            settings.Layers = new ReviewLayerSettings();
            settings.Learn = new ReviewLearnSettings();
            factory.Host.Capabilities = capabilities;
            factory.Completions.Prompted = null;
        }
    }
}
