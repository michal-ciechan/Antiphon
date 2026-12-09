using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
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
    private const string LearnConfigSha = "2042042042042042042042042042042042042042";

    /// <summary>
    /// GitHub #204 acceptance with fakes: the learn loop on a shared instance without touching the product repo. A reply recorded before #190
    /// (a finding event with no learn signal) is classified by <c>POST /api/review-learn/backfill</c>, once (a second call finds nothing). With
    /// <c>Review:Learn:TargetBundle</c> naming the team bundle in a config repo, the proposal from that signal is written there with its scope
    /// (the repo) in the patch, and with <c>Review:Learn:Eval:BeforePullRequest</c> no pull request is opened yet. The A/B evaluates the
    /// candidate layer in place (the case's runs read the patch from the team bundle), keeps the table on the proposal, and only after it passes
    /// opens the pull request on the config repo against the bundle's branch. Auto-merge is on by default (owner steer 2026-12-08), but the
    /// team layer turns it off (<c>Review:Layers:Teams:acme/platform:LearnAutoMerge false</c>), so a gate waits for a person, whose approval
    /// merges it with a merge commit that says who approved it and why a person was needed.
    /// </summary>
    [Test]
    public async Task A_backfilled_reply_becomes_a_scoped_proposal_in_the_config_bundle_ab_tested_in_place_before_its_pull_request()
    {
        const int learnPr = 20400;
        var started = DateTime.UtcNow.AddSeconds(-1);
        factory.Host.OpenedPullRequests.Clear();
        factory.Host.Open(learnPr, "Add the deploy label", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Host.FileContents[(LearnConfigSha, "layer.yaml")] = "name: platform\n";
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Answer = request =>
            !request.AssignedChecks.Contains("SEED-0001") || request.PrNumber != learnPr ? []
            : [new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Label X added without a reason", "The label is added with no reason.",
                request.Pack.Contains(LearnRule, StringComparison.Ordinal) ? FollowedSuggestion : RejectedSuggestion)];
        factory.Completions.Prompted = (request, options, _) => request.Instructions != CompletionReviewLearnAgent.Guidance
            ? Task.FromResult<CompletionResult?>(null)
            : Task.FromResult<CompletionResult?>(new CompletionResult(
                $$"""{"kind":"context-note","text":"{{LearnRule}}","summary":"label X needs a documented reason","why":"a wrong direction with a standing instruction","normalized":"label x needs documented reason"}""",
                new DecisionUsage(900, 120), 0.01m, "actual", new DecisionServedBy(options.ProviderId, "Http", "learn-scripted")));
        var settings = EvalSettings;
        var capabilities = factory.Host.Capabilities;
        using var root = new EvalRoot(settings);
        using var client = factory.CreateClient();
        try
        {
            factory.Host.Capabilities = capabilities with { CanReadFiles = true, CanOpenPullRequests = true };
            settings.Layers = new ReviewLayerSettings
            {
                RepoBundle = true,
                Teams = new(StringComparer.OrdinalIgnoreCase)
                {
                    // GitHub #204: the team layer turns auto-merge off for the proposals written on it.
                    ["acme/platform"] = new ReviewBundleSourceSettings { Repo = "acme/learn-config", Path = ".", Sha = LearnConfigSha, LearnAutoMerge = false },
                },
                RepoTeams = [new ReviewLayerRepoTeamSettings { Repos = ["acme/widgets"], Team = "acme/platform" }],
            };
            // The defaults: the A/B gate on, before the pull request, auto-merge on (GitHub #204); no scheduled pass in this test.
            settings.Learn = new ReviewLearnSettings
            {
                Chain = "completions-cheap",
                IntervalMinutes = 0,
                TargetBundle = new ReviewLearnTargetBundleSettings { Layer = "team", Repo = "acme/learn-config", Path = ".", Branch = "learn" },
            };

            // 1. A reply recorded before #190: a finding event on Antiphon's own thread with no classification and no learn signal.
            var run = await LiveRunAsync(client, learnPr);
            var f1 = Guid.Parse((await FindingsAsync(client, run))["F1"].GetProperty("id").GetString()!);
            var eventId = Guid.NewGuid();
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.ReviewLearnProposals.ExecuteDeleteAsync();
                db.ReviewFindingEvents.Add(new ReviewFindingEvent
                {
                    Id = eventId, FindingId = f1, Action = ReviewFindingAction.Reply, ActorLogin = "dana", Text = $"{LearnReply}\n\n{ReviewThreadSync.Marker("20401")}",
                    SyncState = ReviewSyncState.NotApplicable, CreatedAt = DateTime.UtcNow,
                });
                await db.SaveChangesAsync();
            }

            // 2. The backfill classifies it (the decisions chain reads a wrong direction with a repo instruction); a second call finds nothing.
            factory.Decisions.Pick("reply_1_intent", "wrong_direction", DecisionQuestionKind.Choice).Yes("reply_1_standing", 0.9)
                .Pick("reply_1_scope", "repo", DecisionQuestionKind.Choice);
            var backfill = await BackfillAsync(client, started);
            (backfill.GetProperty("signals").GetInt32(), backfill.GetProperty("classified").GetInt32()).ShouldBe((1, 1), backfill.ToString());
            (await BackfillAsync(client, started)).GetProperty("signals").GetInt32().ShouldBe(0, "the backfill is idempotent");
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var signal = await db.ReviewLearnSignals.AsNoTracking().SingleAsync(s => s.FindingEventId == eventId);
                (signal.Outcome, signal.StandingInstruction, signal.Instruction, signal.SourceCommentId).ShouldBe(
                    (ReviewReplyIntent.WrongDirection, true, LearnReply, "20401"));
                (await db.ReviewFindingEvents.AsNoTracking().SingleAsync(e => e.Id == eventId)).Intent.ShouldBe(ReviewReplyIntent.WrongDirection);
            }

            // 3. The proposal goes to the config repo's team bundle with the repo as its scope; no pull request yet.
            var proposal = await LearnAsync(client, f1);
            (Field(proposal, "status"), Field(proposal, "layerKind"), Field(proposal, "targetLayer"), Field(proposal, "layerRepo")).ShouldBe(
                ("proposed", "repo", "team", "acme/learn-config"), proposal.ToString());
            Field(proposal, "filePath")!.ShouldStartWith("prompts/learn-");
            Field(proposal, "patchText")!.ShouldContain("scope:\n  repos: [\"acme/widgets\"]\n");
            factory.Host.OpenedPullRequests.ShouldBeEmpty("the A/B runs before any pull request");

            // 4. The A/B in place: the candidate's runs read the patch from the team bundle; the table stays on the proposal.
            (Field(await EvalAsync(client, proposal), "status")).ShouldBe("evaluating");
            var decided = await EvalSettledAsync(client, proposal);
            Field(decided, "status").ShouldBe("passed", decided.ToString());
            factory.Reviewer.Requests.ShouldContain(r => r.PrNumber == learnPr && r.Pack.Contains(LearnRule, StringComparison.Ordinal),
                "the candidate variant's runs read the patch in the team layer");
            var shown = await client.GetFromJsonAsync<JsonElement>($"/api/review-learn/proposals/{Field(proposal, "id")}");
            Field(shown, "evalTable")!.ShouldContain("| Variant | Eval | Cases passed |");

            // 5. Only now is the pull request opened: on the config repo, against the bundle's branch; auto-merge is off, so a person decides.
            var (target, draft) = factory.Host.OpenedPullRequests.ShouldHaveSingleItem();
            (target.Repo, draft.BaseRef).ShouldBe(("acme/learn-config", "learn"));
            draft.Files.Keys.ShouldBe([Field(proposal, "filePath")!]);
            draft.Body.ShouldContain("- **Scope:** written on the team layer for repos acme/widgets only");
            draft.Body.ShouldContain("a person decides: auto-merge is off (Review:Layers:Teams:acme/platform:LearnAutoMerge)");
            draft.Body.ShouldContain($"  - F1 by dana (wrong_direction) on ");
            draft.Body.ShouldContain($"    > {LearnReply}");
            var opened = factory.Host.Opened(decided.GetProperty("pullRequestNumber").GetInt32());
            opened.Read(p => p.Merges.Count).ShouldBe(0, "the team layer turns auto-merge off");
            var gateId = Guid.Parse(Field(decided, "gateId")!);
            using var approved = await client.PostAsJsonAsync($"/api/review-gates/{gateId}/decision", new { decision = "Approve" });
            approved.StatusCode.ShouldBe(HttpStatusCode.OK, await approved.Content.ReadAsStringAsync());
            Field(await client.GetFromJsonAsync<JsonElement>($"/api/review-learn/proposals/{Field(proposal, "id")}"), "status").ShouldBe("merged");
            opened.Read(p => p.Merges.Count).ShouldBe(1);
            var commit = opened.Read(p => p.MergeCommits.ShouldHaveSingleItem());
            commit.Title.ShouldEndWith("; merged after ops approved its gate.");
            commit.Message.ShouldStartWith("Decision: merged after ops approved the `LearnProposal` gate of learn proposal");
            commit.Message.ShouldContain("(a person was needed: auto-merge is off (Review:Layers:Teams:acme/platform:LearnAutoMerge))");
            commit.Message.ShouldContain("| Variant | Eval | Cases passed |");
        }
        finally
        {
            settings.Layers = new ReviewLayerSettings();
            settings.Learn = new ReviewLearnSettings();
            factory.Host.Capabilities = capabilities;
            factory.Host.FileContents.TryRemove((LearnConfigSha, "layer.yaml"), out _);
            factory.Completions.Prompted = null;
            factory.Reviewer.Answer = null;
        }
    }

    private static async Task<JsonElement> BackfillAsync(HttpClient client, DateTime since)
    {
        using var response = await client.PostAsJsonAsync("/api/review-learn/backfill", new { repo = "acme/widgets", since });
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }
}
