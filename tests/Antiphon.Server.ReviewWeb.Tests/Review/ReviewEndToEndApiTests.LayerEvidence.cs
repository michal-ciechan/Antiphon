using System.Net;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    [Test]
    [Arguments("busy", 23381)]
    [Arguments("already-eligible", 23382)]
    [Arguments("candidate-enqueue-failure", 23383)]
    public async Task C2338_Queued_layer_evidence_reaches_original_case_runs(string cut, int number)
    {
        using var deadline = new CancellationTokenSource(StepTimeout);
        var ct = deadline.Token;
        var host = factory.Host;
        var priorCapabilities = host.Capabilities;
        var priorLayers = EvalSettings.Layers;
        var suite = $"golden-{number}";
        var team = $"acme/payments-{number}";
        var source = $"layer-team-acme-payments-{number}-from-org";
        var pin = new string('1', 40);
        var tip = new string('2', 40);
        var teamPin = new string('3', 40);
        var prHead = new string('9', 40);
        var reviewerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReviewer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var busy = cut == "busy";
        var partial = cut == "candidate-enqueue-failure";

        using var client = factory.CreateClient();
        using var root = new EvalRoot(EvalSettings);
        root.Write(suite, "lease", $"""
            host: GitHub
            repo: acme/widgets
            prNumber: {number}
            expect:
              mustFind:
                - file: src/Lease.cs
                  phrases: [released before the save]
                  minSeverity: major
            """);
        host.Open(number, "Release the lease after the save", "dana", BaseSha, HeadSha, Files, Diff);
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "major", 0.9, "src/Lease.cs", LeaseAnchor, "Released before the save", "The lease is released early."));
        if (busy)
        {
            factory.Reviewer.BeforeRun = async (request, token) =>
            {
                if (request.PrNumber != number)
                    return;
                reviewerEntered.TrySetResult();
                await releaseReviewer.Task.WaitAsync(token);
            };
        }

        try
        {
            host.Capabilities = priorCapabilities with { CanReadFiles = true, CanOpenPullRequests = true };
            host.FileContents[(pin, "company/prompts/reviewer.md")] = "## General\nOld text.";
            host.FileContents[(tip, "company/prompts/reviewer.md")] = "## General\nNew text.";
            host.FileContents[(teamPin, "teams/payments/layer.yaml")] = "name: payments\nparent: org\n";
            host.FileContents[(teamPin, "teams/payments/sources.lock")] =
                $"parents:\n  org: {{ repo: acme/review-config, path: company, ref: main, sha: {pin} }}\n";
            // A standalone template with no counterpart leaves this a mechanical lock refresh.
            host.FileContents[(teamPin, "teams/payments/prompts/local.md")] = "Team-only prompt.";
            host.FileContents[(prHead, "teams/payments/prompts/local.md")] = "The proposal at the evaluated head.";
            host.RefComparisons[("acme/review-config", pin, "main")] = new CodeHostComparison(pin, tip, pin, 1, 0,
                [new("company/prompts/reviewer.md", CodeHostFileStatus.Modified, 1, 1)]);
            host.RefComparisons[("acme/review-config", tip, "main")] = new CodeHostComparison(tip, tip, tip, 0, 0, []);
            host.RangeDiffs[("acme/review-config", pin, tip)] = "diff --git a/company/prompts/reviewer.md b/company/prompts/reviewer.md\n";
            EvalSettings.Layers = new ReviewLayerSettings
            {
                Org = new ReviewBundleSourceSettings { Repo = "acme/review-config", Path = "company", Sha = pin },
                Teams = new(StringComparer.OrdinalIgnoreCase)
                {
                    [team] = new ReviewBundleSourceSettings { Repo = "acme/payments-review", Path = "teams/payments", Sha = teamPin },
                },
                RepoTeams = [new ReviewLayerRepoTeamSettings { Repos = ["acme/widgets"], Team = team }],
                MergeDelivery = ReviewLayerSettings.DeliverPullRequest,
                MergeEvidence = true,
                EvidenceSuite = suite,
            };

            if (partial)
                factory.EvidenceCut.Suite = suite;
            using (var before = NewWatcher())
            {
                await before.CheckAsync(ct);
                await before.ReMergeAsync(source, ct);
            }
            var first = await ReadEvidenceAsync();
            var proposal = first.Row;
            var pr = host.Opened(proposal.PullRequestNumber.ShouldNotBeNull());
            var admitted = first.Runs.Select(run => run.Id).Order().ToArray();
            admitted.Length.ShouldBe(partial ? 1 : 2);
            if (partial)
            {
                proposal.State.ShouldBe(ReviewLayerEvidenceState.Held);
                proposal.CandidateEvalId.ShouldBeNull();
                factory.EvidenceCut.Failures.ShouldBe(1);
            }
            else
            {
                proposal.State.ShouldBe(ReviewLayerEvidenceState.Running);
                proposal.HeadSha.ShouldBe(prHead);
                first.Runs.Select(run => run.EvalId).Order().ShouldBe(new[] { proposal.BaselineEvalId, proposal.CandidateEvalId }.Order());
            }

            if (busy)
            {
                await reviewerEntered.Task.WaitAsync(ct);
                using var pending = await client.PostAsync("/api/review-sources/check", null, ct);
                pending.StatusCode.ShouldBe(HttpStatusCode.OK);
                (await ReadEvidenceAsync()).Row.State.ShouldBe(ReviewLayerEvidenceState.Running);
                pr.ConversationReplies.ShouldBeEmpty();
                pr.Merges.ShouldBeEmpty();
                releaseReviewer.TrySetResult();
            }

            foreach (var id in admitted)
                await WaitForAsync(client, id.ToString(), "Closed");
            // Reconstruct the watcher after recipient completion. The explicit HTTP check takes the same recovery path.
            using (var recovered = NewWatcher())
            {
                await recovered.CheckAndAdvanceEvidenceAsync(ct);
                if (partial)
                    await recovered.ReMergeAsync(source, ct);
            }
            using var response = await client.PostAsync("/api/review-sources/check", null, ct);
            response.StatusCode.ShouldBe(HttpStatusCode.OK);

            var final = await ReadEvidenceAsync();
            final.Runs.Select(run => run.Id).Order().ShouldBe(admitted);
            foreach (var run in final.Runs)
            {
                (run.Status, run.EvalSuite, run.EvalCase, run.EvalRepeat).ShouldBe((ReviewRunStatus.Closed, suite, "lease", 1));
                run.Nodes.ShouldContain(node => node.NodeId == "verify" && node.Status == ReviewNodeStatus.Succeeded && node.CompletedAt != null);
            }
            if (partial)
            {
                final.Runs.ShouldHaveSingleItem().EvalVariant.ShouldBeNull();
                final.Row.State.ShouldBe(ReviewLayerEvidenceState.Held);
                ReviewLayerEvidenceRecovery.Draft(final.Row).Delivery.ShouldNotBeNull().ShouldContain("partial start");
                pr.State.ShouldBe(CodeHostPullRequestState.Open);
                pr.Merges.ShouldBeEmpty();
                final.Pins.ShouldBeEmpty();
            }
            else
            {
                var candidate = final.Runs.Single(run => run.EvalId == proposal.CandidateEvalId);
                ReviewConfigBundleStamp.Read(candidate.ConfigBundles).ShouldNotBeNull().Bundles
                    .Single(bundle => bundle.Kind == ReviewLayerKinds.Team).ShouldSatisfyAllConditions(
                        bundle => bundle.Candidate.ShouldBe(true), bundle => bundle.Sha.ShouldBe(prHead));
                pr.ConversationReplies.ShouldHaveSingleItem().ShouldContain($"<!-- antiphon-layer-evidence:{proposal.Id:N} -->");
                pr.Merges.ShouldHaveSingleItem().HeadSha.ShouldBe(prHead);
                final.Pins.ShouldHaveSingleItem().Id.ShouldBe(proposal.Id);
                final.Row.State.ShouldBe(ReviewLayerEvidenceState.Completed);
            }
        }
        finally
        {
            releaseReviewer.TrySetResult();
            factory.Reviewer.BeforeRun = null;
            factory.EvidenceCut.Clear();
            EvalSettings.Layers = priorLayers;
            host.Capabilities = priorCapabilities;
        }

        ReviewSourceWatcher NewWatcher() => new(factory.Services.GetRequiredService<IServiceScopeFactory>(),
            factory.Services.GetRequiredService<IOptions<ReviewSettings>>(), TimeProvider.System, NullLogger<ReviewSourceWatcher>.Instance);

        async Task<(ReviewLayerEvidenceRecord Row, List<ReviewRun> Runs, List<ReviewSourcePinEvent> Pins)> ReadEvidenceAsync()
        {
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return (await db.ReviewLayerEvidence.AsNoTracking().SingleAsync(row => row.Suite == suite, ct),
                await db.ReviewRuns.AsNoTracking().Include(run => run.Nodes).Where(run => run.EvalSuite == suite).ToListAsync(ct),
                await db.ReviewSourcePinEvents.AsNoTracking().Where(pin => pin.SourceName == source).ToListAsync(ct));
        }
    }

    internal sealed class EvidenceEnqueueCut : SaveChangesInterceptor
    {
        internal string? Suite { get; set; }
        internal int Failures { get; private set; }

        internal void Clear()
        {
            Suite = null;
            Failures = 0;
        }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (Suite is { } suite && eventData.Context!.ChangeTracker.Entries<ReviewRun>().Any(entry =>
                entry.State == EntityState.Added && entry.Entity.EvalSuite == suite && entry.Entity.EvalVariant != null))
            {
                Failures++;
                throw new InvalidOperationException("synthetic candidate enqueue failure");
            }
            return base.SavingChangesAsync(eventData, result, ct);
        }
    }
}
