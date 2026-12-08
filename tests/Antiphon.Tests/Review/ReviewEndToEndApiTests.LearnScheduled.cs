using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Learn;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>
    /// GitHub #205: the scheduled learn pass outside any request. A plain scope of the real host cannot resolve the review viewer there (the
    /// <c>ICurrentUser</c> factory throws), which is what failed every scheduled tick. The registered <see cref="ReviewLearnScheduler"/> runs
    /// one tick as the system actor: the learn pass completes over a wrong-direction signal and stamps its proposal <c>scheduler</c>, and the
    /// A/B gate's <see cref="ReviewLearnEvalService.AdvanceAllAsync"/> in the same tick starts the proposal's A/B in place; later ticks, still
    /// outside a request, score and decide it. GitHub #204 (owner steer 2026-12-08): with the default learn settings (A/B on, before the pull
    /// request, auto-merge on) the passing A/B opens the pull request and merges it without a person, and the pull request body and the merge
    /// commit carry the justification (summary line, quoted reply, classifier answer, layer, cost, A/B table, the rule that merged it).
    /// </summary>
    [Test]
    public async Task The_scheduled_learn_pass_and_its_ab_gate_run_outside_a_request_as_the_scheduler()
    {
        const int learnPr = 20500;
        factory.Host.OpenedPullRequests.Clear();
        factory.Host.Open(learnPr, "Add the deploy label", "dana", BaseSha, HeadSha, Files, Diff);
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
            settings.Layers = new ReviewLayerSettings { RepoBundle = true };
            // GitHub #204: the defaults: the A/B before the pull request (the proposal waits as proposed and the gate evaluates it in place),
            // then the pull request, merged without a person when the A/B shows no regression.
            settings.Learn = new ReviewLearnSettings { Chain = "completions-cheap" };
            settings.Learn.Eval.ShouldSatisfyAllConditions(e => e.Enabled.ShouldBeTrue(), e => e.BeforePullRequest.ShouldBeTrue(), e => e.AutoMerge.ShouldBeTrue());
            factory.Host.OpenedPullRequests.Clear();

            // The only learn input: dana's wrong-direction reply with a repo instruction on F1 of a live run.
            var run = Guid.Parse(await LiveRunAsync(client, learnPr));
            var f1 = Guid.Parse((await FindingsAsync(client, run.ToString()))["F1"].GetProperty("id").GetString()!);
            var signalId = Guid.NewGuid();
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.ReviewLearnProposals.ExecuteDeleteAsync();
                await db.ReviewLearnSignals.ExecuteDeleteAsync();
                db.ReviewLearnSignals.Add(new ReviewLearnSignal
                {
                    Id = signalId, Kind = "reply-intent", RunId = run, FindingId = f1, FindingKey = "F1", Repo = "acme/widgets", PrNumber = learnPr,
                    CheckId = "SEED-0001", Outcome = ReviewReplyIntent.WrongDirection, StandingInstruction = true, Instruction = LearnReply,
                    Scope = ReviewInstructionScope.Repo, Confidence = 0.9, SourceUrl = $"https://github.com/acme/widgets/pull/{learnPr}#discussion_r20500",
                    ActorLogin = "dana", Classifier = "model", Chain = "decisions-default", Model = "jev-1", CreatedAt = DateTime.UtcNow,
                });
                await db.SaveChangesAsync();
            }

            // Outside a request: no HTTP context, so a plain scope cannot resolve the viewer (the bug's exception).
            factory.Services.GetRequiredService<IHttpContextAccessor>().HttpContext.ShouldBeNull();
            await using (var plain = factory.Services.CreateAsyncScope())
                Should.Throw<InvalidOperationException>(() => plain.ServiceProvider.GetRequiredService<ReviewViewer>()).Message
                    .ShouldContain("ICurrentUser not available");

            // 1. One tick of the registered scheduler: the learn pass completes as the scheduler, and the A/B gate starts the A/B in place.
            var scheduler = factory.Services.GetServices<IHostedService>().OfType<ReviewLearnScheduler>().Single();
            var tick = await scheduler.TickAsync(CancellationToken.None);
            tick.Learned.Trigger.ShouldBe(ReviewLearnService.Scheduled);
            var proposal = tick.Learned.Proposals.ShouldHaveSingleItem();
            (proposal.Trigger, proposal.RequestedBy, proposal.Problem).ShouldBe((ReviewLearnService.Scheduled, ReviewLearnScheduler.Actor, (string?)null),
                proposal.Problem);
            proposal.SignalIds.ShouldBe([signalId]);
            tick.Advanced.ShouldBe(1, "the A/B gate in the same tick took the proposed proposal");
            (await StatusAsync(proposal.Id)).ShouldBe(ReviewLearnStatuses.Evaluating);

            // 2. Later ticks, still outside a request, learn nothing new and score and decide the A/B.
            var deadline = DateTime.UtcNow + StepTimeout;
            string status;
            while ((status = await StatusAsync(proposal.Id)) == ReviewLearnStatuses.Evaluating)
            {
                if (DateTime.UtcNow > deadline)
                    throw new TimeoutException($"The A/B of proposal {proposal.Id} did not settle within {StepTimeout}.");
                await Task.Delay(250);
                (await scheduler.TickAsync(CancellationToken.None)).Learned.Proposals.ShouldBeEmpty();
            }

            // 3. GitHub #204: the passing A/B opened the pull request and merged it without a person, justified in the body and the commit.
            status.ShouldBe(ReviewLearnStatuses.Merged);
            var (target, draft) = factory.Host.OpenedPullRequests.ShouldHaveSingleItem();
            target.Repo.ShouldBe("acme/widgets");
            var thread = $"https://github.com/acme/widgets/pull/{learnPr}#discussion_r20500";
            draft.Body.ShouldStartWith("Review learn: context-note on `check:SEED-0001` (label X needs a documented reason) on the repo layer");
            draft.Body.ShouldContain("A/B passed with no regression");
            draft.Body.ShouldContain($"  - F1 by dana (wrong_direction) on {thread}:\n    > {LearnReply}");
            draft.Body.ShouldContain("F1 by dana: wrong_direction, standing, scope repo (model jev-1 via decisions-default, p=0.90)");
            draft.Body.ShouldContain("- **Layer:** the repo layer");
            draft.Body.ShouldContain("- **Cost:** proposal $0.01 (learn-scripted)");
            draft.Body.ShouldContain($"under rule `{ReviewLearnJustification.AutoMergeRule}`");
            draft.Body.ShouldContain("| Variant | Eval | Cases passed |");
            draft.Body.ShouldContain(LearnRule);
            var opened = factory.Host.Opened((await ProposalAsync(proposal.Id)).PullRequestNumber!.Value);
            var commit = opened.Read(p => p.MergeCommits.ShouldHaveSingleItem());
            commit.Title.ShouldStartWith("Review learn: context-note on `check:SEED-0001`");
            commit.Title.ShouldEndWith($"; A/B passed with no regression; auto-merged under rule `{ReviewLearnJustification.AutoMergeRule}`.");
            commit.Message.ShouldStartWith($"Decision: merged without a person by `{ReviewLearnJustification.Actor}` under rule `{ReviewLearnJustification.AutoMergeRule}`");
            commit.Message.ShouldContain("auto-merge is on (Review:Learn:Eval:AutoMerge)");
            commit.Message.ShouldContain($"> {LearnReply}");
            commit.Message.ShouldContain("| Variant | Eval | Cases passed |");
            commit.Message.ShouldContain(LearnRule);
            (await ProposalAsync(proposal.Id)).ProvenanceJson!.ShouldContain(ReviewLearnJustification.AutoMergeRule);
        }
        finally
        {
            settings.Layers = new ReviewLayerSettings();
            settings.Learn = new ReviewLearnSettings();
            factory.Host.Capabilities = capabilities;
            factory.Completions.Prompted = null;
            factory.Reviewer.Answer = null;
        }

        async Task<string> StatusAsync(Guid id)
        {
            await using var scope = factory.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<AppDbContext>().ReviewLearnProposals.AsNoTracking()
                .Where(p => p.Id == id).Select(p => p.Status).SingleAsync();
        }

        async Task<ReviewLearnProposal> ProposalAsync(Guid id)
        {
            await using var scope = factory.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<AppDbContext>().ReviewLearnProposals.AsNoTracking().SingleAsync(p => p.Id == id);
        }
    }
}
