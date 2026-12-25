using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;
using static Antiphon.Server.Domain.Entities.ReviewLayerEvidenceState;

namespace Antiphon.Tests.Review;

public partial class ReviewLayerReMergeTests
{
    [Test]
    public async Task C2338_Partial_start_does_not_replace_the_pair()
    {
        var fixture = new EvidenceFixture();
        fixture.Evals.StartFailure = new InvalidOperationException("candidate could not start");
        (await fixture.StartAsync()).Gate.ShouldBe(ReviewLayerReMerge.HumanGate);
        await fixture.RecoverAsync(reMerge: true);
        fixture.Evals.Started.ShouldHaveSingleItem();
        fixture.Row.State.ShouldBe(Held);
        fixture.Row.CandidateEvalId.ShouldBeNull();
        fixture.Pr.State.ShouldBe(CodeHostPullRequestState.Open);
        fixture.Pins.ShouldBeEmpty();
    }

    [Test]
    public async Task C2338_Positive_evidence_does_not_change_a_human_gate()
    {
        var fixture = new EvidenceFixture(confidence: 0.79);
        (await fixture.StartAsync()).Gate.ShouldBe(ReviewLayerReMerge.HumanGate);
        fixture.Score();
        await fixture.RecoverAsync();
        fixture.Pr.ConversationReplies.ShouldHaveSingleItem().ShouldContain("No regression");
        fixture.Pr.State.ShouldBe(CodeHostPullRequestState.Open);
        fixture.Pins.ShouldBeEmpty();
    }

    [Test]
    public async Task C2338_Regression_result_never_authorizes_merge()
    {
        var fixture = new EvidenceFixture();
        await fixture.StartAsync();
        fixture.Evals.Result = new ReviewLayerEvidenceResult(0, ReviewLayerCandidateEvals.Regressed, ["The lease case regressed."],
            "Regressed", "The lease case regressed.");
        await fixture.RecoverAsync();
        fixture.Pr.ConversationReplies.ShouldHaveSingleItem().ShouldContain("The lease case regressed.");
        fixture.Pr.State.ShouldBe(CodeHostPullRequestState.Open);
        fixture.Pr.Merges.ShouldBeEmpty();
        fixture.Pins.ShouldBeEmpty();
    }

    [Test]
    [Arguments("missing", "scored", "current pin", "missing")]
    [Arguments("skipped-budget", "scored", "current pin", "skipped-budget")]
    [Arguments("scored", "missing", "candidate", "missing")]
    [Arguments("scored", "skipped-budget", "candidate", "skipped-budget")]
    public async Task C2338_Unscored_comparison_case_holds_automatic_merge(string baselineState, string candidateState,
        string unscoredSide, string unscoredState)
    {
        var fixture = new EvidenceFixture();
        (await fixture.StartAsync()).Evidence.ShouldNotBeNull().HoldsMerge.ShouldBeTrue();
        fixture.Row.OriginalGate.ShouldBe(ReviewLayerReMerge.AutoApproved);

        var baseline = ReviewEvals.Summarise(fixture.Row.BaselineEvalId!, fixture.Row.Suite, [CaseScore(baselineState)]);
        var candidate = ReviewEvals.Summarise(fixture.Row.CandidateEvalId!, fixture.Row.Suite, [CaseScore(candidateState)]);
        var comparison = ReviewLayerCandidateEvals.Result(baseline, candidate, "candidate", "Eval evidence");
        fixture.Evals.Result = new ReviewLayerEvidenceResult(comparison.Pending, comparison.Decision, comparison.Reasons,
            comparison.Summary, comparison.Markdown);
        var mergeAttempts = 0;
        fixture.Host.BeforeMerge = (_, _) => mergeAttempts++;

        var draft = await fixture.RecoverAsync();

        (fixture.Row.Outcome, draft.Gate, mergeAttempts, fixture.Pins.Count).ShouldBe(
            (ReviewLayerCandidateEvals.Regressed, ReviewLayerReMerge.HumanGate, 0, 0));
        fixture.Row.State.ShouldBe(Held);
        fixture.Pr.State.ShouldBe(CodeHostPullRequestState.Open);
        fixture.Pr.Merges.ShouldBeEmpty();
        var reason = $"The case lease was not scored with the {unscoredSide} ({unscoredState}).";
        draft.Evidence.ShouldNotBeNull().Reasons.ShouldNotBeNull().ShouldHaveSingleItem().ShouldBe(reason);
        draft.Delivery.ShouldNotBeNull().ShouldContain(reason);
        fixture.Pr.ConversationReplies.ShouldHaveSingleItem().ShouldContain(reason);

        static ReviewEvalCaseScore CaseScore(string state) => state switch
        {
            "scored" => new("lease", Guid.NewGuid(), state, [new("must find src/Lease.cs", true, "found")], 1, 0, 0),
            "skipped-budget" => new("lease", Guid.NewGuid(), state, [], null, 0, 0),
            _ => new("lease", null, state, [], null, 0, 0),
        };
    }

