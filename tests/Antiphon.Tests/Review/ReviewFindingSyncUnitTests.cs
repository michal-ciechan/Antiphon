using System.Data;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// <see cref="ReviewFindingSync"/> over an in-memory <see cref="IReviewFindingSyncStore"/> and unit of work (CARD-1729
/// Phase 9): no pending response reads nothing more and saves nothing; a response on a run with no code host is marked
/// not applicable, the finding with it, in one save before the run's change is published. Phase9ReviewFindingSyncStoreTests
/// covers the queries.
/// </summary>
[Category("Unit")]
public sealed class ReviewFindingSyncUnitTests
{
    [Test]
    public async Task No_pending_response_reads_no_finding_and_saves_nothing()
    {
        var store = new FakeStore([], []);
        var work = new CountingWork();

        (await Sync(store, work, new MockEventBus()).SyncAsync(default)).ShouldBe(0);

        store.FindingReads.ShouldBe(0);
        work.Saves.ShouldBe(0);
    }

    [Test]
    public async Task A_response_with_no_code_host_is_not_applicable_and_saved_once()
    {
        var runId = Guid.NewGuid();
        var finding = new ReviewFinding { Id = Guid.NewGuid(), RunId = runId, Key = "F1" };
        var evt = new ReviewFindingEvent { Id = Guid.NewGuid(), FindingId = finding.Id, SyncState = ReviewSyncState.Pending };
        finding.Events.Add(evt);
        var subject = new ReviewSubject { Host = ReviewHost.GitHub, Repo = "org/repo", PrNumber = 1 };
        var store = new FakeStore([finding], [new ReviewFindingSyncRun(runId, subject, null, "head")]);
        var work = new CountingWork();
        var events = new MockEventBus();

        (await Sync(store, work, events).SyncAsync(default)).ShouldBe(1);

        evt.SyncState.ShouldBe(ReviewSyncState.NotApplicable);
        finding.SyncState.ShouldBe(ReviewSyncState.NotApplicable);
        work.Saves.ShouldBe(1);
        events.PublishedEvents.Count.ShouldBe(1);
    }

    [Test]
    public async Task Summary_only_settlement_is_one_capped_conversation_comment()
    {
        var runId = Guid.NewGuid();
        var settlement = Pending("F1", "Dismissed.\n\n(dispute settlement F1 dismissed)", runId);
        var ordinary = Pending("F2", "Still looking.", runId);
        var (sync, _, pr) = Hosted([settlement, ordinary], runId);

        (await sync.SyncAsync(default)).ShouldBe(2);

        pr.ConversationReplies.ShouldBe([settlement.Events[0].Text!]);
        settlement.Events[0].SyncState.ShouldBe(ReviewSyncState.Synced);
        ordinary.Events[0].SyncState.ShouldBe(ReviewSyncState.NotApplicable);
    }

    [Test]
    public async Task Summary_settlement_stays_pending_when_the_post_is_unavailable()
    {
        var runId = Guid.NewGuid();
        var settlement = Pending("F1", "Dismissed.\n\n(dispute settlement F1 dismissed)", runId);
        var (sync, host, _) = Hosted([settlement], runId);
        host.BeforeConversationReply = (_, _) => throw new CodeHostException(CodeHostFailureKind.Unavailable, "down");

        (await sync.SyncAsync(default)).ShouldBe(1);

        settlement.Events[0].SyncState.ShouldBe(ReviewSyncState.Pending);
    }

    private static ReviewFinding Pending(string key, string text, Guid runId)
    {
        var finding = new ReviewFinding { Id = Guid.NewGuid(), RunId = runId, Key = key };
        finding.Events.Add(new ReviewFindingEvent
        {
            Id = Guid.NewGuid(),
            FindingId = finding.Id,
            Action = key == "F2" ? ReviewFindingAction.Reply : ReviewFindingAction.Dismiss,
            Text = text,
            SyncState = ReviewSyncState.Pending,
            CreatedAt = DateTime.UtcNow,
        });
        return finding;
    }

    private static (ReviewFindingSync Sync, ScriptedCodeHost Host, ScriptedPr Pr) Hosted(IReadOnlyList<ReviewFinding> findings, Guid runId)
    {
        var host = new ScriptedCodeHost();
        var pr = host.Open(1, "Dispute", "author", new string('a', 40), new string('b', 40), [], "");
        var codeHosts = new ReviewCodeHostSettings();
        codeHosts.ApplyDefaults();
        var subject = new ReviewSubject { Host = ReviewHost.GitHub, Repo = "org/repo", PrNumber = 1 };
        var store = new FakeStore(findings.ToList(), [new ReviewFindingSyncRun(runId, subject, null, "head")]);
        var sync = new ReviewFindingSync(store, new CountingWork(), new CodeHostRouter([host], Options.Create(codeHosts)), new MockEventBus(),
            TimeProvider.System, Options.Create(new ReviewSettings()), NullLogger<ReviewFindingSync>.Instance, Options.Create(new ReviewPolicySettings()));
        return (sync, host, pr);
    }

    private static ReviewFindingSync Sync(IReviewFindingSyncStore store, IUnitOfWork work, MockEventBus events) => new(store, work,
        new CodeHostRouter([], Options.Create(new ReviewCodeHostSettings())), events, TimeProvider.System, Options.Create(new ReviewSettings()),
        NullLogger<ReviewFindingSync>.Instance, Options.Create(new ReviewPolicySettings()));

    private sealed class FakeStore(List<ReviewFinding> findings, List<ReviewFindingSyncRun> runs) : IReviewFindingSyncStore
    {
        public int FindingReads { get; private set; }

        public Task<List<Guid>> PendingFindingIdsAsync(CancellationToken ct) => Task.FromResult(findings.Select(f => f.Id).ToList());

        public Task<List<ReviewFinding>> TrackedFindingsAsync(List<Guid> pending, CancellationToken ct)
        {
            FindingReads++;
            return Task.FromResult(findings.Where(f => pending.Contains(f.Id)).ToList());
        }

        public Task<Dictionary<Guid, ReviewFindingSyncRun>> RunsAsync(List<Guid> runIds, CancellationToken ct) =>
            Task.FromResult(runs.Where(r => runIds.Contains(r.Id)).ToDictionary(r => r.Id));
    }

    private sealed class CountingWork : IUnitOfWork
    {
        public int Saves { get; private set; }
        public bool InTransaction => false;

        public Task<ITransactionScope> BeginAsync(CancellationToken ct, IsolationLevel? isolation = null, bool joinExisting = true) =>
            throw new NotSupportedException();

        public Task SaveAsync(CancellationToken ct)
        {
            Saves++;
            return Task.CompletedTask;
        }

        public Task<SaveOutcome> TrySaveAsync(CancellationToken ct, bool captureConcurrencyConflict = true) => throw new NotSupportedException();

        public void Discard() { }
    }
}
