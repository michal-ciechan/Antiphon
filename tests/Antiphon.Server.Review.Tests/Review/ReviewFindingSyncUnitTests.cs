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

    /// <summary>
    /// CARD-2452 (D-4): a bot <c>Fixed</c> that resolves another reviewer's outdated thread posts the sentence only when the reply
    /// audience allows the thread's author; a person under the <c>bots</c> default gets the thread resolved and no reply.
    /// </summary>
    [Test]
    public async Task Outdated_resolve_posts_the_sentence_only_when_the_audience_allows()
    {
        var host = new ScriptedCodeHost();
        var hosts = new ReviewCodeHostSettings();
        hosts.ApplyDefaults();
        var router = new CodeHostRouter(new ICodeHost[] { host }, Options.Create(hosts));

        host.Open(1, "t", "erin", "abc", "def", [], "");
        var (_, personThread) = await SyncOutdatedFixed(router, "erin", "991");
        host.Pr(1).Replies.ShouldBeEmpty("the bots audience posts nothing to a person's thread");
        host.Pr(1).Resolved.ShouldContain(personThread, "the thread is resolved without a reply");

        host.Open(1, "t", "erin", "abc", "def", [], "");
        var (_, botThread) = await SyncOutdatedFixed(router, "coderabbit[bot]", "992");
        var body = host.Pr(1).Replies.ShouldHaveSingleItem("a bot author is in the bots audience").Body;
        body.ShouldStartWith("Fixed.");
        body.ShouldContain(ReviewThreadVerdicts.OutdatedPrefix);
        host.Pr(1).Resolved.ShouldContain(botThread);
    }

    /// <summary>
    /// CARD-2452 Review 18d5bdc5 D-1: Antiphon's fix-check confirmation on its own finding (a bot <c>Fixed</c> whose text also starts
    /// with <c>Outdated at </c>, <c>ReviewFixVerifier</c>'s claimed-outdated verdict) is not another reviewer's outdated thread; under
    /// the default audience it is still posted, then the thread is resolved.
    /// </summary>
    [Test]
    public async Task Own_fix_check_outdated_confirmation_is_still_posted_under_the_default_audience()
    {
        const string Confirmation = "Outdated at abcdefg: the code it is about is gone; erin marked it fixed (Antiphon's fix check, p=0.93).";
        var host = new ScriptedCodeHost();
        var hosts = new ReviewCodeHostSettings();
        hosts.ApplyDefaults();
        var router = new CodeHostRouter(new ICodeHost[] { host }, Options.Create(hosts));
        host.Open(1, "t", "erin", "abc", "def", [], "");

        var runId = Guid.NewGuid();
        var finding = new ReviewFinding
        {
            Id = Guid.NewGuid(),
            RunId = runId,
            Key = "F1",
            CheckId = "lease-leak",
            FilePath = "src/Lease.cs",
            LineStart = 4,
            Status = ReviewFindingStatus.Fixed,
            ExternalCommentId = "993",
            ExternalThreadId = "T993",
            SyncState = ReviewSyncState.Pending,
        };
        var evt = new ReviewFindingEvent
        {
            Id = Guid.NewGuid(),
            FindingId = finding.Id,
            Action = ReviewFindingAction.Fixed,
            ActorLogin = Antiphon.Server.Application.Review.Execution.ReviewWalk.BotLogin,
            Text = Confirmation,
            SyncState = ReviewSyncState.Pending,
            CreatedAt = DateTime.UtcNow,
        };
        finding.Events.Add(evt);
        var subject = new ReviewSubject { Host = ReviewHost.GitHub, Repo = "acme/widgets", PrNumber = 1 };
        var store = new FakeStore([finding], [new ReviewFindingSyncRun(runId, subject, null, "def")]);
        var sync = new ReviewFindingSync(store, new CountingWork(), router, new MockEventBus(), TimeProvider.System,
            Options.Create(new ReviewSettings()), NullLogger<ReviewFindingSync>.Instance, Options.Create(new ReviewPolicySettings()));

        (await sync.SyncAsync(default)).ShouldBe(1);

        var body = host.Pr(1).Replies.ShouldHaveSingleItem("Antiphon's own fix-check confirmation is posted under the default audience").Body;
        body.ShouldStartWith("Fixed.");
        body.ShouldContain(Confirmation);
        body.ShouldContain($"<!-- antiphon-thread-reply:{evt.Id:N} -->");
        host.Pr(1).Resolved.ShouldContain("T993");
        evt.SyncState.ShouldBe(ReviewSyncState.Synced);
    }

    private const string NoPermission = "GitHub GraphQL: reviewer-bot does not have the correct permissions to execute ResolveReviewThread";

    /// <summary>
    /// GitHub #363: the reply posts and the resolve is refused: the event records the resolve as the failed operation, the kind and the
    /// message, and is Failed; a later pass makes no reply call and no resolve call.
    /// </summary>
    [Test]
    public async Task C363_a_refused_resolve_after_a_posted_reply_records_the_resolve_and_is_not_retried_by_itself()
    {
        var (host, router) = Host();
        host.Pr(1).ResolveFailure = () => new CodeHostException(CodeHostFailureKind.Rejected, NoPermission);
        var (finding, evt, store) = BotFixed();
        var sync = SyncWith(store, router, TimeProvider.System);

        (await sync.SyncAsync(default)).ShouldBe(1);
        (await sync.SyncAsync(default)).ShouldBe(0, "a Failed event is not retried on later passes");

        host.Pr(1).Replies.Count.ShouldBe(1);
        host.Pr(1).ResolveAttempts.ShouldBe(1);
        (evt.SyncState, evt.SyncFailedOperation, evt.SyncErrorKind, evt.SyncError, evt.SyncAttempts)
            .ShouldBe((ReviewSyncState.Failed, "resolve", "Rejected", NoPermission, 1));
        finding.SyncState.ShouldBe(ReviewSyncState.Failed);
        ReviewService.ToDto(finding).SyncIssue.ShouldNotBeNull().Operation.ShouldBe("resolve");
    }

    /// <summary>
    /// GitHub #356: a refused resolve whose host then remembers read access is that account's limit: Synced with a NoAccess note,
    /// and once remembered, later resolves are not tried at all.
    /// </summary>
    [Test]
    public async Task C356_a_read_only_account_replies_and_records_the_skipped_resolve_instead_of_failing()
    {
        const string Why = "Not resolved: the reviewer account reviewer-bot has read access to acme/widgets.";
        var (host, router) = Host();
        host.Pr(1).ResolveFailure = () =>
        {
            host.ThreadResolvesRefusedReason = Why;
            return new CodeHostException(CodeHostFailureKind.Rejected, NoPermission);
        };
        var (finding, evt, store) = BotFixed();
        (await SyncWith(store, router, TimeProvider.System).SyncAsync(default)).ShouldBe(1);
        (evt.SyncState, evt.SyncFailedOperation, evt.SyncErrorKind, evt.SyncError).ShouldBe((ReviewSyncState.Synced, "resolve", "NoAccess", Why));
        finding.SyncState.ShouldBe(ReviewSyncState.Synced);

        var (_, second, secondStore) = BotFixed("994");
        (await SyncWith(secondStore, router, TimeProvider.System).SyncAsync(default)).ShouldBe(1);
        host.Pr(1).ResolveAttempts.ShouldBe(1, "the remembered refusal skips the resolve call");
        host.Pr(1).Replies.Count.ShouldBe(2);
        second.SyncErrorKind.ShouldBe("NoAccess");
    }

    /// <summary>
    /// GitHub #363: an unavailable host keeps the event Pending: retried on the next pass once, then with backoff; a pass before it is
    /// due makes no call.
    /// </summary>
    [Test]
    public async Task C363_an_unavailable_host_backs_off_and_retries_when_due()
    {
        var (host, router) = Host();
        var failures = 2;
        host.Pr(1).ResolveFailure = () => failures-- > 0 ? new CodeHostException(CodeHostFailureKind.Unavailable, "502 Bad Gateway") : null;
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero));
        var (finding, evt, store) = BotFixed();
        var sync = SyncWith(store, router, clock);

        await sync.SyncAsync(default);
        (evt.SyncState, evt.SyncAttempts, evt.SyncFailedOperation, evt.SyncNextAttemptAt).ShouldBe((ReviewSyncState.Pending, 1, "resolve", (DateTime?)null));
        await sync.SyncAsync(default);
        (evt.SyncState, evt.SyncAttempts).ShouldBe((ReviewSyncState.Pending, 2));
        evt.SyncNextAttemptAt.ShouldBe(clock.GetUtcNow().UtcDateTime.AddMinutes(1));
        (await sync.SyncAsync(default)).ShouldBe(0, "not due yet");

        clock.Advance(TimeSpan.FromMinutes(1));
        (await sync.SyncAsync(default)).ShouldBe(1);
        evt.SyncState.ShouldBe(ReviewSyncState.Synced);
        evt.SyncFailedOperation.ShouldBeNull();
        host.Pr(1).Replies.Count.ShouldBe(1, "the reply that posted is not posted again");
        host.Pr(1).ResolveAttempts.ShouldBe(3);
        finding.SyncState.ShouldBe(ReviewSyncState.Synced);
    }

    /// <summary>
    /// GitHub #363: a manual retry sets the Failed event Pending; the next pass retries only the resolve (no duplicate reply); and a
    /// thread resolved on the code host settles a resolve-only failure.
    /// </summary>
    [Test]
    public async Task C363_a_retry_resolves_without_a_second_reply_and_a_resolved_thread_settles_the_failure()
    {
        var (host, router) = Host();
        var refuse = true;
        host.Pr(1).ResolveFailure = () => refuse ? new CodeHostException(CodeHostFailureKind.Rejected, NoPermission) : null;
        var (finding, evt, store) = BotFixed();
        var sync = SyncWith(store, router, TimeProvider.System);
        await sync.SyncAsync(default);
        evt.SyncState.ShouldBe(ReviewSyncState.Failed);

        refuse = false;
        ReviewFindingSync.ResetFailed([finding], DateTime.UtcNow).ShouldBe(1);
        (evt.SyncState, evt.SyncAttempts).ShouldBe((ReviewSyncState.Pending, 0));
        (await sync.SyncAsync(default)).ShouldBe(1);
        host.Pr(1).Replies.Count.ShouldBe(1);
        host.Pr(1).Resolved.ShouldContain("T993");
        finding.SyncState.ShouldBe(ReviewSyncState.Synced);

        var (other, otherEvt, otherStore) = BotFixed("995");
        refuse = true;
        await SyncWith(otherStore, router, TimeProvider.System).SyncAsync(default);
        other.SyncState.ShouldBe(ReviewSyncState.Failed);
        ReviewFindingSync.SettleResolvedThread(other, "erin", DateTime.UtcNow).ShouldBeTrue();
        (otherEvt.SyncState, otherEvt.SyncFailedOperation, otherEvt.SyncError)
            .ShouldBe((ReviewSyncState.Synced, (string?)null, "The thread was resolved on the code host by erin."));
        other.SyncState.ShouldBe(ReviewSyncState.Synced);
    }

    private static (ScriptedCodeHost Host, CodeHostRouter Router) Host()
    {
        var host = new ScriptedCodeHost();
        var hosts = new ReviewCodeHostSettings();
        hosts.ApplyDefaults();
        host.Open(1, "t", "erin", "abc", "def", [], "");
        return (host, new CodeHostRouter(new ICodeHost[] { host }, Options.Create(hosts)));
    }

    private static (ReviewFinding Finding, ReviewFindingEvent Event, FakeStore Store) BotFixed(string commentId = "993")
    {
        var runId = Guid.NewGuid();
        var finding = new ReviewFinding
        {
            Id = Guid.NewGuid(), RunId = runId, Key = "F1", CheckId = "lease-leak", FilePath = "src/Lease.cs", LineStart = 4,
            Status = ReviewFindingStatus.Fixed, ExternalCommentId = commentId, ExternalThreadId = "T" + commentId, SyncState = ReviewSyncState.Pending,
        };
        var evt = new ReviewFindingEvent
        {
            Id = Guid.NewGuid(), FindingId = finding.Id, Action = ReviewFindingAction.Fixed,
            ActorLogin = Antiphon.Server.Application.Review.Execution.ReviewWalk.BotLogin, Text = "Gone at the head.",
            SyncState = ReviewSyncState.Pending, CreatedAt = DateTime.UtcNow,
        };
        finding.Events.Add(evt);
        var subject = new ReviewSubject { Host = ReviewHost.GitHub, Repo = "acme/widgets", PrNumber = 1 };
        return (finding, evt, new FakeStore([finding], [new ReviewFindingSyncRun(runId, subject, null, "def")]));
    }

    private static ReviewFindingSync SyncWith(FakeStore store, CodeHostRouter router, TimeProvider clock) => new(store, new CountingWork(), router,
        new MockEventBus(), clock, Options.Create(new ReviewSettings()), NullLogger<ReviewFindingSync>.Instance, Options.Create(new ReviewPolicySettings()));

    private static async Task<(ReviewFinding Finding, string ThreadId)> SyncOutdatedFixed(CodeHostRouter router, string login, string commentId)
    {
        var runId = Guid.NewGuid();
        var finding = new ReviewFinding
        {
            Id = Guid.NewGuid(),
            RunId = runId,
            Key = "F1",
            CheckId = ReviewThreadSync.ExternalCheckPrefix + login,
            Flags = [ReviewThreadSync.ExternalFlag],
            FilePath = "src/Lease.cs",
            LineStart = 4,
            Status = ReviewFindingStatus.Fixed,
            ExternalCommentId = commentId,
            ExternalThreadId = "T" + commentId,
            SyncState = ReviewSyncState.Pending,
        };
        finding.Events.Add(new ReviewFindingEvent
        {
            Id = Guid.NewGuid(),
            FindingId = finding.Id,
            Action = ReviewFindingAction.Fixed,
            ActorLogin = Antiphon.Server.Application.Review.Execution.ReviewWalk.BotLogin,
            Text = "Outdated at abcdefg at src/Lease.cs:4: the thread's code is gone at the head (Antiphon's check).",
            SyncState = ReviewSyncState.Pending,
            CreatedAt = DateTime.UtcNow,
        });
        var subject = new ReviewSubject { Host = ReviewHost.GitHub, Repo = "acme/widgets", PrNumber = 1 };
        var store = new FakeStore([finding], [new ReviewFindingSyncRun(runId, subject, null, "def")]);
        var sync = new ReviewFindingSync(store, new CountingWork(), router, new MockEventBus(), TimeProvider.System,
            Options.Create(new ReviewSettings()), NullLogger<ReviewFindingSync>.Instance, Options.Create(new ReviewPolicySettings()));

        (await sync.SyncAsync(default)).ShouldBe(1);
        return (finding, finding.ExternalThreadId!);
    }

    private static ReviewFindingSync Sync(IReviewFindingSyncStore store, IUnitOfWork work, MockEventBus events) => new(store, work,
        new CodeHostRouter([], Options.Create(new ReviewCodeHostSettings())), events, TimeProvider.System, Options.Create(new ReviewSettings()),
        NullLogger<ReviewFindingSync>.Instance, Options.Create(new ReviewPolicySettings()));

    private sealed class FakeStore(List<ReviewFinding> findings, List<ReviewFindingSyncRun> runs) : IReviewFindingSyncStore
    {
        private readonly Dictionary<(string, string), int> _attempts = [];
        private readonly HashSet<(string, string)> _sent = [];

        public Task<bool> RecordThreadReplyAttemptAsync(string repo, string key, int pr, DateTime now, CancellationToken ct)
        {
            _attempts[(repo, key)] = _attempts.GetValueOrDefault((repo, key)) + 1;
            return Task.FromResult(!_sent.Contains((repo, key)));
        }

        public Task<int?> ClaimThreadReplyAsync(string repo, string key, DateTime now, CancellationToken ct) =>
            Task.FromResult<int?>(_sent.Add((repo, key)) ? _attempts[(repo, key)] : null);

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

    private sealed class CountingWork : IUnitOfWork, ITransactionScope
    {
        public int Saves { get; private set; }
        public bool InTransaction { get; private set; }
        public bool Owned => true;

        public Task<ITransactionScope> BeginAsync(CancellationToken ct, IsolationLevel? isolation = null, bool joinExisting = true)
        {
            InTransaction.ShouldBeFalse();
            InTransaction = true;
            return Task.FromResult<ITransactionScope>(this);
        }

        public Task CommitAsync(CancellationToken ct) => Task.CompletedTask;
        public Task RollbackAsync(CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync()
        {
            InTransaction = false;
            return ValueTask.CompletedTask;
        }

        public Task SaveAsync(CancellationToken ct)
        {
            Saves++;
            return Task.CompletedTask;
        }

        public Task<SaveOutcome> TrySaveAsync(CancellationToken ct, bool captureConcurrencyConflict = true) => throw new NotSupportedException();

        public void Discard() { }
    }
}