    [Test]
    [Arguments(true, true)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    public async Task C2338_Empty_comparison_side_holds_automatic_merge(bool baselineEmpty, bool candidateEmpty)
    {
        var fixture = new EvidenceFixture();
        (await fixture.StartAsync()).Evidence.ShouldNotBeNull().HoldsMerge.ShouldBeTrue();
        fixture.Row.OriginalGate.ShouldBe(ReviewLayerReMerge.AutoApproved);

        var scoredCase = new ReviewEvalCaseScore("lease", Guid.NewGuid(), "scored",
            [new("must find src/Lease.cs", true, "found")], 1, 0, 0);
        var baseline = ReviewEvals.Summarise(fixture.Row.BaselineEvalId!, fixture.Row.Suite, baselineEmpty ? [] : [scoredCase]);
        var candidate = ReviewEvals.Summarise(fixture.Row.CandidateEvalId!, fixture.Row.Suite, candidateEmpty ? [] : [scoredCase]);
        var comparison = ReviewLayerCandidateEvals.Result(baseline, candidate, "candidate", "Eval evidence");
        comparison.Pending.ShouldBe(0);
        fixture.Evals.Result = new ReviewLayerEvidenceResult(comparison.Pending, comparison.Decision, comparison.Reasons,
            comparison.Summary, comparison.Markdown);
        var mergeAttempts = 0;
        fixture.Host.BeforeMerge = (_, _) => mergeAttempts++;

        var draft = await fixture.RecoverAsync();

        (fixture.Row.Outcome, draft.Gate, mergeAttempts, fixture.Pins.Count).ShouldBe(
            (ReviewLayerCandidateEvals.Regressed, ReviewLayerReMerge.HumanGate, 0, 0));
        fixture.Row.State.ShouldBe(Held);
        fixture.Pr.State.ShouldBe(CodeHostPullRequestState.Open);
        var reasons = draft.Evidence.ShouldNotBeNull().Reasons.ShouldNotBeNull();
        reasons.Contains("The current pin has no cases to score.").ShouldBe(baselineEmpty);
        reasons.Contains("The candidate has no cases to score.").ShouldBe(candidateEmpty);
    }

    [Test]
    public async Task C2338_Legacy_open_pr_does_not_resume_by_title()
    {
        var fixture = new EvidenceFixture();
        await using var services = fixture.Services();
        using var watcher = Watcher(services, fixture.Settings);
        await watcher.CheckAsync(CancellationToken.None);
        var layer = watcher.LayerSources.ShouldHaveSingleItem();
        fixture.Host.Open(77, ReviewLayerMergePullRequests.Title(layer, OrgTip), "old-reviewer", OrgPin, OrgTip, [], "");
        var draft = await watcher.ReMergeAsync(Name, CancellationToken.None);
        (draft.Gate, draft.PullRequestNumber).ShouldBe((ReviewLayerReMerge.HumanGate, 77));
        await fixture.RecoverAsync(reMerge: true);
        fixture.Evals.Started.ShouldBeEmpty();
        fixture.Host.OpenedPullRequests.ShouldBeEmpty();
        fixture.Pins.ShouldBeEmpty();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C2338_Changed_or_closed_pr_cannot_use_original_evidence(bool close)
    {
        var fixture = new EvidenceFixture();
        await fixture.StartAsync();
        fixture.Score();
        if (close)
            fixture.Pr.State = CodeHostPullRequestState.Closed;
        else
            fixture.Pr.Push(new string('7', 40), [], "");
        var attempts = 0;
        fixture.Host.BeforeMerge = (_, _) => attempts++;
        var draft = await fixture.RecoverAsync();
        draft.Gate.ShouldBe(ReviewLayerReMerge.HumanGate);
        attempts.ShouldBe(0);
        fixture.Pins.ShouldBeEmpty();
    }

    [Test]
    public async Task C2338_Closed_pr_at_evaluated_head_stays_held()
    {
        var fixture = new EvidenceFixture();
        await fixture.StartAsync();
        fixture.Score();
        fixture.Pr.State = CodeHostPullRequestState.Closed;
        var attempts = 0;
        fixture.Host.BeforeMerge = (_, _) => attempts++;
        var draft = await fixture.RecoverAsync();
        attempts.ShouldBe(0);
        draft.Delivery.ShouldNotBeNull().ShouldContain("evaluated pull request is closed");
        fixture.Pr.HeadSha.ShouldBe(fixture.Row.HeadSha);
        fixture.Pins.ShouldBeEmpty();
    }

    [Test]
    public async Task C2338_Push_between_read_and_merge_cannot_use_stale_evidence()
    {
        var fixture = new EvidenceFixture();
        await fixture.StartAsync();
        fixture.Score();
        var replacement = new string('7', 40);
        var attemptedHeads = new List<string>();
        fixture.Host.BeforeMerge = (_, head) =>
        {
            attemptedHeads.Add(head);
            fixture.Pr.Push(replacement, [], "");
        };
        await fixture.RecoverAsync();
        fixture.Pr.HeadSha.ShouldBe(replacement);
        fixture.Pr.State.ShouldBe(CodeHostPullRequestState.Open);
        fixture.Pins.ShouldBeEmpty();
        attemptedHeads.ShouldHaveSingleItem().ShouldBe(fixture.Row.HeadSha);
    }

    [Test]
    public async Task C2338_Cut_before_result_commit_produces_no_host_effect()
    {
        var fixture = new EvidenceFixture();
        await fixture.StartAsync();
        fixture.Score();
        fixture.Store.BeforeUpdate = next =>
        {
            if (next.State == Scored)
                throw new InvalidOperationException("result did not commit");
        };
        await fixture.AdvanceAsync();
        fixture.Pr.ConversationReplies.ShouldBeEmpty();
        fixture.Pr.Merges.ShouldBeEmpty();
        fixture.Row.State.ShouldBe(Running);
        fixture.Store.BeforeUpdate = null;
        await fixture.RecoverAsync();
        fixture.Pr.ConversationReplies.ShouldHaveSingleItem();
        fixture.Pins.ShouldHaveSingleItem();
    }

    [Test]
    public async Task C2338_Lost_comment_ack_reuses_the_durable_marker()
    {
        var fixture = new EvidenceFixture();
        await fixture.StartAsync();
        fixture.Score();
        fixture.Host.AfterConversationReply = (target, id, body) =>
        {
            fixture.Host.Comment(target.PrNumber!.Value, id, "antiphon-bot", "MEMBER", body);
            throw new CodeHostException(CodeHostFailureKind.Unavailable, "lost comment reply");
        };
        await fixture.AdvanceAsync();
        fixture.Row.State.ShouldBe(Commenting);
        fixture.Pr.Merges.ShouldBeEmpty();
        await fixture.RecoverAsync();
        fixture.Pr.ConversationReplies.ShouldHaveSingleItem().ShouldContain($"<!-- antiphon-layer-evidence:{fixture.Row.Id:N} -->");
        fixture.Row.CommentId.ShouldBe("conversation1");
        fixture.Pins.ShouldHaveSingleItem();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C2338_Manual_close_or_merge_is_not_an_automatic_receipt(bool manuallyMerged)
    {
        var fixture = new EvidenceFixture();
        await fixture.StartAsync();
        fixture.Score();
        fixture.Host.BeforeMerge = (_, _) => throw new OperationCanceledException("cut before host applies effect");
        await Should.ThrowAsync<OperationCanceledException>(() => fixture.AdvanceAsync());
        fixture.Row.State.ShouldBe(Merging);
        fixture.Pr.State = manuallyMerged ? CodeHostPullRequestState.Merged : CodeHostPullRequestState.Closed;
        (await fixture.RecoverAsync()).Delivery.ShouldNotBeNull().ShouldContain("no confirmed receipt");
        fixture.Pr.Merges.ShouldBeEmpty();
        fixture.Pins.ShouldBeEmpty();
    }

    [Test]
    public async Task C2338_Confirmed_merge_receipt_recovers_one_audit()
    {
        var fixture = new EvidenceFixture();
        await fixture.StartAsync();
        fixture.Score();
        fixture.Store.FailCompletion = true;
        await fixture.AdvanceAsync();
        fixture.Row.State.ShouldBe(MergeConfirmed);
        fixture.Row.MergeSha.ShouldBe(new string('a', 40));
        fixture.Pr.State.ShouldBe(CodeHostPullRequestState.Merged);
        fixture.Pins.ShouldBeEmpty();

        fixture.Store.FailCompletion = false;
        await fixture.RecoverAsync();
        await fixture.AdvanceAsync();
        fixture.Row.State.ShouldBe(Completed);
        fixture.Pr.Merges.ShouldHaveSingleItem().HeadSha.ShouldBe(fixture.Row.HeadSha);
        fixture.Pins.ShouldHaveSingleItem().Id.ShouldBe(fixture.Row.Id);
    }

    internal sealed class EvidenceFixture
    {
        private readonly MemoryPinStore _pins = new();
        private readonly FakeMergeAgent _agent;
        internal const string Source = Name;
        internal const string OriginalPin = OrgPin;
        internal const string Upstream = OrgTip;
        internal ScriptedCodeHost Host { get; } = ReviewLayerReMergeTests.Host(
            OrgReviewer.Replace("- Missing XML docs.", "- Missing XML docs or comments.", StringComparison.Ordinal));
        internal ScriptedPr Pr => Host.Opened(9001);
        internal ReviewSettings Settings { get; }
        internal MemoryEvidenceStore Store { get; }
        internal ReviewLayerEvidenceRecord Row => Store.Rows.Values.ShouldHaveSingleItem();
        internal IReadOnlyList<ReviewSourcePinEvent> Pins => _pins.Events;
        internal int EvalStarts => Evals.Started.Count;
        internal FakeEvidence Evals { get; } = new();

        internal EvidenceFixture(double confidence = 0.95, Action<ReviewLayerSettings>? configure = null)
        {
            Settings = ReviewLayerReMergeTests.Settings(layers =>
            {
                layers.MergeDelivery = ReviewLayerSettings.DeliverPullRequest;
                layers.MergeEvidence = true;
                configure?.Invoke(layers);
            });
            _agent = new FakeMergeAgent(new ReviewLayerMergeProposal(new Dictionary<string, string>
            {
                ["prompts/append.patch.md"] = TeamPatch.Replace("- Generated client code.", "- Generated client code (also its comments).", StringComparison.Ordinal),
            }, confidence, [], "ok"));
            Store = new MemoryEvidenceStore(_pins);
        }

        internal ServiceProvider Services() => ReviewLayerReMergeTests.Services(Host, _agent, _pins, evidence: Evals, evidenceStore: Store);

        internal async Task<ReviewSourceDraftDto> StartAsync()
        {
            await using var services = Services();
            using var watcher = Watcher(services, Settings);
            await watcher.CheckAsync(CancellationToken.None);
            return await watcher.ReMergeAsync(Name, CancellationToken.None);
        }

        internal void Score() => Evals.Result = new ReviewLayerEvidenceResult(0, ReviewLayerCandidateEvals.NoRegression, [],
            "No regression.", "## No regression");

        internal async Task AdvanceAsync()
        {
            await using var services = Services();
            using var watcher = Watcher(services, Settings);
            await watcher.CheckAndAdvanceEvidenceAsync(CancellationToken.None);
        }

        internal async Task<ReviewSourceDraftDto> RecoverAsync(bool reMerge = false)
        {
            await using var services = Services();
            using var watcher = Watcher(services, Settings);
            await watcher.CheckAndAdvanceEvidenceAsync(CancellationToken.None);
            if (reMerge)
                await watcher.ReMergeAsync(Name, CancellationToken.None);
            return DraftOfRow();
        }

        private ReviewSourceDraftDto DraftOfRow() => ReviewLayerEvidenceRecovery.Draft(Row);

        internal Task DecidePinAsync(string action) => _pins.AddAsync(new ReviewSourcePinEvent
        {
            Id = Guid.NewGuid(), SourceName = Name, ConfigSha = OrgPin, FromSha = OrgPin,
            ToSha = OrgTip, Action = action, At = DateTime.UtcNow, Actor = "ops",
        }, CancellationToken.None);

        internal async Task RejectWithStaleWatcherAsync()
        {
            var ct = CancellationToken.None;
            await using var services = Services();
            using var stale = Watcher(services, Settings);
            await stale.CheckAsync(ct);
            await using var decisionScope = services.CreateAsyncScope();
            using var fresh = Watcher(services, Settings);
            var router = decisionScope.ServiceProvider.GetRequiredService<CodeHostRouter>();
            var options = Microsoft.Extensions.Options.Options.Create(Settings);
            var reads = new ReviewReadScope(null!, options, router);
            var pins = new ReviewSourcePinService(_pins, fresh, options, new ReviewViewer("ops", null, []), reads,
                TimeProvider.System, null!, router, Store);
            await pins.RejectAsync(Name, new ReviewSourceDecisionRequest(OrgTip), ct);
            await stale.AdvanceEvidenceAsync(ct);
        }
    }

    internal sealed class MemoryEvidenceStore(MemoryPinStore pins) : IReviewLayerEvidenceStore
    {
        internal Dictionary<Guid, ReviewLayerEvidenceRecord> Rows { get; } = [];
        internal Action<ReviewLayerEvidenceRecord>? BeforeUpdate { get; set; }
        internal bool FailCompletion { get; set; }
        private readonly SemaphoreSlim _lock = new(1);

        public async Task<IAsyncDisposable?> TryLockSourceAsync(string sourceName, CancellationToken ct) =>
            await _lock.WaitAsync(0, ct) ? new Lock(_lock) : null;
        public Task<ReviewLayerEvidenceRecord?> FindAsync(Guid id, CancellationToken ct) => Task.FromResult(Rows.GetValueOrDefault(id));
        public Task<ReviewLayerEvidenceRecord?> FindAsync(string proposalKey, CancellationToken ct) =>
            Task.FromResult(Rows.Values.SingleOrDefault(row => row.ProposalKey == proposalKey));
        public Task<IReadOnlyList<ReviewLayerEvidenceRecord>> ReadBatchAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ReviewLayerEvidenceRecord>>(Rows.Values.Where(row => row.State < Held).Take(IReviewLayerEvidenceStore.BatchSize).ToList());
        public Task<bool> TryCreateAsync(ReviewLayerEvidenceRecord row, CancellationToken ct) =>
            Task.FromResult(Rows.Values.All(old => old.ProposalKey != row.ProposalKey) && Rows.TryAdd(row.Id, row));
        public Task<bool> TryUpdateAsync(ReviewLayerEvidenceRecord previous, ReviewLayerEvidenceRecord next, CancellationToken ct)
        {
            BeforeUpdate?.Invoke(next);
            if (!Rows.TryGetValue(previous.Id, out var stored) || stored.Version != previous.Version)
                return Task.FromResult(false);
            Rows[next.Id] = next;
            return Task.FromResult(true);
        }
        public Task<bool> IsCurrentPinAsync(ReviewLayerEvidenceRecord row, CancellationToken ct)
        {
            var source = new ReviewSourceSettings { Name = row.SourceName, Sha = row.ConfigSha };
            return Task.FromResult(ReviewSourcePins.Effective(source, pins.Events) == row.FromSha
                && !ReviewSourcePins.IsRejected(source, row.FromSha, row.ToSha, pins.Events));
        }
        public Task<bool> HasUnresolvedMergeAsync(string sourceName, CancellationToken ct) =>
            Task.FromResult(Rows.Values.Any(row => row.SourceName == sourceName && row.State is Merging or MergeConfirmed));
        public async Task<bool> TryCompleteAsync(ReviewLayerEvidenceRecord previous, ReviewLayerEvidenceRecord next,
            ReviewSourcePinEvent audit, CancellationToken ct)
        {
            if (FailCompletion)
                throw new InvalidOperationException("completion transaction did not commit");
            if (!await TryUpdateAsync(previous, next, ct))
                return false;
            await pins.AddAsync(audit, ct);
            return true;
        }

        private sealed class Lock(SemaphoreSlim semaphore) : IAsyncDisposable
        {
            public ValueTask DisposeAsync()
            {
                semaphore.Release();
                return ValueTask.CompletedTask;
            }
        }
    }
}
