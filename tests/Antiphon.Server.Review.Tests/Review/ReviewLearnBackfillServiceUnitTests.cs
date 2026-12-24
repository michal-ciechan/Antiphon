using System.Data;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Learn;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// <see cref="ReviewLearnBackfillService"/> over an in-memory <see cref="IReviewLearnBackfillStore"/> (CARD-1729 Phase 9): the store's
/// constants are the thread sync's and the service's; no unsignalled reply reads nothing more and saves nothing; a reply #190 already
/// stamped keeps its reading and gets one signal, a reply whose run is gone is a problem, and the batch is saved once.
/// Phase9ReviewLearnBackfillStoreTests covers the queries; the backfill route is covered by the learn API tests.
/// </summary>
[Category("Unit")]
public sealed class ReviewLearnBackfillServiceUnitTests
{
    private static readonly DateTime Now = new(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public void The_store_constants_are_the_thread_sync_flag_and_the_service_limit()
    {
        IReviewLearnBackfillStore.ExternalFlag.ShouldBe(ReviewThreadSync.ExternalFlag);
        IReviewLearnBackfillStore.MaxReplies.ShouldBe(ReviewLearnBackfillService.MaxReplies);
    }

    [Test]
    public async Task No_unsignalled_reply_reads_nothing_more_and_saves_nothing()
    {
        var store = new FakeStore(0, [], [], []);
        var work = new CountingWork();
        var since = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

        var result = await Service(store, work).BackfillAsync(new ReviewLearnBackfillRequest(" org/one ", since), default);

        (result.Replies, result.Classified, result.Signals, result.Remaining, result.Problems.Count).ShouldBe((0, 0, 0, 0, 0));
        var marker = ReviewThreadSync.Marker("");
        store.Calls.ShouldBe([$"replies {marker[..^1]} org/one {since:O}"]);
        work.Saves.ShouldBe(0);
    }

    [Test]
    public async Task A_stamped_reply_keeps_its_reading_a_reply_without_its_run_is_a_problem_and_the_batch_saves_once()
    {
        var subject = new ReviewSubject { Id = Guid.NewGuid(), Repo = "org/one", PrNumber = 7 };
        var run = new ReviewRun { Id = Guid.NewGuid(), SubjectId = subject.Id, Subject = subject };
        var finding = new ReviewFinding { Id = Guid.NewGuid(), RunId = run.Id, Key = "F1" };
        var orphan = new ReviewFinding { Id = Guid.NewGuid(), RunId = Guid.NewGuid(), Key = "F2" };
        var stamped = new ReviewFindingEvent
        {
            Id = Guid.NewGuid(), FindingId = finding.Id, ActorLogin = "octocat", CreatedAt = Now,
            Text = "not a bug " + ReviewThreadSync.Marker("11"), Intent = ReviewReplyIntent.FalsePositive, IntentSource = "model",
        };
        var lost = new ReviewFindingEvent { Id = Guid.NewGuid(), FindingId = orphan.Id, ActorLogin = "octocat", CreatedAt = Now, Text = ReviewThreadSync.Marker("12") };
        var store = new FakeStore(5, [stamped, lost], [finding, orphan], [run]);
        var work = new CountingWork();

        var result = await Service(store, work).BackfillAsync(new ReviewLearnBackfillRequest(), default);

        (result.Replies, result.Classified, result.Signals, result.Remaining).ShouldBe((2, 0, 1, 3));
        result.Problems.ShouldHaveSingleItem().ShouldContain($"Run {orphan.RunId} is gone");
        var signal = store.Signals.ShouldHaveSingleItem();
        (signal.FindingEventId, signal.Outcome, signal.Repo, signal.SourceCommentId).ShouldBe((stamped.Id, ReviewReplyIntent.FalsePositive, "org/one", "11"));
        store.Calls[1..].ShouldBe([$"findings {finding.Id},{orphan.Id}", $"runs {run.Id},{orphan.RunId}"]);
        work.Saves.ShouldBe(1);
    }

    private static ReviewLearnBackfillService Service(FakeStore store, CountingWork work)
    {
        var runs = new InMemoryReviewStore();
        var settings = Options.Create(new ReviewSettings { Auth = { Mode = ReviewAuthModes.None } });
        var router = new CodeHostRouter([], Options.Create(new ReviewCodeHostSettings()));
        var reads = new ReviewReadScope(runs, settings, router);
        return new ReviewLearnBackfillService(store, work, reads, new ReviewViewer("admin", null, []), Options.Create(new ReviewPolicySettings()),
            new FixedTime(Now));
    }

    private sealed class FixedTime(DateTime now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(now);
    }

    private sealed class FakeStore(int total, List<ReviewFindingEvent> events, List<ReviewFinding> findings, List<ReviewRun> runs)
        : IReviewLearnBackfillStore
    {
        public List<string> Calls { get; } = [];
        public List<ReviewLearnSignal> Signals { get; } = [];

        public Task<(int Total, List<ReviewFindingEvent> Events)> UnsignalledRepliesAsync(string markerPrefix, string? repo, DateTime? since,
            CancellationToken ct)
        {
            Calls.Add($"replies {markerPrefix} {repo ?? "-"} {since:O}");
            return Task.FromResult((total, events));
        }

        public Task<Dictionary<Guid, ReviewFinding>> FindingsByIdAsync(List<Guid> findingIds, CancellationToken ct)
        {
            Calls.Add($"findings {string.Join(',', findingIds)}");
            return Task.FromResult(findings.Where(f => findingIds.Contains(f.Id)).ToDictionary(f => f.Id));
        }

        public Task<Dictionary<Guid, ReviewRun>> RunsWithSubjectAsync(List<Guid> runIds, CancellationToken ct)
        {
            Calls.Add($"runs {string.Join(',', runIds)}");
            return Task.FromResult(runs.Where(r => runIds.Contains(r.Id)).ToDictionary(r => r.Id));
        }

        public Task<Dictionary<Guid, ReviewRun>> RunsWithIterationsAsync(List<Guid> runIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<Dictionary<Guid, ReviewFindingEvent>> EventsByIdAsync(List<Guid> eventIds, CancellationToken ct) => throw new NotSupportedException();
        public void AddSignal(ReviewLearnSignal signal) => Signals.Add(signal);
    }

    private sealed class CountingWork : IUnitOfWork
    {
        public int Saves { get; private set; }
        public bool InTransaction => false;
        public Task<ITransactionScope> BeginAsync(CancellationToken ct, IsolationLevel? isolation = null, bool joinExisting = true) =>
            throw new InvalidOperationException("no transaction expected");
        public Task SaveAsync(CancellationToken ct) { Saves++; return Task.CompletedTask; }
        public Task<SaveOutcome> TrySaveAsync(CancellationToken ct, bool captureConcurrencyConflict = true) =>
            throw new InvalidOperationException("no TrySave expected");
        public void Discard() { }
    }
}
